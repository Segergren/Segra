using Segra.Backend.App;
using Segra.Backend.Core.Models;
using Segra.Backend.Recorder;
#if WINDOWS
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
#endif

namespace Segra.Backend.Media
{
    // Captures one frame of the session being recorded for the live session card
    internal static class LiveThumbnailService
    {
        private const int Width = 960;
        private const int BlackPixelThreshold = 20;

        private static readonly object _lock = new();
        private static string? _filePath;
        private static byte[]? _jpeg;

        public static void OnRecordingStarted(Recording recording)
        {
            if (recording.FilePath is not string filePath)
                return;

            lock (_lock)
            {
                _filePath = filePath;
                _jpeg = null;
            }
            _ = Task.Run(() => CaptureLoop(recording, filePath));
        }

        public static byte[]? Get(string filePath)
        {
            lock (_lock)
                return _filePath != null && LiveMp4.SamePath(_filePath, filePath) ? _jpeg : null;
        }

        private static async Task CaptureLoop(Recording recording, string filePath)
        {
            // A black loading screen is retried every 500 ms for the first 10 s, then every 5 s
            for (int attempt = 0; ReferenceEquals(AppState.Instance.Recording, recording); attempt++)
            {
                byte[]? jpeg = await TryCapture(filePath);
                if (jpeg != null)
                {
                    lock (_lock)
                    {
                        if (_filePath == null || !LiveMp4.SamePath(_filePath, filePath))
                            return;
                        _jpeg = jpeg;
                    }
                    await MessageService.SendFrontendMessage("LiveThumbnailReady", new { filePath });
                    return;
                }
                await Task.Delay(attempt < 20 ? 500 : 5000);
            }
        }

#if WINDOWS
        private static Task<byte[]?> TryCapture(string filePath)
        {
            var screenshot = OBSService.TakeCanvasScreenshot();
            if (screenshot == null || IsBlack(screenshot.Pixels))
                return Task.FromResult<byte[]?>(null);

            try
            {
                return Task.FromResult<byte[]?>(EncodeJpeg(screenshot.Pixels, (int)screenshot.Width, (int)screenshot.Height));
            }
            catch
            {
                return Task.FromResult<byte[]?>(null);
            }
        }

        // True when no sampled pixel is brighter than near-black
        private static bool IsBlack(byte[] bgra)
        {
            for (int i = 0; i + 3 < bgra.Length; i += 4 * 7)
            {
                if (0.114 * bgra[i] + 0.587 * bgra[i + 1] + 0.299 * bgra[i + 2] > BlackPixelThreshold)
                    return false;
            }
            return true;
        }

        private static readonly ImageCodecInfo _jpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.MimeType == "image/jpeg");

        private static byte[] EncodeJpeg(byte[] bgra, int width, int height)
        {
            using var source = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            var data = source.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                for (int y = 0; y < height; y++)
                    Marshal.Copy(bgra, y * width * 4, data.Scan0 + y * data.Stride, width * 4);
            }
            finally
            {
                source.UnlockBits(data);
            }

            int targetWidth = Math.Min(Width, width);
            int targetHeight = Math.Max(1, (int)Math.Round(height * (double)targetWidth / width));
            using var scaled = new Bitmap(targetWidth, targetHeight, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(scaled))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(source, 0, 0, targetWidth, targetHeight);
            }

            using var ms = new MemoryStream();
            using var encoderParams = new EncoderParameters(1);
            encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, 85L);
            scaled.Save(ms, _jpegCodec, encoderParams);
            return ms.ToArray();
        }
#else
        // No GDI+ off Windows, so the frame is read back from the file being written
        private static async Task<byte[]?> TryCapture(string filePath)
        {
            TimeSpan complete;
            try
            {
                complete = LiveMp4.Build(filePath).Duration;
            }
            catch (InvalidDataException)
            {
                return null;
            }

            try
            {
                // Seeking past the fully written fragments lands on the partial tail, which does not decode
                return await FFmpegService.GenerateLiveThumbnail(filePath, Math.Max(0, complete.TotalSeconds - 1), Width);
            }
            catch (Exception)
            {
                return null;
            }
        }
#endif
    }
}
