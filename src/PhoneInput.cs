namespace Garden
{
    // One input sent to the phone: who sent it, what it was and, where it has
    // a place, where on the phone's screen (phone pixels).
    //   Who   "bot"    the engine, over its own session with the phone
    //         "mirror" a person, on the mirror window
    //   What  "down" "move" "up"    a touch
    //         "scroll"              with H and V, the amounts
    //         "key down" "key up"   a key that is not a character, with its Name
    //         "typed"               a character was typed: which one is never kept
    //         "other"               anything else, with the sender's word for it as Name
    internal record PhoneInput(string Who, string What, int? X = null, int? Y = null,
                               string? Name = null, double? H = null, double? V = null)
    {
        public const string Bot = "bot";
        public const string Mirror = "mirror";

        public const string Down = "down";
        public const string Move = "move";
        public const string Up = "up";
        public const string Scroll = "scroll";
        public const string KeyDown = "key down";
        public const string KeyUp = "key up";
        public const string Typed = "typed";
        public const string Other = "other";

        // When it was sent, as known where the input is first seen: by the
        // engine as it sends its own, by the reader of the mirror's report.
        // Everything that keeps the input keeps this time. It is whole
        // milliseconds, which is what the input log writes, so an input read
        // back from the log is the input that was written.
        public DateTime At { get; init; } = WholeMilliseconds(DateTime.Now);

        private static DateTime WholeMilliseconds(DateTime time)
        {
            return new DateTime(time.Ticks - time.Ticks % TimeSpan.TicksPerMillisecond, time.Kind);
        }

        // The keys that have a name here are the ones that are not characters.
        // Any other key is text someone typed -- a password, perhaps -- and is
        // kept only as "typed".
        private static readonly Dictionary<int, string> KeyNames = new()
        {
            [3] = "home", [4] = "back", [24] = "volume up", [25] = "volume down",
            [26] = "power", [66] = "enter", [82] = "menu", [187] = "app switch",
        };

        // a key going down or up, as the input to keep for it; nothing for the
        // release of a character, whose press already said "typed"
        public static PhoneInput? Key(string who, int code, bool down)
        {
            if (KeyNames.TryGetValue(code, out string? name))
            {
                return new PhoneInput(who, down ? KeyDown : KeyUp, Name: name);
            }
            if (!down)
            {
                return null;
            }
            return new PhoneInput(who, Typed);
        }

        // is this the press or the release of that key
        public bool IsKey(int code)
        {
            return (What == KeyDown || What == KeyUp) && KeyNames.TryGetValue(code, out string? name) && name == Name;
        }
    }
}
