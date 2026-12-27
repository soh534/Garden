using OpenCvSharp;
using System.Collections.Concurrent;

namespace Garden
{
    // Making and editing a script's images with the mouse, on the capture
    // window. This class turns drags and clicks into places on the phone's
    // screen and asks its questions; every change itself is RoiStore's, the
    // same one a typed command with numbers reaches.
    public class RoiRecorder : Recorder
    {
        private readonly Scripts _scripts;
        private readonly RoiStore _store;
        // The working script when the command in hand began: a recording that
        // spans prompts stays in the script it started in.
        private string _script = "";
        private readonly BlockingCollection<string> _promptInput = new();
        private readonly CancellationTokenSource _cts = new();
        private int _startX, _startY;
        private int _currentX, _currentY;
        private bool _hasStartPoint = false;
        private volatile bool _isPrompting = false;
        private string _pendingName = "";
        private bool _pendingFixed = false;
        private enum CaptureMode { None, ClickPoint, BoundingBox }
        private volatile CaptureMode _captureMode = CaptureMode.None;
        private volatile bool _captureReady = false;
        private Mat? _currentFrame = null;
        private readonly object _currentFrameLock = new();

        // a box dragged on the phone's screen as it was then, for the image called Name
        private record Drawn(Mat Picture, Rect Box, string Name, bool Fixed);
        private readonly BlockingCollection<Drawn> _drawnQueue = new(boundedCapacity: 1);
        private Drawn? _pendingRestart = null;
        private volatile CancellationTokenSource? _restartCts = null;

        public bool IsRecording => _isRecording;
        public bool IsPrompting => _isPrompting;
        public void FeedInput(string input) => _promptInput.Add(input);

        public RoiRecorder(Scripts scripts, RoiStore store) : base(WindowType.CapturedFrame)
        {
            _scripts = scripts;
            _store = store;
            new Thread(WorkerLoop) { IsBackground = true, Name = "RoiRecorder.Worker" }.Start();
        }

        private void WorkerLoop()
        {
            try
            {
                while (!_cts.Token.IsCancellationRequested)
                {
                    Drawn? drawn;
                    try { drawn = _drawnQueue.Take(_cts.Token); }
                    catch (OperationCanceledException) { break; }

                    while (drawn != null && !_cts.Token.IsCancellationRequested)
                    {
                        _restartCts = new CancellationTokenSource();
                        _isPrompting = true;
                        bool restarted = false;
                        try
                        {
                            AskAndSave(drawn, _restartCts.Token);
                        }
                        catch (OperationCanceledException) when (_restartCts.IsCancellationRequested)
                        {
                            restarted = true;
                        }
                        finally
                        {
                            drawn.Picture.Dispose();
                            _isPrompting = false;
                            _restartCts.Dispose();
                            _restartCts = null;
                        }

                        if (restarted)
                        {
                            drawn = Interlocked.Exchange(ref _pendingRestart, null);
                            if (drawn != null) { Console.WriteLine("Restarting with new selection..."); }
                        }
                        else
                        {
                            StopRecording();
                            drawn = null;
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        // Every command applies to the working script. False, with a line
        // saying so, when there is none.
        private bool Enter()
        {
            if (_isRecording || _isPrompting)
            {
                return true;     // the recording in hand keeps the script it began with
            }
            string? script = _scripts.Working;
            if (script == null)
            {
                Console.WriteLine("No script to work on. Make one first: script new <name>");
                return false;
            }
            _script = script;
            return true;
        }

        public void StartRecording(string name, bool fixedLocation = false)
        {
            if (!Enter()) { return; }
            if (!_isRecording)
            {
                _pendingName = name;
                _pendingFixed = fixedLocation;
                _hasStartPoint = false;
                base.StartRecording();
                Console.WriteLine($"ROI recording started (will save as '{name}').");
            }
            else
            {
                Console.WriteLine("ROI recording is already active.");
            }
        }

        public override void StopRecording()
        {
            if (_isRecording)
            {
                base.StopRecording();
                _hasStartPoint = false;
                Console.WriteLine("ROI recording stopped.");
            }
        }

        public void SetCurrentFrame(Mat frame)
        {
            lock (_currentFrameLock)
            {
                _currentFrame?.Dispose();
                _currentFrame = frame.Clone();
            }
        }

        private Mat? CurrentFrame()
        {
            lock (_currentFrameLock)
            {
                return _currentFrame?.Clone();
            }
        }

        public Rect? GetCurrentRoi()
        {
            if (!_hasStartPoint || !_isRecording)
                return null;

            int x = Math.Min(_startX, _currentX);
            int y = Math.Min(_startY, _currentY);
            int width = Math.Abs(_currentX - _startX);
            int height = Math.Abs(_currentY - _startY);

            if (width > 0 && height > 0)
                return new Rect(x, y, width, height);

            return null;
        }

        // ---- from the window to the phone's screen: the only place the
        // window's size comes into it ----

        private static Point OnPhone(int windowX, int windowY)
        {
            IntPtr hWnd = WindowManager.Instance.GetWindowHandle(WindowType.CapturedFrame);
            Win32Api.GetClientRect(hWnd, out Win32Api.RECT rect);
            var (x, y) = InputManager.DisplayToPhone(windowX, windowY, rect.Right, rect.Bottom);
            return new Point(x, y);
        }

        // the box between two corners of a drag, whichever way it was dragged
        private static Rect OnPhone(int x1, int y1, int x2, int y2)
        {
            Point a = OnPhone(Math.Min(x1, x2), Math.Min(y1, y2));
            Point b = OnPhone(Math.Max(x1, x2), Math.Max(y1, y2));
            return new Rect(a.X, a.Y, b.X - a.X, b.Y - a.Y);
        }

        protected override void OnMouseClick(object? sender, MouseEventReporter.MouseEvent e)
        {
            if (!_isRecording || _currentFrame == null) return;

            if (e.IsMouseDown)
            {
                _startX = e.X;
                _startY = e.Y;
                _currentX = e.X;
                _currentY = e.Y;
                _hasStartPoint = true;
                if (_captureMode == CaptureMode.ClickPoint) { _captureReady = true; }
                else if (_captureMode == CaptureMode.None) { Console.WriteLine($"ROI start point: ({_startX}, {_startY})"); }
            }
            else if (_hasStartPoint && _captureMode != CaptureMode.ClickPoint)
            {
                if (e.X != _startX && e.Y != _startY)
                {
                    if (_captureMode == CaptureMode.BoundingBox) { _currentX = e.X; _currentY = e.Y; _captureReady = true; }
                    else
                    {
                        Mat? picture = CurrentFrame();
                        if (picture != null)
                        {
                            var drawn = new Drawn(picture, OnPhone(_startX, _startY, e.X, e.Y), _pendingName, _pendingFixed);
                            if (_isPrompting)
                            {
                                var old = Interlocked.Exchange(ref _pendingRestart, drawn);
                                old?.Picture.Dispose();
                                _restartCts?.Cancel();
                                Console.WriteLine("Selection updated, restarting...");
                            }
                            else if (!_drawnQueue.TryAdd(drawn))
                            {
                                Console.WriteLine("ROI recording busy, finish current ROI first.");
                                picture.Dispose();
                            }
                        }
                    }
                }
                _hasStartPoint = false;
            }
        }

        private (int startX, int startY, int endX, int endY) WaitForCapture(CaptureMode mode, CancellationToken restartToken)
        {
            _hasStartPoint = false;
            _captureReady = false;
            _captureMode = mode;
            while (!_captureReady)
            {
                restartToken.ThrowIfCancellationRequested();
                Thread.Sleep(50);
            }
            _captureMode = CaptureMode.None;
            return (_startX, _startY, _currentX, _currentY);
        }

        // The questions that follow a drag: a point to tap, areas to read. The
        // image is saved once, when they are all answered.
        private void AskAndSave(Drawn drawn, CancellationToken restartToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, restartToken);
            CancellationToken token = linked.Token;

            Console.WriteLine($"ROI name: {drawn.Name}");

            Console.Write("Set click point? (y/n): ");
            Point? click = null;
            if (_promptInput.Take(token).Trim().ToLower() == "y")
            {
                Console.WriteLine("Click the target point anywhere on the frame...");
                var (sx, sy, _, _) = WaitForCapture(CaptureMode.ClickPoint, restartToken);
                click = OnPhone(sx, sy);
                Console.WriteLine($"Click point set at ({click.Value.X}, {click.Value.Y})");
            }

            var areas = new List<(string Name, Rect Box)>();
            Console.Write("Add read area? (y/n): ");
            string again = _promptInput.Take(token);
            while (again.Trim().ToLower() == "y")
            {
                Console.WriteLine("Draw read area on frame (drag to select)...");
                var (x1, y1, x2, y2) = WaitForCapture(CaptureMode.BoundingBox, restartToken);
                Rect box = OnPhone(x1, y1, x2, y2);

                Console.Write("Enter read area name: ");
                string areaName = _promptInput.Take(token).Trim();
                if (areaName.Length > 0)
                {
                    areas.Add((areaName, box));
                    Console.WriteLine($"Read area '{areaName}' at ({box.X}, {box.Y}) [{box.Width}x{box.Height}]");
                }
                else
                {
                    Console.WriteLine("Read area discarded (empty name).");
                }

                Console.Write("Add another read area? (y/n): ");
                again = _promptInput.Take(token);
            }

            _store.Add(_script, drawn.Name, drawn.Picture, drawn.Box, drawn.Fixed, click, areas);
        }

        protected override void OnMouseMove(object? sender, MouseEventReporter.MouseEvent e)
        {
            if (!_isRecording || !_hasStartPoint) return;

            _currentX = e.X;
            _currentY = e.Y;
        }

        // ---- editing a saved image with one click or one drag ----

        // Turn the mouse on, wait for the click or drag on a thread of its own
        // (the mouse hook lives on the caller's thread, which pumps messages),
        // hand it to `then`, turn the mouse off.
        private void Capture(string name, string ask, CaptureMode mode, Action<string, (int x1, int y1, int x2, int y2), CancellationToken> then)
        {
            if (!Enter()) { return; }
            if (_isRecording || _isPrompting) { Console.WriteLine("Finish the current recording/edit first."); return; }
            string script = _script;
            if (!_store.Has(script, name)) { Console.WriteLine($"{script} has no image called '{name}'"); return; }
            base.StartRecording();
            Console.WriteLine(ask);
            new Thread(() =>
            {
                using var cts = new CancellationTokenSource();
                try
                {
                    then(script, WaitForCapture(mode, cts.Token), cts.Token);
                }
                catch (Exception ex) { Console.WriteLine($"edit failed: {ex.Message}"); }
                finally { _isPrompting = false; StopRecording(); }
            }) { IsBackground = true, Name = "RoiRecorder.Capture" }.Start();
        }

        public void EditClickPoint(string name)
        {
            Capture(name, $"Click the new target point for '{name}' on the frame...", CaptureMode.ClickPoint, (script, at, _) =>
            {
                _store.SetClickPoint(script, name, OnPhone(at.x1, at.y1));
            });
        }

        public void AddReadArea(string name)
        {
            Capture(name, $"Drag the read-area box for '{name}' on the frame...", CaptureMode.BoundingBox, (script, at, token) =>
            {
                Rect box = OnPhone(at.x1, at.y1, at.x2, at.y2);
                _isPrompting = true;
                Console.Write("Enter read area name: ");
                string area = _promptInput.Take(token).Trim();
                _isPrompting = false;
                _store.AddReadArea(script, name, area, box);
            });
        }

        public void EditBox(string name)
        {
            Capture(name, $"Drag the new bounding box for '{name}' on the frame...", CaptureMode.BoundingBox, (script, at, _) =>
            {
                using Mat? picture = CurrentFrame();
                if (picture == null) { Console.WriteLine("no frame available; aborted"); return; }
                _store.SetBox(script, name, picture, OnPhone(at.x1, at.y1, at.x2, at.y2));
            });
        }

        public override void Dispose()
        {
            _cts.Cancel();
            _drawnQueue.CompleteAdding();
            _promptInput.CompleteAdding();
            base.Dispose();
        }
    }
}
