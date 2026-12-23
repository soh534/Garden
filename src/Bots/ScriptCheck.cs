using System.Text;
using System.Text.RegularExpressions;

namespace Garden.Bots
{
    // Refuses a script that could run forever by accident. What is left can only
    // run as long as it says: every loop has a count fixed when it starts, and
    // every wait already has a maximum.
    //   - while / repeat / goto                    no built-in end
    //   - for ... in <not pairs() or ipairs()>     a home-made iterator may never finish
    //   - functions that call each other in a circle, by name
    // Not caught: a count that is huge on purpose, and a circle that goes through a
    // table of functions. Comments and quoted text are ignored.
    internal static class ScriptCheck
    {
        private readonly record struct Token(string Text, int Line);

        private static readonly Regex TokenPattern =
            new(@"[0-9][A-Za-z0-9_.]*|[A-Za-z_][A-Za-z0-9_]*|[^\sA-Za-z0-9_]", RegexOptions.Compiled);

        // One line per problem, "line N: what and what to write instead". Empty = accepted.
        public static List<string> Problems(string source)
        {
            List<Token> tokens = Tokens(source);
            var found = new List<(int Line, string Text)>();
            FindLoops(tokens, found);
            FindCallCircles(tokens, found);
            return found.Distinct().OrderBy(p => p.Line).Select(p => $"line {p.Line}: {p.Text}").ToList();
        }

        private static List<Token> Tokens(string source)
        {
            string code = BlankCommentsAndStrings(source);
            var tokens = new List<Token>();
            int line = 1;
            int at = 0;
            foreach (Match m in TokenPattern.Matches(code))
            {
                for (; at < m.Index; at++)
                {
                    if (code[at] == '\n') { line++; }
                }
                tokens.Add(new Token(m.Value, line));
            }
            return tokens;
        }

        // Same text with every comment and string turned into spaces. Line breaks
        // stay, so a line number here is the line number in the file.
        private static string BlankCommentsAndStrings(string source)
        {
            var code = new StringBuilder(source);
            int i = 0;
            while (i < source.Length)
            {
                int end;
                if (source[i] == '-' && i + 1 < source.Length && source[i + 1] == '-')
                {
                    end = LongBracketEnd(source, i + 2);
                    if (end < 0)
                    {
                        end = source.IndexOf('\n', i);
                        if (end < 0) { end = source.Length; }
                    }
                }
                else if (source[i] == '"' || source[i] == '\'')
                {
                    end = QuotedEnd(source, i);
                }
                else if (source[i] == '[')
                {
                    end = LongBracketEnd(source, i);
                }
                else
                {
                    end = -1;
                }

                if (end < 0)
                {
                    i++;
                    continue;
                }
                for (int k = i; k < end; k++)
                {
                    if (source[k] != '\n') { code[k] = ' '; }
                }
                i = end;
            }
            return code.ToString();
        }

        // If a long bracket ("[[", "[=[", ...) opens at `at`: the index just past its
        // close (the end of the text if it never closes). Otherwise -1.
        private static int LongBracketEnd(string source, int at)
        {
            if (at >= source.Length || source[at] != '[') { return -1; }
            int level = at + 1;
            while (level < source.Length && source[level] == '=') { level++; }
            if (level >= source.Length || source[level] != '[') { return -1; }
            string close = "]" + new string('=', level - at - 1) + "]";
            int closeAt = source.IndexOf(close, level + 1, StringComparison.Ordinal);
            return closeAt < 0 ? source.Length : closeAt + close.Length;
        }

        // The index just past the quote that closes the string opening at `at`.
        private static int QuotedEnd(string source, int at)
        {
            char quote = source[at];
            int i = at + 1;
            while (i < source.Length && source[i] != quote && source[i] != '\n')
            {
                if (source[i] != '\\')
                {
                    i++;
                    continue;
                }
                bool skipsWhitespace = i + 1 < source.Length && source[i + 1] == 'z';
                i += 2;   // the backslash and the character it escapes (a line break included)
                while (skipsWhitespace && i < source.Length && char.IsWhiteSpace(source[i])) { i++; }
            }
            return Math.Min(source.Length, i + 1);
        }

        private static void FindLoops(List<Token> tokens, List<(int, string)> found)
        {
            for (int k = 0; k < tokens.Count; k++)
            {
                string word = tokens[k].Text;
                if (word == "while" || word == "repeat" || word == "goto")
                {
                    found.Add((tokens[k].Line, $"'{word}' has no built-in end -- write the loop with a count:  for round = 1, N do ... end"));
                    continue;
                }
                if (word != "for") { continue; }

                int j = k + 1;
                while (j < tokens.Count && tokens[j].Text != "in" && tokens[j].Text != "=" && tokens[j].Text != "do") { j++; }
                if (j >= tokens.Count || tokens[j].Text != "in") { continue; }
                string iterator = j + 1 < tokens.Count ? tokens[j + 1].Text : "";
                bool called = j + 2 < tokens.Count && tokens[j + 2].Text == "(";
                if (!called || (iterator != "pairs" && iterator != "ipairs"))
                {
                    found.Add((tokens[k].Line, $"'for ... in {iterator}' may never finish -- only pairs() and ipairs() are known to end"));
                }
            }
        }

        private static bool IsName(string text) => char.IsAsciiLetter(text[0]) || text[0] == '_';

        // `function name(` (local or not), and `name = function(` outside a table.
        private static string? DefinedName(List<Token> tokens, int functionAt)
        {
            if (functionAt + 2 < tokens.Count && IsName(tokens[functionAt + 1].Text) && tokens[functionAt + 2].Text == "(")
            {
                return tokens[functionAt + 1].Text;
            }
            if (functionAt >= 2 && tokens[functionAt - 1].Text == "=" && IsName(tokens[functionAt - 2].Text))
            {
                string before = functionAt >= 3 ? tokens[functionAt - 3].Text : "";
                if (before != "." && before != ":" && before != "," && before != "{") { return tokens[functionAt - 2].Text; }
            }
            return null;
        }

        private static void FindCallCircles(List<Token> tokens, List<(int, string)> found)
        {
            var names = new HashSet<string>();
            for (int k = 0; k < tokens.Count; k++)
            {
                if (tokens[k].Text != "function") { continue; }
                string? name = DefinedName(tokens, k);
                if (name != null) { names.Add(name); }
            }

            // which named functions each named function mentions anywhere in its body
            var mentions = new Dictionary<string, SortedSet<string>>();
            var firstLine = new Dictionary<string, int>();
            var open = new List<string?>();   // one entry per open block; a name for a named function's body
            for (int k = 0; k < tokens.Count; k++)
            {
                string word = tokens[k].Text;
                if (word == "function")
                {
                    string? name = DefinedName(tokens, k);
                    open.Add(name);
                    if (name != null)
                    {
                        mentions.TryAdd(name, new SortedSet<string>(StringComparer.Ordinal));
                        firstLine.TryAdd(name, tokens[k].Line);
                        if (k + 1 < tokens.Count && tokens[k + 1].Text == name) { k++; }   // its own name, not a mention
                    }
                }
                else if (word == "if" || word == "do" || word == "repeat")
                {
                    open.Add(null);
                }
                else if (word == "end" || word == "until")
                {
                    if (open.Count > 0) { open.RemoveAt(open.Count - 1); }
                }
                else if (names.Contains(word) && (k == 0 || (tokens[k - 1].Text != "." && tokens[k - 1].Text != ":")))
                {
                    foreach (string? enclosing in open)
                    {
                        if (enclosing != null) { mentions[enclosing].Add(word); }
                    }
                }
            }

            var state = new Dictionary<string, int>();   // 1 = on the current path, 2 = done
            var path = new List<string>();
            foreach (string start in mentions.Keys.OrderBy(n => n, StringComparer.Ordinal))
            {
                if (!state.ContainsKey(start)) { Walk(start, mentions, firstLine, state, path, found); }
            }
        }

        private static void Walk(string name, Dictionary<string, SortedSet<string>> mentions, Dictionary<string, int> firstLine,
            Dictionary<string, int> state, List<string> path, List<(int, string)> found)
        {
            state[name] = 1;
            path.Add(name);
            foreach (string next in mentions[name])
            {
                if (!mentions.ContainsKey(next)) { continue; }
                if (!state.TryGetValue(next, out int s))
                {
                    Walk(next, mentions, firstLine, state, path, found);
                }
                else if (s == 1)
                {
                    var circle = path.Skip(path.IndexOf(next)).Append(next);
                    found.Add((firstLine[next], "functions call each other in a circle: " + string.Join(" -> ", circle)));
                }
            }
            path.RemoveAt(path.Count - 1);
            state[name] = 2;
        }
    }
}
