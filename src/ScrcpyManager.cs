using System.Diagnostics;
using System.Net.Sockets;
using NLog;

namespace Garden
{
    internal class ScrcpyManager
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
        private const string Executable = "scrcpy";
        private const int GardenServerScid = 1;
        private const int GardenServerPort = 27184;

        // what a person does on the mirror window, as the mirror reports it
        public MirrorInputs Mirror { get; } = new();

        public record GardenServer(TcpClient VideoClient, TcpClient ControlClient, NetworkStream VideoStream, NetworkStream ControlStream, int PhoneWidth, int PhoneHeight) : IDisposable
        {
            public void Dispose() { VideoClient.Dispose(); ControlClient.Dispose(); }
        }

        internal static bool IsAvailable()
        {
            return Environment
                .GetEnvironmentVariable("PATH")!
                .Split(';')
                .Any(dir => File.Exists(Path.Combine(dir, "scrcpy.exe")));
        }

        private static string? GetScrcpyDir() =>
            Environment.GetEnvironmentVariable("PATH")!
                .Split(';')
                .FirstOrDefault(dir => File.Exists(Path.Combine(dir, "scrcpy.exe")));

        private static string GetScrcpyVersion()
        {
            using var proc = Process.Start(new ProcessStartInfo("scrcpy", "--version")
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
            })!;
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit();
            var parts = output.Split(' ');
            return parts.Length >= 2 ? parts[1].Trim() : "2.7";
        }

        private static void RunAdb(string args)
        {
            using var proc = Process.Start(new ProcessStartInfo("adb", args)
            {
                UseShellExecute = false, CreateNoWindow = true
            })!;
            proc.WaitForExit();
        }

        internal GardenServer? StartGardenServer()
        {
            string? scrcpyDir = GetScrcpyDir();
            if (scrcpyDir == null) { Logger.Error("scrcpy not found"); return null; }

            string serverPath = Path.Combine(scrcpyDir, "scrcpy-server");
            if (!File.Exists(serverPath)) { Logger.Error($"scrcpy-server not found in {scrcpyDir}"); return null; }

            string version = GetScrcpyVersion();
            Console.WriteLine($"[Garden] scrcpy version: {version}");
            Logger.Info($"Starting Garden server (scrcpy {version})");

            RunAdb($"push \"{serverPath}\" /data/local/tmp/scrcpy-server.jar");

            string scidHex = GardenServerScid.ToString("x8");
            RunAdb("shell pkill -f scid=1");    // sweep a wedged predecessor: it lingers half-dead holding the socket name
            Thread.Sleep(500);
            RunAdb($"forward tcp:{GardenServerPort} localabstract:scrcpy_{scidHex}");

            string serverArgs = $"shell CLASSPATH=/data/local/tmp/scrcpy-server.jar app_process / " +
                $"com.genymobile.scrcpy.Server {version} " +
                $"scid={GardenServerScid} video=true audio=false control=true " +
                $"tunnel_forward=true send_device_meta=true send_dummy_byte=true cleanup=true";
            Process.Start(new ProcessStartInfo("adb", serverArgs)
            {
                UseShellExecute = false, CreateNoWindow = true
            });

            // The server takes a variable moment to start listening; the old fixed
            // 500ms sleep raced it ("Garden server rejected connection" = handshake
            // read EOF). Retry the whole handshake instead.
            for (int attempt = 1; attempt <= 5; attempt++)
            {
                Thread.Sleep(1000);
                TcpClient? videoClient = null, controlClient = null;
                try
                {
                    videoClient = new TcpClient("127.0.0.1", GardenServerPort) { NoDelay = true, ReceiveTimeout = 3000 };
                    var videoStream = videoClient.GetStream();
                    controlClient = new TcpClient("127.0.0.1", GardenServerPort) { NoDelay = true };
                    var controlStream = controlClient.GetStream();

                    int dummy = videoStream.ReadByte();
                    if (dummy != 0) { throw new IOException("no dummy byte (server not listening yet)"); }

                    byte[] nameBuf   = new byte[64]; videoStream.ReadExactly(nameBuf);
                    byte[] codecBuf  = new byte[4];  videoStream.ReadExactly(codecBuf);
                    byte[] widthBuf  = new byte[4];  videoStream.ReadExactly(widthBuf);
                    byte[] heightBuf = new byte[4];  videoStream.ReadExactly(heightBuf);
                    int phoneWidth  = (widthBuf[0]  << 24) | (widthBuf[1]  << 16) | (widthBuf[2]  << 8) | widthBuf[3];
                    int phoneHeight = (heightBuf[0] << 24) | (heightBuf[1] << 16) | (heightBuf[2] << 8) | heightBuf[3];
                    videoClient.ReceiveTimeout = 0;   // handshake done: video reads may legitimately idle for minutes on a static screen
                    Logger.Info($"Phone: {phoneWidth}x{phoneHeight} (handshake attempt {attempt})");
                    return new GardenServer(videoClient, controlClient, videoStream, controlStream, phoneWidth, phoneHeight);
                }
                catch (Exception e)
                {
                    videoClient?.Dispose();
                    controlClient?.Dispose();
                    Logger.Info($"Garden server handshake attempt {attempt}/5: {e.Message}");
                }
            }
            Logger.Error("Garden server: handshake failed after 5 attempts");
            return null;
        }

        internal static void RemoveAdbForward()
        {
            RunAdb($"forward --remove tcp:{GardenServerPort}");
        }

        internal Process? Start()
        {
            ProcessStartInfo startInfo = new();
            startInfo.FileName = Executable;
            // no-mouse-hover: hover events would register as taps in some apps
            // verbosity=verbose: the mirror prints every input it sends to the phone (see MirrorInputs)
            startInfo.Arguments = "--no-mouse-hover --stay-awake --power-off-on-close --window-title=Garden --verbosity=verbose";
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.StandardOutputEncoding = System.Text.Encoding.UTF8;
            startInfo.StandardErrorEncoding = System.Text.Encoding.UTF8;
            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = false;
            try
            {
                Process? exeProcess = Process.Start(startInfo);

                if (exeProcess == null)
                {
                    return null;
                }

                // Everything the mirror prints is read, from its first line to
                // its last: an output nobody reads fills up and stops the mirror.
                exeProcess.OutputDataReceived += (_, e) => Mirror.Line(e.Data);
                exeProcess.ErrorDataReceived  += (_, e) => Mirror.Line(e.Data);
                exeProcess.BeginOutputReadLine();
                exeProcess.BeginErrorReadLine();

                // Block until Garden window is created.
                while (string.IsNullOrEmpty(exeProcess.MainWindowTitle))
                {
                    // Check if the process exits before window is created and get out of loop.
                    if (exeProcess.HasExited)
                    {
                        Logger.Info("Process exited before window is created.");
                        return null;
                    }
                    Thread.Sleep(100);
                    exeProcess.Refresh();
                }

                return exeProcess;
            }
            catch (Exception e)
            {
                Logger.Error($"Failed somehow: {e.Message}");
                throw;
            }

        }
    }
}
