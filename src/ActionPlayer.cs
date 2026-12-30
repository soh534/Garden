using Garden;
using NLog;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Garden
{
    public class ActionPlayer
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        // One event of an action, as it is queued and played
        public class MouseEvent
        {
            public DateTime Timestamp { get; set; }
            public int X { get; set; } // Window-relative coordinates
            public int Y { get; set; } // Window-relative coordinates
            public bool IsMouseDown { get; set; } // true for down, false for up
            public bool IsMouseMove { get; set; } = false;
            public bool IsRightClick { get; set; } = false;
            public bool IsFirstInBatch { get; set; } = false;
            public int WaitMs { get; set; } = 0;
        }

        private readonly Scripts _scripts;
        private readonly ConcurrentQueue<MouseEvent> _actionQueue;

        // real time information of executing action
        private int _latestX, _latestY;
        private int _nextX, _nextY;
        private DateTime _latestTime;
        private DateTime _nextTime;
        private DateTime _lastActionTime = DateTime.MinValue;
        private DateTime _lastActionTimestamp = DateTime.MinValue;

        // Current cursor position for visualization
        private OpenCvSharp.Point? _currentCursorPosition = null;
        public OpenCvSharp.Point? CurrentCursorPosition => _currentCursorPosition;

        // True when no queued action events remain to play.
        public bool IsIdle => _actionQueue.IsEmpty;

        public ActionPlayer(Scripts scripts, ConcurrentQueue<MouseEvent> actionQueue)
        {
            _scripts = scripts;
            _actionQueue = actionQueue;
        }

        // Three actions come with the engine and need no recording, and no
        // recording can take their names:
        //   touch  the finger goes down at a place, is at each next place after
        //          a time, and comes up at the last
        //   tap    a touch that stays at its place for a short time
        //   back   the BACK key
        // Everything else is a recording in the script's own actions folder.
        public const string Touch = "touch";
        public const string Tap = "tap";
        public const string Back = "back";
        private const int TapPressMs = 187;
        private const int BackKeyMs = 48;

        public static bool IsBuiltIn(string actionName) => actionName == Touch || actionName == Tap || actionName == Back;

        // The one place numbers become a touch's events: x y, then ms x y for
        // each further place. Down at the first, a move at each one between,
        // up at the last.
        private static List<MouseEvent> TouchEvents(IReadOnlyList<int> numbers)
        {
            bool shaped = numbers.Count >= 5 && (numbers.Count - 2) % 3 == 0;
            for (int i = 2; shaped && i < numbers.Count; i += 3)
            {
                shaped = numbers[i] > 0;
            }
            if (!shaped)
            {
                throw new InvalidOperationException("touch takes its whole path: <x> <y> <ms> <x> <y> [<ms> <x> <y> ...], places in phone pixels with the time from each to the next");
            }
            DateTime at = DateTime.UnixEpoch;
            var events = new List<MouseEvent> { new MouseEvent { Timestamp = at, X = numbers[0], Y = numbers[1], IsMouseDown = true } };
            for (int i = 2; i < numbers.Count; i += 3)
            {
                at = at.AddMilliseconds(numbers[i]);
                events.Add(new MouseEvent { Timestamp = at, X = numbers[i + 1], Y = numbers[i + 2], IsMouseMove = i + 3 < numbers.Count });
            }
            return events;
        }

        private static List<MouseEvent> BackKey()
        {
            DateTime at = DateTime.UnixEpoch;
            return new List<MouseEvent>
            {
                new MouseEvent { Timestamp = at, IsMouseDown = true, IsRightClick = true },
                new MouseEvent { Timestamp = at.AddMilliseconds(BackKeyMs), IsMouseDown = false, IsRightClick = true },
            };
        }

        public bool Has(string script, string actionName)
        {
            return IsBuiltIn(actionName) || File.Exists(Path.Combine(_scripts.ActionDir(script), $"{actionName}.json"));
        }

        private class StoredEvent
        {
            public DateTime Timestamp { get; set; }
            public double X { get; set; }
            public double Y { get; set; }
            public bool IsMouseDown { get; set; }
            public bool IsMouseMove { get; set; }
            public bool IsRightClick { get; set; }
        }

        // The one place a name, and the numbers given with it, become events to
        // send. The numbers are the part of its path the action does not know
        // itself. A recording knows all of it: no numbers plays it where it was
        // recorded, and a place (x y) puts its first touch there. A tap knows
        // only how long it presses, so it needs its place. A touch knows
        // nothing, so its whole path is given. A name the script does not have
        // is an error, never "nothing happens".
        private List<MouseEvent> LoadAction(string script, string actionName, IReadOnlyList<int> numbers)
        {
            if (actionName == Touch)
            {
                var path = TouchEvents(numbers);
                int w = InputManager.PhoneWidth;
                int h = InputManager.PhoneHeight;
                if (path.Any(e => e.X < 0 || e.X >= w || e.Y < 0 || e.Y >= h))
                {
                    throw new InvalidOperationException($"a touch stays on the screen ({w}x{h})");
                }
                return path;
            }
            if (actionName == Tap)
            {
                if (numbers.Count != 2)
                {
                    throw new InvalidOperationException("tap needs a place: queueActionAt(\"tap\", image)");
                }
                return TouchEvents(new[] { numbers[0], numbers[1], TapPressMs, numbers[0], numbers[1] });
            }
            if (numbers.Count != 0 && numbers.Count != 2)
            {
                throw new InvalidOperationException($"{actionName} takes a place (x y) or nothing, not {numbers.Count} numbers");
            }
            List<MouseEvent> events = actionName == Back ? BackKey() : Recorded(script, actionName);
            if (numbers.Count == 2)
            {
                MoveTo(events, numbers[0], numbers[1]);
            }
            return events;
        }

        // A recording's events, read from its file in the script's actions folder.
        private List<MouseEvent> Recorded(string script, string actionName)
        {
            string filePath = Path.Combine(_scripts.ActionDir(script), $"{actionName}.json");

            if (!File.Exists(filePath))
            {
                throw new InvalidOperationException($"{script} has no action called '{actionName}' (looked in {script}/actions)");
            }

            try
            {
                string jsonString = File.ReadAllText(filePath);
                var stored = JsonSerializer.Deserialize<List<StoredEvent>>(jsonString);

                if (stored == null || stored.Count == 0)
                {
                    throw new InvalidOperationException($"{script}'s action '{actionName}' holds no events");
                }

                int w = InputManager.PhoneWidth;
                int h = InputManager.PhoneHeight;
                Logger.Info($"Loaded {stored.Count} events from {actionName} (phone {w}x{h})");

                return stored.Select(e => new MouseEvent
                {
                    Timestamp = e.Timestamp,
                    X = (int)(e.X * w),
                    Y = (int)(e.Y * h),
                    IsMouseDown = e.IsMouseDown,
                    IsMouseMove = e.IsMouseMove,
                    IsRightClick = e.IsRightClick
                }).ToList();
            }
            catch (Exception ex)
            {
                Logger.Error($"Error loading action file: {ex.Message}");
                throw;
            }
        }

        public void ListActions(string script)
        {
            string dir = _scripts.ActionDir(script);
            var files = Directory.Exists(dir)
                ? Directory.GetFiles(dir, "*.json")
                    .Select(Path.GetFileNameWithoutExtension)
                    .Where(n => n != null && !IsBuiltIn(n))
                    .OrderBy(n => n)
                    .ToList()
                : new List<string?>();
            Console.WriteLine($"\nActions of {script} ({files.Count + 3}):");
            Console.WriteLine("==========================================");
            Console.WriteLine($"  {Touch}  (comes with the engine)");
            Console.WriteLine($"  {Tap}    (comes with the engine)");
            Console.WriteLine($"  {Back}   (comes with the engine)");
            foreach (var name in files) { Console.WriteLine($"  {name}"); }
            Console.WriteLine("==========================================\n");
        }

        public void RemoveAction(string script, string actionName)
        {
            string filePath = Path.Combine(_scripts.ActionDir(script), $"{actionName}.json");
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
                Console.WriteLine($"Removed action '{actionName}'");
            }
            else
            {
                Console.WriteLine($"Action '{actionName}' not found");
            }
        }

        public void QueueReplay(string script, string actionName, IReadOnlyList<int> numbers)
        {
            Queue(LoadAction(script, actionName, numbers));
        }

        public void QueueWait(int ms)
        {
            _actionQueue.Enqueue(new MouseEvent { WaitMs = ms });
        }

        // An action's events, moved so the first of them is at a place.
        private static void MoveTo(List<MouseEvent> events, int x, int y)
        {
            int offsetX = x - events[0].X;
            int offsetY = y - events[0].Y;
            Logger.Info($"Moving {events.Count} events to ({x}, {y}), offset ({offsetX}, {offsetY})");
            foreach (var evt in events)
            {
                evt.X += offsetX;
                evt.Y += offsetY;
            }
        }

        // The one place an action's events are put on the queue.
        private void Queue(List<MouseEvent> events)
        {
            Logger.Info($"Queueing {events.Count} events");
            events[0].IsFirstInBatch = true;
            foreach (var evt in events)
            {
                _actionQueue.Enqueue(evt);
            }
        }

        private OpenCvSharp.Point? CalculateCurrentCursorPosition(DateTime currentTime)
        {
            // Calculate interpolation progress (0.0 to 1.0)
            double totalDuration = (_nextTime - _latestTime).TotalMilliseconds;
            double elapsed = (currentTime - _latestTime).TotalMilliseconds;
            double progress = Math.Clamp(elapsed / totalDuration, 0.0, 1.0);

            // Interpolate position
            int currentX = (int)(_latestX + (_nextX - _latestX) * progress);
            int currentY = (int)(_latestY + (_nextY - _latestY) * progress);

            return new OpenCvSharp.Point(currentX, currentY);
        }

        public void StepAction(DateTime time)
        {
            void ResetTiming()
            {
                _currentCursorPosition = null;
                _lastActionTime = DateTime.MinValue;
                _lastActionTimestamp = DateTime.MinValue;
            }

            // Queue is empty - clear visualization and reset timing
            if (!_actionQueue.TryPeek(out var nextAction))
            {
                ResetTiming();
                return;
            }

            // Batch boundary - reset timing so cross-action timestamps don't interfere
            if (nextAction.IsFirstInBatch)
            {
                ResetTiming();
            }

            // 1. Pop and record down/up information
            MouseEvent? actionToExecute = null;
            var timeSinceLastAction = time - _lastActionTime;
            var requiredDelay = nextAction.WaitMs > 0
                ? TimeSpan.FromMilliseconds(nextAction.WaitMs)
                : nextAction.Timestamp - _lastActionTimestamp;

            if (timeSinceLastAction >= requiredDelay)
            {
                _actionQueue.TryDequeue(out var action);
                Debug.Assert(action != null);
                if (action.WaitMs > 0) { return; }
                _lastActionTime = time;
                _lastActionTimestamp = action.Timestamp;
                actionToExecute = action;

                if (action.IsMouseDown || action.IsMouseMove)
                {
                    // Record latest/next information for interpolation
                    if (_actionQueue.TryPeek(out var upcomingAction))
                    {
                        _latestX = action.X;
                        _latestY = action.Y;
                        _latestTime = time;
                        _nextX = upcomingAction.X;
                        _nextY = upcomingAction.Y;
                        _nextTime = time + (upcomingAction.Timestamp - action.Timestamp);
                    }
                }
            }

            // 2. Interpolate movement
            _currentCursorPosition = CalculateCurrentCursorPosition(time);
            if (_currentCursorPosition.HasValue)
            {
                InputManager.SendTouch(InputManager.TOUCH_MOVE,
                    _currentCursorPosition.Value.X,
                    _currentCursorPosition.Value.Y);
            }

            // 3. Click if it's time
            if (actionToExecute != null && !actionToExecute.IsMouseMove)
            {
                if (actionToExecute.IsRightClick)
                {
                    if (actionToExecute.IsMouseDown) { InputManager.SendKey(InputManager.AKEYCODE_BACK); }
                }
                else
                {
                    InputManager.SendTouch(
                        actionToExecute.IsMouseDown ? InputManager.TOUCH_DOWN : InputManager.TOUCH_UP,
                        actionToExecute.X, actionToExecute.Y);
                }
            }

            // Clear queue after having emptied
            if (_actionQueue.IsEmpty)
            {
                ResetTiming();
                return;
            }
        }
    }
}