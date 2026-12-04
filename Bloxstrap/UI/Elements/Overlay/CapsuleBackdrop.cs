using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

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
        private readonly RectangleGeometry _clip = new();
        private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(33);

        private bool _enabled;
        private Bitmap? _captureBitmap;
        private WriteableBitmap? _frame;
        private Rectangle _lastBounds;
        private TimeSpan _lastFrameTime;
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

            if (_captureExcludedWindow != IntPtr.Zero)
                return;

            IntPtr handle = new WindowInteropHelper(_window).Handle;

            // Keep the overlay out of its own sample so it cannot leave trails as it moves.
            if (handle == IntPtr.Zero || !SetWindowDisplayAffinity(handle, WdaExcludeFromCapture))
            {
                _enabled = false;
                return;
            }

            _captureExcludedWindow = handle;
            CompositionTarget.Rendering += OnRendering;
        }

        private void StopCapture()
        {
            CompositionTarget.Rendering -= OnRendering;
            _image.Source = null;
            _frame = null;
            _captureBitmap?.Dispose();
            _captureBitmap = null;
            _lastBounds = Rectangle.Empty;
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

        private void OnRendering(object? sender, EventArgs e)
        {
            var renderTime = ((RenderingEventArgs)e).RenderingTime;
            if (renderTime == _lastFrameTime && _frame is not null)
                return;

            UpdateClip();
            var topLeft = _layer.PointToScreen(new Point());
            var bottomRight = _layer.PointToScreen(new Point(_layer.ActualWidth, _layer.ActualHeight));
            var bounds = Rectangle.FromLTRB((int)Math.Floor(topLeft.X), (int)Math.Floor(topLeft.Y),
                (int)Math.Ceiling(bottomRight.X), (int)Math.Ceiling(bottomRight.Y));
            if (bounds == _lastBounds && renderTime - _lastFrameTime < FrameInterval)
                return;

            _lastFrameTime = renderTime;
            _lastBounds = bounds;
            var capture = Rectangle.Intersect(bounds, System.Windows.Forms.SystemInformation.VirtualScreen);
            if (capture.Width <= 0 || capture.Height <= 0)
            {
                _layer.Visibility = Visibility.Hidden;
                return;
            }

            try
            {
                if (_captureBitmap is null || _captureBitmap.Size != bounds.Size)
                {
                    _captureBitmap?.Dispose();
                    _captureBitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
                    _frame = new WriteableBitmap(bounds.Width, bounds.Height, 96, 96, PixelFormats.Bgr32, null);
                }

                using (var graphics = Graphics.FromImage(_captureBitmap))
                {
                    if (capture != bounds)
                        graphics.Clear(System.Drawing.Color.Black);

                    var offset = new System.Drawing.Point(capture.X - bounds.X, capture.Y - bounds.Y);
                    graphics.CopyFromScreen(capture.Location, offset, capture.Size, CopyPixelOperation.SourceCopy);
                }

                var pixels = _captureBitmap.LockBits(new Rectangle(0, 0, bounds.Width, bounds.Height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                try
                {
                    _frame!.WritePixels(new Int32Rect(0, 0, pixels.Width, pixels.Height),
                        pixels.Scan0, pixels.Stride * pixels.Height, pixels.Stride);
                }
                finally
                {
                    _captureBitmap.UnlockBits(pixels);
                }

                _image.Width = _layer.ActualWidth;
                _image.Height = _layer.ActualHeight;
                _image.Source = _frame;
                _layer.Visibility = Visibility.Visible;
            }
            catch (ExternalException)
            {
                _layer.Visibility = Visibility.Hidden;
            }
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
    }
}
