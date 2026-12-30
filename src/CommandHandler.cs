using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using OpenCvSharp;
using NLog;
using System.Collections.Concurrent;

namespace Garden
{
    internal class CommandHandler
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
        private readonly string _imageSavePath;
        private readonly Scripts _scripts;
        private readonly ActionRecorder _actionRecorder;
        private readonly ActionPlayer _actionPlayer;
        private readonly ConcurrentQueue<ActionPlayer.MouseEvent> _actionQueue;
        private readonly RoiStore _roiStore;
        private readonly RoiRecorder _roiRecorder;
        private readonly FrameManager _frameManager;

        public CommandHandler(string imageSavePath, Scripts scripts, ActionRecorder actionRecorder, ActionPlayer actionPlayer, ConcurrentQueue<ActionPlayer.MouseEvent> actionQueue, RoiStore roiStore, RoiRecorder roiRecorder, FrameManager frameManager)
        {
            _roiStore = roiStore;
            _imageSavePath = imageSavePath;
            _scripts = scripts;
            _actionRecorder = actionRecorder;
            _actionPlayer = actionPlayer;
            _actionQueue = actionQueue;
            _roiRecorder = roiRecorder;
            _frameManager = frameManager;
        }

        public bool Handle(string command, Mat frame)
        {
            var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return true;

            string subject = parts[0].ToLowerInvariant();
            string verb = parts.Length > 1 ? parts[1].ToLowerInvariant() : "";

            switch (subject)
            {
                case "quit":
                    Logger.Info("Quit command received.");
                    _frameManager.DisableBot();
                    return false;

                case "help":
                    ShowHelp();
                    return true;

                case "image":
                    if (verb == "save")
                    {
                        HandleSaveCommand(command, frame);
                    }
                    return true;

                case "action":
                    switch (verb)
                    {
                        // What a person does on the mirror window is taken as it
                        // happens when the command leaves the time out, and from
                        // the video ring's input log when the command gives it.
                        case "record":
                        {
                            const string usage = "Usage: action record [path] <name>  (then do it on the mirror window)  |  action record [path] <name> from <time> to <time>";
                            var rest = parts.Skip(2).ToList();
                            bool isPath = rest.Count > 0 && rest[0].ToLowerInvariant() == "path";
                            if (isPath) { rest.RemoveAt(0); }
                            bool stretch = rest.Count >= 4 && rest[^4].ToLowerInvariant() == "from" && rest[^2].ToLowerInvariant() == "to";
                            if (rest.Count == 0 || (stretch && rest.Count == 4))
                            {
                                Console.WriteLine(usage);
                            }
                            else if (!stretch)
                            {
                                _actionRecorder.StartRecording(isPath, string.Join(' ', rest));
                            }
                            else if (VideoRing.TryTime(rest[^3], out DateTime from) && VideoRing.TryTime(rest[^1], out DateTime to) && from <= to)
                            {
                                string name = string.Join(' ', rest.Take(rest.Count - 4));
                                Task.Run(() =>      // the log is files: read off this thread
                                {
                                    try
                                    {
                                        List<PhoneInput> inputs = VideoRing.Inputs(_imageSavePath, from, to, out int unread);
                                        if (unread > 0)
                                        {
                                            Console.WriteLine($"{unread} lines of the input log could not be read.");
                                        }
                                        _actionRecorder.RecordFrom(isPath, name, inputs, $"from {VideoRing.Time(from)} to {VideoRing.Time(to)}");
                                    }
                                    catch (Exception ex)
                                    {
                                        Console.WriteLine($"The input log could not be read: {ex.Message}");
                                    }
                                });
                            }
                            else
                            {
                                Console.WriteLine(usage);
                                Console.WriteLine($"       <time> is written as the input log writes it, for example {VideoRing.Time(DateTime.Now)}; the first is not after the second");
                            }
                            break;
                        }
                        case "reset":
                            _actionRecorder.ResetRecording();
                            break;
                        case "stop":
                            _actionRecorder.StopRecording();
                            break;
                        case "replay":
                            HandleRunActionCommand(parts);
                            break;
                        case "list":
                            if (Working(out string listed)) { _actionPlayer.ListActions(listed); }
                            break;
                        case "remove":
                            HandleRemoveActionCommand(command);
                            break;
                    }
                    return true;

                // A place on the phone's screen -- a box, a point -- is drawn with
                // the mouse when the command leaves it out, and taken as typed, in
                // the phone's own pixels, when the command gives it.
                case "roi":
                    switch (verb)
                    {
                        case "record":
                        {
                            const string usage = "Usage: roi record [fixed] <name>  (then drag)  |  roi record [fixed] <name> <x> <y> <w> <h> [from <picture>]";
                            var rest = parts.Skip(2).ToList();
                            bool isFixed = rest.Count > 0 && rest[0].ToLowerInvariant() == "fixed";
                            if (isFixed) { rest.RemoveAt(0); }
                            if (rest.Count == 1) { _roiRecorder.StartRecording(rest[0], isFixed); }
                            else if (rest.Count >= 5 && Numbers(rest, 1, 4, out int[] box))
                            {
                                if (!Working(out string script)) { break; }
                                string name = rest[0];
                                WithPicture(rest.Skip(5).ToList(), frame, usage, picture =>
                                    _roiStore.Add(script, name, picture, new Rect(box[0], box[1], box[2], box[3]), isFixed, null, Array.Empty<(string, Rect)>()));
                            }
                            else { Console.WriteLine(usage); }
                            break;
                        }
                        case "stop":
                            _roiRecorder.StopRecording();
                            break;
                        case "remove":
                            if (parts.Length != 3) { Console.WriteLine("Usage: roi remove <name>"); break; }
                            if (Working(out string removeIn)) { _roiStore.Remove(removeIn, parts[2]); }
                            break;
                        case "list":
                            if (Working(out string listIn)) { _roiStore.List(listIn); }
                            break;
                        case "rename":
                            if (parts.Length != 4) { Console.WriteLine("Usage: roi rename <old> <new>"); break; }
                            if (Working(out string renameIn)) { _roiStore.Rename(renameIn, parts[2], parts[3]); }
                            break;
                        case "fixed":
                            if (parts.Length != 3) { Console.WriteLine("Usage: roi fixed <name>"); break; }
                            if (Working(out string fixedIn)) { _roiStore.ToggleFixed(fixedIn, parts[2]); }
                            break;
                        case "clickpoint":
                            if (parts.Length == 3) { _roiRecorder.EditClickPoint(parts[2]); }
                            else if (parts.Length == 5 && Numbers(parts, 3, 2, out int[] at))
                            {
                                if (Working(out string clickIn)) { _roiStore.SetClickPoint(clickIn, parts[2], new Point(at[0], at[1])); }
                            }
                            else { Console.WriteLine("Usage: roi clickpoint <name>  (then click)  |  roi clickpoint <name> <x> <y>"); }
                            break;
                        case "box":
                        {
                            const string usage = "Usage: roi box <name>  (then drag)  |  roi box <name> <x> <y> <w> <h> [from <picture>]";
                            if (parts.Length == 3) { _roiRecorder.EditBox(parts[2]); }
                            else if (parts.Length >= 7 && Numbers(parts, 3, 4, out int[] box))
                            {
                                if (!Working(out string script)) { break; }
                                string name = parts[2];
                                WithPicture(parts.Skip(7).ToList(), frame, usage, picture =>
                                    _roiStore.SetBox(script, name, picture, new Rect(box[0], box[1], box[2], box[3])));
                            }
                            else { Console.WriteLine(usage); }
                            break;
                        }
                        case "threshold":
                            if (parts.Length != 4 || !Working(out string thresholdIn)) { Console.WriteLine("Usage: roi threshold <name> <value|off>"); break; }
                            if (parts[3].ToLowerInvariant() == "off") { _roiStore.SetThreshold(thresholdIn, parts[2], null); }
                            else if (double.TryParse(parts[3], out double tv) && tv > 0) { _roiStore.SetThreshold(thresholdIn, parts[2], tv); }
                            else { Console.WriteLine("Usage: roi threshold <name> <value|off>"); }
                            break;
                        case "tune":
                            if (parts.Length < 3) { Console.WriteLine("Usage: roi tune <name>  (with the ROI on screen)"); break; }
                            _frameManager.TuneRoi(parts[2]);
                            break;
                        case "readarea":
                        {
                            const string usage = "Usage: roi readarea <name> add  (then drag)  |  roi readarea <name> add <area> <x> <y> <w> <h>  |  roi readarea <name> remove <area>";
                            string what = parts.Length > 3 ? parts[3].ToLowerInvariant() : "";
                            if (what == "add" && parts.Length == 4) { _roiRecorder.AddReadArea(parts[2]); }
                            else if (what == "add" && parts.Length == 9 && Numbers(parts, 5, 4, out int[] box))
                            {
                                if (Working(out string areaIn)) { _roiStore.AddReadArea(areaIn, parts[2], parts[4], new Rect(box[0], box[1], box[2], box[3])); }
                            }
                            else if (what == "remove" && parts.Length == 5)
                            {
                                if (Working(out string areaIn)) { _roiStore.RemoveReadArea(areaIn, parts[2], parts[4]); }
                            }
                            else { Console.WriteLine(usage); }
                            break;
                        }
                    }
                    return true;

                case "ocr":
                    if (verb == "read" && parts.Length >= 3)
                    {
                        _frameManager.OcrRead(parts[2], parts.Length > 3 ? parts[3] : null);
                    }
                    else { Console.WriteLine("Usage: ocr read <png|dir> [lang]"); }
                    return true;

                case "bot":
                    switch (verb)
                    {
                        case "start":
                            _frameManager.EnableBot();
                            Console.WriteLine("Bot started.");
                            break;
                        case "stop":
                            _frameManager.DisableBot();
                            Console.WriteLine("Bot stopped.");
                            break;
                        case "pause":
                            _frameManager.PauseBot();
                            Console.WriteLine("Pause requested -- lands at the next wait (an action in flight, or a login poll, finishes first).");
                            break;
                        case "resume":
                            _frameManager.ResumeBot();
                            Console.WriteLine("Bot resumed.");
                            break;
                    }
                    return true;

                case "tasks":
                    _frameManager.ShowTasks();
                    return true;

                case "script":
                    if (parts.Length == 1)
                    {
                        _frameManager.ShowScripts();
                    }
                    else if (verb == "use" && parts.Length == 3)
                    {
                        if (!_scripts.Use(parts[2])) { Console.WriteLine($"[script] no script is called '{parts[2]}'"); }
                        _frameManager.ShowScripts();
                    }
                    else if (verb == "new" && parts.Length == 3)
                    {
                        string? problem = _scripts.Create(parts[2]);
                        if (problem != null) { Console.WriteLine($"[script] {problem}"); }
                        else { Console.WriteLine($"[script] made {_scripts.LuaFile(parts[2])} -- it is the working script now"); }
                    }
                    else { Console.WriteLine("Usage: script | script use <name> | script new <name>"); }
                    return true;

                case "lua":
                    int sp = command.IndexOf(' ');
                    if (sp >= 0 && sp + 1 < command.Length) { _frameManager.EvalLua(command.Substring(sp + 1)); }
                    else { Console.WriteLine("Usage: lua <code>"); }
                    return true;

                case "abort":
                    _frameManager.AbortLua();
                    Console.WriteLine("Aborting lua eval...");
                    return true;

                case "scan":
                    if (verb == "on")       { _frameManager.SetScanEnabled(true);  Console.WriteLine("Scan ON."); }
                    else if (verb == "off") { _frameManager.SetScanEnabled(false); Console.WriteLine("Scan OFF."); }
                    else { Console.WriteLine($"Scan is {(_frameManager.ScanEnabled ? "ON" : "OFF")}. Usage: scan on | scan off"); }
                    return true;

                default:
                    Console.WriteLine($"Unknown command: '{command}'. Type 'help' for available commands.");
                    return true;
            }
        }

        // The script that recording, editing and `lua` commands apply to. False,
        // with a line saying so, when there is none.
        private bool Working(out string script)
        {
            script = _scripts.Working ?? "";
            if (script == "")
            {
                Console.WriteLine("No script to work on. Make one first: script new <name>");
                return false;
            }
            return true;
        }

        // `count` whole numbers typed at `at`; false when any of them is not one
        private static bool Numbers(IReadOnlyList<string> words, int at, int count, out int[] numbers)
        {
            numbers = new int[count];
            if (words.Count < at + count)
            {
                return false;
            }
            for (int i = 0; i < count; i++)
            {
                if (!int.TryParse(words[at + i], out numbers[i]))
                {
                    return false;
                }
            }
            return true;
        }

        // The picture a typed box is cut from: the phone's screen as it is now,
        // or the one named after `from` -- a picture file, or one frame of a
        // recording (`from <file> frame <n>`); a name that is not a full path is
        // looked for in the engine's own images folder, where `image save` and
        // the video ring put theirs. A named picture is read off this thread,
        // so `then` may run after the command has returned; it is given a
        // picture of the phone's own size or not run at all.
        private void WithPicture(List<string> from, Mat now, string usage, Action<Mat> then)
        {
            if (from.Count == 0)
            {
                then(now);
                return;
            }
            int? frameNumber = null;
            if (from.Count >= 4 && from[^2].ToLowerInvariant() == "frame" && int.TryParse(from[^1], out int n) && n >= 0)
            {
                frameNumber = n;
                from = from.Take(from.Count - 2).ToList();
            }
            if (from.Count < 2 || from[0].ToLowerInvariant() != "from")
            {
                Console.WriteLine(usage);
                Console.WriteLine("       <picture> is a picture file, or: <recording> frame <n>");
                return;
            }
            string path = Path.Combine(_imageSavePath, string.Join(' ', from.Skip(1)));
            int width = now.Width, height = now.Height;
            Task.Run(() =>
            {
                try
                {
                    using Mat? picture = Picture.Load(path, frameNumber, out string problem);
                    if (picture == null)
                    {
                        Console.WriteLine(problem);
                    }
                    else if (picture.Width != width || picture.Height != height)
                    {
                        Console.WriteLine($"{path} is {picture.Width}x{picture.Height}; the phone's screen is {width}x{height}");
                    }
                    else
                    {
                        then(picture);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"{path}: {ex.Message}");
                }
            });
        }

        public static void ShowHelp()
        {
            Console.WriteLine("\nAvailable commands (roi, action and lua apply to the working script):");
            Console.WriteLine("  image save <filename.png>   - Save screenshot");
            Console.WriteLine("  action record <name>        - Start recording what you do on the mirror window (presses and releases)");
            Console.WriteLine("  action record path <name>   - The same, keeping the path of each drag");
            Console.WriteLine("  action record [path] <name> from <time> to <time>");
            Console.WriteLine("                              - The same from what was already done on the mirror window: the");
            Console.WriteLine("                                inputs the video ring kept from one time to the other, each");
            Console.WriteLine("                                written as its line in <segment>.inputs writes it");
            Console.WriteLine("  action reset                - Clear recorded events (stay recording)");
            Console.WriteLine("  action stop                 - Stop recording and save");
            Console.WriteLine("  action replay <name> [<x> <y>]");
            Console.WriteLine("                              - Replay an action; with a place, its first touch is there (phone pixels)");
            Console.WriteLine("  action replay touch <x> <y> <ms> <x> <y> [<ms> <x> <y> ...]");
            Console.WriteLine("                              - A touch without a recording: down at the first place, at each next");
            Console.WriteLine("                                one after its time, up at the last");
            Console.WriteLine("  action list                 - List the working script's actions");
            Console.WriteLine("  action remove <name>        - Remove an action");
            Console.WriteLine("  roi record <name>           - Record an ROI and save it as <name>");
            Console.WriteLine("  roi record fixed <name>     - Record a fixed-location ROI (checked in place, no search)");
            Console.WriteLine("  roi record|box|clickpoint|readarea ... <numbers>");
            Console.WriteLine("                              - The same without the mouse: give the place in phone pixels");
            Console.WriteLine("                                (box: <x> <y> <w> <h>, point: <x> <y>). A box may end with");
            Console.WriteLine("                                'from <picture.png>' or 'from <recording> frame <n>' to cut");
            Console.WriteLine("                                from that picture instead of the screen as it is now");
            Console.WriteLine("  script                      - List the scripts; * marks the working one");
            Console.WriteLine("  script use <name>           - Choose the working script");
            Console.WriteLine("  script new <name>           - Make a script: a folder with a starter file");
            Console.WriteLine("  lua <code>                  - Run Lua in the working script's live state (debug)");
            Console.WriteLine("  abort                       - Stop a running 'lua' eval");
            Console.WriteLine("  scan on | scan off          - Toggle the background detection scan / overlay");
            Console.WriteLine("  roi stop                    - Cancel ROI recording");
            Console.WriteLine("  roi list                    - List the working script's ROIs");
            Console.WriteLine("  roi remove <roi_name>       - Remove an ROI and its image");
            Console.WriteLine("  roi rename <old> <new>      - Rename an ROI (image + metadata)");
            Console.WriteLine("  roi fixed <name>            - Toggle an ROI's fixedLocation flag");
            Console.WriteLine("  roi clickpoint <name>       - Re-set the clickpoint (then click the target)");
            Console.WriteLine("  roi box <name>              - Re-draw the box (then drag); re-crops, keeps clickpoint/read areas");
            Console.WriteLine("  roi threshold <name> <v|off> - Per-ROI detection threshold override");
            Console.WriteLine("  roi tune <name>             - Auto-set threshold from live samples (ROI must be on screen)");
            Console.WriteLine("  roi readarea <name> add     - Add a read area (then drag + name it)");
            Console.WriteLine("  roi readarea <name> remove <area> - Remove a read area");
            Console.WriteLine("  ocr read <png|dir> [lang]   - Run the OCR pipeline on saved crops (verify a read-area language offline)");
            Console.WriteLine("  bot start                   - Start the bot automation");
            Console.WriteLine("  bot stop                    - Stop the bot automation");
            Console.WriteLine("  bot pause | bot resume      - Hold at the next wait, mid-script / continue from that exact point");
            Console.WriteLine("  tasks                       - Show the tasks the scripts have issued, and when each is due");
            Console.WriteLine("  help                        - Show this help message");
            Console.WriteLine("  quit                        - Exit application");
            Console.WriteLine();
        }

        private void HandleSaveCommand(string command, Mat frame)
        {
            var parts = command.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3)
            {
                string filename = parts[2].Trim();
                if (!filename.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) { filename += ".png"; }
                string savePath = Path.Combine(_imageSavePath, filename);
                Directory.CreateDirectory(_imageSavePath);
                if (File.Exists(savePath))
                {
                    Logger.Info($"Warning: Overwriting existing file {savePath}");
                }
                Cv2.ImWrite(savePath, frame);
                Console.WriteLine($"Saved: {savePath}");
            }
            else
            {
                Logger.Info("Usage: image save filename.png");
            }
        }

        // The name, then whatever numbers follow it: none replays an action
        // where it was recorded, a place (x y, the phone's own pixels) puts its
        // first touch there, and `touch` takes its whole path. What the numbers
        // mean for an action is the player's to say.
        private void HandleRunActionCommand(string[] parts)
        {
            var rest = parts.Skip(2).ToList();
            if (rest.Count == 0)
            {
                Console.WriteLine("Usage: action replay <name>  |  action replay <name> <x> <y>  |  action replay touch <x> <y> <ms> <x> <y> [<ms> <x> <y> ...]");
                return;
            }
            if (!Working(out string script)) { return; }
            try
            {
                int named = 1;
                int[] numbers;
                while (!Numbers(rest, named, rest.Count - named, out numbers))
                {
                    named++;
                }
                _actionPlayer.QueueReplay(script, string.Join(' ', rest.Take(named)), numbers);
            }
            catch (InvalidOperationException ex)
            {
                Console.WriteLine(ex.Message);
            }
        }

        private void HandleRemoveActionCommand(string command)
        {
            var parts = command.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3)
            {
                if (Working(out string script)) { _actionPlayer.RemoveAction(script, parts[2].Trim()); }
            }
            else
            {
                Logger.Info("Usage: action remove <name>");
            }
        }

    }
}
