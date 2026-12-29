using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Threading;
using StreamMesh.UI.Views;
using StreamMesh.Core.Network;
using StreamMesh.Core.Media;
using StreamMesh.Models;
using StreamMesh.Core.Utils;

using StreamMesh.UI.ViewModels;

namespace StreamMesh.UI.Windows
{
    public partial class MainWindow : Window
    {
        public static MainWindow? Instance { get; private set; }
        public MainWindowViewModel ViewModel { get; } = new MainWindowViewModel();
        public System.Collections.Generic.IReadOnlyList<Channel>? GetCachedLibraryChannels() => _homeView?.GetLoadedChannelsSnapshot();

        private HomeView _homeView = new HomeView();
        private PlayerView _playerView = new PlayerView();
        private SettingsView? _settingsView;
        private SearchAceStreamView? _searchAceView;
        private EpgGuideView? _epgGuideView;
        private object? _preDetailsContent;
        private string _lastRailLibraryTag = "Home";

        private readonly UpdateService _updateService = new UpdateService();
        private DispatcherTimer _epgTimer;
        private DispatcherTimer _metaTimer;
        private DispatcherTimer? _globalToastTimer;
        private System.Windows.Forms.NotifyIcon? _notifyIcon;
        private bool _isExplicitExit = false;

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        public MainWindow()
        {
            Instance = this;
            InitializeComponent();

            try
            {
                // Set Window Icon from Vector Resource (Runtime Render)
                var windowIcon = RenderVectorIcon(256);
                if (windowIcon != null) this.Icon = windowIcon;
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[STARTUP] Pencere ikonu yükleme hatası: {ex.Message}");
            }

            try
            {
                SetupTrayIcon();
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[STARTUP] Tepsi ikonu yükleme hatası: {ex.Message}");
            }

            DataContext = ViewModel;
            MainContent.Content = _homeView;
            ApplyTvModeSetting();

            Title = $"StreamMesh Hybrid v{ViewModel.Version}";

            UpdateService.OnVersionUpdated += (newVer) => {
                Dispatcher.Invoke(() => {
                    ViewModel.Version = newVer;
                    Title = $"StreamMesh Hybrid v{newVer}";
                    if (_notifyIcon != null) _notifyIcon.Text = $"StreamMesh Hybrid v{newVer}";
                });
            };

            // AceStream motoru On-Demand olarak yalnızca AceStream yayını açıldığında başlatılır.

            _ = Task.Run(async () =>
            {
                await Task.Delay(12000).ConfigureAwait(false);
                await CheckForUpdatesAsync().ConfigureAwait(false);
            });

            _epgTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(12) };
            _epgTimer.Tick += async (s, e) => { await RunAutoEpgUpdateAsync(); };
            _epgTimer.Start();
            _ = Task.Run(async () => { await Task.Delay(30000).ConfigureAwait(false); await RunAutoEpgUpdateAsync(); });

            // 30-Minute Film & Series Metadata Auto-Enricher Worker (Açılışta 120 sn sonra sessizce çalışır)
            _metaTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
            _metaTimer.Tick += async (s, e) => { await RunAutoMetadataEnrichmentAsync(); };
            _metaTimer.Start();
            _ = Task.Run(async () => { await Task.Delay(120000).ConfigureAwait(false); await RunAutoMetadataEnrichmentAsync(); });

            this.KeyDown += MainWindow_KeyDown;
            this.StateChanged += MainWindow_StateChanged;
            this.IsVisibleChanged += MainWindow_IsVisibleChanged;
        }

        public void ShowToast(string message, bool isError = false, bool isWarning = false, int durationMs = 3200)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            void Apply()
            {
                if (GlobalToastBorder == null || GlobalToastText == null) return;
                GlobalToastText.Text = message;

                if (isError)
                {
                    GlobalToastBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x7F, 0x1D, 0x1D));
                    GlobalToastBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44));
                    GlobalToastText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFE, 0xE2, 0xE2));
                }
                else if (isWarning)
                {
                    GlobalToastBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x78, 0x35, 0x0F));
                    GlobalToastBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B));
                    GlobalToastText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFE, 0xF3, 0xC7));
                }
                else
                {
                    GlobalToastBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x06, 0x5F, 0x46));
                    GlobalToastBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81));
                    GlobalToastText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEC, 0xFD, 0xF5));
                }

                GlobalToastBorder.Visibility = Visibility.Visible;
                _globalToastTimer ??= new DispatcherTimer();
                _globalToastTimer.Stop();
                _globalToastTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(durationMs, 1500, 10000));
                _globalToastTimer.Tick -= GlobalToastTimer_Tick;
                _globalToastTimer.Tick += GlobalToastTimer_Tick;
                _globalToastTimer.Start();
            }

            if (Dispatcher.CheckAccess()) Apply();
            else Dispatcher.InvokeAsync(Apply);
        }

        private void GlobalToastTimer_Tick(object? sender, EventArgs e)
        {
            _globalToastTimer?.Stop();
            if (GlobalToastBorder != null) GlobalToastBorder.Visibility = Visibility.Collapsed;
        }

        private void MainWindow_StateChanged(object? sender, EventArgs e)
        {
            if (this.WindowState == WindowState.Minimized)
            {
                if (this.Visibility == Visibility.Visible)
                {
                    _playerView.PauseForMinimize();
                }
            }
            else if (this.WindowState == WindowState.Normal || this.WindowState == WindowState.Maximized)
            {
                if (this.Visibility == Visibility.Visible)
                {
                    _playerView.ResumeFromMinimize();
                }
            }
        }

        private void MainWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (this.Visibility != Visibility.Visible)
            {
                _playerView.Stop();
            }
        }

        private string _availableRemoteVersion = "";

        private async Task CheckForUpdatesAsync()
        {
            try
            {
                var updatePlugin = StreamMesh.Core.Plugins.PluginManager.Instance.GetPluginById("auto_updater") as StreamMesh.Core.Plugins.UpdatePlugin;
                if (updatePlugin != null && (!updatePlugin.IsEnabled || !updatePlugin.GetBool("CheckOnStartup")))
                {
                    return;
                }

                var (hasUpdate, remoteVer) = await _updateService.CheckForUpdateAsync().ConfigureAwait(false);
                if (hasUpdate)
                {
                    _availableRemoteVersion = remoteVer;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        ViewModel.IsUpdateAvailable = true;
                        ViewModel.UpdateMessage = $"Yeni Güncelleme (v{remoteVer}) — Güncelle";
                        UpdateBadgeButton.Visibility = Visibility.Visible;
                    });
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[UPDATE] Güncelleme denetimi başarısız: {ex.Message}");
            }
        }

        private async void UpdateBadge_Click(object sender, RoutedEventArgs e)
        {
            string targetVer = !string.IsNullOrWhiteSpace(_availableRemoteVersion) ? _availableRemoteVersion : UpdateService.GetCurrentVersion();

            var result = System.Windows.MessageBox.Show(
                $"StreamMesh v{targetVer} sürümüne otomatik güncellensin mi?\n\n- Yeni kurulum paketi indirilecek\n- Uygulama otomatik kapanıp yeni sürüm kurulacak\n- Kurulum bittiğinde uygulama otomatik yeniden açılacaktır.",
                "StreamMesh Otomatik Güncelleme",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes) return;

            var progressWin = new UpdateProgressWindow(targetVer);
            progressWin.Owner = this;
            progressWin.Show();

            try
            {
                UpdateBadgeButton.IsEnabled = false;

                bool success = await _updateService.DownloadAndInstallUpdateAsync(targetVer, (percent, msg, detail) => {
                    progressWin.UpdateProgress(percent, msg, detail);
                });

                if (!success)
                {
                    progressWin.ShowError("Kurulum dosyası indirilemedi veya başlatılamadı.");
                    UpdateBadgeButton.IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("UpdateBadge_Click error", ex);
                progressWin.ShowError(ex.Message);
                UpdateBadgeButton.IsEnabled = true;
            }
        }

        private bool _isFullscreen = false;
        private bool _isMiniPlayer = false;
        private double _preMiniWidth = 1300;
        private double _preMiniHeight = 800;
        private double _preMiniLeft = 100;
        private double _preMiniTop = 100;

        public void SetFullscreen(bool isFullscreen)
        {
            if (_isMiniPlayer && isFullscreen) SetMiniPlayer(false);
            _isFullscreen = isFullscreen;
            if (_isFullscreen)
            {
                SidebarBorder.Visibility = Visibility.Collapsed;
                SidebarColumn.Width = new GridLength(0);
                TopOverlay.Visibility = Visibility.Collapsed;
                this.WindowStyle = WindowStyle.None;
                this.WindowState = WindowState.Maximized;
            }
            else
            {
                SidebarBorder.Visibility = Visibility.Visible;
                SidebarColumn.Width = new GridLength(56);
                TopOverlay.Visibility = Visibility.Visible;
                this.WindowStyle = WindowStyle.SingleBorderWindow;
                this.WindowState = WindowState.Normal;
            }
        }

        public void ToggleFullscreen()
        {
            SetFullscreen(!_isFullscreen);
        }

        public void ApplyTvModeSetting(bool? overrideState = null)
        {
            try
            {
                bool enabled = overrideState ?? StreamMesh.Core.Utils.AppSettingsService.GetTvMode();
                double scale = enabled ? 1.15 : 1.0;
                if (TvModeScaleTransform != null)
                {
                    TvModeScaleTransform.ScaleX = scale;
                    TvModeScaleTransform.ScaleY = scale;
                }
            }
            catch (Exception ex)
            {
                StreamMesh.Core.Utils.LogService.LogWarning($"ApplyTvModeSetting failed: {ex.Message}");
            }
        }

        public void SetMiniPlayer(bool enable)
        {
            if (_isMiniPlayer == enable) return;
            _isMiniPlayer = enable;

            if (enable)
            {
                if (_isFullscreen) SetFullscreen(false);
                _preMiniWidth = this.Width > 0 ? this.Width : 1300;
                _preMiniHeight = this.Height > 0 ? this.Height : 800;
                _preMiniLeft = this.Left;
                _preMiniTop = this.Top;

                SidebarBorder.Visibility = Visibility.Collapsed;
                SidebarColumn.Width = new GridLength(0);
                TopOverlay.Visibility = Visibility.Collapsed;
                this.WindowState = WindowState.Normal;
                this.WindowStyle = WindowStyle.None;
                this.ResizeMode = ResizeMode.CanResizeWithGrip;
                this.Topmost = true;
                this.Width = 480;
                this.Height = 270;

                var workArea = SystemParameters.WorkArea;
                this.Left = Math.Max(workArea.Left, workArea.Right - 500);
                this.Top = Math.Max(workArea.Top, workArea.Bottom - 290);
                this.MouseLeftButtonDown += MiniPlayer_MouseLeftButtonDown;
            }
            else
            {
                this.MouseLeftButtonDown -= MiniPlayer_MouseLeftButtonDown;
                this.Topmost = false;
                this.WindowStyle = WindowStyle.SingleBorderWindow;
                this.ResizeMode = ResizeMode.CanResize;
                SidebarBorder.Visibility = Visibility.Visible;
                SidebarColumn.Width = new GridLength(56);
                TopOverlay.Visibility = Visibility.Visible;
                this.Width = _preMiniWidth;
                this.Height = _preMiniHeight;
                this.Left = _preMiniLeft;
                this.Top = _preMiniTop;
            }
        }

        public void ToggleMiniPlayer()
        {
            SetMiniPlayer(!_isMiniPlayer);
        }

        private void MiniPlayer_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_isMiniPlayer && e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        }

        public void TryDragMiniPlayer()
        {
            if (_isMiniPlayer && System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        }

        public void HandleForwardedKeyDown(System.Windows.Input.KeyEventArgs e) => MainWindow_KeyDown(this, e);

        private void MainWindow_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Escape && _isMiniPlayer)
            {
                SetMiniPlayer(false);
                e.Handled = true;
                return;
            }

            if (e.Key == System.Windows.Input.Key.Escape && _isFullscreen)
            {
                SetFullscreen(false);
                e.Handled = true;
                return;
            }

            if (MainContent.Content == _playerView)
            {
                if (e.Key == System.Windows.Input.Key.Space)
                {
                    _playerView.TogglePause();
                    e.Handled = true;
                }
                else if (e.Key == System.Windows.Input.Key.Left)
                {
                    _playerView.Rewind(10000);
                    e.Handled = true;
                }
                else if (e.Key == System.Windows.Input.Key.Right)
                {
                    _playerView.Forward(10000);
                    e.Handled = true;
                }
                else if (e.Key == System.Windows.Input.Key.Up)
                {
                    _playerView.ChangeVolume(5);
                    e.Handled = true;
                }
                else if (e.Key == System.Windows.Input.Key.Down)
                {
                    _playerView.ChangeVolume(-5);
                    e.Handled = true;
                }
                else if (e.Key == System.Windows.Input.Key.L)
                {
                    _playerView.GoLive();
                    e.Handled = true;
                }
                else if (e.Key == System.Windows.Input.Key.F || e.Key == System.Windows.Input.Key.F11)
                {
                    ToggleFullscreen();
                    e.Handled = true;
                }
                else if (e.Key == System.Windows.Input.Key.M)
                {
                    _playerView.ToggleMute();
                    e.Handled = true;
                }
                else if (e.Key == System.Windows.Input.Key.PageUp)
                {
                    ZapChannel(1);
                    e.Handled = true;
                }
                else if (e.Key == System.Windows.Input.Key.PageDown)
                {
                    ZapChannel(-1);
                    e.Handled = true;
                }
            }
        }

        private static System.Windows.Media.Imaging.RenderTargetBitmap? RenderVectorIcon(int size)
        {
            try
            {
                if (System.Windows.Application.Current?.Resources["AppIconImage"] is System.Windows.Media.DrawingImage drawingImage)
                {
                    var visual = new System.Windows.Media.DrawingVisual();
                    using (var context = visual.RenderOpen())
                    {
                        context.DrawDrawing(drawingImage.Drawing);
                    }

                    var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(size, size, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    bitmap.Render(visual);
                    return bitmap;
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[STARTUP] RenderVectorIcon hatası: {ex.Message}");
            }
            return null;
        }

        private System.Drawing.Icon GetTrayIcon()
        {
            try
            {
                // Render Vector to Tray Icon
                var bitmap = RenderVectorIcon(64);
                if (bitmap != null)
                {
                    using var stream = new System.IO.MemoryStream();
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                    encoder.Save(stream);
                    using var drawingBmp = new System.Drawing.Bitmap(stream);
                    IntPtr hIcon = drawingBmp.GetHicon();
                    var icon = (System.Drawing.Icon)System.Drawing.Icon.FromHandle(hIcon).Clone();
                    DestroyIcon(hIcon);
                    return icon;
                }
            }
            catch { }

            try
            {
                string mainExe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (!string.IsNullOrEmpty(mainExe) && System.IO.File.Exists(mainExe))
                {
                    var exeIcon = System.Drawing.Icon.ExtractAssociatedIcon(mainExe);
                    if (exeIcon != null) return exeIcon;
                }
            }
            catch { }

            return System.Drawing.SystemIcons.Application;
        }

        private void SetupTrayIcon()
        {
            try
            {
                _notifyIcon = new System.Windows.Forms.NotifyIcon();
                _notifyIcon.Icon = GetTrayIcon();
                _notifyIcon.Visible = true;
                _notifyIcon.Text = $"StreamMesh Hybrid v{UpdateService.GetCurrentVersion()}";

                _notifyIcon.MouseClick += (s, e) => {
                    if (e.Button == System.Windows.Forms.MouseButtons.Left)
                    {
                        ShowWindow();
                    }
                };

                _notifyIcon.DoubleClick += (s, e) => { ShowWindow(); };

                var menu = new System.Windows.Forms.ContextMenuStrip();
                menu.Items.Add("StreamMesh Göster", null, (s, e) => { ShowWindow(); });
                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                menu.Items.Add("Tamamen Çıkış Yap", null, (s, e) => {
                    ExitApplication();
                });
                _notifyIcon.ContextMenuStrip = menu;
            }
            catch (Exception ex)
            {
                LogService.LogError("SetupTrayIcon failed", ex);
            }
        }

        public void DisposeResources()
        {
            try { _epgTimer?.Stop(); } catch { }
            try { _metaTimer?.Stop(); } catch { }
            try { _globalToastTimer?.Stop(); } catch { }
            try { _playerView.Dispose(); } catch { }
        }

        public void ExitApplication()
        {
            _isExplicitExit = true;
            DisposeResources();
            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }
            System.Windows.Application.Current.Shutdown();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_isExplicitExit)
            {
                base.OnClosing(e);
                return;
            }

            if (!AppSettingsService.GetCloseToTray())
            {
                _isExplicitExit = true;
                DisposeResources();
                if (_notifyIcon != null)
                {
                    _notifyIcon.Visible = false;
                    _notifyIcon.Dispose();
                    _notifyIcon = null;
                }
                base.OnClosing(e);
                System.Windows.Application.Current.Shutdown();
                return;
            }

            e.Cancel = true;
            Hide();
            if (_notifyIcon != null && _notifyIcon.Visible)
            {
                _notifyIcon.ShowBalloonTip(2000, "StreamMesh", "StreamMesh tepside (arka planda) çalışmaya devam ediyor.", System.Windows.Forms.ToolTipIcon.Info);
            }
        }

        private void ShowWindow()
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        }

        private void ExitApp_Click(object sender, RoutedEventArgs e)
        {
            ExitApplication();
        }

        private void Nav_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.RadioButton rb && rb.Tag is string tag) NavigateTo(tag);
        }

        private void SyncRailCheckedState(string tag)
        {
            switch (tag)
            {
                case "Home":
                    if (NavHomeBtn != null) NavHomeBtn.IsChecked = true;
                    break;
                case "TV":
                    if (NavLiveTvBtn != null) NavLiveTvBtn.IsChecked = true;
                    break;
                case "Movies":
                    if (NavMoviesBtn != null) NavMoviesBtn.IsChecked = true;
                    break;
                case "Series":
                    if (NavSeriesBtn != null) NavSeriesBtn.IsChecked = true;
                    break;
                case "EpgGuide":
                    if (NavEpgBtn != null) NavEpgBtn.IsChecked = true;
                    break;
                case "AceSearch":
                    if (NavSearchBtn != null) NavSearchBtn.IsChecked = true;
                    break;
                case "Player":
                    if (NavPlayerBtn != null) NavPlayerBtn.IsChecked = true;
                    break;
                case "Settings":
                    if (NavSettingsBtn != null) NavSettingsBtn.IsChecked = true;
                    break;
            }
        }

        public void NavigateTo(string tag)
        {
            _preDetailsContent = null;
            SyncRailCheckedState(tag);

            switch (tag)
            {
                case "Home":
                    if (!string.Equals(_lastRailLibraryTag, "Home", StringComparison.OrdinalIgnoreCase))
                    {
                        _homeView.RestoreHomeModeSnapshot();
                        _lastRailLibraryTag = "Home";
                    }
                    MainContent.Content = _homeView;
                    break;
                case "TV":
                    if (string.Equals(_lastRailLibraryTag, "Home", StringComparison.OrdinalIgnoreCase))
                    {
                        _homeView.SaveHomeModeSnapshot();
                    }
                    if (!string.Equals(_lastRailLibraryTag, "TV", StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(_homeView.CurrentCategory, "TV", StringComparison.OrdinalIgnoreCase))
                    {
                        _homeView.SelectCategory("TV");
                    }
                    _lastRailLibraryTag = "TV";
                    MainContent.Content = _homeView;
                    break;
                case "Movies":
                    if (string.Equals(_lastRailLibraryTag, "Home", StringComparison.OrdinalIgnoreCase))
                    {
                        _homeView.SaveHomeModeSnapshot();
                    }
                    if (!string.Equals(_lastRailLibraryTag, "Movies", StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(_homeView.CurrentCategory, "Movies", StringComparison.OrdinalIgnoreCase))
                    {
                        _homeView.SelectCategory("Movies");
                    }
                    _lastRailLibraryTag = "Movies";
                    MainContent.Content = _homeView;
                    break;
                case "Series":
                    if (string.Equals(_lastRailLibraryTag, "Home", StringComparison.OrdinalIgnoreCase))
                    {
                        _homeView.SaveHomeModeSnapshot();
                    }
                    if (!string.Equals(_lastRailLibraryTag, "Series", StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(_homeView.CurrentCategory, "Series", StringComparison.OrdinalIgnoreCase))
                    {
                        _homeView.SelectCategory("Series");
                    }
                    _lastRailLibraryTag = "Series";
                    MainContent.Content = _homeView;
                    break;
                case "Player":
                    MainContent.Content = _playerView;
                    break;
                case "EpgGuide":
                    bool isNewEpgGuide = _epgGuideView == null;
                    _epgGuideView ??= new EpgGuideView();
                    MainContent.Content = _epgGuideView;
                    if (!isNewEpgGuide)
                    {
                        _ = _epgGuideView.EnsureLoadedAsync();
                    }
                    break;
                case "Settings":
                    _settingsView ??= new SettingsView();
                    MainContent.Content = _settingsView;
                    break;
                case "AceSearch":
                    _searchAceView ??= new SearchAceStreamView();
                    MainContent.Content = _searchAceView;
                    break;
            }
        }

        public void OpenVodDetails(Channel item)
        {
            if (item == null) return;

            if (MainContent.Content is not SeriesDetailsView && MainContent.Content is not MediaDetailsView)
            {
                _preDetailsContent = MainContent.Content ?? _homeView;
            }

            if (item is SeriesGroup series)
            {
                MainContent.Content = new SeriesDetailsView(series);
            }
            else
            {
                MainContent.Content = new MediaDetailsView(item);
            }
        }

        public void GoBackFromDetails()
        {
            MainContent.Content = _preDetailsContent ?? _homeView;
            _preDetailsContent = null;
        }

        public void LoadChannelToPlayer(Channel ch)
        {
            NavigateTo("Player");
            _playerView.LoadChannel(ch);
        }

        public void ZapChannel(int offset)
        {
            var current = _playerView.ViewModel.CurrentChannel;
            var next = _homeView.GetAdjacentChannel(current, offset);
            if (next != null)
            {
                _playerView.LoadChannel(next);
            }
        }

        public void PlayCatchup(Channel ch, EpgProgram prog)
        {
            NavigateTo("Player");
            _playerView.PlayCatchupProgram(ch, prog);
        }

        public async System.Threading.Tasks.Task RunAutoEpgUpdateAsync(bool force = false)
        {
            try
            {
                var epgPlugin = StreamMesh.Core.Plugins.PluginManager.Instance.GetPluginById("epg_guide") as StreamMesh.Core.Plugins.EpgPlugin;
                if (!force && epgPlugin != null && !epgPlugin.IsEnabled)
                {
                    return;
                }

                var db = StreamMesh.Core.Database.DatabaseEngine.Instance;

                if (epgPlugin == null || epgPlugin.GetBool("AutoPurgeExpired"))
                {
                    await db.CleanupOldEpgProgramsAsync(2);
                }

                int epgCount = await db.GetEpgProgramsCountAsync();
                string lastEpgStr = db.GetSetting("LastAutoEpgUpdate", "0");
                long.TryParse(lastEpgStr, out long lastEpgUnix);
                long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                int refreshHours = epgPlugin?.GetInt("AutoRefreshHours", 12) ?? 12;
                long refreshSeconds = Math.Max(1, refreshHours) * 3600L;

                if (force || epgCount == 0 || (nowUnix - lastEpgUnix >= refreshSeconds))
                {
                    LogService.LogInfo($"[AutoEPG] EPG güncellemesi başlatılıyor (force={force}, mevcutKayıt={epgCount})...");
                    var epgSources = db.GetEpgSources();
                    if (epgSources == null || epgSources.Count == 0)
                    {
                        var defaultEpgs = new[]
                        {
                            "https://iptv-epg.org/files/epg-tr.xml.gz",
                            "https://iptv-epg.org/files/epg-de.xml.gz",
                            "https://epgshare01.online/epgshare01/epg_ripper_TR1.xml.gz",
                            "https://epgshare01.online/epgshare01/epg_ripper_DE1.xml.gz"
                        };
                        foreach (var src in defaultEpgs) db.AddEpgSource(src);
                        epgSources = db.GetEpgSources();
                    }

                    if (epgSources != null && epgSources.Count > 0)
                    {
                        var epgEng = new StreamMesh.Core.Media.EpgEngine();
                        foreach (var url in epgSources)
                        {
                            if (!string.IsNullOrWhiteSpace(url))
                            {
                                try { await epgEng.LoadEpgAsync(url).ConfigureAwait(false); }
                                catch (Exception ex) { LogService.LogWarning($"[AutoEPG] EPG kaynağı atlandı ({url}): {ex.Message}"); }
                            }
                        }
                    }
                    db.SetSetting("LastAutoEpgUpdate", nowUnix.ToString());
                    StreamMesh.Core.Database.DatabaseEngine.NotifyDatabaseUpdated();
                    LogService.LogInfo("[AutoEPG] Otomatik EPG güncellemesi başarıyla tamamlandı.");
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("[AutoEPG] Otomatik EPG güncelleme hatası", ex);
            }
        }

        private async System.Threading.Tasks.Task RunAutoMetadataEnrichmentAsync()
        {
            try
            {
                var metaPlugin = StreamMesh.Core.Plugins.PluginManager.Instance.GetPluginById("metadata_enricher") as StreamMesh.Core.Plugins.MetadataPlugin;
                if (metaPlugin != null && !metaPlugin.IsEnabled)
                {
                    return;
                }

                var db = StreamMesh.Core.Database.DatabaseEngine.Instance;
                var metaEng = new StreamMesh.Core.Media.MetadataEngine();
                int dailyLimit = Math.Max(10, metaPlugin?.GetInt("DailyQueryLimit", 1000) ?? 1000);

                var stats = db.GetDailyQueryStats();
                if (stats.count >= dailyLimit - 50)
                {
                    LogService.LogInfo($"[AutoMetadata] Günlük meta veri sorgu limitine ({dailyLimit}) yaklaşıldı. Otomatik zenginleştirme duraklatıldı.");
                    return;
                }

                var pendingMedia = await db.GetPendingMetadataChannelsAsync(50);

                if (pendingMedia.Count > 0)
                {
                    LogService.LogInfo($"[AutoMetadata] {pendingMedia.Count} adet eksik açıklamalı film/dizi zenginleştiriliyor...");
                    foreach (var item in pendingMedia)
                    {
                        try
                        {
                            var curStats = db.GetDailyQueryStats();
                            if (curStats.count >= dailyLimit - 50) break;

                            await metaEng.EnrichChannelAsync(item);
                            await System.Threading.Tasks.Task.Delay(500);
                        }
                        catch (Exception innerEx)
                        {
                            LogService.LogError($"[AutoMetadata] Kanal metadata hatası: {item.Name}", innerEx);
                        }
                    }
                    LogService.LogInfo("[AutoMetadata] Otomatik metadata taraması tamamlandı.");
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("[AutoMetadata] Otomatik metadata tarama hatası", ex);
            }
        }
    }
}
