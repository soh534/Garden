using NLua;
using NLua.Exceptions;

namespace Garden.Bots
{
    // A script's side of the scheduler: the `task` word it issues tasks with,
    // and the pass that asks the script for its list, lets the scheduler pick,
    // and runs the pick to its end.
    //
    // The list is asked for again on every pass and never kept, so it cannot go
    // stale: it is whatever tasks() says from the clock and the script's saved
    // facts at that moment.
    public sealed class TaskLoop
    {
        public enum Pass { Idle, Ran, RanAndResting, Cancelled }

        private readonly Scheduler _scheduler;
        private readonly Func<double> _clock;
        private readonly Action<string> _say;
        private readonly List<ScriptTask> _issued = new();
        private LuaFunction? _tasks;        // the loaded script's tasks(); null if it defines none
        private bool _collecting;           // true only while tasks() runs
        private string? _lastListProblem;   // said once while tasks() keeps failing the same way

        public TaskLoop(Scheduler scheduler, Func<double> clock, Action<string> say)
        {
            _scheduler = scheduler;
            _clock = clock;
            _say = say;
        }

        // True while the script's tasks() is running. The engine's phone words
        // refuse to work then: the list depends on the clock and saved facts only.
        public bool Collecting => _collecting;

        public bool HasTasks => _tasks != null;

        // Give a Lua state the words a script issues tasks with.
        public void Bind(Lua lua)
        {
            lua["task"] = (Action<LuaTable>)Issue;
            lua["lastDone"] = (Func<string, double>)(name => _scheduler.LastDone(name));
        }

        // The script that has just loaded into this state is the one to run.
        public void Use(Lua lua)
        {
            Forget();
            _tasks = lua["tasks"] as LuaFunction;
            _lastListProblem = null;
            _scheduler.ScriptChanged();
        }

        // task { name = ..., run = ..., at = ... }
        private void Issue(LuaTable fields)
        {
            try
            {
                if (!_collecting)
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
                _issued.Add(new ScriptTask(name, at, run));
            }
            finally
            {
                fields.Dispose();
            }
        }

        private void Forget()
        {
            foreach (ScriptTask task in _issued)
            {
                ((LuaFunction)task.Run).Dispose();
            }
            _issued.Clear();
        }

        // Ask the script for its tasks. A tasks() that fails gives no list at all
        // (half a list is not a list) and says why once.
        private IReadOnlyList<ScriptTask> Collect()
        {
            Forget();
            if (_tasks == null)
            {
                return _issued;
            }
            _collecting = true;
            try
            {
                _tasks.Call();
                _lastListProblem = null;
            }
            catch (Exception ex)
            {
                Forget();
                string reason = Reason(ex);
                if (reason != _lastListProblem)
                {
                    _lastListProblem = reason;
                    _say($"tasks() failed, so nothing is scheduled: {reason}");
                }
            }
            finally
            {
                _collecting = false;
            }
            return _issued;
        }

        // One pass. `judge` says what an exception out of a task's run means:
        // an outcome, or null when the engine itself is stopping.
        public Pass Step(Func<Exception, TaskOutcome?> judge)
        {
            if (_tasks == null)
            {
                return Pass.Idle;
            }
            IReadOnlyList<ScriptTask> tasks = Collect();
            double started = _clock();
            ScriptTask? task = _scheduler.Next(tasks, started);
            if (task == null)
            {
                return Pass.Idle;
            }

            TaskOutcome outcome;
            string? error = null;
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
            bool resting = _scheduler.Ended(task, started, _clock(), outcome, error);
            return resting ? Pass.RanAndResting : Pass.Ran;
        }

        // The list as the scheduler sees it right now, for the console.
        public List<string> Describe()
        {
            if (_tasks == null)
            {
                return new List<string> { "the script has no tasks()" };
            }
            return _scheduler.Describe(Collect(), _clock());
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
