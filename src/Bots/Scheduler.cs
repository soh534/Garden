using System.Globalization;
using System.Text.Json;

namespace Garden.Bots
{
    // One piece of phone work a script has issued: whose it is, the kind of
    // work, when it should start (null: it has no time of its own and takes the
    // phone when there is room), and what the engine calls to do it.
    public sealed class ScriptTask
    {
        public ScriptTask(string script, string name, double? at, object run)
        {
            Script = script;
            Name = name;
            At = at;
            Run = run;
        }

        public string Script { get; }
        public string Name { get; }
        public string Label => $"{Script}: {Name}";
        public double? At { get; }
        public object Run { get; }
    }

    // How a task's run ended. Stopped is the person's `bot stop`: it says
    // nothing about the task, so it is neither counted nor measured.
    public enum TaskOutcome { Ok, Failed, Error, Stopped }

    // Decides which task gets the phone. It knows time, what has run and which
    // script each task belongs to; it knows nothing about screens. A task that
    // has started always runs to its own end -- nothing here ends one. Times are
    // seconds since the epoch, as a script's os.time() gives them.
    public sealed class Scheduler
    {
        public const int Attempts = 3;                // a script may fail this many times in a row...
        public const double RestSeconds = 16 * 60;    // ...then nothing of it starts for this long
        public const int Remembered = 10;             // runs kept per task name; the longest is its expected length

        private sealed class Record
        {
            public List<double> Lengths { get; set; } = new();
            public double LastDone { get; set; }      // end of its last run that succeeded (0: never)
            public double LastEnded { get; set; }     // end of its last run, however it went (0: never)
        }

        private readonly string _recordsPath;
        private readonly Action<string> _say;
        private readonly Dictionary<string, Dictionary<string, Record>> _records;   // script -> task name -> its runs
        private readonly Dictionary<string, int> _failures = new();        // script -> failures in a row
        private readonly Dictionary<string, double> _restUntil = new();    // script -> nothing of it starts before this
        private string? _lastPlan;      // the idle line last said, so it is said once

        public Scheduler(string recordsPath, Action<string> say)
        {
            _recordsPath = recordsPath;
            _say = say;
            _records = LoadRecords();
        }

        // Is this script resting after its failures?
        public bool Resting(string script, double now)
        {
            return now < RestUntil(script);
        }

        private double RestUntil(string script)
        {
            return _restUntil.TryGetValue(script, out double until) ? until : 0;
        }

        // When a timed task can start: its own time, or the end of its script's
        // rest if that is later.
        private double StartOf(ScriptTask task)
        {
            return Math.Max(task.At!.Value, RestUntil(task.Script));
        }

        // The task to start now, or null when the phone should stay idle.
        //   - a task whose time has come goes first, the earliest time first;
        //   - else a task with no time of its own, if its expected length ends
        //     before the next timed start (one that has never run has no
        //     expected length yet: its first run is the measurement). Of several,
        //     the one that ran longest ago.
        // Nothing of a resting script starts.
        public ScriptTask? Next(IReadOnlyList<ScriptTask> tasks, double now)
        {
            ScriptTask? due = null;
            ScriptTask? upcoming = null;
            foreach (ScriptTask task in tasks)
            {
                if (task.At == null)
                {
                    continue;
                }
                if (StartOf(task) <= now)
                {
                    if (due == null || task.At < due.At)
                    {
                        due = task;
                    }
                }
                else if (upcoming == null || StartOf(task) < StartOf(upcoming))
                {
                    upcoming = task;
                }
            }
            if (due != null)
            {
                return due;
            }

            double room = upcoming == null ? double.PositiveInfinity : StartOf(upcoming) - now;
            ScriptTask? spare = null;
            foreach (ScriptTask task in tasks)
            {
                if (task.At != null || Resting(task.Script, now))
                {
                    continue;
                }
                double? expected = Expected(task.Script, task.Name);
                if (expected != null && expected > room)
                {
                    continue;
                }
                if (spare == null || LastEnded(task.Script, task.Name) < LastEnded(spare.Script, spare.Name))
                {
                    spare = task;
                }
            }
            if (spare != null)
            {
                return spare;
            }

            string plan = upcoming == null
                ? "nothing to do: no script has a task that can start"
                : $"idle until {Clock(StartOf(upcoming))}: {upcoming.Label}";
            if (plan != _lastPlan)
            {
                _lastPlan = plan;
                _say(plan);
            }
            return null;
        }

        // The task Next gave has the phone from here on.
        public void Started(ScriptTask task)
        {
            _lastPlan = null;
            _say($"task started: {task.Label}");
        }

        // The script did what was asked of it: its failures in a row end here.
        public void Succeeded(string script)
        {
            _failures.Remove(script);
        }

        // One more failure in a row for this script; `what` is the line that says
        // so. Returns true when it was the last one the engine accepts: nothing
        // of that script starts for RestSeconds.
        public bool Failed(string script, string what, double now, string? detail)
        {
            int count = (_failures.TryGetValue(script, out int before) ? before : 0) + 1;
            _failures[script] = count;
            _say($"{what} (failure {count} of {Attempts}){(detail == null ? "" : $": {detail}")}");
            if (count < Attempts)
            {
                return false;
            }
            _failures.Remove(script);
            _restUntil[script] = now + RestSeconds;
            _lastPlan = null;
            _say($"{Attempts} failures in a row: nothing of {script} starts until {Clock(now + RestSeconds)}");
            return true;
        }

        // A started task has ended. Returns true when this was the last failure
        // in a row the engine accepts of its script.
        public bool Ended(ScriptTask task, double started, double ended, TaskOutcome outcome, string? error)
        {
            string length = Span(ended - started);
            if (outcome == TaskOutcome.Stopped)
            {
                _say($"task ended: {task.Label} -- stopped, {length}");
                return false;
            }

            if (!_records.TryGetValue(task.Script, out Dictionary<string, Record>? ofScript))
            {
                ofScript = new Dictionary<string, Record>();
                _records[task.Script] = ofScript;
            }
            if (!ofScript.TryGetValue(task.Name, out Record? record))
            {
                record = new Record();
                ofScript[task.Name] = record;
            }
            record.Lengths.Add(ended - started);
            if (record.Lengths.Count > Remembered)
            {
                record.Lengths.RemoveAt(0);
            }
            record.LastEnded = ended;

            if (outcome == TaskOutcome.Ok)
            {
                record.LastDone = ended;
                SaveRecords();
                Succeeded(task.Script);
                _say($"task ended: {task.Label} -- ok, {length}");
                return false;
            }

            SaveRecords();
            string what = outcome == TaskOutcome.Error ? "error" : "failed";
            return Failed(task.Script, $"task ended: {task.Label} -- {what}, {length}", ended, error);
        }

        // The expected length of a task: the longest of its remembered runs
        // (the cautious figure -- its use is to keep timed tasks from starting
        // late). Null if it has never run.
        public double? Expected(string script, string name)
        {
            Record? record = Find(script, name);
            if (record != null && record.Lengths.Count > 0)
            {
                return record.Lengths.Max();
            }
            return null;
        }

        // When that script's task of this name last ended successfully; 0 if it never has.
        public double LastDone(string script, string name)
        {
            return Find(script, name)?.LastDone ?? 0;
        }

        private double LastEnded(string script, string name)
        {
            return Find(script, name)?.LastEnded ?? 0;
        }

        private Record? Find(string script, string name)
        {
            if (_records.TryGetValue(script, out Dictionary<string, Record>? ofScript)
                && ofScript.TryGetValue(name, out Record? record))
            {
                return record;
            }
            return null;
        }

        // A newly loaded script is new code: failures counted against the code
        // before it, and the rest they led to, do not carry over.
        public void ScriptChanged(string script)
        {
            _failures.Remove(script);
            _restUntil.Remove(script);
            _lastPlan = null;
        }

        // The list as the scheduler sees it, for the console.
        public List<string> Describe(IReadOnlyList<ScriptTask> tasks, double now)
        {
            var lines = new List<string> { $"now {Clock(now)}" };
            foreach (KeyValuePair<string, double> rest in _restUntil.OrderBy(r => r.Key, StringComparer.Ordinal))
            {
                if (now < rest.Value)
                {
                    lines.Add($"{rest.Key}: resting until {Clock(rest.Value)} ({Attempts} failures in a row)");
                }
            }
            foreach (KeyValuePair<string, int> failed in _failures.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                lines.Add($"{failed.Key}: {failed.Value} of {Attempts} failures in a row so far");
            }
            if (tasks.Count == 0)
            {
                lines.Add("no script has issued a task");
            }
            foreach (ScriptTask task in tasks)
            {
                string when = task.At == null ? "when there is room" : $"at {Clock(task.At.Value)}";
                double? expected = Expected(task.Script, task.Name);
                string length = expected == null
                    ? "not measured yet"
                    : $"expected {Span(expected.Value)} (longest of its last {Find(task.Script, task.Name)!.Lengths.Count} runs)";
                lines.Add($"{task.Label}: {when}, {length}");
            }
            return lines;
        }

        private Dictionary<string, Dictionary<string, Record>> LoadRecords()
        {
            if (!File.Exists(_recordsPath))
            {
                return new Dictionary<string, Dictionary<string, Record>>();
            }
            try
            {
                return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, Record>>>(File.ReadAllText(_recordsPath))
                    ?? new Dictionary<string, Dictionary<string, Record>>();
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException)
            {
                // run lengths are measurements: an unreadable file is measured again
                _say($"task records not readable ({ex.Message}) -- starting them again");
                return new Dictionary<string, Dictionary<string, Record>>();
            }
        }

        // atomically (temp file + rename), so a kill mid-write cannot corrupt it
        private void SaveRecords()
        {
            try
            {
                string json = JsonSerializer.Serialize(_records, new JsonSerializerOptions { WriteIndented = true });
                string tmp = _recordsPath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, _recordsPath, true);
            }
            catch (IOException ex)
            {
                _say($"task records not saved: {ex.Message}");
            }
        }

        private static string Clock(double t)
        {
            if (double.IsNaN(t) || t < 0 || t > 253402300799)   // outside what a date can hold
            {
                return t.ToString(CultureInfo.InvariantCulture);
            }
            return DateTimeOffset.FromUnixTimeMilliseconds((long)(t * 1000)).LocalDateTime
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }

        private static string Span(double seconds)
        {
            long s = (long)Math.Round(Math.Max(0, seconds));
            if (s < 60)
            {
                return $"{s}s";
            }
            if (s < 3600)
            {
                return $"{s / 60}m{s % 60:00}s";
            }
            return $"{s / 3600}h{s % 3600 / 60:00}m";
        }
    }
}
