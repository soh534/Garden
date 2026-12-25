using System.Text.Json;

namespace Garden
{
    public class MouseEventRecorder : Recorder
    {
        private readonly List<MouseEventReporter.MouseEvent> _recordedEvents;
        private readonly Scripts _scripts;
        private string _saveDirectory = "";     // the working script's actions folder, as it was when the recording began
        private bool _isPathRecording = false;
        private bool _isMouseDown = false;
        private DateTime _lastMoveTime = DateTime.MinValue;
        private string? _pendingName = null;

        public MouseEventRecorder(Scripts scripts) : base(WindowType.Garden)
        {
            _recordedEvents = new();
            _scripts = scripts;
        }

        public void StartRecording(bool isPath, string name)
        {
            string? script = _scripts.Working;
            if (script == null)
            {
                Console.WriteLine("No script to record into. Make one first: script new <name>");
            }
            else if (ActionPlayer.IsBuiltIn(name))
            {
                Console.WriteLine($"'{name}' comes with the engine and needs no recording. Choose another name.");
            }
            else if (!_isRecording)
            {
                _recordedEvents.Clear();
                _isPathRecording = isPath;
                _pendingName = name;
                _saveDirectory = _scripts.ActionDir(script);
                base.StartRecording();
                Console.WriteLine($"Mouse recording started ({script}: {name})...");
            }
            else
            {
                Console.WriteLine("Recording is already active.");
            }
        }

        public override void StopRecording()
        {
            if (_isRecording)
            {
                base.StopRecording();
                _isPathRecording = false;
                Console.WriteLine($"Mouse recording stopped. Recorded {_recordedEvents.Count} events.");
                if (_pendingName != null) { SaveRecording(_pendingName); _pendingName = null; }
            }
        }

        public void ResetRecording()
        {
            if (_isRecording)
            {
                int previousCount = _recordedEvents.Count;
                _recordedEvents.Clear();
                Console.WriteLine($"Recording buffer cleared. Removed {previousCount} events. Recording continues...");
            }
            else
            {
                Console.WriteLine("No active recording to reset. Use 'start recording' first.");
            }
        }

        private void SaveRecording(string actionName)
        {
            if (_recordedEvents.Count == 0)
            {
                Console.WriteLine("No mouse events to save.");
                return;
            }

            IntPtr hWnd = WindowManager.Instance.GetScrcpyWindowHandle();
            Win32Api.GetClientRect(hWnd, out Win32Api.RECT rect);
            double w = rect.Right;
            double h = rect.Bottom;

            Directory.CreateDirectory(_saveDirectory);
            string filePath = Path.Combine(_saveDirectory, $"{actionName}.json");

            var options = new JsonSerializerOptions { WriteIndented = true };
            var stored = _recordedEvents.Select(e => new
            {
                e.Timestamp,
                X = e.X / w,
                Y = e.Y / h,
                e.IsMouseDown,
                e.IsMouseMove,
                e.IsRightClick
            });
            string jsonString = JsonSerializer.Serialize(stored, options);
            File.WriteAllText(filePath, jsonString);
            Console.WriteLine($"Mouse events saved to {filePath} (normalized by scrcpy window {w}x{h} → playback at phone native)");
        }

        protected override void OnMouseClick(object? sender, MouseEventReporter.MouseEvent e)
        {
            _recordedEvents.Add(e);
            _isMouseDown = e.IsMouseDown;
            Console.WriteLine($"{(e.IsMouseDown ? "Mouse down" : "Mouse up")} at ({e.X}, {e.Y})");
        }

        protected override void OnMouseMove(object? sender, MouseEventReporter.MouseEvent e)
        {
            if (!_isRecording || !_isMouseDown || !_isPathRecording) return;
            if ((e.Timestamp - _lastMoveTime).TotalMilliseconds < 16) return;
            _lastMoveTime = e.Timestamp;
            _recordedEvents.Add(e);
        }
    }
}
