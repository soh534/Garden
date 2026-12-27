using OpenCvSharp;
using System.IO.Pipes;
using System.Text;

namespace Garden
{
    // Offline harnesses: run the live pipelines over saved frames/crops and exit -- no
    // phone, no capture, no console. They write their debug ring and recorder lines to a
    // temp folder, so a running engine's ring and flight recorder are never touched.
    //   Garden.exe --ocr-read <png|dir> [lang]     OCR each crop (OcrReader.Read)
    //   Garden.exe --find-all <script> <roi> <png|dir>   every match of one of a script's ROIs
    //                                              on each frame, with its read areas (FindAllRoi)
    //
    // And one that talks to the engine that is running, through its console pipe:
    //   Garden.exe --say "<command>" [seconds]     send one command line, and print what the
    //                                              engine's console says for [seconds] (default 1)
    internal static class Cli
    {
        public const string Usage =
            "Garden.exe                                   run the engine\n" +
            "Garden.exe --say \"<command>\" [seconds]       send one command to the running engine and print what its console says\n" +
            "Garden.exe --ocr-read <png|dir> [lang]       OCR saved crops\n" +
            "Garden.exe --find-all <script> <roi> <png|dir>   every match of one image on saved frames";

        // 0 when the line reached an engine
        public static int Say(string pipeName, string line, double seconds)
        {
            Console.OutputEncoding = Encoding.UTF8;
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                pipe.Connect(2000);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                Console.WriteLine("no engine is listening");
                return 1;
            }
            if (line.Trim().Length > 0)
            {
                byte[] sent = Encoding.UTF8.GetBytes(line.Replace("\r", " ").Replace("\n", " ") + "\n");
                pipe.Write(sent, 0, sent.Length);
                pipe.Flush();
            }
            using var until = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            var decoder = Encoding.UTF8.GetDecoder();
            var bytes = new byte[4096];
            var chars = new char[4096];
            try
            {
                while (true)
                {
                    int read = pipe.ReadAsync(bytes, until.Token).AsTask().GetAwaiter().GetResult();
                    if (read == 0)
                    {
                        break;
                    }
                    Console.Write(chars, 0, decoder.GetChars(bytes, 0, read, chars, 0));
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            Console.Out.Flush();
            return 0;
        }

        private static string TempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "garden_cli");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static string[] Pngs(string path) => Directory.Exists(path)
            ? Directory.GetFiles(path, "*.png").OrderBy(f => f).ToArray()
            : new[] { path };

        public static void OcrRead(string path, string? lang)
        {
            Environment.CurrentDirectory = AppContext.BaseDirectory;   // Tesseract native DLL lookup
            string? prefix = Environment.GetEnvironmentVariable("TESSDATA_PREFIX");
            if (string.IsNullOrEmpty(prefix))
            {
                Console.WriteLine("TESSDATA_PREFIX is not set");
                return;
            }
            using var reader = new OcrReader(Path.Combine(prefix, "tessdata"), TempDir(), "jpn");
            foreach (string f in Pngs(path))
            {
                using Mat m = Cv2.ImRead(f);
                if (m.Empty())
                {
                    Console.WriteLine($"{Path.GetFileName(f)}\t<unreadable>");
                    continue;
                }
                Console.WriteLine($"{Path.GetFileName(f)}\t{reader.Read(m, "", lang)}");
            }
        }

        public static void FindAll(string script, string roiName, string path)
        {
            Environment.CurrentDirectory = AppContext.BaseDirectory;
            string? data = Environment.GetEnvironmentVariable("GARDEN_DATA");
            if (string.IsNullOrEmpty(data))
            {
                Console.WriteLine("GARDEN_DATA is not set");
                return;
            }
            string tmp = TempDir();
            Environment.SetEnvironmentVariable("GARDEN_STATE_DIR", tmp);   // log lines go to temp
            var scripts = new Scripts(data);
            using var detector = new RoiDetector(scripts, new Logbook(scripts.LogDir), tmp, "jpn");
            if (!detector.Has(script, roiName))
            {
                Console.WriteLine($"{script} has no image called '{roiName}'");
                return;
            }
            foreach (string f in Pngs(path))
            {
                using Mat frame = Cv2.ImRead(f);
                if (frame.Empty())
                {
                    Console.WriteLine($"{Path.GetFileName(f)}\t<unreadable>");
                    continue;
                }
                detector.SetFrame(frame);
                var matches = detector.FindAllRoi(script, roiName, 32);
                var parts = matches.Select(m => $"y={m.Y} x={m.X} s={m.Score:F4} click=({m.ClickX},{m.ClickY}) "
                    + string.Join(" ", m.Readings.Select(kv => $"{kv.Key}=[{kv.Value}]")));
                Console.WriteLine($"{Path.GetFileName(f)}\t{matches.Count}\t{string.Join(" | ", parts)}");
            }
        }
    }
}
