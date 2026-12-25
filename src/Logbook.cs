using NLog;

namespace Garden
{
    // The logs: one per script, and the engine's own.
    //
    //   <state folder>/log.txt            the engine: what it picked, what comes
    //                                     next, each task's start, end and result
    //   <state folder>/<script>/log.txt   a script: what it said and what it saw
    //
    // Every line is written once. A script's messages and image checks go to
    // its own log. What the engine itself decides goes to the engine's log.
    // What the engine merely notices (a stalled video, a reload, a pause) goes
    // to the log of whoever has the phone at that moment, because that is whose
    // work it explains -- the engine's own while nobody has.
    //
    // Consecutive repeats of the same check collapse into a "repeated xN" line
    // so a polling loop cannot flush real history. Each log rotates by its own
    // size into log.old.txt, so a busy script cannot push another's history
    // out; total disk is bounded and logging never stops.
    //
    // Sized for weeks, not hours: a cap that holds only a few hours rotates
    // away the ONSET of a failure before anyone reads it. The text log IS the
    // decision trail.
    public sealed class Logbook
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
        private const long MaxBytes = 8 * 1024 * 1024;
        public const string FileName = "log.txt";
        public const string OldFileName = "log.old.txt";

        private sealed class Book
        {
            public string? LastKey;
            public int Repeat;
            public bool RotateFailed;      // warn once per failure streak
        }

        private readonly Func<string?, string> _dirOf;     // a script, or null for the engine -> its folder
        private readonly object _lock = new();
        private readonly Dictionary<string, Book> _books = new(StringComparer.Ordinal);
        private volatile string? _holder;                  // the script whose code has the phone; null when none

        public Logbook(Func<string?, string> dirOf)
        {
            _dirOf = dirOf;
        }

        // The task loop says whose code is running: from here until Hold(null),
        // what the engine notices belongs to that script's log.
        public void Hold(string? script)
        {
            _holder = script;
        }

        // A script's own line: a message it logged.
        public void Said(string script, string message)
        {
            Write(script, $"[bot] {message}", null);
        }

        // A script's own line: something it looked for. `key` names the check
        // and its outcome; the same key again collapses into a repeat count.
        public void Saw(string script, string line, string key)
        {
            Write(script, line, key);
        }

        // What the engine decided: always the engine's own log.
        public void Engine(string message)
        {
            Write(null, $"[bot] (engine) {message}", null);
        }

        // What the engine noticed: the log of whoever has the phone.
        public void Noticed(string message)
        {
            Write(_holder, $"[bot] (engine) {message}", null);
        }

        private void Write(string? owner, string text, string? key)
        {
            lock (_lock)
            {
                string id = owner ?? "";
                if (!_books.TryGetValue(id, out Book? book))
                {
                    book = new Book();
                    _books[id] = book;
                }
                if (key != null && key == book.LastKey)
                {
                    book.Repeat++;
                    return;
                }
                if (book.Repeat > 1)
                {
                    Append(owner, book, $"                     ... repeated x{book.Repeat}");
                }
                book.LastKey = key;
                book.Repeat = key == null ? 0 : 1;
                Append(owner, book, $"{DateTime.Now:MM-dd HH:mm:ss}  {text}");
            }
        }

        private void Append(string? owner, Book book, string line)
        {
            try
            {
                string dir = _dirOf(owner);
                string path = Path.Combine(dir, FileName);
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > MaxBytes)
                {
                    // Rotation gets its OWN try: a failed move must never stop the
                    // append. Sharing one try turns a TRANSIENT lock into PERMANENT
                    // silent death -- the file stays over the cap, so every later
                    // append retries the same doomed move and never recovers.
                    // Plenty of things hold these files briefly -- a sync client,
                    // antivirus, an editor, a person tailing the log -- so this path
                    // must degrade to "the log grows past its cap", never to
                    // "logging stops".
                    try
                    {
                        File.Move(path, Path.Combine(dir, OldFileName), true);
                        book.RotateFailed = false;
                    }
                    catch (Exception ex)
                    {
                        if (!book.RotateFailed)
                        {
                            book.RotateFailed = true;
                            Logger.Warn($"log rotation blocked for {path} ({ex.Message}) -- still appending; the log will exceed its {MaxBytes / (1024 * 1024)}MB cap until the lock clears");
                        }
                    }
                }
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch
            {
                // a log must never break what it records
            }
        }
    }
}
