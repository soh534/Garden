namespace Garden
{
    // The scripts in the data folder, and where each one's files are.
    //
    // A script is a folder in the data folder holding a Lua file of its own
    // name. Everything it uses is in that folder -- its images in rois/, its
    // recorded actions in actions/ -- so a name lives in exactly one place and
    // a script folder is complete on its own. What the engine remembers about a
    // script (saved facts, its log) is in a folder of the same name in the
    // state folder; the engine's own files sit at the state folder's top.
    //
    // Which scripts exist is answered by looking, every time: there is no list.
    // Every other part of the engine asks here, so a path is spelled once.
    public sealed class Scripts
    {
        public string DataRoot { get; }

        // GARDEN_STATE_DIR (for example a synced folder, readable from another
        // device), or the data folder itself. Data is durable and versioned;
        // state is mutable runtime memory.
        public string StateRoot { get; }

        private volatile string? _chosen;     // `script use <name>`

        public Scripts(string dataRoot)
        {
            DataRoot = dataRoot;
            string? state = Environment.GetEnvironmentVariable("GARDEN_STATE_DIR");
            StateRoot = string.IsNullOrEmpty(state) ? dataRoot : state;
            Directory.CreateDirectory(StateRoot);
        }

        public List<string> Names()
        {
            var names = new List<string>();
            foreach (string dir in Directory.GetDirectories(DataRoot))
            {
                string name = Path.GetFileName(dir);
                if (File.Exists(Path.Combine(dir, name + ".lua")))
                {
                    names.Add(name);
                }
            }
            names.Sort(StringComparer.Ordinal);
            return names;
        }

        public bool Exists(string script)
        {
            return IsName(script) && File.Exists(LuaFile(script));
        }

        // a name that is one folder, and nothing that walks out of the data folder
        public static bool IsName(string script)
        {
            return script.Length > 0
                && script.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                && script != "." && script != ".."
                && !script.Contains(' ');
        }

        public string Folder(string script) => Path.Combine(DataRoot, script);
        public string LuaFile(string script) => Path.Combine(DataRoot, script, script + ".lua");
        public string RoiDir(string script) => Path.Combine(DataRoot, script, "rois");
        public string FrameDir(string script) => Path.Combine(DataRoot, script, "rois", "frames");
        public string ActionDir(string script) => Path.Combine(DataRoot, script, "actions");

        // the engine's own run records
        public string TasksFile => Path.Combine(StateRoot, "tasks.json");

        // a script's saved facts
        public string StateFile(string script)
        {
            string dir = Path.Combine(StateRoot, script);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "state.json");
        }

        // where a log is kept: a script's in its state folder, the engine's own
        // (null) at the top
        public string LogDir(string? script)
        {
            string dir = script == null ? StateRoot : Path.Combine(StateRoot, script);
            Directory.CreateDirectory(dir);
            return dir;
        }

        // The working script: the one the console's recording, editing and `lua`
        // commands apply to. The one chosen with `script use`, or while none is
        // chosen (or it is gone) the first by name. Null when there is none.
        public string? Working
        {
            get
            {
                string? chosen = _chosen;
                if (chosen != null && Exists(chosen))
                {
                    return chosen;
                }
                List<string> names = Names();
                return names.Count > 0 ? names[0] : null;
            }
        }

        public bool Use(string script)
        {
            if (!Exists(script))
            {
                return false;
            }
            _chosen = script;
            return true;
        }

        // `script new <name>`: the folder and a starter file. Null when made,
        // otherwise why not.
        public string? Create(string script)
        {
            if (!IsName(script))
            {
                return $"'{script}' cannot be a script's name";
            }
            if (Directory.Exists(Folder(script)))
            {
                return $"{Folder(script)} already exists";
            }
            Directory.CreateDirectory(Folder(script));
            File.WriteAllText(LuaFile(script), Starter(script));
            _chosen = script;
            return null;
        }

        private static string Starter(string script)
        {
            return string.Join("\n", new[]
            {
                $"-- {script}: one app's work. See \"Scripting\" in docs/manual.md.",
                "--",
                "-- Before each task the phone script opens this app by tapping the image",
                $"-- called \"{script}\". Record that one in the phone script, with the phone",
                $"-- on its home screen:  script use phone, then  roi record {script}",
                "-- Everything inside the app is recorded here:",
                $"--     script use {script}, then  roi record <name>  /  action record <name>",
                "",
                "local function work()",
                "    -- look at the screen and act on what is there, for example:",
                "    -- doIf(\"some_button\", \"tap\", 1000)",
                "end",
                "",
                "function tasks()",
                "    -- issue the work once this app's image and the first images are recorded:",
                "    -- task { name = \"work\", run = work }",
                "end",
                "",
            });
        }
    }
}
