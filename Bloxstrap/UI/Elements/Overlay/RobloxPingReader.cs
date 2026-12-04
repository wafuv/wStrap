using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Bloxstrap.UI.Elements.Overlay
{
    [SupportedOSPlatform("windows10.0.19041")]
    internal sealed class RobloxPingReader
    {
        private static readonly Regex Milliseconds = new(
            @"^(\d{1,5}(?:[.,]\d{1,3})?)\s*(?:ms|мс)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly OcrEngine? _english = OcrEngine.TryCreateFromLanguage(new Language("en-US"));
        private readonly OcrEngine? _russian = OcrEngine.TryCreateFromLanguage(new Language("ru-RU"));

        public async Task<int?> ReadAsync(IntPtr gameWindow)
        {
            if (gameWindow == IntPtr.Zero || GetForegroundWindow() != gameWindow ||
                !GetClientRect(gameWindow, out var client) || !ClientToScreen(gameWindow, out var origin))
                return null;

            // The Performance Stats bar is at the top of the game client.
            int bandHeight = Math.Min(client.Bottom, (int)Math.Ceiling(160 * GetDpiForWindow(gameWindow) / 96.0));
            var band = Rectangle.Intersect(
                new Rectangle(origin.X, origin.Y, client.Right, bandHeight),
                System.Windows.Forms.SystemInformation.VirtualScreen);
            if (band.Width <= 0 || band.Height <= 0)
                return null;

            try
            {
                using var frame = CaptureBand(band);
                if (_english is not null)
                {
                    var englishResult = await _english.RecognizeAsync(frame);
                    if (FindPing(englishResult) is int ping)
                        return ping;
                }

                return _russian is null ? null : FindPing(await _russian.RecognizeAsync(frame));
            }
            catch (ExternalException)
            {
                return null;
            }
        }

        private static SoftwareBitmap CaptureBand(Rectangle band)
        {
            // Double the text size for OCR on small or low-DPI Roblox windows.
            double scale = Math.Min(2, OcrEngine.MaxImageDimension / (double)band.Width);
            using var captured = new Bitmap(band.Width, band.Height, PixelFormat.Format32bppRgb);
            using (var graphics = Graphics.FromImage(captured))
                graphics.CopyFromScreen(band.Location, Point.Empty, band.Size, CopyPixelOperation.SourceCopy);

            int width = Math.Max(1, (int)Math.Floor(captured.Width * scale));
            int height = Math.Max(1, (int)Math.Round(captured.Height * scale));
            using var enlarged = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(enlarged))
                graphics.DrawImage(captured, new Rectangle(0, 0, width, height));

            var data = enlarged.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var bytes = new byte[data.Stride * height];
                Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
                using var writer = new DataWriter();
                writer.WriteBytes(bytes);
                return SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(), BitmapPixelFormat.Bgra8,
                    width, height, BitmapAlphaMode.Ignore);
            }
            finally
            {
                enlarged.UnlockBits(data);
            }
        }

        internal static int? FindPing(OcrResult result)
        {
            var words = result.Lines.SelectMany(line => line.Words).ToArray();
            for (int labelIndex = 0; labelIndex < words.Length; labelIndex++)
            {
                var label = words[labelIndex];
                string caption = label.Text.TrimEnd(':').ToUpperInvariant();
                bool isNetworkPing = caption == "NETWORKPING" ||
                    (caption == "NETWORK" && labelIndex + 1 < words.Length &&
                     words[labelIndex + 1].Text.TrimEnd(':').Equals("Ping", StringComparison.OrdinalIgnoreCase) &&
                     OnSameRow(label, words[labelIndex + 1]) &&
                     words[labelIndex + 1].BoundingRect.X - label.BoundingRect.Right <= label.BoundingRect.Height);

                if (!isNetworkPing)
                {
                    if (caption is not ("PING" or "ПИНГ" or "ЗАДЕРЖКА"))
                        continue;

                    // A generic "Ping" caption also appears in some games. Require a Roblox stats heading nearby.
                    if (!words.Any(word => (word.Text.ToUpperInvariant() is "CPU" or "GPU" or "ЦП" or "ГП") &&
                        word.BoundingRect.X < label.BoundingRect.X &&
                        Math.Abs(word.BoundingRect.Y - label.BoundingRect.Y) <= Math.Max(36, label.BoundingRect.Height * 2)))
                        continue;
                }

                double bestDistance = double.PositiveInfinity;
                int? best = null;
                for (int i = 0; i < words.Length; i++)
                {
                    var word = words[i];
                    if (word.BoundingRect.Y < label.BoundingRect.Y + label.BoundingRect.Height / 2 ||
                        word.BoundingRect.Y - label.BoundingRect.Bottom > Math.Max(80, label.BoundingRect.Height * 5))
                        continue;

                    double distance = Math.Abs(word.BoundingRect.X - label.BoundingRect.X);
                    if (distance > Math.Max(30, label.BoundingRect.Width) || distance >= bestDistance)
                        continue;

                    var match = Milliseconds.Match(word.Text);
                    if (!match.Success && i + 1 < words.Length)
                    {
                        var unit = words[i + 1];
                        if (OnSameRow(word, unit) && unit.BoundingRect.X - word.BoundingRect.Right <= word.BoundingRect.Height)
                            match = Milliseconds.Match(word.Text + unit.Text);
                    }

                    if (match.Success && double.TryParse(match.Groups[1].Value.Replace(',', '.'),
                        NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double milliseconds))
                    {
                        best = (int)Math.Round(milliseconds);
                        bestDistance = distance;
                    }
                }

                if (best is not null)
                    return best;
            }

            return null;
        }

        private static bool OnSameRow(OcrWord first, OcrWord second) =>
            Math.Abs(first.BoundingRect.Y - second.BoundingRect.Y) <= first.BoundingRect.Height / 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct ClientRect
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ScreenPoint
        {
            public int X, Y;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetClientRect(IntPtr hwnd, out ClientRect rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ClientToScreen(IntPtr hwnd, out ScreenPoint point);
    }
}
