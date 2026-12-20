using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using StreamMesh.Core.Database;
using StreamMesh.Core.Media;
using StreamMesh.Core.Network;
using StreamMesh.Core.Plugins;
using StreamMesh.Core.Utils;
using StreamMesh.Models;
using StreamMesh.UI.ViewModels;
using StreamMesh.UI.Windows;

using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;

namespace StreamMesh.UI.Views
{
    public partial class SettingsView : System.Windows.Controls.UserControl
    {
        public SettingsViewModel ViewModel { get; } = new SettingsViewModel();
        private readonly DatabaseEngine _db = DatabaseEngine.Instance;
        private readonly XtreamService _xtream = new XtreamService();

        private bool _isServerRunning;
        private CancellationTokenSource? _validationCts;
        private bool _isLoadedOnce;

        private static System.Windows.Media.SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private static readonly System.Windows.Media.Brush LanBgStopped = CreateFrozenBrush(0x33, 0x41, 0x55);
        private static readonly System.Windows.Media.Brush LanFgStopped = CreateFrozenBrush(0x94, 0xa3, 0xb8);
        private static readonly System.Windows.Media.Brush LanBgActive = CreateFrozenBrush(0x06, 0x4e, 0x3b);
        private static readonly System.Windows.Media.Brush LanFgActive = CreateFrozenBrush(0xa7, 0xf3, 0xd0);
        private static readonly System.Windows.Media.Brush LanBgWarn = CreateFrozenBrush(0x85, 0x4d, 0x0e);
        private static readonly System.Windows.Media.Brush LanFgWarn = CreateFrozenBrush(0xfe, 0xf0, 0x8a);

        public SettingsView()
        {
            InitializeComponent();
            DataContext = ViewModel;
            if (ValidationLogsList != null) ValidationLogsList.ItemsSource = ViewModel.ValidationLogs;

            ViewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ViewModel.SyncStatus))
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (SyncProgress != null) SyncProgress.Value = ViewModel.SyncProgress;
                        if (SyncStatusText != null) SyncStatusText.Text = ViewModel.SyncStatus;
                        if (ViewModel.SyncProgress >= 100 && StartSyncBtn != null) StartSyncBtn.IsEnabled = true;
                    });
                }
            };

            Loaded += (_, _) =>
            {
                DatabaseEngine.OnDatabaseUpdated -= OnExternalDatabaseUpdated;
                DatabaseEngine.OnDatabaseUpdated += OnExternalDatabaseUpdated;
                GitHubSyncEngine.OnSyncCompleted -= OnExternalSyncCompleted;
                GitHubSyncEngine.OnSyncCompleted += OnExternalSyncCompleted;

                if (!_isLoadedOnce)
                {
                    _isLoadedOnce = true;
                    _ = LoadSettingsAsync();
                }
                else
                {
                    RefreshIptvList();
                    RefreshSourcesList();
                }
            };

            Unloaded += (_, _) =>
            {
                DatabaseEngine.OnDatabaseUpdated -= OnExternalDatabaseUpdated;
                GitHubSyncEngine.OnSyncCompleted -= OnExternalSyncCompleted;
            };
        }

        private static void Notify(string message, bool isError = false, bool isWarning = false)
        {
            if (MainWindow.Instance != null)
            {
                MainWindow.Instance.ShowToast(message, isError, isWarning);
            }
            else if (isError)
            {
                System.Windows.MessageBox.Show(message, "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            else
            {
                System.Windows.MessageBox.Show(message, "Bilgi", MessageBoxButton.OK, isWarning ? MessageBoxImage.Warning : MessageBoxImage.Information);
            }
        }

        private void OnExternalDatabaseUpdated(object? sender, EventArgs e)
        {
            Dispatcher.InvokeAsync(() =>
            {
                RefreshIptvList();
                RefreshSourcesList();
            });
        }

        private void OnExternalSyncCompleted()
        {
            Dispatcher.InvokeAsync(() =>
            {
                RefreshIptvList();
                RefreshSourcesList();
            });
        }

        private async Task LoadSettingsAsync()
        {
            await ViewModel.LoadSettingsAsync();

            await Task.Run(() =>
            {
                int cache = AppSettingsService.GetMpvCacheMs();
                bool hw = AppSettingsService.GetMpvHwAccel();
                bool audioNorm = AppSettingsService.GetAudioNormEnabled();
                bool sharpen = AppSettingsService.GetVideoEnhanceEnabled();
                string userAgent = AppSettingsService.GetMpvUserAgent();
                string prefAudio = AppSettingsService.GetPreferredAudioLanguage();
                string prefSub = AppSettingsService.GetPreferredSubtitleLanguage();
                string recFolder = AppSettingsService.GetRecordingFolder();
                bool tvMode = AppSettingsService.GetTvMode();
                bool closeToTray = AppSettingsService.GetCloseToTray();
                string appLang = AppSettingsService.GetAppLanguage();
                bool autoStartServer = AppSettingsService.GetAutoStartMediaServer();
                bool enableSsdp = AppSettingsService.GetEnableSsdpDiscovery();
                int serverPort = AppSettingsService.GetServerPort();
                var epgs = _db.GetEpgSourceItems();

                var authPlugin = PluginManager.Instance.GetPluginById("user_auth") as UserAuthPlugin;
                bool pinEnabled = authPlugin?.GetBool("EnableParentalPin", true) ?? true;
                string pinValue = authPlugin?.GetString("ParentalPin", "0000") ?? "0000";

                var epgPlugin = PluginManager.Instance.GetPluginById("epg_guide") as EpgPlugin;
                int epgRefreshHours = epgPlugin?.GetInt("AutoRefreshHours", 12) ?? 12;
                bool epgAutoPurge = epgPlugin?.GetBool("AutoPurgeExpired", true) ?? true;

                var syncPlugin = PluginManager.Instance.GetPluginById("github_sync") as GitHubSyncPlugin;
                bool autoCloudSync = syncPlugin?.GetBool("AutoSyncOnLaunch", false) ?? false;

                var updatePlugin = PluginManager.Instance.GetPluginById("auto_updater") as UpdatePlugin;
                bool autoCheckUpdate = updatePlugin?.GetBool("CheckOnStartup", true) ?? true;

                Dispatcher.InvokeAsync(() =>
                {
                    if (CachingBox != null) CachingBox.Text = cache.ToString();
                    if (HwAccelCheck != null) HwAccelCheck.IsChecked = hw;
                    if (AudioNormCheck != null) AudioNormCheck.IsChecked = audioNorm;
                    if (VideoSharpenCheck != null) VideoSharpenCheck.IsChecked = sharpen;
                    if (UserAgentBox != null) UserAgentBox.Text = userAgent;
                    if (PreferredAudioLangBox != null) PreferredAudioLangBox.Text = prefAudio;
                    if (PreferredSubtitleLangBox != null) PreferredSubtitleLangBox.Text = prefSub;
                    if (RecordingFolderBox != null) RecordingFolderBox.Text = recFolder;
                    if (TvModeCheck != null) TvModeCheck.IsChecked = tvMode;
                    if (CloseToTrayCheck != null) CloseToTrayCheck.IsChecked = closeToTray;
                    if (AutoStartServerCheck != null) AutoStartServerCheck.IsChecked = autoStartServer;
                    if (EnableSsdpCheck != null) EnableSsdpCheck.IsChecked = enableSsdp;
                    if (ServerPortBox != null) ServerPortBox.Text = serverPort.ToString();
                    if (ParentalPinEnabledCheck != null) ParentalPinEnabledCheck.IsChecked = pinEnabled;
                    if (ParentalPinBox != null) ParentalPinBox.Password = pinValue;
                    if (EpgRefreshHoursBox != null) EpgRefreshHoursBox.Text = epgRefreshHours.ToString();
                    if (EpgAutoPurgeCheck != null) EpgAutoPurgeCheck.IsChecked = epgAutoPurge;
                    if (AutoCloudSyncCheck != null) AutoCloudSyncCheck.IsChecked = autoCloudSync;
                    if (CheckAutoUpdateStartup != null) CheckAutoUpdateStartup.IsChecked = autoCheckUpdate;
                    if (EpgSourcesList != null) EpgSourcesList.ItemsSource = epgs;

                    if (AppLanguageCombo != null)
                    {
                        foreach (var item in AppLanguageCombo.Items.OfType<ComboBoxItem>())
                        {
                            if (string.Equals(item.Tag as string, appLang, StringComparison.OrdinalIgnoreCase))
                            {
                                AppLanguageCombo.SelectedItem = item;
                                break;
                            }
                        }
                    }
                });
            });

            await UpdateServerStatusUIAsync();
        }

        private void RefreshSourcesList() => ViewModel.RefreshSources();
        private void RefreshIptvList() => ViewModel.RefreshIptvAccounts();

        private void RefreshEpgList()
        {
            Task.Run(() =>
            {
                var list = _db.GetEpgSourceItems();
                Dispatcher.InvokeAsync(() =>
                {
                    if (EpgSourcesList != null) EpgSourcesList.ItemsSource = list;
                });
            });
        }

        private void SaveSettings_Click(object sender, RoutedEventArgs e)
        {
            // Numeric validation for libmpv cache
            if (!int.TryParse(CachingBox?.Text?.Trim(), out int cacheMs) ||
                cacheMs < AppSettingsService.MinMpvCacheMs || cacheMs > AppSettingsService.MaxMpvCacheMs)
            {
                Notify($"Arabellek süresi {AppSettingsService.MinMpvCacheMs} – {AppSettingsService.MaxMpvCacheMs} ms arasında bir sayı olmalıdır.", isWarning: true);
                return;
            }

            // Numeric validation for ServerPort
            if (!int.TryParse(ServerPortBox?.Text?.Trim(), out int serverPort) || serverPort < 1 || serverPort > 65535)
            {
                Notify("Geçerli bir sunucu port numarası girin (1 - 65535).", isWarning: true);
                return;
            }

            // Numeric validation for EPG refresh hours
            if (!int.TryParse(EpgRefreshHoursBox?.Text?.Trim(), out int epgHours) || epgHours < 1 || epgHours > 168)
            {
                Notify("EPG yenileme sıklığı 1 – 168 saat arasında olmalıdır.", isWarning: true);
                return;
            }

            bool tvMode = TvModeCheck?.IsChecked == true;
            bool closeToTray = CloseToTrayCheck?.IsChecked == true;
            string selectedLang = (AppLanguageCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "tr";

            AppSettingsService.SetMpvCacheMs(cacheMs);
            AppSettingsService.SetMpvHwAccel(HwAccelCheck?.IsChecked == true);
            AppSettingsService.SetAudioNormEnabled(AudioNormCheck?.IsChecked == true);
            AppSettingsService.SetVideoEnhanceEnabled(VideoSharpenCheck?.IsChecked == true);
            AppSettingsService.SetMpvUserAgent(UserAgentBox?.Text ?? "");
            AppSettingsService.SetPreferredAudioLanguage(PreferredAudioLangBox?.Text ?? "");
            AppSettingsService.SetPreferredSubtitleLanguage(PreferredSubtitleLangBox?.Text ?? "");
            AppSettingsService.SetRecordingFolder(RecordingFolderBox?.Text ?? "");
            AppSettingsService.SetTvMode(tvMode);
            AppSettingsService.SetCloseToTray(closeToTray);
            AppSettingsService.SetAppLanguage(selectedLang);
            AppSettingsService.SetServerPort(serverPort);
            AppSettingsService.SetAutoStartMediaServer(AutoStartServerCheck?.IsChecked == true);
            AppSettingsService.SetEnableSsdpDiscovery(EnableSsdpCheck?.IsChecked == true);
            ViewModel.ServerPort = serverPort.ToString();

            // Sync core plugin mirrors cleanly
            if (PluginManager.Instance.GetPluginById("user_auth") is UserAuthPlugin authPlugin)
            {
                authPlugin.SetSettingValue("EnableParentalPin", ParentalPinEnabledCheck?.IsChecked == true ? "true" : "false");
                if (ParentalPinBox != null && !string.IsNullOrWhiteSpace(ParentalPinBox.Password))
                {
                    authPlugin.SetSettingValue("ParentalPin", ParentalPinBox.Password.Trim());
                }
                PluginManager.Instance.SavePluginSettings(authPlugin);
            }

            if (PluginManager.Instance.GetPluginById("epg_guide") is EpgPlugin epgPlugin)
            {
                epgPlugin.SetSettingValue("AutoRefreshHours", epgHours.ToString());
                epgPlugin.SetSettingValue("AutoPurgeExpired", EpgAutoPurgeCheck?.IsChecked == true ? "true" : "false");
                PluginManager.Instance.SavePluginSettings(epgPlugin);
            }

            if (PluginManager.Instance.GetPluginById("github_sync") is GitHubSyncPlugin syncPlugin)
            {
                syncPlugin.SetSettingValue("AutoSyncOnLaunch", AutoCloudSyncCheck?.IsChecked == true ? "true" : "false");
                PluginManager.Instance.SavePluginSettings(syncPlugin);
            }

            if (PluginManager.Instance.GetPluginById("auto_updater") is UpdatePlugin updatePlugin)
            {
                updatePlugin.SetSettingValue("CheckOnStartup", CheckAutoUpdateStartup?.IsChecked == true ? "true" : "false");
                PluginManager.Instance.SavePluginSettings(updatePlugin);
            }

            MainWindow.Instance?.ApplyTvModeSetting(tvMode);
            Notify("Ayarlar kaydedildi ve eklentilerle senkronize edildi.");
        }

        private void BackupDatabase_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string portableDb = Path.Combine(baseDir, "database_v2.db");
                string localDb = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamMesh", "database_v2.db");
                string sourceDb = File.Exists(localDb) ? localDb : portableDb;

                if (!File.Exists(sourceDb))
                {
                    Notify("Yedeklenecek veritabanı dosyası bulunamadı.", isWarning: true);
                    return;
                }

                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "Veritabanı Yedeğini Kaydet",
                    Filter = "SQLite Veritabanı (*.db)|*.db",
                    FileName = $"StreamMesh_Backup_{DateTime.Now:yyyyMMdd_HHmm}.db"
                };

                if (dlg.ShowDialog() == true)
                {
                    File.Copy(sourceDb, dlg.FileName, overwrite: true);
                    Notify("Veritabanı yedeği başarıyla kaydedildi.");
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("BackupDatabase_Click failed", ex);
                Notify($"Yedekleme hatası: {ex.Message}", isError: true);
            }
        }

        private void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string logsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
                if (!Directory.Exists(logsDir)) Directory.CreateDirectory(logsDir);
                Process.Start(new ProcessStartInfo { FileName = logsDir, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"OpenLogsFolder_Click error: {ex.Message}");
                Notify($"Log klasörü açılamadı: {ex.Message}", isWarning: true);
            }
        }

        private void BrowseRecordingFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                using var dlg = new System.Windows.Forms.FolderBrowserDialog
                {
                    Description = "Yayın kayıtlarının kaydedileceği klasörü seçin",
                    SelectedPath = Directory.Exists(RecordingFolderBox?.Text)
                        ? RecordingFolderBox.Text
                        : AppSettingsService.GetDefaultRecordingFolder()
                };
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK && RecordingFolderBox != null)
                {
                    RecordingFolderBox.Text = dlg.SelectedPath;
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"BrowseRecordingFolder_Click error: {ex.Message}");
            }
        }

        private void M3uDropZone_DragOver(object sender, System.Windows.DragEventArgs e)
        {
            if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            {
                e.Effects = System.Windows.DragDropEffects.Copy;
                e.Handled = true;
            }
        }

        private void M3uDropZone_Drop(object sender, System.Windows.DragEventArgs e)
        {
            if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                M3uUrlBox.Text = files[0];
                Notify("M3U dosyası seçildi. 'Yükle' butonu ile içe aktarabilirsiniz.");
            }
        }

        private void CopyLink_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string boxName) return;
            string? text = boxName switch
            {
                "M3uServerLink" => M3uServerLink?.Text,
                "M3uDirectServerLink" => M3uDirectServerLink?.Text,
                "WebServerLink" => WebServerLink?.Text,
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(text))
            {
                System.Windows.Clipboard.SetText(text);
                Notify("Bağlantı panoya kopyalandı.");
            }
        }

        private void OpenWebLink_Click(object sender, RoutedEventArgs e)
        {
            string url = WebServerLink?.Text ?? "";
            if (string.IsNullOrWhiteSpace(url)) return;
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Notify($"Tarayıcı açılamadı: {ex.Message}", isWarning: true);
            }
        }

        private async void AddIptvAccount_Click(object sender, RoutedEventArgs e)
        {
            string url = XtreamUrlBox.Text?.Trim() ?? "";
            string user = XtreamUserBox.Text?.Trim() ?? "";
            string pass = XtreamPassBox.Password ?? "";

            if (string.IsNullOrWhiteSpace(url))
            {
                Notify("Lütfen Sunucu URL adresini girin.", isWarning: true);
                return;
            }

            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                url = "http://" + url;
            }

            try
            {
                var uri = new Uri(url);
                var acc = new IptvAccount
                {
                    ServerUrl = url,
                    Username = user,
                    Password = pass,
                    Name = uri.Host,
                    Status = "Bağlanıyor..."
                };

                _db.SaveIptvAccount(acc);
                RefreshIptvList();

                bool success = await _xtream.SyncAccountAsync(acc);
                RefreshIptvList();

                if (success)
                {
                    Notify($"'{acc.Name}' IPTV hesabı doğrulandı ve eklendi.");
                    XtreamUrlBox.Clear();
                    XtreamUserBox.Clear();
                    XtreamPassBox.Clear();
                }
                else
                {
                    var keepChoice = System.Windows.MessageBox.Show(
                        "Bu sunucudan Xtream kanal listesi / VOD arşivi alınamadı.\n\nHesap kaydı listeden kaldırılsın mı?\n('Hayır' seçerseniz daha sonra tekrar denemek üzere listede tutulur.)",
                        "IPTV Doğrulama Başarısız",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);

                    if (keepChoice == MessageBoxResult.Yes)
                    {
                        _db.RemoveIptvAccount(acc.Id);
                        RefreshIptvList();
                        RefreshSourcesList();
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("AddIptvAccount_Click failed", ex);
                Notify($"IPTV hesap hatası: {ex.Message}", isError: true);
            }
        }

        private async void ConnectStalker_Click(object sender, RoutedEventArgs e)
        {
            string portalUrl = StalkerPortalUrlBox?.Text?.Trim() ?? "";
            string mac = StalkerMacBox?.Text?.Trim() ?? "";

            if (string.IsNullOrWhiteSpace(portalUrl) || string.IsNullOrWhiteSpace(mac))
            {
                Notify("Lütfen Stalker Portal URL ve MAC adresini girin.", isWarning: true);
                return;
            }

            if (ConnectStalkerBtn != null)
            {
                ConnectStalkerBtn.IsEnabled = false;
                ConnectStalkerBtn.Content = "Bağlanıyor...";
            }

            try
            {
                var (success, channels, message) = await StalkerPortalService.FetchChannelsAsync(portalUrl, mac);
                if (!success || channels.Count == 0)
                {
                    Notify(message, isWarning: true);
                    return;
                }

                string playlistKey = channels[0].PlaylistUrl ?? $"stalker://{StalkerPortalService.NormalizePortalEndpoint(portalUrl)}|{StalkerPortalService.NormalizeMac(mac)}";
                _db.AddM3uSource(playlistKey);
                await _db.SaveChannelsBatchAsync(channels, clearFirst: false, notifyUpdated: true);
                RefreshSourcesList();

                Notify(message);
                StalkerPortalUrlBox?.Clear();
                StalkerMacBox?.Clear();
            }
            catch (Exception ex)
            {
                LogService.LogError("SettingsView.ConnectStalker_Click error", ex);
                Notify($"Stalker Portal hatası: {ex.Message}", isError: true);
            }
            finally
            {
                if (ConnectStalkerBtn != null)
                {
                    ConnectStalkerBtn.IsEnabled = true;
                    ConnectStalkerBtn.Content = "MAC Portal Bağla";
                }
            }
        }

        private void RemoveIptv_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.CommandParameter is string id)
            {
                if (System.Windows.MessageBox.Show("Bu IPTV hesabını silmek istediğinize emin misiniz?", "Hesabı Sil", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
                _db.RemoveIptvAccount(id);
                RefreshIptvList();
                Notify("IPTV hesabı silindi.");
            }
        }

        private void ReAddProviderEpg_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.CommandParameter is string id)
            {
                var acc = _db.GetAllIptvAccounts().FirstOrDefault(a => a.Id == id);
                if (acc != null)
                {
                    ViewModel.ReAddProviderEpg(acc);
                    RefreshEpgList();
                }
            }
        }

        private async Task<(bool Success, int Count, string Message)> ImportAccountInternalAsync(IptvAccount acc)
        {
            var accInfo = IptvAccountInfo.FromAccount(acc);
            var res = await Task.Run(() => IptvAccountHelper.FetchAndImportFullAccountAsync(accInfo, null));
            await _xtream.SyncAccountAsync(acc);
            return res;
        }

        private async void ImportAccountChannels_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            string? accId = btn?.CommandParameter as string;
            if (string.IsNullOrEmpty(accId)) return;

            var acc = _db.GetAllIptvAccounts().FirstOrDefault(a => a.Id == accId);
            if (acc == null) return;

            if (btn != null)
            {
                btn.IsEnabled = false;
                btn.Content = "İndiriliyor...";
            }

            try
            {
                var (success, count, msg) = await ImportAccountInternalAsync(acc);
                RefreshIptvList();
                DatabaseEngine.NotifyDatabaseUpdated();
                if (success)
                    Notify($"{acc.Name}: {count:N0} içerik kütüphaneye eklendi.");
                else
                    Notify($"İndirme uyarısı: {msg}", isWarning: true);
            }
            catch (Exception ex)
            {
                Notify($"Hata: {ex.Message}", isError: true);
            }
            finally
            {
                if (btn != null)
                {
                    btn.IsEnabled = true;
                    btn.Content = "Kütüphaneye İndir";
                }
            }
        }

        private async void ImportAllIptvChannels_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn != null)
            {
                btn.IsEnabled = false;
                btn.Content = "İndiriliyor...";
            }

            try
            {
                var accounts = _db.GetAllIptvAccounts();
                if (accounts.Count == 0)
                {
                    Notify("Kayıtlı IPTV hesabı bulunamadı.", isWarning: true);
                    return;
                }

                int totalAdded = 0;
                int successCount = 0;
                foreach (var acc in accounts)
                {
                    try
                    {
                        var (success, count, _) = await ImportAccountInternalAsync(acc);
                        if (success)
                        {
                            totalAdded += count;
                            successCount++;
                        }
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"ImportAllIptv failed for {acc.Name}: {ex.Message}");
                    }
                }

                RefreshIptvList();
                DatabaseEngine.NotifyDatabaseUpdated();
                Notify($"{successCount} sağlayıcıdan {totalAdded:N0} içerik eklendi.");
            }
            finally
            {
                if (btn != null)
                {
                    btn.IsEnabled = true;
                    btn.Content = "Tüm Sağlayıcıları İndir";
                }
            }
        }

        private async void DiscoverIptvAccounts_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn != null)
            {
                btn.IsEnabled = false;
                btn.Content = "Taranıyor...";
            }

            try
            {
                int beforeCount = _db.GetAllIptvAccounts().Count;
                var accounts = await Task.Run(() => _db.DiscoverAndSyncAccountsFromChannelsAsync((msg, _) =>
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (btn != null && !btn.IsEnabled)
                            btn.Content = msg.Length > 28 ? msg[..28] + "..." : msg;
                    });
                }));

                RefreshIptvList();
                int afterCount = accounts?.Count ?? _db.GetAllIptvAccounts().Count;
                int newlyFound = Math.Max(0, afterCount - beforeCount);
                Notify($"Hesap keşfi bitti. Yeni: {newlyFound}, Toplam: {afterCount}");
            }
            catch (Exception ex)
            {
                Notify($"Keşif hatası: {ex.Message}", isError: true);
            }
            finally
            {
                if (btn != null)
                {
                    btn.IsEnabled = true;
                    btn.Content = "Kütüphaneden Hesap Keşfet";
                }
            }
        }

        private async void RefreshIptvStats_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn != null)
            {
                btn.IsEnabled = false;
                btn.Content = "Güncelleniyor...";
            }

            try
            {
                var accounts = _db.GetAllIptvAccounts();
                foreach (var acc in accounts)
                {
                    try { await _xtream.SyncAccountAsync(acc); }
                    catch (Exception ex) { LogService.LogWarning($"RefreshIptvStats failed for {acc.Name}: {ex.Message}"); }
                }
                RefreshIptvList();
                Notify("IPTV hesap bilgileri güncellendi.");
            }
            finally
            {
                if (btn != null)
                {
                    btn.IsEnabled = true;
                    btn.Content = "İstatistikleri Güncelle";
                }
            }
        }

        private void ToggleServer_Click(object sender, RoutedEventArgs e)
        {
            if (!_isServerRunning)
            {
                if (!int.TryParse(ServerPortBox.Text?.Trim(), out int port) || port < 1 || port > 65535)
                {
                    Notify("Geçerli bir port numarası girin (1 - 65535).", isWarning: true);
                    return;
                }
                ViewModel.ServerPort = port.ToString();
                AppSettingsService.SetServerPort(port);

                if (App.Server == null || App.Server.Port != port)
                {
                    App.Server?.Stop();
                    App.Server = new MediaServer(port);
                }

                bool started = App.Server != null && App.Server.Start();
                _isServerRunning = started && (App.Server?.IsRunning == true);
                Notify(_isServerRunning ? $"Medya sunucusu port {port} üzerinde başlatıldı." : "Sunucu başlatılamadı.", isWarning: !_isServerRunning);
            }
            else
            {
                App.Server?.Stop();
                _isServerRunning = false;
                Notify("Medya sunucusu durduruldu.");
            }
            UpdateServerStatusUI();
        }

        private void RepairNetwork_Click(object sender, RoutedEventArgs e)
        {
            int currentPort = App.Server?.Port ?? (int.TryParse(ServerPortBox?.Text, out int p) ? p : AppSettingsService.DefaultServerPort);
            bool result = MediaServer.RepairNetworkAclAndFirewall(currentPort);

            if (_isServerRunning && App.Server != null)
            {
                App.Server.Stop();
                App.Server = new MediaServer(currentPort);
                App.Server.Start();
                _isServerRunning = App.Server.IsRunning;
            }

            UpdateServerStatusUI();
            if (result)
                Notify($"Port {currentPort} güvenlik duvarı ve URL izni güncellendi.");
            else
                Notify("Ağ izni için uygulamayı bir defalığına Yönetici olarak çalıştırın.", isWarning: true);
        }

        private async Task UpdateServerStatusUIAsync()
        {
            if (ServerControlBtn == null) return;

            bool isRunning = App.Server?.IsRunning == true;
            bool isLanAccessible = App.Server?.IsLanAccessible == true;
            string bindingMode = App.Server?.BindingMode ?? "Kapalı";
            _isServerRunning = isRunning;

            ServerControlBtn.Content = _isServerRunning ? "Sunucuyu Durdur" : "Sunucuyu Başlat";

            int currentPort = App.Server?.Port ?? AppSettingsService.GetServerPort();
            string portStr = currentPort.ToString();
            if (ServerPortBox != null && ServerPortBox.Text != portStr)
                ServerPortBox.Text = portStr;

            string lanIp = await Task.Run(() => MediaServer.GetPrimaryLocalIPv4Address());

            if (M3uServerLink != null) M3uServerLink.Text = $"http://{lanIp}:{portStr}/playlist.m3u";
            if (M3uDirectServerLink != null) M3uDirectServerLink.Text = $"http://{lanIp}:{portStr}/direct.m3u";
            if (WebServerLink != null) WebServerLink.Text = $"http://{lanIp}:{portStr}/web";

            if (LanStatusBorder != null && LanStatusText != null)
            {
                if (!isRunning)
                {
                    LanStatusBorder.Background = LanBgStopped;
                    LanStatusText.Foreground = LanFgStopped;
                    LanStatusText.Text = "Sunucu Kapalı";
                }
                else if (isLanAccessible)
                {
                    LanStatusBorder.Background = LanBgActive;
                    LanStatusText.Foreground = LanFgActive;
                    LanStatusText.Text = $"Ağ Erişimi Aktif ({bindingMode})";
                }
                else
                {
                    LanStatusBorder.Background = LanBgWarn;
                    LanStatusText.Foreground = LanFgWarn;
                    LanStatusText.Text = "Yerel Ağ Kısıtlı — Onar";
                }
            }
        }

        private void UpdateServerStatusUI() => _ = UpdateServerStatusUIAsync();

        private void EditSource_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.CommandParameter is string url)
            {
                var win = new SourceEditWindow(url) { Owner = Window.GetWindow(this) };
                win.ShowDialog();
                RefreshSourcesList();
            }
        }

        private void AddEpgSource_Click(object sender, RoutedEventArgs e)
        {
            string url = EpgUrlBox.Text?.Trim() ?? "";
            if (!string.IsNullOrWhiteSpace(url))
            {
                _db.AddEpgSource(url);
                EpgUrlBox.Clear();
                RefreshEpgList();
                Notify("EPG kaynağı eklendi, arka planda indiriliyor...");
                _ = Task.Run(() => new EpgEngine().LoadEpgAsync(url));
            }
        }

        private void RemoveEpgSource_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.CommandParameter is string url)
            {
                if (System.Windows.MessageBox.Show($"Bu EPG kaynağını ve ilişkili yayın akışlarını silmek istediğinize emin misiniz?\n\n{url}", "EPG Kaynağını Sil", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
                _db.RemoveEpgSource(url);
                RefreshEpgList();
                Notify("EPG kaynağı kaldırıldı.");
            }
        }

        private async void RefreshSingleEpg_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.CommandParameter is string url)
            {
                b.IsEnabled = false;
                try
                {
                    var epgEng = new EpgEngine();
                    await Task.Run(() => epgEng.LoadEpgAsync(url, (msg, _) =>
                    {
                        Dispatcher.Invoke(() => { if (EpgStatusText != null) EpgStatusText.Text = msg; });
                    }));
                    RefreshEpgList();
                    Notify("EPG kaynağı güncellendi.");
                }
                catch (Exception ex)
                {
                    Notify($"EPG güncelleme hatası: {ex.Message}", isError: true);
                }
                finally
                {
                    b.IsEnabled = true;
                }
            }
        }

        private void TimeShift_DropDownClosed(object? sender, EventArgs e)
        {
            if (!IsLoaded) return;
            if (sender is ComboBox cb && cb.Tag is string url && cb.SelectedItem is ComboBoxItem item &&
                item.Tag is string tagStr && int.TryParse(tagStr, out int shift))
            {
                if (_db.GetEpgSourceTimeShift(url) == shift) return;
                _db.SetEpgSourceTimeShift(url, shift);
                DatabaseEngine.NotifyDatabaseUpdated();
                Notify($"EPG saat ofseti ({shift:+0;-0;0} saat) güncellendi.");
            }
        }

        private async void PurgeDeadEpgSources_Click(object sender, RoutedEventArgs e)
        {
            var sources = _db.GetEpgSources();
            if (sources.Count == 0)
            {
                Notify("Kayıtlı EPG kaynağı yok.", isWarning: true);
                return;
            }

            if (EpgStatusText != null) EpgStatusText.Text = "EPG kaynakları test ediliyor (silmeden önce liste gösterilecek)...";

            var deadSources = new List<string>();
            await Task.Run(async () =>
            {
                foreach (var src in sources)
                {
                    if (!src.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        using var req = new HttpRequestMessage(HttpMethod.Head, src);
                        req.Headers.TryAddWithoutValidation("User-Agent", AppSettingsService.GetEffectiveUserAgent());
                        using var resp = await MediaHttpClient.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

                        // Only flag definitive 404/410 as dead (not temporary timeouts or 405 Method Not Allowed)
                        if ((int)resp.StatusCode == 404 || (int)resp.StatusCode == 410)
                        {
                            deadSources.Add(src);
                        }
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[EPG Check] {src} geçici erişim hatası (silinmedi): {ex.Message}");
                    }
                }
            });

            if (deadSources.Count == 0)
            {
                if (EpgStatusText != null) EpgStatusText.Text = "Kesin ölü (404/410) EPG kaynağı bulunamadı.";
                Notify("Tüm EPG kaynakları erişilebilir veya geçici meşgul; hiçbir kaynak silinmedi.");
                return;
            }

            string preview = string.Join("\n• ", deadSources.Take(10));
            if (deadSources.Count > 10) preview += $"\n... (+{deadSources.Count - 10} diğer)";

            var confirm = System.Windows.MessageBox.Show(
                $"{deadSources.Count} adet kesin ölü (404/410) EPG kaynağı bulundu:\n\n• {preview}\n\nBu kaynaklar silinsin mi?",
                "Ölü EPG Kaynaklarını Onayla",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes)
            {
                if (EpgStatusText != null) EpgStatusText.Text = "Temizlik iptal edildi.";
                return;
            }

            foreach (var dead in deadSources)
                _db.RemoveEpgSource(dead);

            RefreshEpgList();
            if (EpgStatusText != null) EpgStatusText.Text = $"{deadSources.Count} ölü EPG kaynağı silindi.";
            Notify($"{deadSources.Count} ölü EPG kaynağı temizlendi.");
        }

        private async void UpdateAllEpg_Click(object sender, RoutedEventArgs e)
        {
            if (UpdateAllEpgBtn != null) UpdateAllEpgBtn.IsEnabled = false;
            if (EpgProgressBar != null)
            {
                EpgProgressBar.Visibility = Visibility.Visible;
                EpgProgressBar.Value = 0;
            }
            if (EpgStatusText != null) EpgStatusText.Text = "EPG güncellemesi başlatılıyor...";

            try
            {
                var sources = _db.GetEpgSources();
                if (sources == null || sources.Count == 0)
                {
                    if (EpgStatusText != null) EpgStatusText.Text = "Kayıtlı EPG kaynağı bulunamadı.";
                    return;
                }

                var epgEng = new EpgEngine();
                for (int i = 0; i < sources.Count; i++)
                {
                    string src = sources[i];
                    int srcIdx = i + 1;
                    int srcTotal = sources.Count;
                    await Task.Run(async () =>
                    {
                        await epgEng.LoadEpgAsync(src, (msg, pct) =>
                        {
                            Dispatcher.Invoke(() =>
                            {
                                if (EpgStatusText != null) EpgStatusText.Text = $"[{srcIdx}/{srcTotal}] {msg}";
                                if (EpgProgressBar != null)
                                    EpgProgressBar.Value = Math.Clamp(((srcIdx - 1) * 100.0 + pct) / srcTotal, 0, 100);
                            });
                        });
                    });
                }

                int totalCount = await _db.GetEpgProgramsCountAsync();
                _db.SetSetting("LastAutoEpgUpdate", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
                if (EpgStatusText != null) EpgStatusText.Text = $"EPG güncellendi. Toplam {totalCount:N0} program hazır.";
                Notify($"EPG güncellendi ({totalCount:N0} program).");
            }
            catch (Exception ex)
            {
                if (EpgStatusText != null) EpgStatusText.Text = $"Hata: {ex.Message}";
                Notify($"EPG hatası: {ex.Message}", isError: true);
            }
            finally
            {
                if (UpdateAllEpgBtn != null) UpdateAllEpgBtn.IsEnabled = true;
                if (EpgProgressBar != null) EpgProgressBar.Visibility = Visibility.Collapsed;
            }
        }

        private void BrowseM3uFile_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Yerel M3U / M3U8 Oynatma Listesi Seç",
                Filter = "Oynatma Listeleri (*.m3u;*.m3u8)|*.m3u;*.m3u8|Tüm Dosyalar (*.*)|*.*"
            };
            if (dlg.ShowDialog() == true)
                M3uUrlBox.Text = dlg.FileName;
        }

        private async void AddSource_Click(object sender, RoutedEventArgs e)
        {
            string url = M3uUrlBox.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(url)) return;

            if (AddM3uSourceBtn != null)
            {
                AddM3uSourceBtn.IsEnabled = false;
                AddM3uSourceBtn.Content = "Taranıyor...";
            }

            try
            {
                var engine = new M3uEngine();
                var (rawContent, preScan) = await engine.PreScanM3uAsync(url);

                if (string.IsNullOrWhiteSpace(rawContent) || preScan.TotalEntries == 0)
                {
                    Notify("Belirtilen M3U kaynağı boş veya okunamadı.", isWarning: true);
                    return;
                }

                var wizard = new M3uImportWizardWindow(url, preScan) { Owner = Window.GetWindow(this) };
                if (wizard.ShowDialog() != true) return;

                if (AddM3uSourceBtn != null) AddM3uSourceBtn.Content = "Aktarılıyor...";

                var channels = await engine.ParseM3uContentAsync(rawContent, url, wizard.Options);
                if (channels != null && channels.Count > 0)
                {
                    string optionsJson = Newtonsoft.Json.JsonConvert.SerializeObject(wizard.Options);
                    string forcedLang = wizard.Options.HasForcedLanguage ? wizard.Options.SingleLanguageCode : "";
                    string forcedCat = wizard.Options.HasForcedCategory ? wizard.Options.ContentTypeHint : "";
                    _db.SaveM3uSourceWithOptions(url, forcedLang, forcedCat, optionsJson);
                    M3uUrlBox.Clear();

                    await _db.SyncIncomingChannelsAsync(channels);
                    RefreshSourcesList();
                    Notify($"{channels.Count:N0} içerik kütüphaneye eklendi.");
                }
                else
                {
                    Notify("Filtre kurallarına uyan yeni yayın bulunamadı.", isWarning: true);
                }
            }
            catch (Exception ex)
            {
                Notify($"M3U yükleme hatası: {ex.Message}", isError: true);
            }
            finally
            {
                if (AddM3uSourceBtn != null)
                {
                    AddM3uSourceBtn.IsEnabled = true;
                    AddM3uSourceBtn.Content = "Yükle";
                }
            }
        }

        private void SetDefaultSource_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.CommandParameter is string url)
            {
                _db.SetDefaultM3uSource(url);
                RefreshSourcesList();
                Notify("Varsayılan yayın kaynağı güncellendi.");
            }
        }

        private void RemoveSource_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.CommandParameter is string url)
            {
                if (System.Windows.MessageBox.Show($"Bu yayın kaynağını listeden kaldırmak istediğinize emin misiniz?\n\n{url}", "Kaynağı Sil", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
                _db.RemoveM3uSource(url);
                RefreshSourcesList();
                Notify("Yayın kaynağı kaldırıldı.");
            }
        }

        private async void StartCloudSync_Click(object sender, RoutedEventArgs e)
        {
            if (StartSyncBtn != null) StartSyncBtn.IsEnabled = false;
            await ViewModel.StartCloudSyncAsync();
        }

        private async void ClearSources_Click(object sender, RoutedEventArgs e)
        {
            if (System.Windows.MessageBox.Show("Tüm M3U ve EPG XML yayın kaynakları silinecek. Emin misiniz?", "Kaynakları Sil", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            {
                await _db.ClearAllSourcesAsync();
                RefreshSourcesList();
                RefreshEpgList();
                Notify("Tüm yayın ve EPG kaynakları silindi.");
            }
        }

        private async void ClearContents_Click(object sender, RoutedEventArgs e)
        {
            if (System.Windows.MessageBox.Show("Tüm kanallar, filmler, diziler ve EPG yayın akışı verileri silinecek. Emin misiniz?", "İçerikleri Sil", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            {
                await _db.ClearAllContentsAsync();
                RefreshSourcesList();
                RefreshEpgList();
                Notify("Tüm kütüphane içerikleri silindi.");
            }
        }

        private async void StartValidation_Click(object sender, RoutedEventArgs e)
        {
            if (_validationCts != null) return;

            var allChannels = await _db.GetAllChannelsAsync();
            if (allChannels.Count == 0)
            {
                Notify("Test edilecek kanal bulunamadı.", isWarning: true);
                return;
            }

            bool onlyUnverified = CheckOnlyUnverified.IsChecked == true;
            var channelsToTest = onlyUnverified ? allChannels.Where(c => !c.IsVerified).ToList() : allChannels;
            if (channelsToTest.Count == 0)
            {
                Notify("Test edilecek taranmamış kanal bulunamadı.");
                return;
            }

            bool reportOnly = CheckReportOnly?.IsChecked == true;
            if (!reportOnly)
            {
                var confirm = System.Windows.MessageBox.Show(
                    $"{channelsToTest.Count:N0} kanal test edilecek ve erişilemeyenler KALICI olarak silinecek.\n\nDevam etmek istiyor musunuz?",
                    "Silme Modu Onayı",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;
            }

            int concurrency = 5;
            if (ComboConcurrency.SelectedItem is ComboBoxItem comboItem && comboItem.Content != null)
            {
                var match = System.Text.RegularExpressions.Regex.Match(comboItem.Content.ToString() ?? "", @"\d+");
                if (match.Success && int.TryParse(match.Value, out int parsed)) concurrency = Math.Clamp(parsed, 1, 20);
            }

            ValidationLevel level = ValidationLevel.Fast;
            if (RadioDetailed.IsChecked == true) level = ValidationLevel.Detailed;
            if (RadioFull.IsChecked == true) level = ValidationLevel.Full;
            bool autoPurgeDead = !reportOnly && CheckFastDeadAccountPurge?.IsChecked == true;

            ViewModel.ValidationLogs.Clear();
            ValidationProgressBar.Value = 0;
            ValidationProgressBar.Maximum = channelsToTest.Count;
            StartValidationBtn.IsEnabled = false;
            StopValidationBtn.Visibility = Visibility.Visible;
            _validationCts = new CancellationTokenSource();

            string modeLabel = reportOnly ? "Rapor Modu (Silme Kapalı)" : "Temizleme Modu";
            ViewModel.ValidationLogs.Insert(0, $"{DateTime.Now:HH:mm:ss} - Test başladı ({modeLabel}): {channelsToTest.Count} kanal, {concurrency}x");

            try
            {
                var summary = await StreamValidationCoordinator.RunAsync(
                    channelsToTest,
                    level,
                    concurrency,
                    reportOnly,
                    autoPurgeDead,
                    progress =>
                    {
                        Dispatcher.InvokeAsync(() =>
                        {
                            if (progress.NewLogs.Count > 0)
                            {
                                foreach (var line in progress.NewLogs) ViewModel.ValidationLogs.Insert(0, line);
                                while (ViewModel.ValidationLogs.Count > 400) ViewModel.ValidationLogs.RemoveAt(ViewModel.ValidationLogs.Count - 1);
                            }
                            ValidationProgressBar.Value = progress.Processed;
                            ValidationHealthyText.Text = $"Sağlam: {progress.Online}";
                            ValidationDeletedText.Text = reportOnly ? $"Sorunlu: {progress.Offline}" : $"Silinen: {progress.Offline}";
                            ValidationPendingText.Text = $"Kalan: {Math.Max(0, progress.Total - progress.Processed)}";
                            ValidationTotalText.Text = $"(Toplam: {progress.Total})";
                            ValidationTimeText.Text = $"Geçen: {progress.Elapsed:mm\\:ss} / Kalan: {progress.EstimatedRemaining:mm\\:ss}";
                        });
                    },
                    _validationCts.Token);

                string finishMsg = reportOnly
                    ? $"Rapor tamamlandı: {summary.Online} sağlam, {summary.Offline} sorunlu kanal bulundu (hiçbir kanal silinmedi)."
                    : $"Doğrulama tamamlandı: {summary.Online} sağlam kanal korundu, {summary.Deleted} ölü kanal silindi.";
                ViewModel.ValidationLogs.Insert(0, $"{DateTime.Now:HH:mm:ss} - {finishMsg}");
                Notify(finishMsg);
            }
            catch (Exception ex)
            {
                LogService.LogError("SettingsView.StartValidation_Click error", ex);
                Notify($"Doğrulama hatası: {ex.Message}", isError: true);
            }
            finally
            {
                _validationCts?.Dispose();
                _validationCts = null;
                StartValidationBtn.IsEnabled = true;
                StopValidationBtn.Visibility = Visibility.Collapsed;
            }
        }

        private void StopValidation_Click(object sender, RoutedEventArgs e) => _validationCts?.Cancel();

        #region Plugins & Modules Handlers

        private void TogglePluginCheckBox_Click(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox cb && cb.Tag is IPlugin plugin)
                ViewModel.TogglePlugin(plugin);
        }

        private void ToggleSelectedPlugin_Click(object sender, RoutedEventArgs e) => ViewModel.TogglePlugin(ViewModel.SelectedPlugin);
        private void SavePluginSettings_Click(object sender, RoutedEventArgs e) => ViewModel.SaveSelectedPluginSettings();
        private void ResetPluginSettings_Click(object sender, RoutedEventArgs e) => ViewModel.ResetSelectedPluginSettings();

        private async void ExecuteSelectedPluginAction_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel.SelectedPlugin == null) return;

            if (string.Equals(ViewModel.SelectedPlugin.Id, "media_intelligence", StringComparison.OrdinalIgnoreCase))
            {
                ViewModel.SaveSelectedPluginSettings();
                if (ViewModel.SelectedPlugin is MediaIntelligencePlugin aiPlugin)
                {
                    if (!aiPlugin.IsEnabled)
                    {
                        ViewModel.PluginActionFeedback = "Birleşik Medya Zekâsı eklentisi devre dışı. Önce etkinleştirin.";
                        return;
                    }

                    bool autoApply = aiPlugin.GetBool("AutoApplyOnSync", false);
                    if (autoApply)
                    {
                        await ViewModel.ExecuteSelectedPluginActionAsync("AutoApplyNow");
                    }
                    else
                    {
                        ViewModel.PluginActionFeedback = "Kütüphane çevrimdışı Medya Zekâsı ile analiz ediliyor...";
                        try
                        {
                            var report = await Core.Media.Ai.MediaIntelligenceEngine.Instance.AnalyzeLibraryAsync();
                            var preview = new AiClassificationPreviewWindow(report) { Owner = Window.GetWindow(this) };
                            bool? applied = preview.ShowDialog();
                            ViewModel.PluginActionFeedback = applied == true
                                ? $"Değişiklikler uygulandı (Güncellenen: {preview.AppliedUpdatedCount:N0}, Temizlenen: {preview.AppliedDeletedCount:N0})."
                                : $"Analiz tamamlandı ({report.Changes.Count:N0} öneri görüntülendi).";
                            ViewModel.RefreshSelectedPluginDetails();
                        }
                        catch (Exception ex)
                        {
                            ViewModel.PluginActionFeedback = $"Analiz hatası: {ex.Message}";
                        }
                    }
                }
                return;
            }

            if (ViewModel.SelectedPlugin.Id is "web_streaming_hub" or "geil_to_provider" or "hdfilmcehennemi_site" or "diziyou_site" or "artidijitalmedya_site")
                ViewModel.SaveSelectedPluginSettings();

            string defaultAction = ViewModel.SelectedPlugin.Id switch
            {
                "epg_guide" => "CleanOldData",
                "stream_resolution" => "ResetBuffer",
                "local_network_server" => "TestPortAvailability",
                "metadata_enricher" => "TestMetadataConnection",
                "xtream_client" => "TestAllAccounts",
                "github_sync" => "StartSync",
                "p2p_stats" => "TestEngine",
                "auto_updater" => "CheckForUpdates",
                "system_maintenance" => "RunMaintenance",
                "user_auth" => "TestPin",
                "global_search" => "TestSearch",
                "geil_to_provider" => "SyncAll",
                "web_streaming_hub" => "AnalyzeOrSync",
                _ => "Test"
            };
            await ViewModel.ExecuteSelectedPluginActionAsync(defaultAction);
        }

        private async void SyncAllCustomSitesAction_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.SaveSelectedPluginSettings();
            await ViewModel.ExecuteSelectedPluginActionAsync("SyncAllSites");
        }

        private async void ReSyncSingleWebSite_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string siteId && !string.IsNullOrWhiteSpace(siteId))
            {
                ViewModel.SaveSelectedPluginSettings();
                await ViewModel.ExecuteSelectedPluginActionAsync("SyncSingleSite", new Dictionary<string, object> { ["siteId"] = siteId });
            }
        }

        private async void ToggleWebSiteEnabled_Click(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox cb && cb.Tag is string siteId && !string.IsNullOrWhiteSpace(siteId))
            {
                await ViewModel.ExecuteSelectedPluginActionAsync("ToggleSiteEnabled", new Dictionary<string, object>
                {
                    ["siteId"] = siteId,
                    ["enabled"] = cb.IsChecked == true
                });
            }
        }

        private async void RemoveCustomWebSite_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string siteId && !string.IsNullOrWhiteSpace(siteId))
                await ViewModel.ExecuteSelectedPluginActionAsync("RemoveCustomSite", new Dictionary<string, object> { ["siteId"] = siteId });
        }

        private async void ClearDeadQuarantineAction_Click(object sender, RoutedEventArgs e) => await ViewModel.ExecuteSelectedPluginActionAsync("ClearDeadQuarantine");
        private async void ClearLogoCacheAction_Click(object sender, RoutedEventArgs e) => await ViewModel.ExecuteSelectedPluginActionAsync("ClearLogoCache");
        private async void BroadcastSsdpAction_Click(object sender, RoutedEventArgs e) => await ViewModel.ExecuteSelectedPluginActionAsync("BroadcastNow");
        private async void SyncIptvOrgAction_Click(object sender, RoutedEventArgs e) => await ViewModel.ExecuteSelectedPluginActionAsync("SyncIptvOrg");

        private async void TestOllamaAction_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.SaveSelectedPluginSettings();
            await ViewModel.ExecuteSelectedPluginActionAsync("TestOllama");
        }

        private async void RollbackAiAction_Click(object sender, RoutedEventArgs e) => await ViewModel.ExecuteSelectedPluginActionAsync("Rollback");
        private void EnableAllPlugins_Click(object sender, RoutedEventArgs e) => ViewModel.EnableAllPlugins();
        private void DisableAllPlugins_Click(object sender, RoutedEventArgs e) => ViewModel.DisableAllPlugins();

        #endregion
    }
}
