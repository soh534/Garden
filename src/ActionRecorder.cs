using System.Text.Json;

namespace Garden
{
    // Makes an action out of what a person did on the mirror window. The
    // inputs are the mirror's own report of what it sent to the phone
    // (MirrorInputs), the report the video ring keeps too, so nothing listens
    // to the mouse of the computer for it. They are taken as they happen,
    // between `action record` and `action stop`, or afterwards from the video
    // ring's input log, for a stretch of time: one maker serves both, so the
    // same inputs make the same action either way.
    // An action holds a person's touches, whole, and the BACK key. Anything
    // else in the stretch is left out, and the command says what.
    internal class ActionRecorder
    {
        // points of a drag closer together than this add nothing: the player
        // moves in a straight line from each point to the next
        private const int MoveSpacingMs = 16;

        // one event as the action file holds it; ActionPlayer reads these names
        private record Stored(DateTime Timestamp, double X, double Y, bool IsMouseDown, bool IsMouseMove, bool IsRightClick);

        // An action in the making: it is given the inputs of a stretch of
        // time, one by one, in the order they were sent.
        private class Take
        {
            private readonly List<Stored> _events = new();
            private readonly SortedDictionary<string, int> _leftOut = new();
            private DateTime _lastMove = DateTime.MinValue;
            private bool _pressed;              // a touch is down
            private bool _beganPressed;         // a move or a release came with no press before it

            public Take(bool keepMoves)
            {
                KeepMoves = keepMoves;
            }

            public bool KeepMoves { get; }
            public IReadOnlyList<Stored> Events => _events;
            public string LeftOut => string.Join(", ", _leftOut.Select(k => $"{k.Value} {k.Key}"));

            // why these inputs are not whole touches; null when they are
            public string? Cut => _beganPressed ? "It begins in the middle of a touch"
                                : _pressed ? "It ends in the middle of a touch"
                                : null;

            public void Add(PhoneInput input)
            {
                if (input.Who != PhoneInput.Mirror)
                {
                    Leave("sent by the engine");
                }
                else if (input.What == PhoneInput.Down || input.What == PhoneInput.Up)
                {
                    bool down = input.What == PhoneInput.Down;
                    if (!down && !_pressed)
                    {
                        _beganPressed = true;
                    }
                    _pressed = down;
                    _events.Add(Touch(input, down, isMove: false));
                    Console.WriteLine($"{(down ? "Down" : "Up")} at ({input.X}, {input.Y})");
                }
                else if (input.What == PhoneInput.Move)
                {
                    if (!_pressed)
                    {
                        _beganPressed = true;
                    }
                    if (KeepMoves && (input.At - _lastMove).TotalMilliseconds >= MoveSpacingMs)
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
                    Leave(input.What switch
                    {
                        PhoneInput.KeyDown => $"key {input.Name}",
                        PhoneInput.Other => input.Name ?? PhoneInput.Other,
                        _ => input.What,
                    });
                }
            }

            private void Leave(string kind)
            {
                _leftOut[kind] = _leftOut.GetValueOrDefault(kind) + 1;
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

        private readonly object _lock = new();
        private readonly Scripts _scripts;
        private Take? _take;                    // the recording that is on, when one is
        private string _name = "";
        private string _saveDirectory = "";     // the working script's actions folder, as it was when the recording began

        public ActionRecorder(Scripts scripts, MirrorInputs mirror)
        {
            _scripts = scripts;
            mirror.Input += OnInput;
        }

        // Where an action called `name` is saved. False, with a line saying
        // why, when there is no such place.
        private bool Place(string name, out string script, out string directory)
        {
            script = _scripts.Working ?? "";
            directory = "";
            if (script == "")
            {
                Console.WriteLine("No script to record into. Make one first: script new <name>");
                return false;
            }
            if (ActionPlayer.IsBuiltIn(name))
            {
                Console.WriteLine($"'{name}' comes with the engine and needs no recording. Choose another name.");
                return false;
            }
            directory = _scripts.ActionDir(script);
            return true;
        }

        public void StartRecording(bool isPath, string name)
        {
            if (!Place(name, out string script, out string directory))
            {
                return;
            }
            lock (_lock)
            {
                if (_take != null)
                {
                    Console.WriteLine("Recording is already active.");
                    return;
                }
                _name = name;
                _saveDirectory = directory;
                _take = new Take(isPath);
            }
            Console.WriteLine($"Recording {script}: {name} -- do it on the mirror window, then: action stop");
        }

        public void ResetRecording()
        {
            lock (_lock)
            {
                if (_take == null)
                {
                    Console.WriteLine("No action is being recorded.");
                    return;
                }
                int previousCount = _take.Events.Count;
                _take = new Take(_take.KeepMoves);
                Console.WriteLine($"Recording buffer cleared. Removed {previousCount} events. Recording continues...");
            }
        }

        public void StopRecording()
        {
            Take take;
            string name, directory;
            lock (_lock)
            {
                if (_take == null)
                {
                    Console.WriteLine("No action is being recorded.");
                    return;
                }
                take = _take;
                _take = null;
                name = _name;
                directory = _saveDirectory;
            }
            Save(take, name, directory, "Nothing was done on the mirror window: no action saved.");
        }

        // The same action from what was already done: `inputs` are the ones
        // the video ring kept for `stretch`, in the order they were sent.
        public void RecordFrom(bool isPath, string name, IReadOnlyList<PhoneInput> inputs, string stretch)
        {
            if (!Place(name, out _, out string directory))
            {
                return;
            }
            var take = new Take(isPath);
            foreach (PhoneInput input in inputs)
            {
                take.Add(input);
            }
            Save(take, name, directory, $"Nothing was done on the mirror window {stretch}: no action saved.");
        }

        // one input the mirror sent to the phone; called on the threads that read the mirror's output
        private void OnInput(PhoneInput input)
        {
            lock (_lock)
            {
                _take?.Add(input);
            }
        }

        private static void Save(Take take, string name, string directory, string nothingDone)
        {
            if (take.LeftOut != "")
            {
                Console.WriteLine($"Left out (an action holds a person's touches and the back key): {take.LeftOut}");
            }
            if (take.Cut != null)
            {
                Console.WriteLine($"{take.Cut}: no action saved.");
                return;
            }
            if (take.Events.Count == 0)
            {
                Console.WriteLine(nothingDone);
                return;
            }
            Directory.CreateDirectory(directory);
            string filePath = Path.Combine(directory, $"{name}.json");
            File.WriteAllText(filePath, JsonSerializer.Serialize(take.Events, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Action saved to {filePath} ({take.Events.Count} events)");
        }
    }
}
