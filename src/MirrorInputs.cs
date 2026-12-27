using System.Globalization;
using System.Text.RegularExpressions;
using NLog;

namespace Garden
{
    // What a person does on the mirror window goes from the mirror straight to
    // the phone, past the engine. The mirror says each input it sends on a line
    // of its own (it is started with --verbosity=verbose for that), and this
    // reads those lines: the mirror is the one that knows what it sent.
    // That level is asked for only for the inputs. Of the rest, what the mirror
    // would have printed anyway goes to the log; its running commentary (a line
    // a second about its sound, for one) is dropped.
    internal class MirrorInputs
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
        private const string Mark = "input: ";

        private static readonly Regex Commentary = new(@"^(\[server\] )?(VERBOSE|DEBUG): ", RegexOptions.Compiled);
        private static readonly Regex Texture = new(@"Texture: (\d+)x(\d+)", RegexOptions.Compiled);
        private static readonly Regex Touch = new(@"^touch \[id=[^\]]+\] (down|up|move)\s+position=(-?\d+),(-?\d+) ", RegexOptions.Compiled);
        private static readonly Regex Scroll = new(@"^scroll position=(-?\d+),(-?\d+) hscroll=(-?[\d.]+) vscroll=(-?[\d.]+)", RegexOptions.Compiled);
        private static readonly Regex Key = new(@"^key (down|up)\s+code=(\d+) ", RegexOptions.Compiled);
        private static readonly Regex Back = new(@"^back-or-screen-on (down|up)", RegexOptions.Compiled);

        private readonly object _lock = new();
        private readonly HashSet<string> _unread = new();
        private (int W, int H)? _picture;      // the size of the mirror's own picture: its positions are points in it

        public event Action<PhoneInput>? Input;

        // One line the mirror printed. Called on the threads that read the
        // mirror's output, where an exception would end the engine: must never throw.
        public void Line(string? line)
        {
            if (string.IsNullOrEmpty(line))
            {
                return;
            }
            int at = line.IndexOf(Mark, StringComparison.Ordinal);
            if (at < 0)
            {
                Other(line);
                return;
            }
            // from here on the line is never written anywhere: it can hold what was typed
            string said = line[(at + Mark.Length)..];
            PhoneInput? input;
            lock (_lock)
            {
                try
                {
                    input = Read(said);
                }
                catch (Exception e) when (e is FormatException || e is OverflowException)
                {
                    Unread(said.Split(' ', 2)[0]);
                    return;
                }
            }
            if (input != null)
            {
                Input?.Invoke(input);
            }
        }

        private void Other(string line)
        {
            Match m = Texture.Match(line);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int w) && int.TryParse(m.Groups[2].Value, out int h) && w > 0 && h > 0)
            {
                lock (_lock)
                {
                    _picture = (w, h);
                }
            }
            if (Commentary.IsMatch(line))
            {
                return;
            }
            if (line.Contains("ERROR") || line.Contains("WARN"))
            {
                Logger.Warn($"mirror: {line}");
            }
            else
            {
                Logger.Info($"mirror: {line}");
            }
        }

        private PhoneInput? Read(string said)
        {
            string word = said.Split(' ', 2)[0];
            Match m;
            switch (word)
            {
                case "touch":
                    m = Touch.Match(said);
                    if (m.Success && Place(m.Groups[2].Value, m.Groups[3].Value) is (int x, int y))
                    {
                        return new PhoneInput(PhoneInput.Mirror, m.Groups[1].Value, x, y);
                    }
                    break;
                case "scroll":
                    m = Scroll.Match(said);
                    if (m.Success && Place(m.Groups[1].Value, m.Groups[2].Value) is (int sx, int sy))
                    {
                        return new PhoneInput(PhoneInput.Mirror, PhoneInput.Scroll, sx, sy,
                            H: double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                            V: double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture));
                    }
                    break;
                case "key":
                    m = Key.Match(said);
                    if (m.Success)
                    {
                        return PhoneInput.Key(PhoneInput.Mirror, int.Parse(m.Groups[2].Value), m.Groups[1].Value == "down");
                    }
                    break;
                case "back-or-screen-on":
                    m = Back.Match(said);
                    if (m.Success)
                    {
                        return PhoneInput.Key(PhoneInput.Mirror, InputManager.AKEYCODE_BACK, m.Groups[1].Value == "down");
                    }
                    break;
                case "text":
                    return new PhoneInput(PhoneInput.Mirror, PhoneInput.Typed);
                default:
                    // the mirror's own word for it, and no more of the line
                    return new PhoneInput(PhoneInput.Mirror, PhoneInput.Other, Name: word);
            }
            Unread(word);
            return null;
        }

        // a position the mirror printed, as a point on the phone
        private (int X, int Y)? Place(string x, string y)
        {
            if (_picture is not (int w, int h) || InputManager.PhoneWidth <= 0)
            {
                return null;
            }
            return InputManager.DisplayToPhone(int.Parse(x), int.Parse(y), w, h);
        }

        // said once for each kind: a line of it could not be read, so inputs of
        // that kind are missing from the record until this is put right
        private void Unread(string word)
        {
            if (!_unread.Add(word))
            {
                return;
            }
            string why = _picture == null ? "the mirror has not said the size of its picture" : "its wording is not the one known here";
            string message = $"[mirror] cannot read the mirror's '{word}' input lines ({why}); inputs of that kind on the mirror are not being recorded";
            Logger.Warn(message);
            Console.WriteLine(message);
        }
    }
}
