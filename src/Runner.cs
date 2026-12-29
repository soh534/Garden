using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using NLog;
using Garden.Bots;

namespace Garden
{
    class Runner
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        public void Run()
        {
            // InteropDotNet (Tesseract) uses Environment.CurrentDirectory to find native DLLs.
            // Without Visual Studio, dotnet run sets it to src/ instead of the output folder.
            Environment.CurrentDirectory = AppContext.BaseDirectory;

            string? dataRoot = Environment.GetEnvironmentVariable("GARDEN_DATA");
            if (string.IsNullOrEmpty(dataRoot))
            {
                Logger.Error("GARDEN_DATA environment variable is not set. Run setup.ps1.");
                return;
            }
            if (!Directory.Exists(dataRoot))
            {
                Logger.Error($"GARDEN_DATA directory does not exist: {dataRoot}");
                return;
            }

            string configPath = Path.Combine(AppContext.BaseDirectory, "config.json");
            ConfigManager configManager = new(configPath);

            // the engine's own files: screenshots, the video ring, OCR debug crops
            string imageSavePath  = Path.Combine(dataRoot, "images");
            // everything a script owns is in its own folder
            Scripts scripts = new(dataRoot);
            Logbook log = new(scripts.LogDir);

            if (!ScrcpyManager.IsAvailable())
            {
                Logger.Error("scrcpy not found on PATH. Run setup.ps1 to install it.");
                return;
            }

            // Initialize window manager with the window title and scale
            WindowManager.Instance.SetWindowTitle("Garden");
            WindowManager.Instance.SetScale(configManager.Scale);

            ScrcpyManager scrcpyManager = new();
            Process? proc = scrcpyManager.Start();
            Debug.Assert(proc != null);

            var gardenServer = scrcpyManager.StartGardenServer();
            Debug.Assert(gardenServer != null);
            InputManager.Initialize(gardenServer.ControlStream, gardenServer.PhoneWidth, gardenServer.PhoneHeight);

            // Position scrcpy window
            // Create window position manager
            WindowPositionManager windowPosManager = new(configManager.WindowPositions);
            windowPosManager.PositionAndAdvance(proc.MainWindowHandle);

            Console.WriteLine();
            Console.WriteLine("==========================================");
            Console.WriteLine("     Garden - Ready for Commands");
            Console.WriteLine("==========================================");
            CommandHandler.ShowHelp();
            Console.WriteLine("==========================================");
            Console.Write("Enter command: ");

            var cts = new CancellationTokenSource();

            // Start a command listener
            ConcurrentQueue<string> commandQueue = new ConcurrentQueue<string>();
            // the same commands, from another program on this computer
            using ConsolePipe consolePipe = new(ConsolePipe.Name, commandQueue.Enqueue);
            consolePipe.Open();
            ConcurrentQueue<ActionPlayer.MouseEvent> actionQueue = new ConcurrentQueue<ActionPlayer.MouseEvent>();
            Task.Run(() =>
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    var command = Console.ReadLine();
                    if (command != null)
                    {
                        commandQueue.Enqueue(command);
                    }
                }
            });

            ActionRecorder actionRecorder = new(scripts, scrcpyManager.Mirror);
            ActionPlayer actionPlayer = new(scripts, actionQueue);
            RoiStore roiStore = new(scripts);
            RoiRecorder roiRecorder = new(scripts, roiStore);
            RoiDetector roiDetector = new(scripts, log, imageSavePath, configManager.OcrLang);

            LuaBot bot = new(scripts, log, roiDetector, actionPlayer);
            FrameManager ssManager = new(imageSavePath, scripts, log, bot, actionRecorder, actionPlayer, roiStore, roiRecorder, roiDetector, windowPosManager, scrcpyManager, gardenServer);

            // Same as typing `bot start`: the flag is read by the bot loop, which
            // ProcessFrames only launches once the capture is live -- so arming it
            // here never runs Lua against a screen that isn't there yet. Set
            // bot.autoStart false in config.json for a recording session.
            if (configManager.BotAutoStart)
            {
                ssManager.EnableBot();
                Console.WriteLine("[Garden] bot auto-started (config bot.autoStart)");
            }


            var processingTask = Task.Run(() => ssManager.ProcessFrames(cts, proc, commandQueue, actionQueue), cts.Token);

            // Wait for processing to finish (cancellation will be triggered by "quit" command
            processingTask.Wait();

            // Send close message, this doesn't ensure process is killed.
            proc.Refresh();
            if (!proc.CloseMainWindow())
            {
                // Could not send close message, fallback to kill.
                proc.Kill();
            }
            else
            {
                if (!proc.WaitForExit(5000))
                {
                    // If didn't close after 5 seconds, fallback to kill.
                    proc.Kill();
                }
            }

            cts.Cancel();
            processingTask.Wait();
            roiRecorder.Dispose();
            roiDetector.Dispose();
            bot.Dispose();
            gardenServer.Dispose();
            Notifier.Close();
            ScrcpyManager.RemoveAdbForward();
            return;
        }
    }
}
