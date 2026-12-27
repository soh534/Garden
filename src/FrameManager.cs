using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Net.Sockets;

using OpenCvSharp;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.Collections.Concurrent;
using NLog;
using Garden.Bots;

namespace Garden
{
    internal class FrameManager
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
        private readonly LuaBot _bot;
        private readonly ActionRecorder _actionRecorder;
        private readonly ActionPlayer _actionPlayer;
        private readonly RoiRecorder _roiRecorder;
        private readonly RoiStore _roiStore;
        private readonly RoiDetector _roiDetector;
        private readonly WindowPositionManager _windowPosManager;

        private readonly string _imageSavePath;
        private readonly Scripts _scripts;
        private readonly Logbook _log;
        private NetworkStream _videoStream;                // per-session: swapped by RebuildSession
        private readonly VideoRing _videoRing;
        private readonly int _phoneWidth;
        private readonly int _phoneHeight;
        private Mat? _latestVideoFrame;
        private CaptureTiming.FrameStamp? _latestVideoStamp;
        private readonly object _videoFrameLock = new();
        private readonly CaptureTiming _timing;

        // --- capture-session self-heal ---------------------------------------
        // The phone-side scrcpy server dies after long uptimes (~35h observed:
        // encoder gives out, video socket EOFs, the process lingers half-dead).
        // The pump threads flag the death the INSTANT they see it (the catch
        // block IS the event); the render loop then tears down and rebuilds the
        // whole session: sweep the dead server, re-handshake, fresh ffmpeg.
        // A stall check backstops silent deaths: an input no frame has followed
        // for 30s (see InputWatch). Five manual rescues (07-08 .. 07-23) preceded this.
        private readonly ScrcpyManager _scrcpy;
        private ScrcpyManager.GardenServer _server;
        private Process? _ffmpeg;
        private int _sessionGen;
        private volatile bool _streamDead;
        private long _frameSeq;                 // bumps once per REAL decoded frame; render/scan gate on it
        private DateTime _lastRebuildTry = DateTime.MinValue;

        private const int TARGET_FRAME_TIME_MS = 33;

        // Shared frame between render and detection threads
        private Mat? _sharedFrame;
        private readonly object _frameLock = new();

        // Profiling (_msCapture/_msDraw written by render thread)
        private readonly Stopwatch _sw = new();
        private double _msCapture, _msDraw;

        // Bot control
        private bool _isBotEnabled = false;
        public bool IsBotEnabled => _isBotEnabled;
        public void EnableBot()  { _isBotEnabled = true;  _bot.Enable(); }
        public void DisableBot() { _isBotEnabled = false; _bot.Disable(); }
        public void PauseBot()   { _bot.Pause(); }
        public void ResumeBot()  { _bot.Resume(); }
        public void EvalLua(string code) => _bot.Eval(code);
        public void ShowTasks() => _bot.ShowTasks();
        public void ShowScripts() => _bot.ShowScripts();
        public void AbortLua() => _bot.AbortEval();
        public void SetScanEnabled(bool on) => _roiDetector.SetScanEnabled(on);
        public bool ScanEnabled => _roiDetector.ScanEnabled;
        public void OcrRead(string path, string? lang) => _roiDetector.OcrRead(path, lang);

        public FrameManager(string imageSavePath, Scripts scripts, Logbook log, LuaBot bot, ActionRecorder actionRecorder, ActionPlayer actionPlayer, RoiStore roiStore, RoiRecorder roiRecorder, RoiDetector roiDetector, WindowPositionManager windowPosManager, ScrcpyManager scrcpyManager, ScrcpyManager.GardenServer gardenServer)
        {
            _imageSavePath    = imageSavePath;
            _scripts          = scripts;
            _log              = log;
            _bot              = bot;
            _actionRecorder   = actionRecorder;
            _actionPlayer     = actionPlayer;
            _roiRecorder      = roiRecorder;
            _roiStore         = roiStore;
            _roiDetector      = roiDetector;
            _windowPosManager = windowPosManager;
            _scrcpy           = scrcpyManager;
            _server           = gardenServer;
            _videoStream      = gardenServer.VideoStream;
            _phoneWidth       = gardenServer.PhoneWidth;
            _phoneHeight      = gardenServer.PhoneHeight;
            _videoRing        = new VideoRing(imageSavePath);
            // every input to the phone goes beside the pictures: the engine's own, and a person's on the mirror
            InputManager.Sent    += _videoRing.Input;
            _scrcpy.Mirror.Input += _videoRing.Input;
            _timing           = new CaptureTiming(imageSavePath, log.Noticed);
            bot.PreserveVideo = tag => _videoRing.Preserve(tag);
        }

        private System.Net.Sockets.TcpListener? _ffmpegOutputListener;
        private System.Net.Sockets.TcpClient?   _ffmpegOutputClient;

        private Process StartVideoDecoder(int width, int height)
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            _ffmpegOutputListener = listener;

            // -threads 1 on BOTH sides of -i: a frame-threaded codec holds frames back
            // to keep its threads busy. On the decoder that was the old "capture lags
            // the phone" bug; on the output side the rawvideo encoder still held one
            // frame -- and on a stream that goes quiet whenever the screen does, a held
            // frame stays held until the screen next changes.
            var proc = new Process();
            proc.StartInfo.FileName               = "ffmpeg";
            proc.StartInfo.Arguments              = $"-loglevel warning -fflags +discardcorrupt -probesize 32 -analyzeduration 0 -threads 1 -f h264 -i pipe:0 -threads 1 -f rawvideo -pix_fmt bgr24 tcp://127.0.0.1:{port}";
            proc.StartInfo.RedirectStandardInput  = true;
            proc.StartInfo.RedirectStandardError  = true;
            proc.StartInfo.UseShellExecute        = false;
            proc.StartInfo.CreateNoWindow         = true;
            proc.Start();
            Task.Run(() => {
                string? line;
                while ((line = proc.StandardError.ReadLine()) != null)
                    Console.WriteLine($"[ffmpeg] {line}");
            });

            return proc;
        }

        // Written into ffmpeg after every frame packet. scrcpy sends exactly one access
        // unit (one frame) per packet, but the raw H.264 piped into ffmpeg has no packet
        // boundaries: its parser knows a frame has ended only when the NEXT frame's first
        // bytes arrive, so the last frame of every burst sat inside ffmpeg until the
        // screen changed again. An access unit delimiter is H.264's own "a new access
        // unit starts here" marker -- the boundary scrcpy already gave us, passed on.
        // The ring keeps the packets exactly as received.
        private static readonly byte[] AccessUnitDelimiter = { 0x00, 0x00, 0x00, 0x01, 0x09, 0xF0 };

        private void VideoStreamLoop(Process ffmpeg, int gen, CancellationToken token)
        {
            var header = new byte[12];
            var stream = _videoStream;                     // THIS session's stream: a rebuild swaps the field, not our capture
            try
            {
                while (!token.IsCancellationRequested)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    stream.ReadExactly(header);
                    // scrcpy packet header: top bits of the 8-byte PTS field
                    // flag config (SPS/PPS) and keyframe packets; the rest is
                    // the phone-side capture time in microseconds
                    bool isConfig   = (header[0] & 0x80) != 0;
                    bool isKeyFrame = (header[0] & 0x40) != 0;
                    long ptsUs = (long)(BinaryPrimitives.ReadUInt64BigEndian(header) & 0x3FFF_FFFF_FFFF_FFFFUL);
                    int packetSize = (header[8] << 24) | (header[9] << 16) | (header[10] << 8) | header[11];
                    var data = new byte[packetSize];
                    stream.ReadExactly(data);
                    long t1 = Stopwatch.GetTimestamp();
                    _timing.OnPacket(ptsUs, isConfig, isKeyFrame, packetSize, t1, t1 - t0);
                    _videoRing.Write(data, isConfig, isKeyFrame);
                    long t2 = Stopwatch.GetTimestamp();
                    var ffIn = ffmpeg.StandardInput.BaseStream;
                    ffIn.Write(data, 0, data.Length);
                    if (!isConfig)
                    {
                        ffIn.Write(AccessUnitDelimiter, 0, AccessUnitDelimiter.Length);
                    }
                    ffIn.Flush();
                    _timing.OnForwarded(t2 - t1, Stopwatch.GetTimestamp() - t2);
                }
            }
            catch (Exception e)
            {
                if (!token.IsCancellationRequested && gen == _sessionGen)
                {
                    Logger.Error($"VideoStreamLoop error: {e.Message}");
                    _log.Noticed($"VIDEO STREAM DIED: {e.Message} -- rebuilding session");
                    _streamDead = true;
                }
            }
        }

        private void VideoDecodeLoop(Process ffmpeg, int gen, CancellationToken token)
        {
            int frameSize = _phoneWidth * _phoneHeight * 3;
            var buf = new byte[frameSize];
            var stream = _ffmpegOutputClient!.GetStream();
            try
            {
                while (!token.IsCancellationRequested)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    stream.ReadExactly(buf);
                    long t1 = Stopwatch.GetTimestamp();
                    var mat = new Mat(_phoneHeight, _phoneWidth, MatType.CV_8UC3);
                    Marshal.Copy(buf, 0, mat.Data, frameSize);
                    var stamp = _timing.OnFrame(t1, t1 - t0);
                    lock (_videoFrameLock)
                    {
                        _latestVideoFrame?.Dispose();
                        _latestVideoFrame = mat;
                        _latestVideoStamp = stamp;
                    }
                    InputWatch.Answered(stamp?.ArrivalTicks ?? t1);
                    Interlocked.Increment(ref _frameSeq);
                }
            }
            catch (Exception e)
            {
                if (!token.IsCancellationRequested && gen == _sessionGen)
                {
                    Console.WriteLine($"[Garden] VideoDecodeLoop error: {e.Message}");
                    _log.Noticed($"VIDEO DECODE DIED: {e.Message} -- rebuilding session");
                    _streamDead = true;
                }
            }
        }

        // start (or restart) the decode pipeline for the CURRENT _videoStream
        private bool StartSession(CancellationToken token)
        {
            int gen = ++_sessionGen;
            _timing.NewSession(gen);
            var ffmpeg = StartVideoDecoder(_phoneWidth, _phoneHeight);
            _ffmpeg = ffmpeg;
            Task.Run(() => VideoStreamLoop(ffmpeg, gen, token));
            for (int i = 0; i < 100 && !_ffmpegOutputListener!.Pending(); i++) { Thread.Sleep(100); }   // ffmpeg connects back within ~10s or the session is dead
            if (!_ffmpegOutputListener!.Pending())
            {
                Logger.Error("ffmpeg never connected its output socket");
                return false;
            }
            _ffmpegOutputClient = _ffmpegOutputListener.AcceptTcpClient();
            _ffmpegOutputListener.Stop();
            Console.WriteLine("[Garden] ffmpeg TCP output connected");
            Task.Run(() => VideoDecodeLoop(ffmpeg, gen, token));
            return true;
        }

        // full capture-session teardown + rebuild; paced to one attempt per 30s
        private void RebuildSession(CancellationToken token)
        {
            if ((DateTime.UtcNow - _lastRebuildTry).TotalSeconds < 30) { return; }
            _lastRebuildTry = DateTime.UtcNow;
            _sessionGen++;   // retire the old pumps NOW so their teardown EOFs don't log as new deaths
            _log.Noticed("rebuilding capture session...");
            try { _server.Dispose(); } catch { }
            try { if (_ffmpeg != null && !_ffmpeg.HasExited) { _ffmpeg.Kill(); } _ffmpeg?.Dispose(); } catch { }
            try { _ffmpegOutputClient?.Dispose(); } catch { }
            var server = _scrcpy.StartGardenServer();      // sweeps the dead phone-side server + retried handshake
            if (server == null)
            {
                _log.Noticed("capture session rebuild FAILED (handshake) -- retrying in 30s");
                return;
            }
            _server = server;
            _videoStream = server.VideoStream;
            InputManager.Initialize(server.ControlStream, server.PhoneWidth, server.PhoneHeight);
            if (!StartSession(token))
            {
                _log.Noticed("capture session rebuild FAILED (ffmpeg) -- retrying in 30s");
                return;
            }
            _streamDead = false;
            InputWatch.Reset();
            _log.Noticed("capture session REBUILT -- stream restored");
        }

        // Sample an on-screen ROI's score for ~3s (sweeps animation phases), then
        // set its per-ROI threshold to 3x the worst present-score, capped at 0.05
        // (absent-cluster starts ~0.20) and floored at the global default.
        public void TuneRoi(string name)
        {
            string? script = _scripts.Working;      // the script it began in, whatever is chosen meanwhile
            if (script == null || !_roiDetector.Has(script, name))
            {
                Console.WriteLine(script == null ? "roi tune: there is no script" : $"roi tune: {script} has no image called '{name}'");
                return;
            }
            Task.Run(() =>
            {
                var scores = new List<double>();
                for (int i = 0; i < 30; i++)
                {
                    if (!_roiDetector.Has(script, name))
                    {
                        Console.WriteLine($"roi tune: '{name}' is gone");
                        return;
                    }
                    _roiDetector.TryFindRoi(script, name, out var info);
                    scores.Add(info.Score);
                    Thread.Sleep(100);
                }
                double worst = scores.Max();
                if (worst > 0.15)
                {
                    Console.WriteLine($"roi tune: '{name}' does not look on-screen (worst sample {worst:F4}) -- put it on screen and re-run");
                    return;
                }
                double t = Math.Max(Math.Min(worst * 3, 0.05), RoiDetector.TemplateThreshold);
                Console.WriteLine($"roi tune: sampled {scores.Count} frames, score {scores.Min():F4}-{worst:F4}");
                _roiStore.SetThreshold(script, name, t);
            });
        }

        public Mat CaptureWindow(IntPtr hWnd)
        {
            Win32Api.GetClientRect(hWnd, out Win32Api.RECT clientRect);
            Win32Api.POINT clientTopLeft = new Win32Api.POINT { X = 0, Y = 0 };
            Win32Api.ClientToScreen(hWnd, ref clientTopLeft);

            int width = clientRect.Right;
            int height = clientRect.Bottom;

            using var bmp = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(clientTopLeft.X, clientTopLeft.Y, 0, 0, new System.Drawing.Size(width, height));
            }

            return OpenCvSharp.Extensions.BitmapConverter.ToMat(bmp);
        }

        internal void ProcessFrames(CancellationTokenSource cts, Process proc, ConcurrentQueue<string> commandQueue, ConcurrentQueue<ActionPlayer.MouseEvent> actionQueue)
        {
            var token = cts.Token;

            IntPtr hWnd = WindowManager.Instance.GetScrcpyWindowHandle();
            Win32Api.GetClientRect(hWnd, out Win32Api.RECT scrcpyRect);
            int displayW = scrcpyRect.Right  > 0 ? scrcpyRect.Right  : _phoneWidth  / 2;
            int displayH = scrcpyRect.Bottom > 0 ? scrcpyRect.Bottom : _phoneHeight / 2;

            Console.WriteLine("[Garden] starting capture session...");
            if (!StartSession(token))
            {
                Logger.Error("initial capture session failed");
                return;
            }

            Mat? firstVideoFrame = null;
            while (firstVideoFrame == null)
            {
                lock (_videoFrameLock) { firstVideoFrame = _latestVideoFrame?.Clone(); }
                if (firstVideoFrame == null) Thread.Sleep(10);
            }
            // the detector has the phone's first picture before the bot's first look
            _roiDetector.SetFrame(firstVideoFrame);

            Cv2.NamedWindow("Captured Frame", WindowFlags.AutoSize);
            using var displayFirst = new Mat();
            Cv2.Resize(firstVideoFrame, displayFirst, new OpenCvSharp.Size(displayW, displayH));
            firstVideoFrame.Dispose();
            Cv2.ImShow("Captured Frame", displayFirst);
            Cv2.WaitKey(1);
            _windowPosManager.PositionAndAdvance(Win32Api.FindWindow(null, "Captured Frame"));

            var commandHandler = new CommandHandler(_imageSavePath, _scripts, _actionRecorder, _actionPlayer, actionQueue, _roiStore, _roiRecorder, this);

            Task botTask = Task.Run(() => _bot.Run(token));
            Task controlTask = Task.Run(() => ControlLoop(token));

            long lastDrawnSeq = -1;
            while (!token.IsCancellationRequested && !proc.HasExited)
            {
                var frameStartTime = DateTime.Now;

                try
                {
                    _timing.Tick(Stopwatch.GetTimestamp());
                    if (_streamDead) { RebuildSession(token); }
                    else
                    {
                        // silent-stall backstop: the oldest input no frame has followed.
                        // Static idle screens can't trigger it (no input, no expectation).
                        // It can misfire on an input that changes nothing followed by 30s of
                        // a still screen; that costs one rebuild, a frozen stream costs the
                        // whole recovery run.
                        if (InputWatch.WaitingTicks(Stopwatch.GetTimestamp()) > 30 * Stopwatch.Frequency)
                        {
                            _log.Noticed("VIDEO STALLED (input sent, no frame followed) -- rebuilding session");
                            _streamDead = true;
                        }
                    }
                    // Console commands are their own event stream: handle them every
                    // tick, frames or not (the frame argument is cloned on demand --
                    // commands are rare, frames may be absent on a static screen).
                    if (commandQueue.TryDequeue(out var command))
                    {
                        if (_roiRecorder.IsPrompting)
                        {
                            _roiRecorder.FeedInput(command);
                        }
                        else
                        {
                            Mat? cmdFrame = null;
                            lock (_videoFrameLock) { cmdFrame = _latestVideoFrame?.Clone(); }
                            using (cmdFrame)
                            {
                                if (cmdFrame != null && !commandHandler.Handle(command, cmdFrame))
                                {
                                    cts.Cancel();
                                    break;
                                }
                            }
                        }
                    }

                    // Frame gate: the phone-side encoder is already event-driven (a
                    // static screen sends NOTHING), so a new decoded frame is the only
                    // event that makes the pipeline below worth running. Without the
                    // gate this loop did four full-frame clones + resize + redraw of
                    // IDENTICAL pixels at 30Hz -- measured 1.4 cores while the bot
                    // idled. Time-based duties (watchdog above, console above, UI pump
                    // below) stay outside the gate and keep their 30Hz heartbeat.
                    long seq = Interlocked.Read(ref _frameSeq);
                    if (seq == lastDrawnSeq)
                    {
                        Cv2.WaitKey(1);
                        var idleElapsed = (DateTime.Now - frameStartTime).TotalMilliseconds;
                        Thread.Sleep(Math.Max(0, TARGET_FRAME_TIME_MS - (int)idleElapsed));
                        continue;
                    }
                    lastDrawnSeq = seq;

                    _sw.Restart();
                    Mat? phoneFrame = null;
                    CaptureTiming.FrameStamp? phoneStamp = null;
                    lock (_videoFrameLock)
                    {
                        phoneFrame = _latestVideoFrame?.Clone();
                        phoneStamp = _latestVideoStamp;
                    }
                    if (phoneFrame == null) { Thread.Sleep(1); continue; }

                    _roiRecorder.SetCurrentFrame(phoneFrame);
                    _roiDetector.SetFrame(phoneFrame);
                    _timing.OnView(phoneStamp, Stopwatch.GetTimestamp());
                    _msCapture = _sw.Elapsed.TotalMilliseconds;

                    lock (_frameLock)
                    {
                        _sharedFrame?.Dispose();
                        _sharedFrame = phoneFrame.Clone();
                    }

                    var snapshot = _roiDetector.Snapshot;
                    _sw.Restart();

                    using var displayFrame = new Mat();
                    Cv2.Resize(phoneFrame, displayFrame, new OpenCvSharp.Size(displayW, displayH));
                    phoneFrame.Dispose();

                    DrawCreatingRoi(displayFrame, _roiRecorder);
                    if (!_roiRecorder.IsRecording)
                    {
                        long now = Stopwatch.GetTimestamp();
                        bool readFresh = now - snapshot.ReadAt < RoiDetector.MarkLife;
                        DrawDetectedRois(displayFrame, snapshot);
                        DrawFound(displayFrame, snapshot.Marks, now);
                        if (readFresh)
                        {
                            DrawReadAreas(displayFrame, snapshot);
                        }
                        DrawAction(displayFrame);       // the touch is drawn over what it touches
                        int line = DrawBotStatus(displayFrame, snapshot);
                        line = DrawProfiler(displayFrame, snapshot, readFresh, line);
                        DrawRoiScores(displayFrame, snapshot, line);
                    }
                    Cv2.ImShow("Captured Frame", displayFrame);
                    Cv2.WaitKey(1);
                    _msDraw = _sw.Elapsed.TotalMilliseconds;
                }
                catch (Exception e)
                {
                    Logger.Error($"Error in render loop: {e.Message}");
                    throw;
                }

                var frameElapsed = (DateTime.Now - frameStartTime).TotalMilliseconds;
                int sleepTime = Math.Max(0, TARGET_FRAME_TIME_MS - (int)frameElapsed);
                Thread.Sleep(sleepTime);
            }

            Task.WaitAll(botTask, controlTask);
            try { if (_ffmpeg != null && !_ffmpeg.HasExited) { _ffmpeg.Kill(); } _ffmpeg?.Dispose(); } catch { }
            _ffmpegOutputClient?.Dispose();
            lock (_videoFrameLock) { _latestVideoFrame?.Dispose(); }
            Cv2.DestroyAllWindows();
        }

        private void ControlLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                // the action pump must survive anything: if it dies, IsIdle
                // freezes and the Lua thread hangs forever in WaitForActions
                try { _actionPlayer.StepAction(DateTime.Now); }
                catch (Exception e) { Logger.Error($"StepAction error: {e.Message}"); }
                Thread.Sleep(10);
            }
        }

        private void DrawAction(Mat frame)
        {
            var cursorPos = _actionPlayer.CurrentCursorPosition;
            if (cursorPos.HasValue)
            {
                var (x, y) = InputManager.PhoneToDisplay(cursorPos.Value.X, cursorPos.Value.Y, frame.Width, frame.Height);
                Cv2.Circle(frame, new OpenCvSharp.Point(x, y), 10, Scalar.Red, 2);
            }
        }

        // What the bot's own looks found, while it is fresh: a box where the
        // image is, its name and score above it, a dot where a tap on it lands.
        public static void DrawFound(Mat frame, IReadOnlyList<RoiDetector.Mark> marks, long now)
        {
            foreach (RoiDetector.Mark m in marks)
            {
                if (now - m.At >= RoiDetector.MarkLife)
                {
                    continue;
                }
                var (x, y) = InputManager.PhoneToDisplay(m.Box.X, m.Box.Y, frame.Width, frame.Height);
                var (w, h) = InputManager.PhoneToDisplay(m.Box.Width, m.Box.Height, frame.Width, frame.Height);
                var box = new Rect(x, y, w, h);
                Cv2.Rectangle(frame, box, Scalar.Black, 5);
                Cv2.Rectangle(frame, box, Scalar.LimeGreen, 3);
                double scale = frame.Height / 2600.0;       // the label keeps its size against the picture
                int above = box.Y - 10, below = box.Y + box.Height + (int)(40 * scale) + 6;
                Say(frame, m.Label, box.X, above > 40 * scale ? above : below, Scalar.LimeGreen, scale, 2);
                var (cx, cy) = InputManager.PhoneToDisplay(m.Click.X, m.Click.Y, frame.Width, frame.Height);
                Cv2.Circle(frame, new OpenCvSharp.Point(cx, cy), 7, Scalar.Black, -1);
                Cv2.Circle(frame, new OpenCvSharp.Point(cx, cy), 5, Scalar.LimeGreen, -1);
            }
        }

        // a line of text on a dark backing, so it reads on any screen; `y` is its baseline
        private static void Say(Mat frame, string text, int x, int y, Scalar color, double scale, int thickness)
        {
            OpenCvSharp.Size size = Cv2.GetTextSize(text, HersheyFonts.HersheySimplex, scale, thickness, out int baseline);
            x = Math.Max(4, Math.Min(x, frame.Width - size.Width - 4));
            Cv2.Rectangle(frame, new Rect(x - 4, y - size.Height - 4, size.Width + 8, size.Height + baseline + 6), Scalar.Black, -1);
            Cv2.PutText(frame, text, new OpenCvSharp.Point(x, y), HersheyFonts.HersheySimplex, scale, color, thickness, LineTypes.AntiAlias);
        }

        private void DrawCreatingRoi(Mat frame, RoiRecorder roiRecorder)
        {
            var roi = roiRecorder.GetCurrentRoi();
            if (roi.HasValue)
            {
                Cv2.Rectangle(frame, roi.Value, Scalar.Green, 2);
            }
        }

        private void DrawReadAreas(Mat frame, RoiDetector.DetectionSnapshot snapshot)
        {
            foreach (var (key, rect) in snapshot.ReadAreaRects)
            {
                var (rx, ry) = InputManager.PhoneToDisplay(rect.X, rect.Y, frame.Width, frame.Height);
                var (rw, rh) = InputManager.PhoneToDisplay(rect.Width, rect.Height, frame.Width, frame.Height);
                var dispRect = new Rect(rx, ry, rw, rh);
                Cv2.Rectangle(frame, dispRect, Scalar.Cyan, 2);
                Cv2.PutText(frame, key, new OpenCvSharp.Point(dispRect.X, dispRect.Y - 5),
                    HersheyFonts.HersheySimplex, 0.4, Scalar.Cyan, 1);
            }
        }

        private static readonly Scalar[] DetectedColors =
        {
            Scalar.LimeGreen,
            Scalar.Orange,
            Scalar.Magenta,
            Scalar.Cyan,
            Scalar.Yellow,
        };

        private void DrawDetectedRois(Mat frame, RoiDetector.DetectionSnapshot snapshot)
        {
            int colorIdx = 0;
            string? scanned = snapshot.LatestScores.Count == 0 ? null : _scripts.Working;   // the scan sweeps the working script
            foreach (var kv in snapshot.LatestScores)
            {
                string name = kv.Key;
                RoiDetector.RoiScanResult r = kv.Value;
                if (!r.Detected) { continue; }
                Scalar color = DetectedColors[colorIdx++ % DetectedColors.Length];
                Mat? roiMat = scanned == null ? null : _roiDetector.GetRoiMat(scanned, name);
                if (roiMat == null) { continue; }
                var (dispCx, dispCy) = InputManager.PhoneToDisplay(r.CenterX, r.CenterY, frame.Width, frame.Height);
                var (dispW, dispH)   = InputManager.PhoneToDisplay(roiMat.Width, roiMat.Height, frame.Width, frame.Height);
                Rect box = new Rect(dispCx - dispW / 2, dispCy - dispH / 2, dispW, dispH);
                Cv2.Rectangle(frame, box, color, 2);
                Cv2.PutText(frame, $"{name} {r.Score:F4}",
                    new OpenCvSharp.Point(box.X, box.Y - 5),
                    HersheyFonts.HersheySimplex, 0.4, color, 1);
                var (clx, cly) = InputManager.PhoneToDisplay(r.ClickX, r.ClickY, frame.Width, frame.Height);
                Cv2.Circle(frame, new OpenCvSharp.Point(clx, cly), 6, color, 2);
                int ty = box.Y + box.Height + 15;
                foreach (var (raName, val) in r.Readings)
                {
                    Cv2.PutText(frame, $"{raName}: {val}",
                        new OpenCvSharp.Point(box.X, ty),
                        HersheyFonts.HersheySimplex, 0.4, color, 1);
                    ty += 15;
                }
            }
        }

        // The status lines stack from the top, each under the one before: every
        // one of these takes the line it starts on and gives back the next free one.
        private const int LineHeight = 24;

        private int DrawProfiler(Mat frame, RoiDetector.DetectionSnapshot snapshot, bool readFresh, int y)
        {
            double total = _msCapture + _msDraw;
            double fps = total > 0 ? 1000.0 / total : 0;
            Say(frame, $"FPS:{fps:F0} Cap:{_msCapture:F1}ms Draw:{_msDraw:F1}ms", 10, y, Scalar.White, 0.5, 2);
            y += LineHeight;

            if (readFresh)
            {
                foreach (var (key, val) in snapshot.OcrReadings)
                {
                    Say(frame, $"ocr {key}: {val}", 10, y, Scalar.Cyan, 0.5, 2);
                    y += LineHeight;
                }
            }
            return y;
        }

        private void DrawRoiScores(Mat frame, RoiDetector.DetectionSnapshot snapshot, int y)
        {
            int x = 10;
            int colorIdx = 0;
            foreach (var kv in snapshot.LatestScores)
            {
                Scalar color = kv.Value.Detected ? DetectedColors[colorIdx++ % DetectedColors.Length] : Scalar.Black;
                Cv2.PutText(frame, $"{kv.Key} {kv.Value.Score:F4}", new OpenCvSharp.Point(x, y),
                    HersheyFonts.HersheySimplex, 0.5, color, 2);
                y += 20;
            }
        }

        private int DrawBotStatus(Mat frame, RoiDetector.DetectionSnapshot snapshot)
        {
            string waitTarget = snapshot.WaitingForRoi ?? "none";
            bool found = snapshot.WaitingRoiResult.HasValue;
            Scalar color = found ? Scalar.LimeGreen : Scalar.Yellow;
            string status = !_isBotEnabled ? "OFF" : _bot.IsHeld ? "PAUSED" : _bot.PauseRequested ? "PAUSING" : "ON";
            Say(frame, $"Bot:{status} Waiting:{waitTarget} [{(found ? "FOUND" : "searching")}]", 10, 20, color, 0.5, 2);
            return 20 + LineHeight;
        }
    }
}
