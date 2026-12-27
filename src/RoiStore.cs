using OpenCvSharp;
using System.Text.Json;

namespace Garden
{
    // A script's saved images. Each one is a picture cut from the phone's
    // screen (<script>/rois/<name>.png), the whole screen it was cut from
    // (<script>/rois/frames/<name>.png) and an entry in the script's
    // roi_metadata.json saying where on the screen it was and what goes with
    // it.
    //
    // Every change to them is made here, in the phone's own pixels. Where the
    // numbers came from -- a drag on the capture window, a typed command -- is
    // the caller's business. The detector reads the same file through Read and
    // reloads when it changes.
    public sealed class RoiStore
    {
        public class RoiData
        {
            public int x { get; set; }
            public int y { get; set; }
            public int width { get; set; }
            public int height { get; set; }
            public int? clickOffsetX { get; set; }
            public int? clickOffsetY { get; set; }
            public List<ReadArea> readAreas { get; set; } = new();
            public bool fixedLocation { get; set; } = false;
            // per-ROI override for animated/decorated icons whose present-score
            // wobbles above the global threshold (one measured icon: present =
            // 0.0007-0.0103, absent >= 0.20). null = global TemplateThreshold.
            public double? threshold { get; set; }

            public class ReadArea
            {
                public string name { get; set; } = "";
                public int x { get; set; }
                public int y { get; set; }
                public int width { get; set; }
                public int height { get; set; }
                public string? lang { get; set; }   // OCR language for this area; null = engine default
            }
        }

        public const string FileName = "roi_metadata.json";

        private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
        private readonly Scripts _scripts;
        private readonly object _lock = new();      // one change at a time: each is read, change, write of one file
        // No reader in this program meets a file that is half written, and no
        // write fails because the file is being read: both pass through here.
        private static readonly object FileGate = new();

        public RoiStore(Scripts scripts)
        {
            _scripts = scripts;
        }

        // every image entry in a script's file; none when there is no file yet
        public static Dictionary<string, RoiData> Read(string path)
        {
            string json;
            lock (FileGate)
            {
                if (!File.Exists(path))
                {
                    return new();
                }
                json = File.ReadAllText(path);
            }
            return JsonSerializer.Deserialize<Dictionary<string, RoiData>>(json) ?? new();
        }

        // rewritten in place: the detector's watcher does not see a file that is swapped in
        private static void Write(string path, Dictionary<string, RoiData> saved)
        {
            string json = JsonSerializer.Serialize(saved, Indented);
            lock (FileGate)
            {
                File.WriteAllText(path, json);
            }
            Console.WriteLine($"Metadata updated in {path}");
        }

        private string FilePath(string script) => Path.Combine(_scripts.RoiDir(script), FileName);
        private string PicturePath(string script, string name) => Path.Combine(_scripts.RoiDir(script), $"{name}.png");
        private string ScreenPath(string script, string name) => Path.Combine(_scripts.FrameDir(script), $"{name}.png");

        public bool Has(string script, string name)
        {
            lock (_lock)
            {
                return Read(FilePath(script)).ContainsKey(name);
            }
        }

        // One change to one image's entry. False, with a line saying why, when
        // the script has no image of that name or the change itself says no.
        private bool Change(string script, string name, Func<RoiData, bool> change)
        {
            lock (_lock)
            {
                string path = FilePath(script);
                var saved = Read(path);
                if (!saved.TryGetValue(name, out RoiData? roi))
                {
                    Console.WriteLine($"{script} has no image called '{name}'");
                    return false;
                }
                if (!change(roi))
                {
                    return false;
                }
                Write(path, saved);
                return true;
            }
        }

        // a box that can be cut from the picture
        private static bool CanCut(Mat picture, Rect box)
        {
            if (box.Width > 0 && box.Height > 0 && box.X >= 0 && box.Y >= 0 && box.Right <= picture.Width && box.Bottom <= picture.Height)
            {
                return true;
            }
            Console.WriteLine($"the box ({box.X},{box.Y}) [{box.Width}x{box.Height}] is not inside the picture [{picture.Width}x{picture.Height}]");
            return false;
        }

        // the picture file, and the whole screen it came from beside it
        private void Cut(string script, string name, Mat picture, Rect box)
        {
            Directory.CreateDirectory(_scripts.RoiDir(script));
            Directory.CreateDirectory(_scripts.FrameDir(script));
            using (var cut = new Mat(picture, box))
            {
                Cv2.ImWrite(PicturePath(script, name), cut);
            }
            Cv2.ImWrite(ScreenPath(script, name), picture);
        }

        // A place on the screen is kept as a distance from the image's own
        // corner, so it moves with the image wherever the image is found.
        private static void Aim(RoiData roi, Point at)
        {
            roi.clickOffsetX = at.X - roi.x;
            roi.clickOffsetY = at.Y - roi.y;
        }

        private static RoiData.ReadArea Area(RoiData roi, string name, Rect box)
        {
            return new RoiData.ReadArea { name = name, x = box.X - roi.x, y = box.Y - roi.y, width = box.Width, height = box.Height };
        }

        private static bool CanRead(string area, Rect box)
        {
            if (string.IsNullOrWhiteSpace(area))
            {
                Console.WriteLine("a read area needs a name");
                return false;
            }
            if (box.Width <= 0 || box.Height <= 0)
            {
                Console.WriteLine($"read area '{area}' is empty [{box.Width}x{box.Height}]");
                return false;
            }
            return true;
        }

        // A new image: `box` cut from `picture`, which is the phone's whole
        // screen. The point to tap and the areas to read are places on that same
        // screen. An image already called `name` is replaced whole.
        public bool Add(string script, string name, Mat picture, Rect box, bool fixedLocation, Point? click, IReadOnlyList<(string Name, Rect Box)> areas)
        {
            if (!Scripts.IsName(name))
            {
                Console.WriteLine($"'{name}' cannot be an image's name: it has to be one word that can be a file's name");
                return false;
            }
            if (!CanCut(picture, box))
            {
                return false;
            }
            foreach (var (areaName, areaBox) in areas)
            {
                if (!CanRead(areaName, areaBox))
                {
                    return false;
                }
            }
            lock (_lock)
            {
                Cut(script, name, picture, box);
                Console.WriteLine($"ROI saved to {PicturePath(script, name)}");

                string path = FilePath(script);
                var saved = Read(path);
                bool existed = saved.ContainsKey(name);
                var roi = new RoiData { x = box.X, y = box.Y, width = box.Width, height = box.Height, fixedLocation = fixedLocation };
                if (click.HasValue)
                {
                    Aim(roi, click.Value);
                }
                foreach (var (areaName, areaBox) in areas)
                {
                    roi.readAreas.Add(Area(roi, areaName, areaBox));
                }
                saved[name] = roi;
                Console.WriteLine(existed ? $"Overwriting existing ROI: {name}" : $"Saved new ROI: {name}");
                Write(path, saved);
            }
            return true;
        }

        // The same image cut again, from another box. Its tap point and read
        // areas stay where they are on the screen.
        public bool SetBox(string script, string name, Mat picture, Rect box)
        {
            if (!CanCut(picture, box))
            {
                return false;
            }
            return Change(script, name, roi =>
            {
                Cut(script, name, picture, box);
                // where they are on the screen now, before the corner moves
                Point? click = null;
                if (roi.clickOffsetX.HasValue && roi.clickOffsetY.HasValue)
                {
                    click = new Point(roi.x + roi.clickOffsetX.Value, roi.y + roi.clickOffsetY.Value);
                }
                var places = roi.readAreas.Select(a => new Point(roi.x + a.x, roi.y + a.y)).ToList();
                roi.x = box.X;
                roi.y = box.Y;
                roi.width = box.Width;
                roi.height = box.Height;
                if (click.HasValue)
                {
                    Aim(roi, click.Value);
                }
                for (int i = 0; i < roi.readAreas.Count; i++)
                {
                    roi.readAreas[i].x = places[i].X - roi.x;
                    roi.readAreas[i].y = places[i].Y - roi.y;
                }
                Console.WriteLine($"'{name}' box redrawn to ({box.X},{box.Y}) [{box.Width}x{box.Height}]; template re-cropped");
                return true;
            });
        }

        public bool SetClickPoint(string script, string name, Point at)
        {
            return Change(script, name, roi =>
            {
                Aim(roi, at);
                Console.WriteLine($"'{name}' click point set at offset ({roi.clickOffsetX}, {roi.clickOffsetY})");
                return true;
            });
        }

        public bool AddReadArea(string script, string name, string area, Rect box)
        {
            if (!CanRead(area, box))
            {
                return false;
            }
            return Change(script, name, roi =>
            {
                if (roi.readAreas.Any(a => a.name == area))
                {
                    Console.WriteLine($"'{name}' already has a read area called '{area}' -- remove it first");
                    return false;
                }
                var added = Area(roi, area, box);
                roi.readAreas.Add(added);
                Console.WriteLine($"added read area '{area}' to '{name}' at offset ({added.x},{added.y}) [{added.width}x{added.height}]");
                return true;
            });
        }

        public bool RemoveReadArea(string script, string name, string area)
        {
            return Change(script, name, roi =>
            {
                if (roi.readAreas.RemoveAll(a => a.name == area) == 0)
                {
                    Console.WriteLine($"read area '{area}' not found on '{name}'");
                    return false;
                }
                Console.WriteLine($"removed read area '{area}' from '{name}'");
                return true;
            });
        }

        public bool ToggleFixed(string script, string name)
        {
            return Change(script, name, roi =>
            {
                roi.fixedLocation = !roi.fixedLocation;
                Console.WriteLine($"'{name}' fixedLocation = {roi.fixedLocation}");
                return true;
            });
        }

        public bool SetThreshold(string script, string name, double? value)
        {
            return Change(script, name, roi =>
            {
                roi.threshold = value;
                Console.WriteLine(value.HasValue
                    ? $"'{name}' threshold = {value.Value:F4}"
                    : $"'{name}' threshold cleared (global {RoiDetector.TemplateThreshold})");
                return true;
            });
        }

        public bool Remove(string script, string name)
        {
            lock (_lock)
            {
                string path = FilePath(script);
                var saved = Read(path);
                if (!saved.Remove(name))
                {
                    Console.WriteLine($"{script} has no image called '{name}'");
                    return false;
                }
                Write(path, saved);
                File.Delete(PicturePath(script, name));
                File.Delete(ScreenPath(script, name));
                Console.WriteLine($"Removed ROI '{name}'");
                return true;
            }
        }

        public bool Rename(string script, string oldName, string newName)
        {
            if (!Scripts.IsName(newName))
            {
                Console.WriteLine($"'{newName}' cannot be an image's name: it has to be one word that can be a file's name");
                return false;
            }
            lock (_lock)
            {
                string path = FilePath(script);
                var saved = Read(path);
                if (!saved.TryGetValue(oldName, out RoiData? roi))
                {
                    Console.WriteLine($"{script} has no image called '{oldName}'");
                    return false;
                }
                if (saved.ContainsKey(newName))
                {
                    Console.WriteLine($"ROI '{newName}' already exists; choose another name");
                    return false;
                }
                saved.Remove(oldName);
                saved[newName] = roi;
                if (File.Exists(PicturePath(script, oldName)))
                {
                    File.Move(PicturePath(script, oldName), PicturePath(script, newName));
                }
                if (File.Exists(ScreenPath(script, oldName)))
                {
                    File.Move(ScreenPath(script, oldName), ScreenPath(script, newName));
                }
                Write(path, saved);
                Console.WriteLine($"Renamed ROI '{oldName}' -> '{newName}'");
                return true;
            }
        }

        public void List(string script)
        {
            Dictionary<string, RoiData> saved;
            lock (_lock)
            {
                saved = Read(FilePath(script));
            }
            if (saved.Count == 0)
            {
                Console.WriteLine("No ROIs found");
                return;
            }
            Console.WriteLine($"\nAvailable ROIs ({saved.Count}):");
            Console.WriteLine("==========================================");
            foreach (var (name, roi) in saved)
            {
                Console.WriteLine($"  {name} [{roi.width}x{roi.height}]{(roi.fixedLocation ? " [fixed]" : "")}{(roi.clickOffsetX.HasValue ? $" [click@{roi.clickOffsetX},{roi.clickOffsetY}]" : "")}");
            }
            Console.WriteLine("==========================================\n");
        }
    }
}
