using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

using Bloxstrap.Integrations;
using Bloxstrap.UI.Elements.ContextMenu;
using Wpf.Ui.Common;

namespace Bloxstrap.UI.Elements.Overlay
{
    /// <summary>
    /// A small always-on-top draggable pill overlay shown while playing, in a minimal black and white Roblox style.
    /// Shows live server ping and session time. Left click opens the menu, right click opens server details.
    /// </summary>
    public partial class GameOverlayWindow : Window
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;

        private const double ClickThresholdPx = 6;

        private readonly Watcher _watcher;

        private readonly DispatcherTimer _timer;
        private readonly CapsuleBackdrop _backdrop;

        private bool _closedByUser = false;

        private CancellationTokenSource? _pingCancellation;

        private string? _gameName;
        private string? _serverRegion;

        private bool _expanded = false;
        private IntPtr _hwnd = IntPtr.Zero;
        private bool _collapseFinalized = true;
        private DispatcherTimer? _collapseFallback;

        private static GameOverlayWindow? _activeInstance;

        private readonly double _scale;

        private long _pingSum = 0;
        private int _pingCount = 0;
        private int? _lastLatency = null;
        private PingSource _pingSource;

        private readonly List<int> _pingHistory = new();

        private bool _monitorSubscribed;

        private ActivityWatcher? _activityWatcher => _watcher.ActivityWatcher;

        public GameOverlayWindow(Watcher watcher)
        {
            const string LOG_IDENT = "GameOverlayWindow";

            InitializeComponent();

            // never allow two overlay instances
            if (_activeInstance is not null)
                _activeInstance.ForceClose();

            _activeInstance = this;
            Closed += (_, _) =>
            {
                if (_activeInstance == this)
                    _activeInstance = null;
            };

            _watcher = watcher;

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => OnTimerTick();

            // pill darkness is user-configurable (blended towards black)
            byte shade = (byte)(0x14 * Math.Clamp((int)App.Settings.Prop.GameOverlayOpacity, 40, 240) / 200);
            OverlayBorder.Background = new SolidColorBrush(Color.FromRgb(shade, shade, shade));
            BlurTint.Background = new SolidColorBrush(Color.FromArgb(180, shade, shade, shade));
            _backdrop = new CapsuleBackdrop(this, OverlayBorder, BlurLayer, BlurImage);
            _backdrop.Enabled = App.Settings.Prop.GameOverlayBlur;

            // size setting scales the whole pill
            _scale = App.Settings.Prop.GameOverlaySize switch
            {
                GameOverlaySize.Small => 0.85,
                GameOverlaySize.Large => 1.2,
                _ => 1.0
            };
            OverlayBorder.LayoutTransform = new ScaleTransform(_scale, _scale);

            // super-mini mode: ping only, no icon and no clock

            if (App.Settings.Prop.GameOverlaySuperMini)
            {
                GameIcon.Visibility = Visibility.Collapsed;
                TimeText.Visibility = Visibility.Collapsed;
            }

            if (App.Settings.Prop.GameOverlayShowClock)
                ClockText.Visibility = Visibility.Visible;

            UpdateTimerText();

            SubscribeMonitorStats();

            if (_activityWatcher is not null)
            {
                _activityWatcher.OnGameJoin += (_, _) => Dispatcher.Invoke(() =>
                {
                    if (_closedByUser)
                        return;

                    RefreshGameInfo();
                    StartPinging();
                    _timer.Start();
                    UpdateRejoinButton();
                    Show();
                });

                // keep the pill visible after leaving a game, so it can be used to rejoin
                _activityWatcher.OnGameLeave += (_, _) => Dispatcher.Invoke(() =>
                {
                    StopPinging();
                    _timer.Stop();
                    UpdateRejoinButton();
                });
            }
            else
            {
                App.Logger.WriteLine(LOG_IDENT, "No activity watcher, overlay will stay hidden");
            }

            SetDefaultPosition();

            App.Logger.WriteLine(LOG_IDENT, "Overlay initialized");
        }

        private void Window_SourceInitialized(object? sender, EventArgs e)
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            IntPtr hwnd = _hwnd;

            // hide from the alt-tab switcher and stop the overlay from stealing focus
            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);

            TryRoundCorners(hwnd);
        }

        private void OnTimerTick()
        {
            UpdateTimerText();
            CheckAutoHide();

            if (ClockText.Visibility == Visibility.Visible)
                ClockText.Text = DateTime.Now.ToString("HH:mm");

            if (_expanded && DateTime.Now.Second == 0)
                UpdateRemindersPanel();
        }

        private void CheckAutoHide()
        {
            if (!App.Settings.Prop.GameOverlayAutoHide || _hwnd == IntPtr.Zero)
                return;

            bool minimized = IsIconic(_watcher.RobloxWindowHandle);

            if (minimized && IsVisible)
                Hide();
            else if (!minimized && !IsVisible && !_closedByUser)
                Show();
        }

        private void TryRoundCorners(IntPtr hwnd)
        {
            int preference = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
        }

        private void SetDefaultPosition()
        {
            string? saved = App.State.Prop.GameOverlayPosition;

            if (!String.IsNullOrEmpty(saved))
            {
                string[] parts = saved.Split(',');

                if (parts.Length == 2 &&
                    double.TryParse(parts[0], out double left) &&
                    double.TryParse(parts[1], out double top))
                {
                    // make sure the saved position is still on screen
                    if (left >= SystemParameters.VirtualScreenLeft && left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth &&
                        top >= SystemParameters.VirtualScreenTop && top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight)
                    {
                        Left = left;
                        Top = top;
                        return;
                    }
                }
            }

            // default to top-center of the work area, centered on the pill
            Left = SystemParameters.WorkArea.Left + (SystemParameters.WorkArea.Width - CompactWidth * _scale) / 2;
            Top = SystemParameters.WorkArea.Top + 12;
        }

        /// <summary>
        /// Live enable/disable from the tray menu and quick menu.
        /// </summary>
        public void SetEnabled(bool enabled)
        {
            if (enabled)
            {
                _closedByUser = false;

                if (_activityWatcher?.InGame == true)
                {
                    RefreshGameInfo();
                    StartPinging();
                    _timer.Start();
                }
                else
                {
                    GameIcon.Visibility = Visibility.Collapsed;
                    GameIcon.Source = null;
                    UpdatePingDisplay(null);
                }

                UpdateTimerText();
                Show();
            }
            else
            {
                _closedByUser = true;
                StopPinging();
                _timer.Stop();
                ResetToCompact();
                Hide();
            }
        }

        private void RefreshGameInfo()
        {
            if (_activityWatcher is null)
                return;

            ActivityData data = _activityWatcher.Data;

            GameIcon.Visibility = Visibility.Collapsed;
            GameIcon.Source = null;
            _gameName = "Roblox";
            _serverRegion = null;
            UpdateTooltip();

            UpdateTimerText();

            if (data.UniverseId == 0)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    UniverseDetails? details = UniverseDetails.LoadFromCache(data.UniverseId);

                    if (details is null)
                    {
                        await UniverseDetails.FetchSingle(data.UniverseId);
                        details = UniverseDetails.LoadFromCache(data.UniverseId);
                    }

                    if (details is null)
                        return;

                    Dispatcher.Invoke(() =>
                    {
                        _gameName = details.Data.Name;

                        if (!String.IsNullOrEmpty(details.Thumbnail.ImageUrl))
                            LoadGameIcon(details.Thumbnail.ImageUrl);

                        UpdateTooltip();
                    });
                }
                catch (Exception ex)
                {
                    App.Logger.WriteException("GameOverlayWindow::RefreshGameInfo", ex);
                }
            });

            // server region, shown on the pill and in the tooltip
            _ = Task.Run(async () =>
            {
                try
                {
                    string? region = await data.QueryServerLocation();

                    Dispatcher.Invoke(() =>
                    {
                        _serverRegion = region;
                        UpdateTooltip();

                        string shortRegion = region?.Split(',').LastOrDefault()?.Trim() ?? "";

                        if (String.IsNullOrEmpty(shortRegion))
                        {
                            ExpRegionText.Visibility = Visibility.Collapsed;
                            return;
                        }

                        if (shortRegion.Length > 10)
                            shortRegion = shortRegion[..9] + "…";

                        ExpRegionText.Text = "· " + shortRegion;
                        ExpRegionText.Visibility = Visibility.Visible;
                    });
                }
                catch (Exception ex)
                {
                    App.Logger.WriteException("GameOverlayWindow::RefreshGameInfo", ex);
                }
            });
        }

        private void UpdateTooltip()
        {
            string tooltip = _gameName ?? "Roblox";

            if (!String.IsNullOrEmpty(_serverRegion))
                tooltip += $"\n{_serverRegion}";

            if (App.Statistics.Prop.DailySeconds.TryGetValue(DateTime.Now.ToString("yyyy-MM-dd"), out long todaySeconds) && todaySeconds > 0)
                tooltip += $"\n{string.Format(Strings.Menu_Integrations_GameOverlay_Today, Bloxstrap.UI.ViewModels.Settings.GamesViewModel.FormatPlaytime(todaySeconds))}";

            if (_pingCount > 0)
                tooltip += $"\n{string.Format(Strings.Menu_Integrations_GameOverlay_AvgPing, _pingSum / _pingCount)}";

            tooltip += $"\n{Strings.Menu_Integrations_GameOverlay_RejoinHint}";

            ToolTip = tooltip;
        }

        private ActivityData? GetLastServer()
        {
            if (_activityWatcher is { InGame: true, Data: { PlaceId: > 0 } currentServer })
                return currentServer;

            // Joined sessions are stored newest first.
            return _activityWatcher?.History.Find(activity => activity.PlaceId > 0);
        }

        private void UpdateRejoinButton() => RejoinButton.IsEnabled = GetLastServer() is not null;

        private void RejoinLastServer()
        {
            const string LOG_IDENT = "GameOverlayWindow::RejoinLastServer";

            ActivityData? activity = GetLastServer();
            if (activity is null)
                return;
            string deeplink = activity.GetInviteDeeplink(false, true);

            App.Logger.WriteLine(LOG_IDENT, $"Rejoining last server (placeId={activity.PlaceId})");

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = deeplink,
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private void ShowServerInformation()
        {
            var window = new ServerInformation(_watcher);
            window.ShowDialog();
        }

        private void LoadGameIcon(string url)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    byte[] bytes = await App.HttpClient.GetByteArrayAsync(url);

                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.StreamSource = new MemoryStream(bytes);
                    image.EndInit();
                    image.Freeze();

                    Dispatcher.Invoke(() =>
                    {
                        GameIcon.Source = image;
                        GameIcon.Visibility = Visibility.Visible;
                    });
                }
                catch (Exception ex)
                {
                    App.Logger.WriteException("GameOverlayWindow::LoadGameIcon", ex);
                }
            });
        }

        private void UpdateTimerText()
        {
            string text = "0:00";

            if (_activityWatcher is not null)
            {
                DateTime joined = _activityWatcher.Data.RootActivity?.TimeJoined ?? _activityWatcher.Data.TimeJoined;

                if (joined != default)
                {
                    TimeSpan elapsed = DateTime.Now - joined;

                    text = elapsed.TotalHours >= 1
                        ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}"
                        : $"{elapsed.Minutes}:{elapsed.Seconds:D2}";
                }
            }

            TimeText.Text = text;
            ExpTimeText.Text = text;
        }

        private void SavePosition()
        {
            App.State.Prop.GameOverlayPosition = $"{Left:0},{Top:0}";
            App.State.Save();
        }

        private void Window_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_expanded && !IsInsideActionRow(e.OriginalSource as DependencyObject))
            {
                e.Handled = true;
                CollapseMenu();
            }
        }

        private void Window_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_expanded)
                return;

            // remember where the drag started so we can tell a click from a drag
            Point origin = e.GetPosition(this);
            Point screenOrigin = PointToScreen(origin);

            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // can be thrown if the mouse button was released before DragMove ran, safe to ignore
                return;
            }

            // DragMove returns once the button is released
            Point end = new(System.Windows.Forms.Cursor.Position.X, System.Windows.Forms.Cursor.Position.Y);
            double delta = Math.Abs(end.X - screenOrigin.X) + Math.Abs(end.Y - screenOrigin.Y);

            SavePosition();

            if (delta < ClickThresholdPx)
                ExpandMenu();
        }

        private bool IsInsideActionRow(DependencyObject? source)
        {
            while (source is not null)
            {
                if (source == CollapseButton || source == RejoinButton || source == BlurToggle || source == ScreenshotRow || source == CopyInviteRow ||
                    source == InfoRow || source == RestartRow ||
                    source == OverlayToggle || source == StatisticsToggle ||
                    source == WatchdogToggle || source == RejoinToggle ||
                    source == RobuxInput || source == RemindersPanel || source is System.Windows.Controls.Primitives.ScrollBar)
                    return true;

                source = source is FrameworkContentElement content ? content.Parent : VisualTreeHelper.GetParent(source);
            }

            return false;
        }

        #region Expand / collapse

        private const double CompactWidth = 172;
        private const double CompactHeight = 40;
        private const double ExpandedWidth = 232;
        private const double ExpandedHeight = 330;

        private void ExpandMenu()
        {
            if (_expanded)
                return;

            _expanded = true;

            OverlayToggle.IsChecked = App.Settings.Prop.EnableGameOverlay;
            StatisticsToggle.IsChecked = App.Settings.Prop.EnableGameStatistics;
            WatchdogToggle.IsChecked = App.Settings.Prop.GameOverlayWatchdog;
            RejoinToggle.IsChecked = App.Settings.Prop.GameOverlayAutoRejoin;

            UpdateMonitorStats();
            UpdateRemindersPanel();

            UpdateRejoinButton();
            BlurToggle.IsChecked = _backdrop.Enabled;
            BlurToggle.IsEnabled = CapsuleBackdrop.IsSupported;

            CompactPanel.Visibility = Visibility.Collapsed;
            ExpandedPanel.Visibility = Visibility.Visible;
            ExpandedPanel.ScrollToTop();

            // The border is scaled by a LayoutTransform. Size the scrolling menu within the current work area.
            var screen = System.Windows.Forms.Screen.FromHandle(_hwnd);
            var workArea = screen.WorkingArea;
            var topLeft = PointFromScreen(new Point(workArea.Left, workArea.Top));
            var bottomRight = PointFromScreen(new Point(workArea.Right, workArea.Bottom));
            double maxHeight = Math.Max(1, (bottomRight.Y - topLeft.Y - 8) / _scale);
            double targetWidth = ExpandedWidth;
            ExpandedPanel.Measure(new Size(ExpandedWidth - OverlayBorder.BorderThickness.Left - OverlayBorder.BorderThickness.Right,
                double.PositiveInfinity));
            double targetHeight = Math.Min(maxHeight, Math.Clamp(Math.Ceiling(ExpandedPanel.DesiredSize.Height + 4), ExpandedHeight, 660));
            double visualWidth = Math.Round(targetWidth * _scale);
            double visualHeight = Math.Round(targetHeight * _scale);

            // a collapse that is still running must not shrink the menu we are opening now
            _collapseFallback?.Stop();
            _collapseFinalized = true;

            // keep the expanded menu on screen
            if (bottomRight.Y < visualHeight + 4)
                Top += bottomRight.Y - visualHeight - 4;

            if (bottomRight.X < visualWidth + 4)
                Left += bottomRight.X - visualWidth - 4;

            // a little overshoot gives the expansion a springy feel
            var ease = new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut };
            var duration = TimeSpan.FromMilliseconds(300);

            OverlayBorder.BeginAnimation(WidthProperty, new DoubleAnimation(OverlayBorder.ActualWidth, targetWidth, duration) { EasingFunction = ease });
            OverlayBorder.BeginAnimation(HeightProperty, new DoubleAnimation(OverlayBorder.ActualHeight, targetHeight, duration) { EasingFunction = ease });

            OverlayBorder.CornerRadius = new CornerRadius(16);

            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, DrawPingChart);

            // stagger the menu rows in
            UIElement[] rows = { ScreenshotRow, CopyInviteRow, InfoRow, RestartRow, OverlayToggleRow, StatisticsToggleRow };

            for (int i = 0; i < rows.Length; i++)
            {
                var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)) { BeginTime = TimeSpan.FromMilliseconds(110 + i * 32) };
                rows[i].BeginAnimation(OpacityProperty, anim);
            }
        }

        private void CollapseMenu()
        {
            if (!_expanded)
                return;

            _expanded = false;
            _collapseFinalized = false;

            // swap panels right away so the compact pill is always in a known state
            ExpandedPanel.Visibility = Visibility.Collapsed;
            CompactPanel.Visibility = Visibility.Visible;
            OverlayBorder.CornerRadius = new CornerRadius(12);

            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var duration = TimeSpan.FromMilliseconds(200);

            // animate the pill itself - the window is SizeToContent and follows it
            var widthAnim = new DoubleAnimation(OverlayBorder.ActualWidth, CompactWidth, duration) { EasingFunction = ease };
            var heightAnim = new DoubleAnimation(OverlayBorder.ActualHeight, CompactHeight, duration) { EasingFunction = ease };

            heightAnim.Completed += (_, _) => FinishCollapse();

            OverlayBorder.BeginAnimation(WidthProperty, widthAnim);
            OverlayBorder.BeginAnimation(HeightProperty, heightAnim);

            // safety net in case the completed callback never fires
            _collapseFallback?.Stop();
            _collapseFallback = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
            _collapseFallback.Tick += (_, _) =>
            {
                _collapseFallback?.Stop();
                FinishCollapse();
            };
            _collapseFallback.Start();
        }

        private void FinishCollapse()
        {
            // already done, or the menu was opened again while the collapse was running
            if (_collapseFinalized || _expanded)
                return;

            _collapseFinalized = true;
            _collapseFallback?.Stop();

            // drop every animation so nothing keeps holding the old size, then set the exact pill size
            OverlayBorder.BeginAnimation(WidthProperty, null);
            OverlayBorder.BeginAnimation(HeightProperty, null);
            OverlayBorder.Width = CompactWidth;
            OverlayBorder.Height = CompactHeight;
            OverlayBorder.CornerRadius = new CornerRadius(12);

            SavePosition();
        }

        /// <summary>
        /// Instantly returns to the compact pill without animation.
        /// </summary>
        private void ResetToCompact()
        {
            _collapseFallback?.Stop();
            _expanded = false;
            _collapseFinalized = true;

            ExpandedPanel.Visibility = Visibility.Collapsed;
            CompactPanel.Visibility = Visibility.Visible;

            OverlayBorder.BeginAnimation(WidthProperty, null);
            OverlayBorder.BeginAnimation(HeightProperty, null);
            OverlayBorder.Width = CompactWidth;
            OverlayBorder.Height = CompactHeight;
            OverlayBorder.CornerRadius = new CornerRadius(12);
        }

        private void ForceClose()
        {
            _closedByUser = true;
            StopPinging();
            _timer.Stop();
            Close();
        }

        #endregion

        #region Expanded menu actions

        private void CollapseButton_Click(object sender, RoutedEventArgs e) => CollapseMenu();

        private void RejoinButton_Click(object sender, RoutedEventArgs e)
        {
            CollapseMenu();
            RejoinLastServer();
        }

        private void BlurToggle_Click(object sender, RoutedEventArgs e)
        {
            _backdrop.Enabled = BlurToggle.IsChecked == true;
            BlurToggle.IsChecked = _backdrop.Enabled;
            App.Settings.Prop.GameOverlayBlur = _backdrop.Enabled;
            App.Settings.Save();
        }

        private void RestartRow_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            CollapseMenu();

            MessageBoxResult result = Frontend.ShowMessageBox(
                Strings.ContextMenu_RestartRobloxMessage,
                MessageBoxImage.Warning,
                MessageBoxButton.YesNo
            );

            if (result != MessageBoxResult.Yes)
                return;

            _watcher.RestartRoblox();
        }

        private void InfoRow_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            CollapseMenu();
            ShowServerInformation();
        }

        private void ScreenshotRow_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            CollapseMenu();

            bool bufferOnly = App.Settings.Prop.ScreenshotBufferOnly;

            _ = Task.Run(() =>
            {
                var (path, bitmap) = Bloxstrap.Utility.GameScreenshot.Capture(_watcher.RobloxWindowHandle, saveToFile: !bufferOnly);

                Dispatcher.Invoke(() =>
                {
                    if (path is null && bitmap is null)
                    {
                        _watcher.ShowAlert("wStrap", Strings.Menu_Integrations_GameOverlay_ScreenshotFailed, 5);
                        return;
                    }

                    try
                    {
                        var image = bitmap ?? new System.Drawing.Bitmap(path!);
                        System.Windows.Clipboard.SetDataObject(image, true);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteException("GameOverlayWindow::ScreenshotRow_Click", ex);
                    }

                    if (bufferOnly)
                        _watcher.ShowAlert("wStrap", Strings.Overlay_Menu_ScreenshotCopied, 5);
                    else
                        _watcher.ShowAlert("wStrap", string.Format(Strings.Menu_Integrations_GameOverlay_ScreenshotSaved, path), 6);
                });
            });
        }

        private void CopyInviteRow_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            CollapseMenu();

            if (_activityWatcher is null)
                return;

            ActivityData? activity = _activityWatcher.InGame ? _activityWatcher.Data : _activityWatcher.History.FirstOrDefault();

            if (activity is null || activity.PlaceId == 0)
                return;

            try
            {
                System.Windows.Clipboard.SetDataObject(activity.GetInviteDeeplink());
            }
            catch (Exception ex)
            {
                App.Logger.WriteException("GameOverlayWindow::CopyInviteRow_Click", ex);
            }
        }

        private void OverlayToggle_Click(object sender, RoutedEventArgs e)
        {
            bool enabled = OverlayToggle.IsChecked == true;

            App.Settings.Prop.EnableGameOverlay = enabled;
            App.Settings.Save();

            // the overlay window only exists if the setting was on when the watcher started
            if (enabled && _watcher.Overlay is null && _activityWatcher is not null)
                _watcher.Overlay = new GameOverlayWindow(_watcher);

            _watcher.Overlay?.SetEnabled(enabled);
        }

        private void StatisticsToggle_Click(object sender, RoutedEventArgs e)
        {
            bool enabled = StatisticsToggle.IsChecked == true;

            App.Settings.Prop.EnableGameStatistics = enabled;
            App.Settings.Save();

            if (enabled && _watcher.StatisticsTracker is null && _activityWatcher is not null)
                _watcher.StatisticsTracker = new StatisticsTracker(_activityWatcher);

            if (_watcher.StatisticsTracker is not null)
                _watcher.StatisticsTracker.Enabled = enabled;
        }

        private void WatchdogToggle_Click(object sender, RoutedEventArgs e)
        {
            bool enabled = WatchdogToggle.IsChecked == true;

            App.Settings.Prop.GameOverlayWatchdog = enabled;
            App.Settings.Save();

            _watcher.EnsureRobloxMonitor();
            SubscribeMonitorStats();
        }

        private void RejoinToggle_Click(object sender, RoutedEventArgs e)
        {
            bool enabled = RejoinToggle.IsChecked == true;

            App.Settings.Prop.GameOverlayAutoRejoin = enabled;
            App.Settings.Save();

            _watcher.EnsureRobloxMonitor();
            SubscribeMonitorStats();
        }

        private void RobuxInput_TextChanged(object sender, TextChangedEventArgs e)
        {
            string clean = RobuxInput.Text.Trim().Replace(" ", "").Replace(",", "");

            if (!double.TryParse(clean, out double robux) || robux <= 0)
            {
                MenuUsdText.Text = "";
                MenuRubText.Text = "";
                return;
            }

            double usd = robux * App.Settings.Prop.RobuxUsdRate;
            double rub = robux * App.Settings.Prop.RobuxRubRate;

            MenuUsdText.Text = $"${usd:0.00}";
            MenuRubText.Text = $"{rub:0} \u20BD";
        }

        private void SubscribeMonitorStats()
        {
            if (_watcher.RobloxMonitor is null || _monitorSubscribed)
                return;

            _monitorSubscribed = true;
            _watcher.RobloxMonitor.StatsUpdated += (_, _) => Dispatcher.Invoke(UpdateMonitorStats, DispatcherPriority.Background);
            UpdateMonitorStats();
        }

        private void UpdateMonitorStats()
        {
            var monitor = _watcher.RobloxMonitor;

            if (monitor is null)
            {
                MenuMemText.Text = "\u2014";
                MenuCpuText.Text = "\u2014";
                MenuNetText.Text = "\u2014";
                return;
            }

            if (!string.IsNullOrEmpty(monitor.ClientVersion))
                MenuVersionText.Text = monitor.ClientVersion;

            MenuMemText.Text = $"{monitor.MemoryMb:0} MB";
            MenuCpuText.Text = $"{monitor.CpuPercent}%";
            MenuNetText.Text = monitor.IoSpeedMbps >= 1
                ? $"{monitor.IoSpeedMbps:0.0} MB/s"
                : $"{monitor.IoSpeedMbps * 1024:0} KB/s";
        }

        private void UpdateRemindersPanel()
        {
            RemindersPanel.Children.Clear();

            var reminders = App.Settings.Prop.Reminders;

            if (!App.Settings.Prop.RemindersEnabled || reminders.Count == 0)
            {
                var empty = new TextBlock
                {
                    Text = Strings.Overlay_Menu_NoReminders,
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xB4, 0xFF, 0xFF, 0xFF)),
                };
                RemindersPanel.Children.Add(empty);
                return;
            }

            string today = DateTime.Now.ToString("yyyy-MM-dd");
            int nowMinutes = DateTime.Now.Hour * 60 + DateTime.Now.Minute;

            var due = reminders.Where(x =>
                TimeSpan.TryParse(x.Time, out var ts) &&
                x.LastDone != today &&
                Math.Abs(nowMinutes - ts.TotalMinutes) <= 30
            ).ToList();

            foreach (var reminder in due)
            {
                var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var text = new TextBlock
                {
                    Text = $"{reminder.Time}  {reminder.Text}",
                    FontSize = 12,
                    FontFamily = new System.Windows.Media.FontFamily("Inter"),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6)),
                };
                Grid.SetColumn(text, 0);
                row.Children.Add(text);

                var done = new TextBlock
                {
                    Text = Strings.Overlay_Menu_Done,
                    FontSize = 11,
                    FontFamily = new System.Windows.Media.FontFamily("Inter"),
                    Foreground = new SolidColorBrush(Color.FromRgb(0x4F, 0x8C, 0xFF)),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 2, 0, 2),
                    Padding = new Thickness(4, 2, 4, 2),
                    Background = new SolidColorBrush(Color.FromArgb(0x28, 0x4F, 0x8C, 0xFF)),
                };
                done.MouseLeftButtonDown += (_, _) =>
                {
                    reminder.LastDone = DateTime.Now.ToString("yyyy-MM-dd");
                    App.Settings.Save();
                    UpdateRemindersPanel();
                };
                Grid.SetColumn(done, 1);
                row.Children.Add(done);

                RemindersPanel.Children.Add(row);
            }
        }

        private void DrawPingChart()
        {
            PingPolyline.Points.Clear();

            if (_pingHistory.Count < 2 || PingChart.ActualWidth <= 0)
                return;

            double width = PingChart.ActualWidth;
            double height = PingChart.ActualHeight > 0 ? PingChart.ActualHeight : 52;
            double max = Math.Max(80, _pingHistory.Max());

            for (int i = 0; i < _pingHistory.Count; i++)
            {
                double x = width * i / Math.Max(1, _pingHistory.Count - 1);
                double y = height - (height - 4) * (_pingHistory[i] / max) - 2;
                PingPolyline.Points.Add(new Point(Math.Round(x, 1), Math.Round(y, 1)));
            }
        }

        #endregion

        private void Window_MouseRightButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            ShowServerInformation();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            _closedByUser = true;
            StopPinging();
            _timer.Stop();
            Hide();
        }

        #region Server ping

        /// <summary>
        /// Updates the wifi icon, ping number and the compact circle's latency dot.
        /// </summary>
        private void UpdatePingDisplay(int? latency, bool isEstimate = false)
        {
            Color dotColor;

            if (latency is int l)
            {
                string display = !isEstimate ? $"{l} ms" : l == 0 ? "<1 ms" : $"≈{l} ms";
                PingText.Text = display;
                ExpPingText.Text = display;
                _pingHistory.Add(l);
                if (_pingHistory.Count > 48)
                    _pingHistory.RemoveAt(0);
                DrawPingChart();
                ExpWifiIcon.Opacity = 1;
                // note: the fluent glyphs are named backwards - Wifi124 is full signal, Wifi424 is one bar
                var symbol = l <= 50 ? SymbolRegular.Wifi124
                           : l <= 100 ? SymbolRegular.Wifi224
                           : l <= 200 ? SymbolRegular.Wifi324
                           : SymbolRegular.Wifi424;
                WifiIcon.Symbol = symbol;
                ExpWifiIcon.Symbol = symbol;
                dotColor = l <= 50 ? Color.FromRgb(76, 195, 138)
                         : l <= 100 ? Color.FromRgb(242, 199, 68)
                         : l <= 200 ? Color.FromRgb(233, 117, 72)
                         : Color.FromRgb(224, 108, 92);
            }
            else
            {
                PingText.Text = "—";
                ExpPingText.Text = "—";
                ExpWifiIcon.Opacity = 0.4;
                ExpWifiIcon.Symbol = SymbolRegular.WifiOff24;
                WifiIcon.Symbol = SymbolRegular.WifiOff24;
                dotColor = Color.FromRgb(128, 128, 128);
            }

            WifiIcon.Foreground = new SolidColorBrush(dotColor);
            WifiIcon.Opacity = 1;
        }

        private void StartPinging()
        {
            StopPinging();

            _pingCancellation = new CancellationTokenSource();
            var token = _pingCancellation.Token;
            var interval = TimeSpan.FromSeconds(Math.Max(1, App.Settings.Prop.GameOverlayPingInterval));
            var activity = _activityWatcher?.Data;
            _ = Task.Run(() => ReadPingLoopAsync(activity, interval, token));
        }

        private void StopPinging()
        {
            _pingCancellation?.Cancel();
            _pingCancellation?.Dispose();
            _pingCancellation = null;
            SetPingSource(PingSource.None);
            UpdatePingDisplay(null);
        }

        private async Task ReadPingLoopAsync(ActivityData? activity, TimeSpan interval, CancellationToken token)
        {
            try
            {
                var reader = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) ? new RobloxPingReader() : null;
                var direct = GetPublicPingAddress(activity?.GameServerAddress ?? activity?.MachineAddress);
                var relay = activity?.GameServerAddress is not null ? GetPublicPingAddress(activity.MachineAddress) : null;
                using var probe = new Ping();
                using var timer = new PeriodicTimer(interval);
                do
                {
                    if (IsOverlayVisibleForPing())
                    {
                        var source = PingSource.Roblox;
                        int? latency = null;
                        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && reader is not null)
                            latency = await reader.ReadAsync(_watcher.RobloxWindowHandle);

                        if (latency is null && direct is not null)
                        {
                            source = PingSource.ServerIcmp;
                            latency = await ProbeAddressAsync(probe, direct);
                        }

                        if (latency is null && relay is not null)
                        {
                            source = PingSource.RelayIcmp;
                            latency = await ProbeAddressAsync(probe, relay);
                        }

                        await Dispatcher.InvokeAsync(() => ApplyPingSample(latency, source), DispatcherPriority.Background, token);
                    }
                }
                while (await timer.WaitForNextTickAsync(token));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || Dispatcher.HasShutdownStarted)
            {
            }
            catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
            {
                App.Logger.WriteException("GameOverlayWindow::ReadPingLoopAsync", ex);
            }
        }

        private bool IsOverlayVisibleForPing() => Dispatcher.Invoke(() => IsVisible);

        private enum PingSource
        {
            None,
            Roblox,
            ServerIcmp,
            RelayIcmp
        }

        private static IPAddress? GetPublicPingAddress(string? value)
        {
            if (!IPAddress.TryParse(value, out var address) ||
                address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                return null;

            var bytes = address.GetAddressBytes();
            return bytes[0] is 0 or 10 or 127 or >= 224 ||
                (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) ||
                (bytes[0] == 169 && bytes[1] == 254) ||
                (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
                (bytes[0] == 192 && bytes[1] == 168)
                ? null : address;
        }

        private static async Task<int?> ProbeAddressAsync(Ping probe, IPAddress address)
        {
            try
            {
                var reply = await probe.SendPingAsync(address, 900);
                return reply.Status == IPStatus.Success ? (int)reply.RoundtripTime : null;
            }
            catch (PingException)
            {
                return null;
            }
        }

        private void SetPingSource(PingSource source)
        {
            if (_pingSource == source)
                return;

            _pingSource = source;
            _pingHistory.Clear();
            _pingSum = 0;
            _pingCount = 0;
            _lastLatency = null;
            DrawPingChart();

            var description = source switch
            {
                PingSource.ServerIcmp => Strings.Overlay_Menu_PingServer,
                PingSource.RelayIcmp => Strings.Overlay_Menu_PingRelay,
                _ => Strings.Overlay_Menu_PingHint
            };
            PingText.ToolTip = ExpPingText.ToolTip = PingChart.ToolTip = description;
            PingChartLabel.Text = source is PingSource.ServerIcmp or PingSource.RelayIcmp
                ? description : Strings.Overlay_Menu_Ping;
        }

        private void ApplyPingSample(int? latency, PingSource source)
        {
            if (latency is not int milliseconds)
            {
                UpdatePingDisplay(null);
                return;
            }

            SetPingSource(source);
            UpdatePingDisplay(latency, source is PingSource.ServerIcmp or PingSource.RelayIcmp);

            _pingSum += milliseconds;
            _pingCount++;

            if (_lastLatency is int previous && Math.Abs(milliseconds - previous) > 80)
            {
                var pulse = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
                pulse.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                pulse.KeyFrames.Add(new LinearDoubleKeyFrame(0.15, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
                pulse.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(300))));

                WifiIcon.BeginAnimation(OpacityProperty, pulse);
                ExpWifiIcon.BeginAnimation(OpacityProperty, pulse.Clone());
            }

            _lastLatency = milliseconds;
        }

        #endregion

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    }
}
