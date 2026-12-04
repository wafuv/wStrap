using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

using Image = System.Windows.Controls.Image;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using Point = System.Windows.Point;
using Rectangle = System.Drawing.Rectangle;

namespace Bloxstrap.UI.Elements.Overlay
{
    internal sealed class CapsuleBackdrop
    {
        private const uint WdaNone = 0;
        private const uint WdaExcludeFromCapture = 0x11;

        private readonly Window _window;
        private readonly Border _pill;
        private readonly Grid _layer;
        private readonly Image _image;
        private readonly DispatcherTimer _timer;
        private readonly RectangleGeometry _clip = new();
        private bool _enabled;
        private IntPtr _captureExcludedWindow;

        public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);

        public bool Enabled
        {
            get => _enabled;
            set
            {
                _enabled = value && IsSupported;
                UpdateCapture();
            }
        }

        public CapsuleBackdrop(Window window, Border pill, Grid layer, Image image)
        {
            _window = window;
            _pill = pill;
            _layer = layer;
            _image = image;
            _layer.Clip = _clip;
            _layer.SizeChanged += (_, _) => UpdateClip();

            _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(125) };
            _timer.Tick += (_, _) => RefreshBackdrop();

            _window.IsVisibleChanged += (_, _) => UpdateCapture();
            _window.Closed += (_, _) => StopCapture();
        }

        private void UpdateCapture()
        {
            if (!_enabled || !_window.IsVisible)
            {
                StopCapture();
                return;
            }

            if (_timer.IsEnabled)
                return;

            IntPtr handle = new WindowInteropHelper(_window).Handle;

            // Keep the overlay out of its own sample so it cannot leave trails as it moves.
            if (handle == IntPtr.Zero || !SetWindowDisplayAffinity(handle, WdaExcludeFromCapture))
            {
                _enabled = false;
                return;
            }

            _captureExcludedWindow = handle;
            _timer.Start();
        }

        private void StopCapture()
        {
            _timer.Stop();
            _image.Source = null;
            _layer.Visibility = Visibility.Hidden;

            if (_captureExcludedWindow != IntPtr.Zero)
            {
                SetWindowDisplayAffinity(_captureExcludedWindow, WdaNone);
                _captureExcludedWindow = IntPtr.Zero;
            }
        }

        private void UpdateClip()
        {
            _clip.Rect = new Rect(_layer.RenderSize);
            double radius = Math.Max(0, _pill.CornerRadius.TopLeft - _pill.BorderThickness.Left);
            _clip.RadiusX = radius;
            _clip.RadiusY = radius;
        }

        private void RefreshBackdrop()
        {
            UpdateClip();

            var topLeft = _layer.PointToScreen(new Point());
            var bottomRight = _layer.PointToScreen(new Point(_layer.ActualWidth, _layer.ActualHeight));
            var bounds = Rectangle.FromLTRB((int)Math.Floor(topLeft.X), (int)Math.Floor(topLeft.Y),
                (int)Math.Ceiling(bottomRight.X), (int)Math.Ceiling(bottomRight.Y));
            var capture = Rectangle.Intersect(bounds, System.Windows.Forms.SystemInformation.VirtualScreen);
            if (capture.Width <= 0 || capture.Height <= 0)
                return;

            try
            {
                using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    var offset = new System.Drawing.Point(capture.X - bounds.X, capture.Y - bounds.Y);
                    graphics.CopyFromScreen(capture.Location, offset, capture.Size, CopyPixelOperation.SourceCopy);
                }

                var pixels = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                try
                {
                    _image.Source = BitmapSource.Create(pixels.Width, pixels.Height, 96, 96, PixelFormats.Bgr32,
                        null, pixels.Scan0, pixels.Stride * pixels.Height, pixels.Stride);
                }
                finally
                {
                    bitmap.UnlockBits(pixels);
                }

                _layer.Visibility = Visibility.Visible;
            }
            catch (ExternalException)
            {
                _image.Source = null;
                _layer.Visibility = Visibility.Hidden;
            }
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
    }
}
