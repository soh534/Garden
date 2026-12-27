using OpenCvSharp;
using System.Diagnostics;

namespace Garden
{
    // The phone's screen at a moment someone names, when it is not the screen
    // as it is now: a saved picture, or one frame of a recording (a segment of
    // the video ring, or any file ffmpeg reads). A recording's frame is asked
    // for in the pixel layout the live view is decoded to, so what is cut from
    // it is cut from what the bot's looks see.
    internal static class Picture
    {
        // Null, with `problem` saying why, when there is no such picture.
        // `frame` counts a recording's frames from 0; null means `path` is a
        // picture file.
        public static Mat? Load(string path, int? frame, out string problem)
        {
            problem = "";
            if (!File.Exists(path))
            {
                problem = $"there is no file {path}";
                return null;
            }
            if (frame == null)
            {
                Mat picture = Cv2.ImRead(path, ImreadModes.Color);
                if (picture.Empty())
                {
                    picture.Dispose();
                    problem = $"{path} is not a picture (for one frame of a recording: from <file> frame <n>)";
                    return null;
                }
                return picture;
            }

            byte[] bmp;
            string said;
            try
            {
                using var ffmpeg = new Process();
                ffmpeg.StartInfo.FileName = "ffmpeg";
                ffmpeg.StartInfo.Arguments = $"-loglevel error -i \"{path}\" -vf \"select=eq(n\\,{frame.Value})\" -frames:v 1 -c:v bmp -pix_fmt bgr24 -f image2pipe pipe:1";
                ffmpeg.StartInfo.RedirectStandardOutput = true;
                ffmpeg.StartInfo.RedirectStandardError = true;
                ffmpeg.StartInfo.UseShellExecute = false;
                ffmpeg.StartInfo.CreateNoWindow = true;
                ffmpeg.Start();
                Task<string> errors = ffmpeg.StandardError.ReadToEndAsync();
                using var bytes = new MemoryStream();
                ffmpeg.StandardOutput.BaseStream.CopyTo(bytes);
                ffmpeg.WaitForExit();
                bmp = bytes.ToArray();
                said = errors.Result.Trim();
            }
            catch (Exception ex)
            {
                problem = $"ffmpeg could not read {path}: {ex.Message}";
                return null;
            }
            if (bmp.Length == 0)
            {
                problem = said.Length > 0 ? $"ffmpeg could not read {path}: {said}" : $"{path} has no frame {frame.Value}";
                return null;
            }
            Mat decoded = Cv2.ImDecode(bmp, ImreadModes.Color);
            if (decoded.Empty())
            {
                decoded.Dispose();
                problem = $"frame {frame.Value} of {path} could not be decoded";
                return null;
            }
            return decoded;
        }
    }
}
