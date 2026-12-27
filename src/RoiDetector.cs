using NLog;
using OpenCvSharp;
using System.Diagnostics;
using System.Text.Json;

namespace Garden
{
    public class RoiDetector : IDisposable
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        public class RoiData
        {
            public int x { get; set; }
            public int y { get; set; }
            public int width { get; set; }
            public int height { get; set; }
            public int? clickOffsetX { get; set; }
            public int? clickOffsetY { get; set; }
            public List<ReadArea> readAreas { get; set; } = new();
            public bool fixedLocation { get; set; } = false;
            // per-ROI override for animated/decorated icons whose present-score
            // wobbles above the global threshold (one measured icon: present =
            // 0.0007-0.0103, absent >= 0.20). null = global TemplateThreshold.
            public double? threshold { get; set; }

            public class ReadArea
            {
                public string name { get; set; } = "";
                public int x { get; set; }
                public int y { get; set; }
                public int width { get; set; }
                public int height { get; set; }
                public string? lang { get; set; }   // OCR language for this area; null = engine default
            }
        }

        // one place a template matched, with its read areas OCR'd at THAT place
        public record RoiMatch(int X, int Y, double Score, int ClickX, int ClickY, Dictionary<string, string> Readings);

        public struct DetectedRoiInfo
        {
            public string RoiName;
            public Point Center;
            public Point ClickPoint;
            public double Score;
        }

        // Something a script's look found, kept for the capture window: where it
        // is on the phone's picture, and when it was seen. A mark is true of the
        // picture it was made on, so it is shown only while it is fresh.
        public record Mark(string Key, string Label, Rect Box, Point Click, long At);

        // how long a mark, or something read off the screen, counts as fresh
        public static readonly long MarkLife = Stopwatch.Frequency;

        public record DetectionSnapshot(
            string? WaitingForRoi,
            DetectedRoiInfo? WaitingRoiResult,
            Dictionary<string, string> OcrReadings,
            Dictionary<string, Rect> ReadAreaRects,
            Dictionary<string, RoiScanResult> LatestScores,
            IReadOnlyList<Mark> Marks,
            long ReadAt                 // when OcrReadings were read (Stopwatch ticks)
        );

        public record RoiScanResult(
            double Score, bool Detected,
            int CenterX, int CenterY,
            int ClickX, int ClickY,
            Dictionary<string, string> Readings);

        public const double TemplateThreshold = 0.005;

        // One script's images: the folder <script>/rois, with its
        // roi_metadata.json and the pictures it names. A script sees its own
        // images and no others, so a name lives in exactly one place.
        private sealed class RoiSet
        {
            public string Dir = "";
            public Dictionary<string, RoiData> Data = new();
            public Dictionary<string, Mat> Mats = new();
            public bool Loaded;              // a load has succeeded at least once
            public string? Problem;          // why there is nothing to look with: the first load failed
            public FileSystemWatcher? Watcher;
            public DateTime LastWatcherEvent = DateTime.MinValue;
        }

        private readonly Scripts _scripts;
        private readonly Logbook _log;
        private readonly OcrReader _ocrReader;
        private readonly CancellationTokenSource _cts = new();

        private readonly Dictionary<string, RoiSet> _sets = new(StringComparer.Ordinal);
        private readonly object _roiMatsLock = new();
        private volatile string? _readingsOf;     // the script whose look produced the snapshot's OCR readings
        private string? _scanned;                 // the script whose images the overlay scan last swept (scan thread)

        private Mat? _latestFrame;
        private readonly object _frameLock = new();

        private volatile DetectionSnapshot _snapshot = new(null, null, new(), new(), new Dictionary<string, RoiScanResult>(), Array.Empty<Mark>(), 0);
        public DetectionSnapshot Snapshot => _snapshot;
        private readonly object _snapshotLock = new();

        // Every change to the snapshot is made here, from the snapshot as it
        // stands, so the bot's looks and the scan cannot undo each other's part.
        private void Change(Func<DetectionSnapshot, DetectionSnapshot> change)
        {
            lock (_snapshotLock)
            {
                _snapshot = change(_snapshot);
            }
        }

        // A look at an image replaces what was marked for that image: where it
        // was found now, or nothing if it was not. Marks that are no longer
        // fresh are dropped here, so the list holds only what can be shown.
        private static IReadOnlyList<Mark> Marked(IReadOnlyList<Mark> marks, string key, IEnumerable<Mark> found, long now)
        {
            var kept = marks.Where(m => m.Key != key && now - m.At < MarkLife).ToList();
            kept.AddRange(found);
            return kept;
        }

        private volatile bool _scanEnabled = false;
        public bool ScanEnabled => _scanEnabled;
        public void SetScanEnabled(bool on)
        {
            _scanEnabled = on;
            if (!on)
            {
                // Blank the overlay scores so stale values aren't shown while the scan is off.
                Change(s => s with { LatestScores = new Dictionary<string, RoiScanResult>() });
            }
        }

        public RoiDetector(Scripts scripts, Logbook log, string debugDir, string ocrLang)
        {
            string tessPrefix = Environment.GetEnvironmentVariable("TESSDATA_PREFIX")
                ?? throw new InvalidOperationException("TESSDATA_PREFIX environment variable is not set. Run setup.ps1.");
            string tessDataPath = Path.Combine(tessPrefix, "tessdata");
            if (!Directory.Exists(tessDataPath))
            {
                throw new InvalidOperationException($"tessdata directory not found at {tessDataPath}. Run setup.ps1 to download language data.");
            }

            _ocrReader = new OcrReader(tessDataPath, debugDir, ocrLang);
            _scripts = scripts;
            _log = log;
            // the pictures are in memory before the first task looks for one
            lock (_roiMatsLock)
            {
                foreach (string script in _scripts.Names())
                {
                    SetOf(script);
                }
            }
            new Thread(ScanLoop) { IsBackground = true, Name = "RoiDetector.Scan" }.Start();
        }

        // A script's images, loaded the first time they are asked for and kept
        // current by a watcher on its roi_metadata.json. Caller holds _roiMatsLock.
        private RoiSet SetOf(string script)
        {
            if (_sets.TryGetValue(script, out RoiSet? set))
            {
                return set;
            }
            if (!_scripts.Exists(script))
            {
                throw new InvalidOperationException($"no script is called '{script}'");
            }
            set = new RoiSet { Dir = _scripts.RoiDir(script) };
            _sets[script] = set;
            Load(script, set);
            Watch(script, set);
            return set;
        }

        // The one place a name becomes a picture to look for. A name the script
        // does not have is an error, never "not visible": a typo or a misplaced
        // file is seen the first time it is reached. Caller holds _roiMatsLock.
        private void Require(string script, string name, out RoiData data, out Mat mat)
        {
            RoiSet set = SetOf(script);
            if (set.Problem != null)
            {
                throw new InvalidOperationException(set.Problem);
            }
            if (!set.Data.TryGetValue(name, out RoiData? foundData) || !set.Mats.TryGetValue(name, out Mat? foundMat))
            {
                throw new InvalidOperationException($"{script} has no image called '{name}' (looked in {script}/rois)");
            }
            data = foundData;
            mat = foundMat;
        }

        public bool Has(string script, string name)
        {
            lock (_roiMatsLock)
            {
                if (!_scripts.Exists(script))
                {
                    return false;
                }
                RoiSet set = SetOf(script);
                return set.Data.ContainsKey(name) && set.Mats.ContainsKey(name);
            }
        }

        // The script is gone: its pictures and its watcher go with it.
        public void Forget(string script)
        {
            lock (_roiMatsLock)
            {
                if (_sets.Remove(script, out RoiSet? set))
                {
                    set.Watcher?.Dispose();
                    foreach (Mat mat in set.Mats.Values) { mat.Dispose(); }
                }
            }
        }

        // signaled once per REAL frame delivered by the render loop (which is
        // itself gated on decoded-frame arrival): the scan loop BLOCKS on this
        // instead of polling -- identical pixels yield identical scores, so a
        // static screen must cost the scanner nothing
        private readonly AutoResetEvent _frameArrived = new(false);

        public void SetFrame(Mat frame)
        {
            lock (_frameLock)
            {
                _latestFrame?.Dispose();
                _latestFrame = frame.Clone();
            }
            _frameArrived.Set();
        }

        // The picture a look is made on. With no picture there is nothing to look
        // at, and that is an error, never "not visible": a script acts on what it
        // does not see, so "not seen" must mean a picture was looked at.
        private Mat Picture()
        {
            lock (_frameLock)
            {
                if (_latestFrame == null)
                {
                    throw new InvalidOperationException("no picture from the phone yet");
                }
                return _latestFrame.Clone();
            }
        }

        // Every place a template matches on the current frame, top to bottom, each with
        // its read areas OCR'd relative to that match -- for lists of repeated rows,
        // where TryFindRoi (best match only) can see just one row and a fixed read area
        // reads whatever happens to scroll under it. Same threshold rule as TryFindRoi;
        // each pick suppresses its own neighbourhood so the next is a different place.
        // A fixed-location ROI has exactly one place and behaves like TryFindRoi.
        public List<RoiMatch> FindAllRoi(string script, string name, int maxCount)
        {
            var matches = new List<RoiMatch>();
            lock (_roiMatsLock)
            {
                Require(script, name, out _, out _);     // an unknown name is the first error told
            }
            Mat frame = Picture();

            try
            {
                double best = double.NaN;
                Size size;
                lock (_roiMatsLock)
                {
                    Require(script, name, out RoiData roiData, out Mat roiMat);
                    size = roiMat.Size();
                    double threshold = roiData.threshold ?? TemplateThreshold;

                    if (roiData.fixedLocation)
                    {
                        DetectRoi(frame, roiMat, roiData, out double score, out int lx, out int ly, out _, out _);
                        best = score;
                        if (score < threshold) { matches.Add(MakeMatch(frame, name, roiData, roiMat, lx, ly, score)); }
                    }
                    else
                    {
                        using Mat result = new Mat();
                        Cv2.MatchTemplate(frame, roiMat, result, TemplateMatchModes.SqDiffNormed);
                        while (matches.Count < maxCount)
                        {
                            Cv2.MinMaxLoc(result, out double score, out _, out Point loc, out _);
                            if (double.IsNaN(best)) { best = score; }
                            if (score >= threshold) { break; }
                            matches.Add(MakeMatch(frame, name, roiData, roiMat, loc.X, loc.Y, score));
                            int x0 = Math.Max(0, loc.X - roiMat.Width / 2);
                            int y0 = Math.Max(0, loc.Y - roiMat.Height / 2);
                            int x1 = Math.Min(result.Width, loc.X + roiMat.Width / 2 + 1);
                            int y1 = Math.Min(result.Height, loc.Y + roiMat.Height / 2 + 1);
                            using Mat neighbourhood = new Mat(result, new Rect(x0, y0, x1 - x0, y1 - y0));
                            neighbourhood.SetTo(new Scalar(1.0));
                        }
                    }
                }
                matches.Sort((a, b) => a.Y.CompareTo(b.Y));
                long now = Stopwatch.GetTimestamp();
                string key = script + "/" + name;
                var found = matches.Select(m => new Mark(key, $"{name} {m.Score:F4}", new Rect(m.X, m.Y, size.Width, size.Height), new Point(m.ClickX, m.ClickY), now)).ToList();
                Change(s => s with { Marks = Marked(s.Marks, key, found, now) });
                string bestText = double.IsNaN(best) ? "n/a" : best.ToString("F4");
                _log.Saw(script, $"FIND  {name}  n={matches.Count}  best={bestText}", name + "|find" + matches.Count);
                return matches;
            }
            finally
            {
                frame.Dispose();
            }
        }

        // caller holds _roiMatsLock
        private RoiMatch MakeMatch(Mat frame, string name, RoiData roiData, Mat roiMat, int x, int y, double score)
        {
            int clickX = roiData.clickOffsetX.HasValue ? x + roiData.clickOffsetX.Value : x + roiMat.Width / 2;
            int clickY = roiData.clickOffsetY.HasValue ? y + roiData.clickOffsetY.Value : y + roiMat.Height / 2;
            var readings = new Dictionary<string, string>();
            foreach (var ra in roiData.readAreas)
            {
                int ax = Math.Max(0, Math.Min(x + ra.x, frame.Width - 1));
                int ay = Math.Max(0, Math.Min(y + ra.y, frame.Height - 1));
                int aw = Math.Min(ra.width, frame.Width - ax);
                int ah = Math.Min(ra.height, frame.Height - ay);
                if (aw <= 0 || ah <= 0) { continue; }
                using Mat readMat = new Mat(frame, new Rect(ax, ay, aw, ah));
                readings[ra.name] = _ocrReader.Read(readMat, $"{name}/{ra.name}", ra.lang);
            }
            return new RoiMatch(x, y, score, clickX, clickY, readings);
        }

        // Is this image on the screen now? Every answer is a line in the script's
        // log, so the tail always shows what it last saw.
        public bool TryFindRoi(string script, string name, out DetectedRoiInfo info)
        {
            info = default;
            lock (_roiMatsLock)
            {
                Require(script, name, out _, out _);     // an unknown name is the first error told
            }
            Mat frame = Picture();

            try
            {
                bool found = TryFindRoiInFrame(frame, script, name, out info, out Rect box);
                DetectedRoiInfo seen = info;
                long now = Stopwatch.GetTimestamp();
                string key = script + "/" + name;
                var marks = new List<Mark>();
                if (found)
                {
                    marks.Add(new Mark(key, $"{name} {seen.Score:F4}", box, seen.ClickPoint, now));
                }
                Change(s => s with { WaitingForRoi = name, WaitingRoiResult = found ? seen : null, Marks = Marked(s.Marks, key, marks, now) });
                _log.Saw(script, $"{(found ? "HIT " : "miss")}  {name}  score={info.Score:F4}", name + "|" + found);
                return found;
            }
            finally
            {
                frame.Dispose();
            }
        }

        private bool TryFindRoiInFrame(Mat frame, string script, string name, out DetectedRoiInfo info, out Rect box)
        {
            info = default;
            lock (_roiMatsLock)
            {
                Require(script, name, out RoiData roiData, out Mat roiMat);

                DetectRoi(frame, roiMat, roiData, out double score,
                    out int minLocX, out int minLocY, out int centerX, out int centerY);
                box = new Rect(minLocX, minLocY, roiMat.Width, roiMat.Height);
                int clickX = roiData.clickOffsetX.HasValue ? minLocX + roiData.clickOffsetX.Value : centerX;
                int clickY = roiData.clickOffsetY.HasValue ? minLocY + roiData.clickOffsetY.Value : centerY;

                info = new DetectedRoiInfo
                {
                    RoiName = name,
                    Center = new Point(centerX, centerY),
                    ClickPoint = new Point(clickX, clickY),
                    Score = score
                };

                return score < (roiData.threshold ?? TemplateThreshold);
            }
        }

        public void ProcessReadAreas(string script, string roiName, DetectedRoiInfo roiInfo)
        {
            Mat frame = Picture();

            try
            {
                lock (_roiMatsLock)
                {
                    Require(script, roiName, out RoiData roiData, out Mat roiMat);
                    if (roiData.readAreas.Count == 0) { return; }

                    int minLocX = roiInfo.Center.X - roiMat.Width / 2;
                    int minLocY = roiInfo.Center.Y - roiMat.Height / 2;

                    var ocrReadings = new Dictionary<string, string>();
                    var readAreaRects = new Dictionary<string, Rect>();

                    foreach (var readArea in roiData.readAreas)
                    {
                        int areaX = minLocX + readArea.x;
                        int areaY = minLocY + readArea.y;
                        int areaW = readArea.width;
                        int areaH = readArea.height;

                        areaX = Math.Max(0, Math.Min(areaX, frame.Width - 1));
                        areaY = Math.Max(0, Math.Min(areaY, frame.Height - 1));
                        areaW = Math.Min(areaW, frame.Width - areaX);
                        areaH = Math.Min(areaH, frame.Height - areaY);

                        if (areaW <= 0 || areaH <= 0) { continue; }

                        string key = $"{roiName}/{readArea.name}";
                        var readRect = new Rect(areaX, areaY, areaW, areaH);
                        readAreaRects[key] = readRect;
                        using Mat readMat = new Mat(frame, readRect);
                        ocrReadings[key] = _ocrReader.Read(readMat, key, readArea.lang);
                    }

                    _readingsOf = script;
                    Change(s => s with { OcrReadings = ocrReadings, ReadAreaRects = readAreaRects, ReadAt = Stopwatch.GetTimestamp() });
                }
            }
            finally
            {
                frame.Dispose();
            }
        }

        // What a script's last look read in one of its read areas ("image/area").
        // Another script's readings are not this script's, whatever they are called.
        public bool TryGetReading(string script, string key, out string text)
        {
            text = "";
            if (_readingsOf != script)
            {
                return false;
            }
            if (_snapshot.OcrReadings.TryGetValue(key, out string? read) && read != null)
            {
                text = read;
                return true;
            }
            return false;
        }

        // for the overlay: the picture if there is one
        public Mat? GetRoiMat(string script, string name)
        {
            lock (_roiMatsLock)
            {
                return _sets.TryGetValue(script, out RoiSet? set) && set.Mats.TryGetValue(name, out Mat? mat) ? mat : null;
            }
        }

        // console `ocr read <png|dir> [lang]`: run the exact live read pipeline on
        // saved crops (cut from the video ring) so a read-area language is verified
        // against KNOWN digits before it goes live -- never "should work"
        public void OcrRead(string path, string? lang)
        {
            string[] files = Directory.Exists(path)
                ? Directory.GetFiles(path, "*.png").OrderBy(f => f).ToArray()
                : new[] { path };
            foreach (string f in files)
            {
                using Mat m = Cv2.ImRead(f);
                if (m.Empty()) { Console.WriteLine($"  {Path.GetFileName(f)}: cannot read image"); continue; }
                string text = _ocrReader.Read(m, "", lang);
                Console.WriteLine($"  {Path.GetFileName(f),-28} -> '{text}'");
            }
        }

        private void Watch(string script, RoiSet set)
        {
            Directory.CreateDirectory(set.Dir);
            set.Watcher = new FileSystemWatcher(set.Dir, "roi_metadata.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName
            };
            // Renamed too: editors that save atomically write a temp file and rename
            // it over the target, which raises neither Changed nor Created -- a
            // template edited that way stayed unloaded while the engine kept
            // scoring the old one.
            FileSystemEventHandler changed = (_, _) => OnRoiDataFileChanged(script, set);
            set.Watcher.Changed += changed;
            set.Watcher.Created += changed;
            set.Watcher.Renamed += (_, _) => OnRoiDataFileChanged(script, set);
            set.Watcher.EnableRaisingEvents = true;
        }

        private void OnRoiDataFileChanged(string script, RoiSet set)
        {
            try
            {
                lock (set)
                {
                    if ((DateTime.UtcNow - set.LastWatcherEvent).TotalMilliseconds < 500) { return; }
                    set.LastWatcherEvent = DateTime.UtcNow;
                }
                Console.WriteLine($"[RoiDetector] {script}/rois/roi_metadata.json changed, reloading...");
                Thread.Sleep(100);
                string? problem = Reload(script);
                if (problem == null)
                {
                    Console.WriteLine("[RoiDetector] Reload complete.");
                    _log.Noticed($"{script}: images reloaded");
                }
                else
                {
                    Console.WriteLine($"[RoiDetector] NOT reloaded: {problem}");
                    _log.Noticed($"{script}: images NOT reloaded, the ones before stay: {problem}");
                }
            }
            catch (Exception ex)
            {
                // a watcher thread must never take the engine down
                Logger.Error($"{script}: image reload failed: {ex.Message}");
            }
        }

        // Read a script's roi_metadata.json and the pictures it names. All of it
        // or none: a file that cannot be read changes nothing, so the pictures
        // from before stay in use. Null when loaded, otherwise why not.
        // Caller holds _roiMatsLock.
        private string? Load(string script, RoiSet set)
        {
            string path = Path.Combine(set.Dir, "roi_metadata.json");
            var data = new Dictionary<string, RoiData>();
            var mats = new Dictionary<string, Mat>();
            try
            {
                if (File.Exists(path))
                {
                    data = JsonSerializer.Deserialize<Dictionary<string, RoiData>>(File.ReadAllText(path)) ?? new();
                }
                foreach (string name in data.Keys.ToList())
                {
                    string png = Path.Combine(set.Dir, $"{name}.png");
                    Mat mat = File.Exists(png) ? Cv2.ImRead(png, ImreadModes.Color) : new Mat();
                    if (mat.Empty())
                    {
                        // no picture: there is nothing to look with, so the name is
                        // not one this script has (asking for it is an error)
                        mat.Dispose();
                        data.Remove(name);
                        Logger.Warn($"{script}: image '{name}' has no readable picture ({png}) -- left out");
                        continue;
                    }
                    mats[name] = mat;
                }
            }
            catch (Exception ex)
            {
                foreach (Mat mat in mats.Values) { mat.Dispose(); }
                string problem = $"{script}/rois/roi_metadata.json cannot be read: {ex.Message}";
                Logger.Error(problem);
                if (!set.Loaded)
                {
                    set.Problem = problem;
                }
                return problem;
            }

            foreach (Mat mat in set.Mats.Values) { mat.Dispose(); }
            set.Mats = mats;
            set.Data = data;
            set.Loaded = true;
            set.Problem = null;
            Logger.Info($"{script}: loaded {data.Count} images");
            return null;
        }

        private string? Reload(string script)
        {
            lock (_roiMatsLock)
            {
                if (!_sets.TryGetValue(script, out RoiSet? set))
                {
                    return null;
                }
                string? problem = Load(script, set);

                // Drop overlay entries for images no longer there (e.g. after `roi remove`)
                if (script == _scanned)
                {
                    Change(s => s with
                    {
                        LatestScores = s.LatestScores
                            .Where(kv => set.Data.ContainsKey(kv.Key))
                            .ToDictionary(kv => kv.Key, kv => kv.Value)
                    });
                }
                return problem;
            }
        }

        private static void DetectRoi(Mat frame, Mat roiMat, RoiData roiData,
            out double minVal, out int minLocX, out int minLocY, out int centerX, out int centerY)
        {
            if (roiData.fixedLocation)
            {
                minLocX = roiData.x;
                minLocY = roiData.y;
                centerX = roiData.x + roiMat.Width / 2;
                centerY = roiData.y + roiMat.Height / 2;
                if (roiData.x < 0 || roiData.y < 0 ||
                    roiData.x + roiMat.Width > frame.Width || roiData.y + roiMat.Height > frame.Height)
                {
                    minVal = double.MaxValue;   // recorded region falls off this frame
                    return;
                }
                using Mat region = new Mat(frame, new Rect(roiData.x, roiData.y, roiMat.Width, roiMat.Height));
                using Mat fixedResult = new Mat();
                Cv2.MatchTemplate(region, roiMat, fixedResult, TemplateMatchModes.SqDiffNormed);
                minVal = fixedResult.At<float>(0, 0);
                return;
            }

            using Mat result = new Mat();
            Cv2.MatchTemplate(frame, roiMat, result, TemplateMatchModes.SqDiffNormed);
            Cv2.MinMaxLoc(result, out minVal, out _, out Point minLoc, out _);
            minLocX = minLoc.X;
            minLocY = minLoc.Y;
            centerX = minLoc.X + roiMat.Width / 2;
            centerY = minLoc.Y + roiMat.Height / 2;
        }

        // The overlay scan (`scan on`): every image of the working script, scored
        // against each new frame.
        private void ScanLoop()
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            while (!_cts.IsCancellationRequested)
            {
                if (!_scanEnabled) { Thread.Sleep(100); continue; }
                // block until a new frame actually arrives (timeout only so the
                // loop can notice scan-off / shutdown); a signal that fired while
                // we were mid-sweep stays latched, so the newest frame is never
                // missed -- and a static screen costs zero sweeps
                if (!_frameArrived.WaitOne(500)) { continue; }
                string? script = _scripts.Working;
                if (script == null) { continue; }
                Mat frame = Picture();      // there is one: a picture arriving is what woke this loop
                try
                {
                    List<string> names;
                    lock (_roiMatsLock)
                    {
                        if (script != _scanned)
                        {
                            // another script's scores are not this one's
                            _scanned = script;
                            Change(s => s with { LatestScores = new Dictionary<string, RoiScanResult>() });
                        }
                        names = SetOf(script).Data.Keys.ToList();
                    }

                    foreach (var name in names)
                    {
                        if (!_scanEnabled) { break; }
                        Mat? matClone = null;
                        RoiData? roiData = null;
                        lock (_roiMatsLock)
                        {
                            if (!_sets.TryGetValue(script, out RoiSet? set)) { break; }
                            if (!set.Mats.TryGetValue(name, out var mat)) { continue; }
                            if (!set.Data.TryGetValue(name, out roiData)) { continue; }
                            matClone = mat.Clone();
                        }
                        try
                        {
                            DetectRoi(frame, matClone, roiData, out double score, out int minLocX, out int minLocY, out int centerX, out int centerY);
                            bool detected = score < (roiData.threshold ?? TemplateThreshold);
                            int clickX = roiData.clickOffsetX.HasValue ? minLocX + roiData.clickOffsetX.Value : centerX;
                            int clickY = roiData.clickOffsetY.HasValue ? minLocY + roiData.clickOffsetY.Value : centerY;
                            var readings = new Dictionary<string, string>();
                            if (detected && roiData.readAreas.Count > 0)
                            {
                                foreach (var ra in roiData.readAreas)
                                {
                                    int ax = Math.Max(0, Math.Min(minLocX + ra.x, frame.Width - 1));
                                    int ay = Math.Max(0, Math.Min(minLocY + ra.y, frame.Height - 1));
                                    int aw = Math.Min(ra.width, frame.Width - ax);
                                    int ah = Math.Min(ra.height, frame.Height - ay);
                                    if (aw <= 0 || ah <= 0) { continue; }
                                    using Mat readMat = new Mat(frame, new Rect(ax, ay, aw, ah));
                                    readings[ra.name] = _ocrReader.Read(readMat, "", ra.lang);
                                }
                            }
                            var result = new RoiScanResult(score, detected, centerX, centerY, clickX, clickY, readings);
                            if (!_scanEnabled) { break; }
                            Change(s => s with { LatestScores = new Dictionary<string, RoiScanResult>(s.LatestScores) { [name] = result } });
                        }
                        finally { matClone?.Dispose(); }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"overlay scan: {ex.Message}");
                }
                finally { frame.Dispose(); }
                Thread.Sleep(200);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _frameArrived.Set();     // release a scan loop blocked on the wait
            _ocrReader.Dispose();
            lock (_frameLock) { _latestFrame?.Dispose(); }
            lock (_roiMatsLock)
            {
                foreach (RoiSet set in _sets.Values)
                {
                    set.Watcher?.Dispose();
                    foreach (var mat in set.Mats.Values) { mat.Dispose(); }
                }
                _sets.Clear();
            }
        }
    }
}
