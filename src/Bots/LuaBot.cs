using NLog;
using NLua;
using System.Text.Json;

namespace Garden.Bots
{
    public class LuaBot : IDisposable
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        // One script: a folder in the data folder holding a Lua file of its own
        // name. Each has a Lua state of its own, so two scripts can use the same
        // names without meeting.
        private sealed class Script
        {
            public Lua? Lua;             // the state its file last loaded into; null until one has
            public string? Text;         // the file content that is loaded
            public string? FailedText;   // the content that last failed to load: judged once, not again
            public string? IoProblem;    // said once while the file cannot be read
        }

        private readonly string _dataRoot;
        private readonly SortedDictionary<string, Script> _scripts = new(StringComparer.Ordinal);
        private string? _working;        // the script `lua` runs in
        private readonly RoiDetector _roiDetector;
        private readonly ActionPlayer _actionPlayer;
        private readonly TaskLoop _taskLoop;
        private readonly string? _stdlib;   // the text of stdlib.lua, as it was when the engine started

        public LuaBot(string dataRoot, RoiDetector roiDetector, ActionPlayer actionPlayer)
        {
            _dataRoot = dataRoot;
            _roiDetector = roiDetector;
            _actionPlayer = actionPlayer;
            _taskLoop = new TaskLoop(
                new Scheduler(Path.Combine(StateDir, "tasks.json"), Say),
                () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                Say);

            // read once: every state this engine makes gets the stdlib it was built
            // with, whatever happens to the file afterwards
            string stdlibPath = Path.Combine(AppContext.BaseDirectory, "stdlib.lua");
            if (File.Exists(stdlibPath))
            {
                _stdlib = File.ReadAllText(stdlibPath);
            }
            else
            {
                Logger.Warn($"stdlib.lua not found at {stdlibPath}; stdlib combinators unavailable");
            }

            // a new or removed folder changes which scripts there are
            _rootWatcher = new FileSystemWatcher(dataRoot)
            {
                NotifyFilter = NotifyFilters.DirectoryName,
                EnableRaisingEvents = true
            };
            _rootWatcher.Created += OnDataChanged;
            _rootWatcher.Deleted += OnDataChanged;
            _rootWatcher.Renamed += OnDataChanged;

            // a script that is refused or does not compile is simply not loaded;
            // the next save of its file is tried (see LoadScript)
            Rescan();
        }

        // A Lua state holding the engine's words and the stdlib, and no script.
        // Every load of a script file gets a new one, so nothing of a script
        // that was loaded before can linger in the one that runs.
        private Lua NewState(string script)
        {
            var lua = new Lua();
            lua.State.Encoding = System.Text.Encoding.UTF8;

            lua["queueWait"]     = Phone<int>("queueWait", ms => _actionPlayer.QueueWait(ms));
            lua["waitMs"]        = Phone<int>("waitMs", ms => WaitMs(ms));
            // internal, for stdlib's waitUntil only: a timed poll is tied to the real
            // game, so `bot pause` must not land inside one -- it waits for the poll to end
            lua["_pollEnter"]    = Phone("waitUntil", () => _pollDepth++);
            lua["_pollExit"]     = (Action)(() => { if (_pollDepth > 0) { _pollDepth--; } });
            lua["getOcrInt"]     = PhoneRead<string, int>("getOcrInt", key => GetOcrInt(key));
            lua["getOcrStr"]     = PhoneRead<string, string>("getOcrStr", key => GetOcrStr(key));
            lua["queueAction"]   = Phone<string>("queueAction", actionName => QueueAction(actionName, null));
            lua["queueActionAt"] = Phone<string, string>("queueActionAt", (actionName, roiName) => QueueAction(actionName, roiName));
            lua["getRoiScore"]   = PhoneRead<string, double>("getRoiScore", roiName => GetRoiScore(roiName));
            lua["roiVisible"]    = PhoneRead<string, bool>("roiVisible", name => RoiVisible(name));
            lua["roiFindAll"]    = PhoneRead<string, LuaTable>("roiFindAll", name => RoiFindAll(lua, name));
            lua["queueActionAtPoint"] = Phone<string, int, int>("queueActionAtPoint", (actionName, x, y) => QueueActionAtPoint(actionName, x, y));
            lua["saveVideoEvidence"] = PhoneRead<string, string>("saveVideoEvidence", tag => PreserveVideo?.Invoke(tag) ?? "");
            if (script == TaskLoop.PhoneScript)
            {
                // the home screen is the phone script's: no other script can go there
                lua["pressHome"] = Phone("pressHome", InputManager.Home);
            }
            lua["stateSave"]     = Phone<LuaTable>("stateSave", t => StateSave(script, t));
            lua["stateLoad"]     = (Func<object?>)(() => StateLoad(script, lua));
            lua["log"]           = (Action<string>)(msg =>
            {
                Console.WriteLine($"{DateTime.Now:MM-dd HH:mm:ss}  [bot] {msg}");
                _roiDetector.LogEvent(msg);
            });
            _taskLoop.Bind(lua, script);    // task, lastDone

            if (_stdlib != null)
            {
                lua.DoString(_stdlib, "@stdlib.lua");
            }
            return lua;
        }

        // Every word that looks at, touches or waits for the phone, or saves, is
        // bound through one of these: inside a script's tasks() it is an error.
        // The list of tasks depends on the clock and saved facts alone.
        private void NotInTasks(string word)
        {
            if (_taskLoop.Collecting)
            {
                throw new InvalidOperationException(
                    $"{word}: not inside tasks() -- the list of tasks may depend only on the clock and saved facts");
            }
        }
        private Action Phone(string word, Action f) => () => { NotInTasks(word); f(); };
        private Action<A> Phone<A>(string word, Action<A> f) => a => { NotInTasks(word); f(a); };
        private Action<A, B> Phone<A, B>(string word, Action<A, B> f) => (a, b) => { NotInTasks(word); f(a, b); };
        private Action<A, B, C> Phone<A, B, C>(string word, Action<A, B, C> f) => (a, b, c) => { NotInTasks(word); f(a, b, c); };
        private Func<A, R> PhoneRead<A, R>(string word, Func<A, R> f) => a => { NotInTasks(word); return f(a); };

        // an engine line: on the console and in the flight recorder, like a script's log()
        private void Say(string msg)
        {
            Console.WriteLine($"{DateTime.Now:MM-dd HH:mm:ss}  [bot] (engine) {msg}");
            _roiDetector.LogEvent($"(engine) {msg}");
        }

        private volatile bool _enabled = false;
        private long _rescanAt;           // when the data folder is looked at again (UTC ticks); 0 = nothing changed
        private volatile string? _pendingEval = null;
        private volatile string? _pendingUse = null;      // `script` / `script use <name>` asked for ("" = just list)
        private volatile bool _showTasks = false;
        private volatile bool _evaluating = false;
        private volatile bool _abortEval = false;
        private volatile bool _pauseRequested = false;
        private volatile bool _held = false;
        private int _pollDepth;       // bot thread only; > 0 = inside a timed poll
        private readonly FileSystemWatcher _rootWatcher;
        private readonly Dictionary<string, FileSystemWatcher> _folderWatchers = new(StringComparer.OrdinalIgnoreCase);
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

        // `bot pause` takes effect HERE and only here (plus between tasks, in Run):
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
        public void ShowTasks() => _showTasks = true;
        public void AbortEval() => _abortEval = true;
        public void UseScript(string? name) => _pendingUse = name ?? "";

        public void Dispose()
        {
            _rootWatcher.Dispose();
            foreach (FileSystemWatcher watcher in _folderWatchers.Values) { watcher.Dispose(); }
            foreach (Script script in _scripts.Values) { script.Lua?.Dispose(); }
        }

        // Something in the data folder changed. The folder is looked at again a
        // moment after the last change, so a save made in several steps (write a
        // temporary file, then rename it) is seen whole.
        private void OnDataChanged(object? sender, FileSystemEventArgs e)
        {
            Interlocked.Exchange(ref _rescanAt, DateTime.UtcNow.AddMilliseconds(300).Ticks);
        }

        // The script `lua` runs in: the one chosen with `script use`, or while
        // none is chosen (or it is gone) the first by name.
        private string? Working()
        {
            if (_working != null && _scripts.TryGetValue(_working, out Script? chosen) && chosen.Lua != null)
            {
                return _working;
            }
            foreach (KeyValuePair<string, Script> script in _scripts)
            {
                if (script.Value.Lua != null) { return script.Key; }
            }
            return null;
        }

        // `script` lists the scripts; `script use <name>` chooses the working one
        private void ShowScripts(string use)
        {
            if (use != "")
            {
                if (_scripts.TryGetValue(use, out Script? script) && script.Lua != null) { _working = use; }
                else { Console.WriteLine($"[script] no loaded script is called '{use}'"); }
            }
            string? working = Working();
            foreach (KeyValuePair<string, Script> script in _scripts)
            {
                string state = script.Value.Lua == null ? "not loaded (see the log for why)" : "loaded";
                Console.WriteLine($"[script] {(script.Key == working ? "*" : " ")} {script.Key}: {state}");
            }
            if (_scripts.Count == 0)
            {
                Console.WriteLine($"[script] none: a script is a folder in {_dataRoot} holding a Lua file of its own name");
            }
        }

        private void RunEval(string code)
        {
            string? working = Working();
            if (working == null)
            {
                Console.WriteLine("[lua] no script is loaded");
                return;
            }
            _evaluating = true;
            _abortEval = false;
            try
            {
                var results = _scripts[working].Lua!.DoString(code);
                if (results != null && results.Length > 0)
                {
                    foreach (var r in results) { Console.WriteLine($"[lua {working}] => {r ?? "nil"}"); }
                }
                else
                {
                    Console.WriteLine($"[lua {working}] ok");
                }
            }
            catch (Exception ex)
            {
                if (HasInChain<EvalAbortedException>(ex)) { Console.WriteLine("[lua] aborted"); }
                else { Console.WriteLine($"[lua] error: {ex.Message}"); }
            }
            finally { _evaluating = false; _abortEval = false; }
        }

        // Where what the engine remembers is kept: GARDEN_STATE_DIR (for example
        // a synced folder, readable from another device), or the data folder
        // itself. Data (scripts, ROIs, actions) is durable and versioned; state is
        // mutable runtime memory.
        private string StateDir
        {
            get
            {
                string? dir = Environment.GetEnvironmentVariable("GARDEN_STATE_DIR");
                if (string.IsNullOrEmpty(dir)) { return _dataRoot; }
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        // A script's saved facts are its own: <state folder>/<script>/state.json
        private string StatePath(string script)
        {
            string dir = Path.Combine(StateDir, script);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "state.json");
        }

        // Persist a Lua table as JSON, atomically (temp file + rename) so a kill
        // mid-write can never leave a corrupt state file.
        private void StateSave(string script, LuaTable table)
        {
            try
            {
                string path = StatePath(script);
                string json = JsonSerializer.Serialize(LuaToObject(table), new JsonSerializerOptions { WriteIndented = true });
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, path, true);
            }
            catch (Exception ex) { Logger.Error($"stateSave failed: {ex.Message}"); }
        }

        private object? StateLoad(string script, Lua lua)
        {
            try
            {
                string path = StatePath(script);
                if (!File.Exists(path)) { return null; }
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                return JsonToLua(lua, doc.RootElement);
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
        private object? JsonToLua(Lua lua, JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    LuaTable t = NewTable(lua);
                    foreach (var prop in el.EnumerateObject())
                    {
                        object key = long.TryParse(prop.Name, out long n) ? n : prop.Name;
                        t[key] = JsonToLua(lua, prop.Value);
                    }
                    return t;
                }
                case JsonValueKind.Array:
                {
                    LuaTable t = NewTable(lua);
                    long i = 1;
                    foreach (var item in el.EnumerateArray())
                    {
                        t[i++] = JsonToLua(lua, item);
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

        // a table belongs to the state it was made in, so the state is always named
        private static LuaTable NewTable(Lua lua) => (LuaTable)lua.DoString("return {}")[0];

        // Which scripts there are is answered by looking: every folder in the data
        // folder that holds a Lua file of its own name is one. Called at start and
        // after anything in the data folder changed.
        private void Rescan()
        {
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var found = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string dir in Directory.GetDirectories(_dataRoot))
            {
                folders.Add(dir);
                string name = Path.GetFileName(dir);
                if (File.Exists(Path.Combine(dir, name + ".lua")))
                {
                    found.Add(name);
                }
            }

            // a Lua file saved into any folder is a change: watch them all
            foreach (string dir in folders)
            {
                if (!_folderWatchers.ContainsKey(dir))
                {
                    var watcher = new FileSystemWatcher(dir, "*.lua")
                    {
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
                        EnableRaisingEvents = true
                    };
                    watcher.Changed += OnDataChanged;
                    watcher.Created += OnDataChanged;
                    watcher.Deleted += OnDataChanged;
                    watcher.Renamed += OnDataChanged;
                    _folderWatchers[dir] = watcher;
                }
            }
            foreach (string dir in _folderWatchers.Keys.Where(d => !folders.Contains(d)).ToList())
            {
                _folderWatchers[dir].Dispose();
                _folderWatchers.Remove(dir);
            }

            foreach (string name in found)
            {
                LoadScript(name);
            }
            foreach (string name in _scripts.Keys.Where(n => !found.Contains(n)).ToList())
            {
                if (_scripts[name].Lua != null)
                {
                    _taskLoop.Drop(name);
                    _scripts[name].Lua!.Dispose();
                    Say($"{name}: its file is gone -- the script is removed");
                }
                _scripts.Remove(name);
            }
        }

        // The one place a script file becomes running code: at start and on every
        // save. The text that is checked is the text that is run, and it runs in a
        // state of its own. A file that is refused (ScriptCheck), does not compile
        // or fails while loading changes nothing -- whatever was loaded before
        // keeps running, untouched -- and that same content is not judged again.
        private void LoadScript(string name)
        {
            if (!_scripts.TryGetValue(name, out Script? script))
            {
                script = new Script();
                _scripts[name] = script;
            }
            string path = Path.Combine(_dataRoot, name, name + ".lua");
            string text;
            try
            {
                text = File.ReadAllText(path);
                script.IoProblem = null;
            }
            catch (IOException ex)
            {
                // mid-save: looked at again shortly, said once
                if (ex.Message != script.IoProblem)
                {
                    script.IoProblem = ex.Message;
                    Logger.Error($"Script not readable: {ex.Message}");
                    Say($"{name}: SCRIPT NOT READABLE: {ex.Message}");
                }
                Interlocked.Exchange(ref _rescanAt, DateTime.UtcNow.AddMilliseconds(500).Ticks);
                return;
            }
            if (text == script.Text || text == script.FailedText) { return; }

            List<string> problems = ScriptCheck.Problems(text);
            if (problems.Count > 0)
            {
                script.FailedText = text;
                foreach (string problem in problems)
                {
                    Say($"{name}: SCRIPT REFUSED: {problem}");
                }
                return;
            }

            Lua fresh = NewState(name);
            try
            {
                fresh.DoString(text, "@" + path);   // "@": errors name the file and line, as DoFile's do
            }
            catch (Exception ex)
            {
                fresh.Dispose();
                script.FailedText = text;
                string reason = TaskLoop.Reason(ex);
                Logger.Error($"Script load failed: {reason}");
                Say($"{name}: RELOAD FAILED: {reason}");
                return;
            }

            Lua? before = script.Lua;
            script.Lua = fresh;
            script.Text = text;
            script.FailedText = null;
            _taskLoop.Use(name, fresh);
            before?.Dispose();
            Say(before == null ? $"{name}: script loaded" : $"{name}: script reloaded");
        }

        // { {x=, y=, score=, clickX=, clickY=, read={area=text}}, ... } top to bottom
        private LuaTable RoiFindAll(Lua lua, string name)
        {
            CheckAbort();
            LuaTable list = NewTable(lua);
            long i = 1;
            foreach (var m in _roiDetector.FindAllRoi(name, 32))
            {
                LuaTable row = NewTable(lua);
                row["x"] = (long)m.X;
                row["y"] = (long)m.Y;
                row["score"] = m.Score;
                row["clickX"] = (long)m.ClickX;
                row["clickY"] = (long)m.ClickY;
                LuaTable read = NewTable(lua);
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
                long rescanAt = Interlocked.Read(ref _rescanAt);
                if (rescanAt != 0 && DateTime.UtcNow.Ticks >= rescanAt)
                {
                    Interlocked.CompareExchange(ref _rescanAt, 0, rescanAt);   // a change since then keeps its own time
                    Rescan();
                }
                var use = Interlocked.Exchange(ref _pendingUse, null);
                if (use != null) { ShowScripts(use); }
                var evalCode = Interlocked.Exchange(ref _pendingEval, null);
                if (evalCode != null) { RunEval(evalCode); }
                if (_showTasks)
                {
                    _showTasks = false;
                    foreach (string line in _taskLoop.Describe()) { Console.WriteLine($"[tasks] {line}"); }
                }
                if (!_enabled) { Thread.Sleep(100); continue; }
                // idle bot: hold between tasks. Non-blocking on purpose -- the reload
                // and `lua` eval servicing above keep running while paused here.
                if (_pauseRequested)
                {
                    if (!_held)
                    {
                        _held = true;
                        Console.WriteLine("[Garden] bot paused (between tasks)");
                        _roiDetector.LogEvent("(engine) PAUSED between tasks");
                    }
                    Thread.Sleep(100);
                    continue;
                }
                if (_held) { _held = false; _roiDetector.LogEvent("(engine) RESUMED"); }
                _pollDepth = 0;   // a task that unwound mid-poll (stop, error) can't leave it stuck
                TaskLoop.Pass pass = _taskLoop.Step(Judge);
                if (pass == TaskLoop.Pass.Cancelled) { break; }
                if (pass == TaskLoop.Pass.RanAndResting)
                {
                    // what the screen did on the way to the last failure
                    string saved = PreserveVideo?.Invoke("task_failed") ?? "";
                    if (saved != "") { Say($"video kept: {saved}"); }
                }
                Thread.Sleep(100);
            }
        }

        // what an exception out of a script means
        private TaskOutcome? Judge(Exception ex)
        {
            if (HasInChain<OperationCanceledException>(ex)) { return null; }             // the engine is stopping
            if (HasInChain<BotStoppedException>(ex)) { return TaskOutcome.Stopped; }     // `bot stop`
            return TaskOutcome.Error;
        }

    }
}
