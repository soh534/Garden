using System.Text.Json;

namespace Garden
{
    // Records an action: what a person does on the mirror window between
    // `action record` and `action stop`. The inputs are the mirror's own report
    // of what it sent to the phone (MirrorInputs), the report the video ring
    // keeps too, so nothing listens to the mouse of the computer for it.
    // An action holds touches and the BACK key. Anything else done on the
    // mirror meanwhile is left out, and `action stop` says what.
    internal class ActionRecorder
    {
        // points of a drag closer together than this add nothing: the player
        // moves in a straight line from each point to the next
        private const int MoveSpacingMs = 16;

        // one event as the action file holds it; ActionPlayer reads these names
        private record Stored(DateTime Timestamp, double X, double Y, bool IsMouseDown, bool IsMouseMove, bool IsRightClick);

        private readonly object _lock = new();
        private readonly Scripts _scripts;
        private readonly List<Stored> _events = new();
        private readonly SortedDictionary<string, int> _leftOut = new();
        private bool _recording;
        private bool _keepMoves;
        private string _name = "";
        private string _saveDirectory = "";     // the working script's actions folder, as it was when the recording began
        private DateTime _lastMove = DateTime.MinValue;

        public ActionRecorder(Scripts scripts, MirrorInputs mirror)
        {
            _scripts = scripts;
            mirror.Input += OnInput;
        }

        public void StartRecording(bool isPath, string name)
        {
            string? script = _scripts.Working;
            if (script == null)
            {
                Console.WriteLine("No script to record into. Make one first: script new <name>");
                return;
            }
            if (ActionPlayer.IsBuiltIn(name))
            {
                Console.WriteLine($"'{name}' comes with the engine and needs no recording. Choose another name.");
                return;
            }
            lock (_lock)
            {
                if (_recording)
                {
                    Console.WriteLine("Recording is already active.");
                    return;
                }
                _events.Clear();
                _leftOut.Clear();
                _keepMoves = isPath;
                _name = name;
                _saveDirectory = _scripts.ActionDir(script);
                _lastMove = DateTime.MinValue;
                _recording = true;
            }
            Console.WriteLine($"Recording {script}: {name} -- do it on the mirror window, then: action stop");
        }

        public void ResetRecording()
        {
            lock (_lock)
            {
                if (!_recording)
                {
                    Console.WriteLine("No action is being recorded.");
                    return;
                }
                int previousCount = _events.Count;
                _events.Clear();
                _leftOut.Clear();
                Console.WriteLine($"Recording buffer cleared. Removed {previousCount} events. Recording continues...");
            }
        }

        public void StopRecording()
        {
            List<Stored> events;
            string leftOut;
            string name, directory;
            lock (_lock)
            {
                if (!_recording)
                {
                    Console.WriteLine("No action is being recorded.");
                    return;
                }
                _recording = false;
                events = new List<Stored>(_events);
                leftOut = string.Join(", ", _leftOut.Select(k => $"{k.Value} {k.Key}"));
                name = _name;
                directory = _saveDirectory;
            }
            if (leftOut != "")
            {
                Console.WriteLine($"Left out (an action holds touches and the back key): {leftOut}");
            }
            if (events.Count == 0)
            {
                Console.WriteLine("Nothing was done on the mirror window: no action saved.");
                return;
            }
            Directory.CreateDirectory(directory);
            string filePath = Path.Combine(directory, $"{name}.json");
            File.WriteAllText(filePath, JsonSerializer.Serialize(events, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Action saved to {filePath} ({events.Count} events)");
        }

        // one input the mirror sent to the phone; called on the threads that read the mirror's output
        private void OnInput(PhoneInput input)
        {
            lock (_lock)
            {
                if (!_recording)
                {
                    return;
                }
                if (input.What == PhoneInput.Down || input.What == PhoneInput.Up)
                {
                    bool down = input.What == PhoneInput.Down;
                    _events.Add(Touch(input, down, isMove: false));
                    Console.WriteLine($"{(down ? "Down" : "Up")} at ({input.X}, {input.Y})");
                }
                else if (input.What == PhoneInput.Move)
                {
                    if (_keepMoves && (input.At - _lastMove).TotalMilliseconds >= MoveSpacingMs)
                    {
                        _lastMove = input.At;
                        _events.Add(Touch(input, isDown: false, isMove: true));
                    }
                }
                else if (input.IsKey(InputManager.AKEYCODE_BACK))
                {
                    bool down = input.What == PhoneInput.KeyDown;
                    _events.Add(new Stored(input.At, 0, 0, IsMouseDown: down, IsMouseMove: false, IsRightClick: true));
                    if (down)
                    {
                        Console.WriteLine("Back key");
                    }
                }
                else if (input.What != PhoneInput.KeyUp)        // a key counts once, at its press
                {
                    string kind = input.What switch
                    {
                        PhoneInput.KeyDown => $"key {input.Name}",
                        PhoneInput.Other => input.Name ?? PhoneInput.Other,
                        _ => input.What,
                    };
                    _leftOut[kind] = _leftOut.GetValueOrDefault(kind) + 1;
                }
            }
        }

        // A place is kept as a part of the screen's width and height, so the
        // file does not depend on the phone's size. It is the middle of the
        // pixel, so the player's whole-number arithmetic gives back the pixel
        // that was pressed.
        private static Stored Touch(PhoneInput input, bool isDown, bool isMove)
        {
            double x = (input.X!.Value + 0.5) / InputManager.PhoneWidth;
            double y = (input.Y!.Value + 0.5) / InputManager.PhoneHeight;
            return new Stored(input.At, x, y, isDown, isMove, IsRightClick: false);
        }
    }
}
