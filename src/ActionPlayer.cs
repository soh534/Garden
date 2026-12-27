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

        // Two actions come with the engine and need no recording, so every
        // script has them and none can record over them:
        //   tap    a short press at a place
        //   back   the BACK key
        // Everything else is a recording in the script's own actions folder.
        public const string Tap = "tap";
        public const string Back = "back";
        private const int TapPressMs = 187;
        private const int BackKeyMs = 48;

        public static bool IsBuiltIn(string actionName) => actionName == Tap || actionName == Back;

        private static List<MouseEvent> BuiltIn(string actionName)
        {
            DateTime at = DateTime.UnixEpoch;
            bool key = actionName == Back;
            int ms = key ? BackKeyMs : TapPressMs;
            return new List<MouseEvent>
            {
                new MouseEvent { Timestamp = at, IsMouseDown = true, IsRightClick = key },
                new MouseEvent { Timestamp = at.AddMilliseconds(ms), IsMouseDown = false, IsRightClick = key },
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

        // The one place a name becomes events to send. A name the script does
        // not have is an error, never "nothing happens".
        private List<MouseEvent> LoadAction(string script, string actionName)
        {
            if (IsBuiltIn(actionName))
            {
                return BuiltIn(actionName);
            }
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
            Console.WriteLine($"\nActions of {script} ({files.Count + 2}):");
            Console.WriteLine("==========================================");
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

        public void QueueReplay(string script, string actionName)
        {
            if (actionName == Tap)
            {
                throw new InvalidOperationException("tap needs a place: queueActionAt(\"tap\", image)");
            }
            var events = LoadAction(script, actionName);

            Logger.Info($"Queueing {events.Count} events for replay");
            events[0].IsFirstInBatch = true;
            foreach (var evt in events)
            {
                _actionQueue.Enqueue(evt);
            }
        }

        public void QueueWait(int ms)
        {
            _actionQueue.Enqueue(new MouseEvent { WaitMs = ms });
        }

        public void QueueReplayWithOffset(string script, string actionName, int roiCenterX, int roiCenterY)
        {
            var events = LoadAction(script, actionName);

            var firstEvent = events[0];
            int offsetX = roiCenterX - firstEvent.X;
            int offsetY = roiCenterY - firstEvent.Y;

            Logger.Info($"Queueing {events.Count} events based on ROI center ({roiCenterX}, {roiCenterY}), offset ({offsetX}, {offsetY})");

            foreach (var evt in events)
            {
                var modifiedEvent = new MouseEvent
                {
                    Timestamp = evt.Timestamp,
                    X = evt.X + offsetX,
                    Y = evt.Y + offsetY,
                    IsMouseDown = evt.IsMouseDown,
                    IsMouseMove = evt.IsMouseMove,
                    IsRightClick = evt.IsRightClick,     // a key has no place: it is the same key anywhere
                    IsFirstInBatch = evt == events[0]
                };
                _actionQueue.Enqueue(modifiedEvent);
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