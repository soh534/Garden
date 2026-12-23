using NLog;
using NLua;
using System.Text.Json;

namespace Garden.Bots
{
    public class LuaBot : IDisposable
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        private readonly Lua _lua;
        private readonly RoiDetector _roiDetector;
        private readonly ActionPlayer _actionPlayer;

        public LuaBot(string scriptPath, RoiDetector roiDetector, ActionPlayer actionPlayer)
        {
            _scriptPath = scriptPath;
            _roiDetector = roiDetector;
            _actionPlayer = actionPlayer;

            _lua = new Lua();
            _lua.State.Encoding = System.Text.Encoding.UTF8;

            _lua["queueWait"]     = (Action<int>)(ms => _actionPlayer.QueueWait(ms));
            _lua["waitMs"]        = (Action<int>)(ms => WaitMs(ms));
            // internal, for stdlib's waitUntil only: a timed poll is tied to the real
            // game, so `bot pause` must not land inside one -- it waits for the poll to end
            _lua["_pollEnter"]    = (Action)(() => _pollDepth++);
            _lua["_pollExit"]     = (Action)(() => { if (_pollDepth > 0) { _pollDepth--; } });
            _lua["getOcrInt"]     = (Func<string, int>)(key => GetOcrInt(key));
            _lua["getOcrStr"]     = (Func<string, string>)(key => GetOcrStr(key));
            _lua["queueAction"]   = (Action<string>)(actionName => QueueAction(actionName, null));
            _lua["queueActionAt"] = (Action<string, string>)((actionName, roiName) => QueueAction(actionName, roiName));
            _lua["getRoiScore"]   = (Func<string, double>)(roiName => GetRoiScore(roiName));
            _lua["roiVisible"]    = (Func<string, bool>)(name => RoiVisible(name));
            _lua["roiFindAll"]    = (Func<string, LuaTable>)(name => RoiFindAll(name));
            _lua["queueActionAtPoint"] = (Action<string, int, int>)((actionName, x, y) => QueueActionAtPoint(actionName, x, y));
            _lua["saveVideoEvidence"] = (Func<string, string>)(tag => PreserveVideo?.Invoke(tag) ?? "");
            _lua["pressHome"]     = (Action)(InputManager.Home);
            _lua["log"]           = (Action<string>)(msg =>
            {
                Console.WriteLine($"{DateTime.Now:MM-dd HH:mm:ss}  [bot] {msg}");
                _roiDetector.LogEvent(msg);
            });
            _lua["stateSave"]     = (Action<LuaTable>)(t => StateSave(t));
            _lua["stateLoad"]     = (Func<object?>)(StateLoad);

            string stdlibPath = Path.Combine(AppContext.BaseDirectory, "stdlib.lua");
            if (File.Exists(stdlibPath))
            {
                _lua.DoFile(stdlibPath);
            }
            else
            {
                Logger.Warn($"stdlib.lua not found at {stdlibPath}; stdlib combinators unavailable");
            }

            // a script that is refused or does not compile leaves the engine up with
            // no bot; the next save of the file is tried (see LoadScript)
            _reloadPending = !LoadScript();

            _watcher = new FileSystemWatcher(Path.GetDirectoryName(scriptPath)!, Path.GetFileName(scriptPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            _watcher.Changed += OnScriptFileChanged;
            _watcher.Created += OnScriptFileChanged;
            _watcher.Renamed += (_, _) => OnScriptFileChanged(null, null!);
        }

        private readonly string _scriptPath;
        private LuaFunction? _main;       // the loaded script's main(); null until a script has loaded
        private string? _failedText;      // the file content that last failed to load: judged once, not again
        private string? _lastIoProblem;   // said once while the file cannot be read
        private volatile bool _enabled = false;
        private volatile bool _reloadPending = false;
        private volatile string? _pendingEval = null;
        private volatile bool _evaluating = false;
        private volatile bool _abortEval = false;
        private volatile bool _pauseRequested = false;
        private volatile bool _held = false;
        private int _pollDepth;       // bot thread only; > 0 = inside a timed poll
        private readonly FileSystemWatcher _watcher;
        private DateTime _lastWatcherEvent = DateTime.MinValue;
        private CancellationToken _token;

        // wired by FrameManager once the VideoRing exists
        public Func<string, string>? PreserveVideo;

        private class BotStoppedException : Exception { }
        private class EvalAbortedException : Exception { }

        private static bool HasInChain<T>(Exception ex) where T : Exception
        {
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                if (e is T) { return true; }
            }
            return false;
        }

        private void CheckAbort()
        {
            _token.ThrowIfCancellationRequested();
            if (_evaluating)
            {
                if (_abortEval) { throw new EvalAbortedException(); }
                return;
            }
            if (!_enabled) { throw new BotStoppedException(); }
        }

        private void WaitMs(int ms)
        {
            int elapsed = 0;
            while (elapsed < ms)
            {
                CheckAbort();
                HoldWhilePaused();
                int chunk = Math.Min(50, ms - elapsed);
                Thread.Sleep(chunk);
                elapsed += chunk;
            }
            CheckAbort();
        }

        // `bot pause` takes effect HERE and only here (plus between passes, in Run):
        // inside a relative wait, where nothing but settle-time is passing. The
        // wait's own counter doesn't advance while held, so it keeps its remaining
        // time. Never inside a timed poll (waitUntil): those track the real game,
        // so the request waits for the poll to end. Everything on absolute time is
        // untouched: os.time(), the schedule, the action pump (an action in flight
        // always completes -- WaitForActions is not a hold point), the capture
        // watchdog. `bot stop` / quit still unwind from a hold.
        private void HoldWhilePaused()
        {
            if (!_pauseRequested || _evaluating || _pollDepth > 0) { return; }
            _held = true;
            var since = DateTime.Now;
            Console.WriteLine("[Garden] bot paused (in a wait) -- `bot resume` continues from here");
            _roiDetector.LogEvent("(engine) PAUSED in a wait");
            try
            {
                while (_pauseRequested) { CheckAbort(); Thread.Sleep(50); }
            }
            finally
            {
                _held = false;
                _roiDetector.LogEvent($"(engine) RESUMED after {(DateTime.Now - since).TotalSeconds:F0}s");
            }
        }

        public void Enable()   { _pauseRequested = false; _enabled = true; }   // `bot start` always runs
        public void Disable()  => _enabled = false;
        public void Pause()    => _pauseRequested = true;
        public void Resume()   => _pauseRequested = false;
        public bool PauseRequested => _pauseRequested;
        public bool IsHeld         => _held;
        public void Eval(string code) => _pendingEval = code;
        public void AbortEval() => _abortEval = true;

        public void Dispose()
        {
            _watcher.Dispose();
            _lua.Dispose();
        }

        private void OnScriptFileChanged(object? sender, FileSystemEventArgs e)
        {
            if ((DateTime.UtcNow - _lastWatcherEvent).TotalMilliseconds < 500) { return; }
            _lastWatcherEvent = DateTime.UtcNow;
            _reloadPending = true;
        }

        private void RunEval(string code)
        {
            _evaluating = true;
            _abortEval = false;
            try
            {
                var results = _lua.DoString(code);
                if (results != null && results.Length > 0)
                {
                    foreach (var r in results) { Console.WriteLine($"[lua] => {r ?? "nil"}"); }
                }
                else
                {
                    Console.WriteLine("[lua] ok");
                }
            }
            catch (Exception ex)
            {
                if (HasInChain<EvalAbortedException>(ex)) { Console.WriteLine("[lua] aborted"); }
                else { Console.WriteLine($"[lua] error: {ex.Message}"); }
            }
            finally { _evaluating = false; _abortEval = false; }
        }

        // State lives next to the script unless GARDEN_STATE_DIR points elsewhere
        // (e.g. a synced folder shared between machines). Data (scripts, ROIs,
        // actions) is durable and versioned; state is mutable runtime memory.
        private string StatePath
        {
            get
            {
                string? dir = Environment.GetEnvironmentVariable("GARDEN_STATE_DIR");
                if (string.IsNullOrEmpty(dir)) { return Path.Combine(Path.GetDirectoryName(_scriptPath)!, "state.json"); }
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "state.json");
            }
        }

        // Persist a Lua table as JSON, atomically (temp file + rename) so a kill
        // mid-write can never leave a corrupt state file.
        private void StateSave(LuaTable table)
        {
            try
            {
                string json = JsonSerializer.Serialize(LuaToObject(table), new JsonSerializerOptions { WriteIndented = true });
                string tmp = StatePath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, StatePath, true);
            }
            catch (Exception ex) { Logger.Error($"stateSave failed: {ex.Message}"); }
        }

        private object? StateLoad()
        {
            try
            {
                if (!File.Exists(StatePath)) { return null; }
                using var doc = JsonDocument.Parse(File.ReadAllText(StatePath));
                return JsonToLua(doc.RootElement);
            }
            catch (Exception ex)
            {
                Logger.Error($"stateLoad failed: {ex.Message}");
                return null;
            }
        }

        private static object? LuaToObject(object? value)
        {
            if (value is LuaTable t)
            {
                var dict = new Dictionary<string, object?>();
                foreach (var key in t.Keys)
                {
                    dict[key.ToString()!] = LuaToObject(t[key]);
                }
                return dict;
            }
            return value;
        }

        // JSON object keys that parse as integers come back as numeric Lua keys,
        // so tables keyed by account number round-trip correctly.
        private object? JsonToLua(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    LuaTable t = NewTable();
                    foreach (var prop in el.EnumerateObject())
                    {
                        object key = long.TryParse(prop.Name, out long n) ? n : prop.Name;
                        t[key] = JsonToLua(prop.Value);
                    }
                    return t;
                }
                case JsonValueKind.Array:
                {
                    LuaTable t = NewTable();
                    long i = 1;
                    foreach (var item in el.EnumerateArray())
                    {
                        t[i++] = JsonToLua(item);
                    }
                    return t;
                }
                case JsonValueKind.String: return el.GetString();
                case JsonValueKind.Number: return el.TryGetInt64(out long l) ? l : el.GetDouble();
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                default: return null;
            }
        }

        private LuaTable NewTable() => (LuaTable)_lua.DoString("return {}")[0];

        // The one place the script file becomes running code: at start and on every
        // save. The text that is checked is the text that is run. A file that is
        // refused (ScriptCheck) or does not compile changes nothing -- whatever was
        // loaded before keeps running -- and that same content is not judged again.
        private bool LoadScript()
        {
            string text;
            try
            {
                text = File.ReadAllText(_scriptPath);
                _lastIoProblem = null;
            }
            catch (IOException ex)
            {
                // mid-save, or gone: tried again on the next pass, said once
                if (ex.Message != _lastIoProblem)
                {
                    _lastIoProblem = ex.Message;
                    Logger.Error($"Script not readable: {ex.Message}");
                    _roiDetector.LogEvent($"(engine) SCRIPT NOT READABLE: {ex.Message}");
                }
                return false;
            }
            if (text == _failedText) { return false; }

            List<string> problems = ScriptCheck.Problems(text);
            if (problems.Count > 0)
            {
                _failedText = text;
                foreach (string problem in problems)
                {
                    Console.WriteLine($"[LuaBot] script refused -- {problem}");
                    _roiDetector.LogEvent($"(engine) SCRIPT REFUSED: {problem}");
                }
                return false;
            }

            try
            {
                _lua.DoString(text, "@" + _scriptPath);   // "@": errors name the file and line, as DoFile's do
            }
            catch (Exception ex)
            {
                _failedText = text;
                Logger.Error($"Script load failed: {ex.Message}");
                _roiDetector.LogEvent($"(engine) RELOAD FAILED: {ex.Message}");
                return false;
            }

            _failedText = null;
            _main = _lua["main"] as LuaFunction;
            if (_main == null)
            {
                Logger.Error("gardenbot.lua does not define a main() function");
                _roiDetector.LogEvent("(engine) script has no main() -- nothing to run");
            }
            return true;
        }

        private void ReloadScript()
        {
            if (!LoadScript()) { return; }   // stays pending: the file's next content is tried
            _reloadPending = false;
            Console.WriteLine("[LuaBot] gardenbot.lua reloaded.");
            _roiDetector.LogEvent("(engine) gardenbot.lua reloaded");
        }

        // { {x=, y=, score=, clickX=, clickY=, read={area=text}}, ... } top to bottom
        private LuaTable RoiFindAll(string name)
        {
            CheckAbort();
            LuaTable list = NewTable();
            long i = 1;
            foreach (var m in _roiDetector.FindAllRoi(name, 32))
            {
                LuaTable row = NewTable();
                row["x"] = (long)m.X;
                row["y"] = (long)m.Y;
                row["score"] = m.Score;
                row["clickX"] = (long)m.ClickX;
                row["clickY"] = (long)m.ClickY;
                LuaTable read = NewTable();
                foreach (var kv in m.Readings) { read[kv.Key] = kv.Value; }
                row["read"] = read;
                list[i++] = row;
            }
            return list;
        }

        // replay an action offset to an arbitrary point (a match from roiFindAll)
        private void QueueActionAtPoint(string actionName, int x, int y)
        {
            if (!_enabled && !_evaluating) { return; }
            _actionPlayer.QueueReplayWithOffset(actionName, x, y);
            WaitForActions();
        }

        private bool RoiVisible(string name)
        {
            CheckAbort();
            bool found = _roiDetector.TryFindRoi(name, out RoiDetector.DetectedRoiInfo roiInfo);
            if (found) { _roiDetector.ProcessReadAreas(name, roiInfo); }
            return found;
        }

        private void QueueAction(string actionName, string? roiName)
        {
            if (!_enabled && !_evaluating) { return; }
            if (roiName == null)
            {
                _actionPlayer.QueueReplay(actionName);
            }
            else
            {
                _roiDetector.TryFindRoi(roiName, out RoiDetector.DetectedRoiInfo roiInfo);
                if (roiInfo.RoiName == null)
                {
                    Logger.Error($"ROI '{roiName}' not found in detection results");
                    return;
                }

                _actionPlayer.QueueReplayWithOffset(actionName, roiInfo.ClickPoint.X, roiInfo.ClickPoint.Y);
            }

            WaitForActions();
        }

        private void WaitForActions()
        {
            while (!_actionPlayer.IsIdle)
            {
                CheckAbort();
                Thread.Sleep(20);
            }
            CheckAbort();
        }

        private int GetOcrInt(string key)
        {
            var snapshot = _roiDetector.Snapshot;
            if (snapshot.OcrReadings.TryGetValue(key, out string? text) && text != null)
            {
                string digits = "";
                foreach (char c in text) { if (c >= '0' && c <= '9') { digits += c; } }
                if (digits.Length > 0 && int.TryParse(digits, out int value)) { return value; }
                Logger.Warn($"getOcrInt: no digits in '{text}' for key '{key}'");
                return -1;
            }
            Logger.Warn($"getOcrInt: key '{key}' not found in OCR readings");
            return -1;
        }

        private string GetOcrStr(string key)
        {
            var snapshot = _roiDetector.Snapshot;
            if (snapshot.OcrReadings.TryGetValue(key, out string? text) && text != null)
            {
                return text;
            }
            Logger.Warn($"getOcrStr: key '{key}' not found in OCR readings");
            return "";
        }

        private double GetRoiScore(string roiName)
        {
            _roiDetector.TryFindRoi(roiName, out RoiDetector.DetectedRoiInfo roiInfo);
            if (roiInfo.RoiName == null)
            {
                Logger.Warn($"getRoiScore: ROI '{roiName}' not found");
                return double.MaxValue;
            }
            return roiInfo.Score;
        }

        public void Run(CancellationToken token)
        {
            _token = token;
            while (!token.IsCancellationRequested)
            {
                if (_reloadPending) { ReloadScript(); }
                var evalCode = Interlocked.Exchange(ref _pendingEval, null);
                if (evalCode != null) { RunEval(evalCode); }
                if (!_enabled) { Thread.Sleep(100); continue; }
                // idle bot: hold between passes. Non-blocking on purpose -- the reload
                // and `lua` eval servicing above keep running while paused here.
                if (_pauseRequested)
                {
                    if (!_held)
                    {
                        _held = true;
                        Console.WriteLine("[Garden] bot paused (between visits)");
                        _roiDetector.LogEvent("(engine) PAUSED between visits");
                    }
                    Thread.Sleep(100);
                    continue;
                }
                if (_held) { _held = false; _roiDetector.LogEvent("(engine) RESUMED"); }
                if (_main == null) { Thread.Sleep(500); continue; }   // no script loaded yet; LoadScript said why
                _pollDepth = 0;   // a pass that unwound mid-poll (stop, error) can't leave it stuck
                try { _main.Call(); }
                catch (Exception ex)
                {
                    if (HasInChain<OperationCanceledException>(ex)) { break; }
                    if (HasInChain<BotStoppedException>(ex)) { /* bot stop: loop idles */ }
                    else
                    {
                        Logger.Error($"Bot error: {ex.Message}");
                        _roiDetector.LogEvent($"(engine) BOT ERROR: {ex.Message}");
                    }
                }
                Thread.Sleep(100);
            }
        }

    }
}
