using NLua;
using NLua.Exceptions;

namespace Garden.Bots
{
    // The scripts' side of the scheduler: the `task` word a script issues tasks
    // with, and the pass that asks every script for its list, lets the scheduler
    // pick, and gives the pick the phone until it ends.
    //
    // The lists are asked for again on every pass and never kept, so they cannot
    // go stale: each is whatever its script's tasks() says from the clock and
    // its saved facts at that moment.
    //
    // The phone is handed over at the home screen and taken back at the home
    // screen. The script named "phone" owns both ends: its home() brings the
    // home screen up from whatever is showing, its open(name) opens the app of
    // the script called `name`. No task starts from a screen that has not been
    // seen.
    public sealed class TaskLoop
    {
        public const string PhoneScript = "phone";

        public enum Pass { Idle, Ran, RanAndResting, Cancelled }

        private sealed class Loaded
        {
            public LuaFunction? Tasks;          // the script's tasks(); null if it defines none
            public string? LastListProblem;     // said once while tasks() keeps failing the same way
            public readonly List<ScriptTask> Issued = new();
        }

        private readonly Scheduler _scheduler;
        private readonly Func<double> _clock;
        private readonly Action<string> _say;
        private readonly Action<string?> _hold;     // tells the logs whose code has the phone (null: nobody's)
        private readonly SortedDictionary<string, Loaded> _scripts = new(StringComparer.Ordinal);
        private string? _collecting;        // the script whose tasks() is running; null when none is
        private LuaFunction? _home;         // the phone script's home()
        private LuaFunction? _open;         // the phone script's open(name)
        private bool _noPhoneSaid;          // "no phone script" is said once
        private bool _away = true;          // the home screen has not been seen since the phone was last
                                            // in use -- or, at first, since the engine started

        public TaskLoop(Scheduler scheduler, Func<double> clock, Action<string> say, Action<string?> hold)
        {
            _scheduler = scheduler;
            _clock = clock;
            _say = say;
            _hold = hold;
        }

        // True while a script's tasks() is running. The engine's phone words
        // refuse to work then: a list depends on the clock and saved facts only.
        public bool Collecting => _collecting != null;

        // Give a script's Lua state the words it issues tasks with.
        public void Bind(Lua lua, string script)
        {
            lua["task"] = (Action<LuaTable>)(fields => Issue(script, fields));
            lua["lastDone"] = (Func<string, double>)(name => _scheduler.LastDone(script, name));
        }

        // The script of this name has just loaded into this state: that is the
        // one that runs from here on.
        public void Use(string script, Lua lua)
        {
            Drop(script);
            _scripts[script] = new Loaded { Tasks = lua["tasks"] as LuaFunction };
            if (script == PhoneScript)
            {
                _home = lua["home"] as LuaFunction;
                _open = lua["open"] as LuaFunction;
                _noPhoneSaid = false;
            }
            _scheduler.ScriptChanged(script);
        }

        // The script of this name is gone.
        public void Drop(string script)
        {
            if (!_scripts.TryGetValue(script, out Loaded? loaded))
            {
                return;
            }
            Forget(loaded);
            _scripts.Remove(script);
            if (script == PhoneScript)
            {
                _home = null;
                _open = null;
            }
        }

        // task { name = ..., run = ..., at = ... }
        private void Issue(string script, LuaTable fields)
        {
            try
            {
                if (_collecting != script)
                {
                    throw new InvalidOperationException("task: a task is issued only inside tasks()");
                }
                string? name = null;
                LuaFunction? run = null;
                double? at = null;
                foreach (object key in fields.Keys)
                {
                    object value = fields[key];
                    switch (key as string)
                    {
                        case "name":
                            name = value as string;
                            break;
                        case "run":
                            run = value as LuaFunction;
                            break;
                        case "at":
                            at = value is long whole ? whole : value is double number ? number : double.NaN;
                            break;
                        default:
                            throw new InvalidOperationException($"task: unknown field '{key}' -- a task has name, run and at");
                    }
                }
                if (string.IsNullOrEmpty(name))
                {
                    throw new InvalidOperationException("task: name is missing -- the kind of work, as a string");
                }
                if (run == null)
                {
                    throw new InvalidOperationException($"task '{name}': run is missing -- the function that does the work");
                }
                if (at != null && !double.IsFinite(at.Value))
                {
                    throw new InvalidOperationException($"task '{name}': at must be a time, in seconds as os.time() gives it");
                }
                _scripts[script].Issued.Add(new ScriptTask(script, name, at, run));
            }
            finally
            {
                fields.Dispose();
            }
        }

        private static void Forget(Loaded loaded)
        {
            foreach (ScriptTask task in loaded.Issued)
            {
                ((LuaFunction)task.Run).Dispose();
            }
            loaded.Issued.Clear();
        }

        // Ask every script for its tasks. A tasks() that fails gives no list at
        // all for that script (half a list is not a list) and says why once.
        private List<ScriptTask> Collect()
        {
            var all = new List<ScriptTask>();
            foreach (KeyValuePair<string, Loaded> script in _scripts)
            {
                Loaded loaded = script.Value;
                Forget(loaded);
                if (loaded.Tasks == null)
                {
                    continue;
                }
                _collecting = script.Key;
                try
                {
                    loaded.Tasks.Call();
                    loaded.LastListProblem = null;
                }
                catch (Exception ex)
                {
                    Forget(loaded);
                    string reason = Reason(ex);
                    if (reason != loaded.LastListProblem)
                    {
                        loaded.LastListProblem = reason;
                        _say($"{script.Key}: tasks() failed, so nothing of it is scheduled: {reason}");
                    }
                }
                finally
                {
                    _collecting = null;
                }
                all.AddRange(loaded.Issued);
            }
            return all;
        }

        // One pass. `judge` says what an exception out of a script means: an
        // outcome, or null when the engine itself is stopping.
        public Pass Step(Func<Exception, TaskOutcome?> judge)
        {
            if (_home == null || _open == null)
            {
                if (!_noPhoneSaid)
                {
                    _noPhoneSaid = true;
                    _say($"no task can start: {PhoneScript}/{PhoneScript}.lua must define home() and open(name)");
                }
                return Pass.Idle;
            }
            if (_scheduler.Resting(PhoneScript, _clock()))
            {
                return Pass.Idle;
            }

            // the phone was in use, and the home screen has not been seen since:
            // that comes before anything else, whether or not a task is due
            if (_away)
            {
                return Home(judge) ?? Pass.Ran;
            }

            List<ScriptTask> tasks = Collect();
            double started = _clock();
            ScriptTask? task = _scheduler.Next(tasks, started);
            if (task == null)
            {
                return Pass.Idle;
            }

            // a person may have used the phone since: look again before handing it over
            Pass? notHome = Home(judge);
            if (notHome != null)
            {
                return notHome.Value;
            }

            _away = true;
            _scheduler.Started(task);
            TaskOutcome outcome;
            string? error;
            switch (Call(PhoneScript, _open, judge, out error, task.Script))
            {
                case Answer.Cancelled:
                    return Pass.Cancelled;
                case Answer.Stopped:
                    outcome = TaskOutcome.Stopped;
                    break;
                case Answer.No:
                    outcome = TaskOutcome.Failed;
                    error = $"{PhoneScript}'s open(\"{task.Script}\") did not open it" + (error == null ? "" : $" ({error})");
                    break;
                default:
                    _hold(task.Script);
                    try
                    {
                        object[]? result = ((LuaFunction)task.Run).Call();
                        bool saidFalse = result != null && result.Length > 0 && result[0] is bool ok && !ok;
                        outcome = saidFalse ? TaskOutcome.Failed : TaskOutcome.Ok;
                    }
                    catch (Exception ex)
                    {
                        TaskOutcome? judged = judge(ex);
                        if (judged == null)
                        {
                            return Pass.Cancelled;
                        }
                        outcome = judged.Value;
                        if (outcome == TaskOutcome.Error)
                        {
                            error = Reason(ex);
                        }
                    }
                    finally
                    {
                        _hold(null);
                    }
                    break;
            }

            // back to the home screen, however the task went. After `bot stop`
            // the phone words do not work: that waits until the bot runs again.
            Pass? afterwards = outcome == TaskOutcome.Stopped ? null : Home(judge);
            if (afterwards == Pass.Cancelled)
            {
                return Pass.Cancelled;
            }
            bool resting = _scheduler.Ended(task, started, _clock(), outcome, error);
            return resting || afterwards == Pass.RanAndResting ? Pass.RanAndResting : Pass.Ran;
        }

        // Have the phone script bring the home screen up. Null when it has been
        // seen; otherwise how the pass ends.
        private Pass? Home(Func<Exception, TaskOutcome?> judge)
        {
            switch (Call(PhoneScript, _home!, judge, out string? error))
            {
                case Answer.Yes:
                    _scheduler.Succeeded(PhoneScript);
                    _away = false;
                    return null;
                case Answer.Cancelled:
                    return Pass.Cancelled;
                case Answer.Stopped:
                    return Pass.Idle;
                default:
                    _away = true;
                    bool resting = _scheduler.Failed(PhoneScript, $"{PhoneScript}: home() did not reach the home screen", _clock(), error);
                    return resting ? Pass.RanAndResting : Pass.Ran;
            }
        }

        private enum Answer { Yes, No, Stopped, Cancelled }

        // Call one of the phone script's two functions. Yes only when it says
        // true: saying nothing is not having seen.
        private Answer Call(string script, LuaFunction function, Func<Exception, TaskOutcome?> judge, out string? error, params object[] arguments)
        {
            error = null;
            _hold(script);
            try
            {
                object[]? result = function.Call(arguments);
                return result != null && result.Length > 0 && result[0] is bool yes && yes ? Answer.Yes : Answer.No;
            }
            catch (Exception ex)
            {
                TaskOutcome? judged = judge(ex);
                if (judged == null)
                {
                    return Answer.Cancelled;
                }
                if (judged == TaskOutcome.Stopped)
                {
                    return Answer.Stopped;
                }
                error = Reason(ex);
                return Answer.No;
            }
            finally
            {
                _hold(null);
            }
        }

        // The lists as the scheduler sees them right now, for the console.
        public List<string> Describe()
        {
            double now = _clock();
            List<string> lines = _scheduler.Describe(Collect(), now);
            foreach (KeyValuePair<string, Loaded> script in _scripts)
            {
                if (script.Value.Tasks == null)
                {
                    lines.Add($"{script.Key}: defines no tasks()");
                }
            }
            if (_home == null || _open == null)
            {
                lines.Add($"no task can start: {PhoneScript}/{PhoneScript}.lua must define home() and open(name)");
            }
            else if (_away)
            {
                lines.Add("the home screen has not been seen since the phone was last in use");
            }
            return lines;
        }

        // An error raised by an engine word arrives wrapped; the words worth
        // reading are the innermost ones, with the script line when Lua knows it.
        public static string Reason(Exception ex)
        {
            if (ex is LuaScriptException script && script.IsNetException && script.InnerException != null)
            {
                Exception inner = script.InnerException;
                while (inner.InnerException != null)
                {
                    inner = inner.InnerException;
                }
                return (script.Source ?? "") + inner.Message;
            }
            return ex.Message;
        }
    }
}
