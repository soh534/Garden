using System.Globalization;
using System.Text.Json;

namespace Garden.Bots
{
    // One piece of phone work a script has issued: the kind of work, when it
    // should start (null: it has no time of its own and takes the phone when
    // there is room), and what the engine calls to do it.
    public sealed class ScriptTask
    {
        public ScriptTask(string name, double? at, object run)
        {
            Name = name;
            At = at;
            Run = run;
        }

        public string Name { get; }
        public double? At { get; }
        public object Run { get; }
    }

    // How a task's run ended. Stopped is the person's `bot stop`: it says
    // nothing about the task, so it is neither counted nor measured.
    public enum TaskOutcome { Ok, Failed, Error, Stopped }

    // Decides which task gets the phone. It knows time and what has run; it
    // knows nothing about screens or scripts. A task that has started always
    // runs to its own end -- nothing here ends one. Times are seconds since the
    // epoch, as a script's os.time() gives them.
    public sealed class Scheduler
    {
        public const int Attempts = 3;                // a failing task is started this many times in a row...
        public const double RestSeconds = 16 * 60;    // ...then nothing starts for this long
        public const int Remembered = 10;             // runs kept per task name; the longest is its expected length

        private sealed class Record
        {
            public List<double> Lengths { get; set; } = new();
            public double LastDone { get; set; }      // end of its last run that succeeded (0: never)
            public double LastEnded { get; set; }     // end of its last run, however it went (0: never)
        }

        private readonly string _recordsPath;
        private readonly Action<string> _say;
        private readonly Dictionary<string, Record> _records;
        private int _failures;          // failed runs in a row
        private double _restUntil;      // nothing starts before this
        private string? _lastPlan;      // the idle line last said, so it is said once

        public Scheduler(string recordsPath, Action<string> say)
        {
            _recordsPath = recordsPath;
            _say = say;
            _records = LoadRecords();
        }

        // The task to start now, or null when the phone should stay idle.
        //   - a task whose time has come goes first, the earliest time first;
        //   - else a task with no time of its own, if its expected length ends
        //     before the next timed start (one that has never run has no
        //     expected length yet: its first run is the measurement). Of several,
        //     the one that ran longest ago.
        public ScriptTask? Next(IReadOnlyList<ScriptTask> tasks, double now)
        {
            if (now < _restUntil)
            {
                return null;    // said once, when the rest began
            }

            ScriptTask? due = null;
            ScriptTask? upcoming = null;
            foreach (ScriptTask task in tasks)
            {
                if (task.At == null)
                {
                    continue;
                }
                if (task.At <= now)
                {
                    if (due == null || task.At < due.At)
                    {
                        due = task;
                    }
                }
                else if (upcoming == null || task.At < upcoming.At)
                {
                    upcoming = task;
                }
            }
            if (due != null)
            {
                return Start(due);
            }

            double room = upcoming == null ? double.PositiveInfinity : upcoming.At!.Value - now;
            ScriptTask? spare = null;
            foreach (ScriptTask task in tasks)
            {
                if (task.At != null)
                {
                    continue;
                }
                double? expected = Expected(task.Name);
                if (expected != null && expected > room)
                {
                    continue;
                }
                if (spare == null || LastEnded(task.Name) < LastEnded(spare.Name))
                {
                    spare = task;
                }
            }
            if (spare != null)
            {
                return Start(spare);
            }

            string plan = upcoming == null
                ? "nothing to do: the script issued no tasks"
                : $"idle until {Clock(upcoming.At!.Value)}: {upcoming.Name}";
            if (plan != _lastPlan)
            {
                _lastPlan = plan;
                _say(plan);
            }
            return null;
        }

        private ScriptTask Start(ScriptTask task)
        {
            _lastPlan = null;
            _say($"task started: {task.Name}");
            return task;
        }

        // A started task has ended. Returns true when this was the last failure
        // in a row the engine accepts: nothing starts for RestSeconds.
        public bool Ended(ScriptTask task, double started, double ended, TaskOutcome outcome, string? error)
        {
            string length = Span(ended - started);
            if (outcome == TaskOutcome.Stopped)
            {
                _say($"task ended: {task.Name} -- stopped, {length}");
                return false;
            }

            if (!_records.TryGetValue(task.Name, out Record? record))
            {
                record = new Record();
                _records[task.Name] = record;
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
                _failures = 0;
                SaveRecords();
                _say($"task ended: {task.Name} -- ok, {length}");
                return false;
            }

            SaveRecords();
            _failures++;
            string what = outcome == TaskOutcome.Error ? "error" : "failed";
            string detail = error == null ? "" : $": {error}";
            _say($"task ended: {task.Name} -- {what}, {length} (failure {_failures} of {Attempts}){detail}");
            if (_failures < Attempts)
            {
                return false;
            }
            _failures = 0;
            _restUntil = ended + RestSeconds;
            _say($"{Attempts} failures in a row: nothing starts until {Clock(_restUntil)}");
            return true;
        }

        // The expected length of a task: the longest of its remembered runs
        // (the cautious figure -- its use is to keep timed tasks from starting
        // late). Null if it has never run.
        public double? Expected(string name)
        {
            if (_records.TryGetValue(name, out Record? record) && record.Lengths.Count > 0)
            {
                return record.Lengths.Max();
            }
            return null;
        }

        // When the task of this name last ended successfully; 0 if it never has.
        public double LastDone(string name)
        {
            return _records.TryGetValue(name, out Record? record) ? record.LastDone : 0;
        }

        private double LastEnded(string name)
        {
            return _records.TryGetValue(name, out Record? record) ? record.LastEnded : 0;
        }

        // A newly loaded script is new code: failures counted against the code
        // before it, and the rest they led to, do not carry over.
        public void ScriptChanged()
        {
            _failures = 0;
            _restUntil = 0;
            _lastPlan = null;
        }

        // The list as the scheduler sees it, for the console.
        public List<string> Describe(IReadOnlyList<ScriptTask> tasks, double now)
        {
            var lines = new List<string> { $"now {Clock(now)}" };
            if (now < _restUntil)
            {
                lines.Add($"resting until {Clock(_restUntil)} ({Attempts} failures in a row)");
            }
            else if (_failures > 0)
            {
                lines.Add($"{_failures} of {Attempts} failures in a row so far");
            }
            if (tasks.Count == 0)
            {
                lines.Add("the script issued no tasks");
            }
            foreach (ScriptTask task in tasks)
            {
                string when = task.At == null ? "when there is room" : $"at {Clock(task.At.Value)}";
                double? expected = Expected(task.Name);
                string length = expected == null
                    ? "not measured yet"
                    : $"expected {Span(expected.Value)} (longest of its last {_records[task.Name].Lengths.Count} runs)";
                lines.Add($"{task.Name}: {when}, {length}");
            }
            return lines;
        }

        private Dictionary<string, Record> LoadRecords()
        {
            if (!File.Exists(_recordsPath))
            {
                return new Dictionary<string, Record>();
            }
            try
            {
                return JsonSerializer.Deserialize<Dictionary<string, Record>>(File.ReadAllText(_recordsPath))
                    ?? new Dictionary<string, Record>();
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException)
            {
                // run lengths are measurements: an unreadable file is measured again
                _say($"task records not readable ({ex.Message}) -- starting them again");
                return new Dictionary<string, Record>();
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
