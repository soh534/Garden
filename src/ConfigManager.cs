using System.Diagnostics;
using System.Text.Json;

namespace Garden
{
    internal class ConfigManager
    {
        private readonly Config _config;

        public double Scale => _config.scale ?? 1.0;
        public Config.WindowPositions? WindowPositions => _config.windowPositions;
        public string OcrLang => _config.ocr?.lang ?? "jpn";
        public bool BotAutoStart => _config.bot?.autoStart ?? false;

        public class Config
        {
            public double? scale { get; set; }
            public WindowPositions? windowPositions { get; set; }
            public Ocr? ocr { get; set; }
            public Bot? bot { get; set; }

            public class Bot
            {
                public bool? autoStart { get; set; }
            }

            public class Ocr
            {
                public string? lang { get; set; }
            }

            public class WindowPositions
            {
                public Position? topLeft { get; set; }
                public int spacing { get; set; }
            }

            public class Position
            {
                public int x { get; set; }
                public int y { get; set; }
            }
        }

        // config.json holds one machine's own settings. Every key has a default,
        // so the file is optional: without it the defaults above apply.
        public ConfigManager(string configPath)
        {
            if (!File.Exists(configPath))
            {
                _config = new Config();
                return;
            }
            string jsonString = File.ReadAllText(configPath);
            Config? config = JsonSerializer.Deserialize<Config>(jsonString);
            Debug.Assert(config != null);
            _config = config;
        }
    }
}
