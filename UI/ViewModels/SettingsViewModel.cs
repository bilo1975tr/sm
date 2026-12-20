using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using StreamMesh.Models;
using StreamMesh.Core.Database;
using StreamMesh.Core.Media;
using StreamMesh.Core.Media.Web;
using StreamMesh.Core.Plugins;
using StreamMesh.Core.Utils;

namespace StreamMesh.UI.ViewModels
{
    public class SettingsViewModel : INotifyPropertyChanged
    {
        private readonly DatabaseEngine _db = DatabaseEngine.Instance;
        private readonly GitHubSyncEngine _sync = new GitHubSyncEngine();

        public ObservableCollection<M3uSourceDisplay> Sources { get; } = new ObservableCollection<M3uSourceDisplay>();
        public ObservableCollection<IptvAccount> IptvAccounts { get; } = new ObservableCollection<IptvAccount>();
        public ObservableCollection<string> ValidationLogs { get; } = new ObservableCollection<string>();

        // Plugins Management Collections
        public ObservableCollection<IPlugin> DisplayedPlugins { get; } = new ObservableCollection<IPlugin>();
        public ObservableCollection<PluginSettingItem> SelectedPluginSettings { get; } = new ObservableCollection<PluginSettingItem>();
        public ObservableCollection<KeyValuePair<string, string>> SelectedPluginStats { get; } = new ObservableCollection<KeyValuePair<string, string>>();
        public ObservableCollection<WebSiteDisplayItem> SelectedPluginSites { get; } = new ObservableCollection<WebSiteDisplayItem>();
        public ObservableCollection<string> PluginCategories { get; } = new ObservableCollection<string>
        {
            "Tümü",
            "Yayın & Oynatıcı",
            "Veri & Web Kaynakları",
            "Meta Veri",
            "Ağ & Sistem"
        };

        private IPlugin? _selectedPlugin;
        private bool _isExecutingPluginAction;
        public IPlugin? SelectedPlugin
        {
            get => _selectedPlugin;
            set
            {
                if (_selectedPlugin != value)
                {
                    if (_selectedPlugin != null)
                    {
                        _selectedPlugin.PropertyChanged -= SelectedPlugin_PropertyChanged;
                    }
                    _selectedPlugin = value;
                    if (_selectedPlugin != null)
                    {
                        _selectedPlugin.PropertyChanged += SelectedPlugin_PropertyChanged;
                    }
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HasSelectedPlugin));
                    OnPropertyChanged(nameof(SelectedPluginName));
                    OnPropertyChanged(nameof(SelectedPluginDescription));
                    OnPropertyChanged(nameof(SelectedPluginIcon));
                    OnPropertyChanged(nameof(SelectedPluginVersion));
                    OnPropertyChanged(nameof(SelectedPluginAuthor));
                    OnPropertyChanged(nameof(SelectedPluginCategory));
                    OnPropertyChanged(nameof(SelectedPluginStatusText));
                    OnPropertyChanged(nameof(SelectedPluginStatusBadgeColor));
                    OnPropertyChanged(nameof(SelectedPluginActionLabel));
                    OnPropertyChanged(nameof(MediaIntelligenceToolsVisibility));
                    OnPropertyChanged(nameof(AiSiteToolsVisibility));
                    OnPropertyChanged(nameof(MetadataToolsVisibility));
                    OnPropertyChanged(nameof(NetworkToolsVisibility));
                    OnPropertyChanged(nameof(WebSitesSummaryVisibility));
                    RefreshSelectedPluginDetails();
                }
            }
        }

        private void SelectedPlugin_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (sender is not IPlugin plugin || sender != _selectedPlugin) return;
            bool statusChanged = string.IsNullOrEmpty(e.PropertyName) ||
                                 e.PropertyName == nameof(IPlugin.Status) ||
                                 e.PropertyName == nameof(IPlugin.StatusText) ||
                                 e.PropertyName == nameof(IPlugin.StatusBadgeColor) ||
                                 e.PropertyName == nameof(IPlugin.StatusMessage);
            if (!statusChanged) return;

            var disp = System.Windows.Application.Current?.Dispatcher;
            if (disp == null) return;

            disp.InvokeAsync(() =>
            {
                if (_selectedPlugin != plugin) return;
                OnPropertyChanged(nameof(SelectedPluginStatusText));
                OnPropertyChanged(nameof(SelectedPluginStatusBadgeColor));

                if (_isExecutingPluginAction && !string.IsNullOrWhiteSpace(plugin.StatusMessage))
                {
                    PluginActionFeedback = $"🔄 {plugin.StatusMessage}";
                }
            });
        }

        public bool HasSelectedPlugin => SelectedPlugin != null;
        public string SelectedPluginName => SelectedPlugin?.Name ?? "Eklenti Seçilmedi";
        public string SelectedPluginDescription => SelectedPlugin?.Description ?? "";
        public string SelectedPluginIcon => SelectedPlugin?.Icon ?? "🧩";
        public string SelectedPluginVersion => SelectedPlugin != null ? $"v{SelectedPlugin.Version}" : "";
        public string SelectedPluginAuthor => SelectedPlugin?.Author ?? "";
        public string SelectedPluginCategory => SelectedPlugin?.Category ?? "";
        public string SelectedPluginStatusText => SelectedPlugin?.StatusText ?? "";
        public string SelectedPluginStatusBadgeColor => SelectedPlugin?.StatusBadgeColor ?? "#475569";
        public Visibility MediaIntelligenceToolsVisibility =>
            string.Equals(SelectedPlugin?.Id, "media_intelligence", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public Visibility AiSiteToolsVisibility =>
            string.Equals(SelectedPlugin?.Id, "web_streaming_hub", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public Visibility MetadataToolsVisibility =>
            string.Equals(SelectedPlugin?.Id, "metadata_enricher", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public Visibility NetworkToolsVisibility =>
            string.Equals(SelectedPlugin?.Id, "local_network_server", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public Visibility WebSitesSummaryVisibility =>
            string.Equals(SelectedPlugin?.Id, "web_streaming_hub", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public Visibility WebSitesEmptyVisibility =>
            WebSitesSummaryVisibility == Visibility.Visible && SelectedPluginSites.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

        public string SelectedPluginActionLabel => SelectedPlugin?.Id switch
        {
            "geil_to_provider" => "Kütüphaneye Aktar & Test Et",
            "web_streaming_hub" => "Siteyi Analiz Et / Siteleri Tara",
            "metadata_enricher" => "Meta Veri Bağlantısını Test Et",
            "local_network_server" => "Sunucu Portunu Test Et",
            "github_sync" => "Bulut Listelerini Güncelle",
            "media_intelligence" => "Kütüphaneyi Analiz Et (AI)",
            _ => "Eklenti Testini Çalıştır"
        };

        private string _pluginSearchText = "";
        public string PluginSearchText
        {
            get => _pluginSearchText;
            set
            {
                if (_pluginSearchText != value)
                {
                    _pluginSearchText = value;
                    OnPropertyChanged();
                    FilterPlugins();
                }
            }
        }

        private string _selectedCategoryFilter = "Tümü";
        public string SelectedCategoryFilter
        {
            get => _selectedCategoryFilter;
            set
            {
                if (_selectedCategoryFilter != value)
                {
                    _selectedCategoryFilter = value;
                    OnPropertyChanged();
                    FilterPlugins();
                }
            }
        }

        private string _pluginActionFeedback = "";
        public string PluginActionFeedback
        {
            get => _pluginActionFeedback;
            set
            {
                _pluginActionFeedback = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PluginActionFeedbackVisibility));
            }
        }
        public Visibility PluginActionFeedbackVisibility => string.IsNullOrWhiteSpace(_pluginActionFeedback) ? Visibility.Collapsed : Visibility.Visible;

        public int TotalPluginsCount => PluginManager.Instance.Plugins.Count;
        public int ActivePluginsCount => PluginManager.Instance.Plugins.Count(p => p.IsEnabled);

        private string _serverPort = "8088";
        public string ServerPort { get => _serverPort; set { _serverPort = value; OnPropertyChanged(); } }

        private int _syncProgress;
        public int SyncProgress { get => _syncProgress; set { _syncProgress = value; OnPropertyChanged(); } }

        private string _syncStatus = "";
        public string SyncStatus { get => _syncStatus; set { _syncStatus = value; OnPropertyChanged(); } }

        public SettingsViewModel()
        {
            // Ultra-lightweight constructor: do NOT execute synchronous blocking queries on the UI thread
            _sync.OnProgress += (p, msg) => {
                SyncProgress = p;
                SyncStatus = msg;
                if (p >= 100 || msg.StartsWith("Hata") || msg.StartsWith("🎉"))
                {
                    _ = RefreshSourcesAsync();
                }
            };

            FilterPlugins();
            if (DisplayedPlugins.Count > 0)
            {
                SelectedPlugin = DisplayedPlugins[0];
            }
        }

        public async Task LoadSettingsAsync()
        {
            await Task.Run(() =>
            {
                try
                {
                    string serverPort = _db.GetSetting("ServerPort", "8088");

                    var sourcesList = LoadSourcesInternal();
                    var accountsList = LoadIptvAccountsInternal();

                    // Refresh plugins settings from DB
                    PluginManager.Instance.LoadAllSettings();

                    System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        ServerPort = serverPort;

                        Sources.Clear();
                        foreach (var s in sourcesList) Sources.Add(s);

                        IptvAccounts.Clear();
                        foreach (var a in accountsList) IptvAccounts.Add(a);

                        FilterPlugins();
                        RefreshCounters();
                        RefreshSelectedPluginDetails();
                    });
                }
                catch (Exception ex)
                {
                    LogService.LogError("SettingsViewModel.LoadSettingsAsync error", ex);
                }
            }).ConfigureAwait(false);
        }

        public void SaveSettings()
        {
            _db.SetSetting("ServerPort", ServerPort);
        }

        public void FilterPlugins()
        {
            var all = PluginManager.Instance.Plugins;
            string search = (PluginSearchText ?? "").Trim().ToLowerInvariant();
            string category = SelectedCategoryFilter ?? "Tümü";

            var filtered = all.Where(p =>
            {
                bool matchesSearch = string.IsNullOrEmpty(search) ||
                                     p.Name.ToLowerInvariant().Contains(search) ||
                                     p.Description.ToLowerInvariant().Contains(search) ||
                                     p.Id.ToLowerInvariant().Contains(search) ||
                                     p.Category.ToLowerInvariant().Contains(search);

                bool matchesCategory = category == "Tümü" ||
                                       string.Equals(NormalizePluginCategory(p.Category), category, StringComparison.OrdinalIgnoreCase);

                return matchesSearch && matchesCategory;
            }).ToList();

            DisplayedPlugins.Clear();
            foreach (var p in filtered)
            {
                DisplayedPlugins.Add(p);
            }

            if (SelectedPlugin != null && !DisplayedPlugins.Contains(SelectedPlugin) && DisplayedPlugins.Count > 0)
            {
                SelectedPlugin = DisplayedPlugins[0];
            }
            RefreshCounters();
        }

        private static string NormalizePluginCategory(string? raw)
        {
            return (raw ?? "").Trim() switch
            {
                "Yayın & Oynatıcı" or "Medya & Çalma" => "Yayın & Oynatıcı",
                "Veri & Rehber" or "Veri & Senkron" => "Veri & Web Kaynakları",
                "Meta Veri" => "Meta Veri",
                "Ağ & Paylaşım" or "Sistem & Bakım" => "Ağ & Sistem",
                _ => "Ağ & Sistem"
            };
        }

        public void RefreshSelectedPluginDetails()
        {
            SelectedPluginSettings.Clear();
            SelectedPluginStats.Clear();
            SelectedPluginSites.Clear();

            if (SelectedPlugin != null)
            {
                foreach (var setting in SelectedPlugin.Settings)
                {
                    SelectedPluginSettings.Add(setting);
                }

                var stats = SelectedPlugin.GetStatistics();
                foreach (var kvp in stats)
                {
                    SelectedPluginStats.Add(kvp);
                }

                RefreshSelectedPluginSites();
            }

            OnPropertyChanged(nameof(MediaIntelligenceToolsVisibility));
            OnPropertyChanged(nameof(AiSiteToolsVisibility));
            OnPropertyChanged(nameof(MetadataToolsVisibility));
            OnPropertyChanged(nameof(NetworkToolsVisibility));
            OnPropertyChanged(nameof(WebSitesSummaryVisibility));
            OnPropertyChanged(nameof(WebSitesEmptyVisibility));
        }

        private void RefreshSelectedPluginSites()
        {
            if (SelectedPlugin is not WebStreamingHubPlugin hubPlugin) return;

            var customSites = SmartSiteAnalyzerAi.LoadCustomSites();
            foreach (var s in customSites)
            {
                string filmText = s.VerifiedMoviesCount > 0
                    ? $"Film: {s.DetectedMoviesCount} algılandı ({s.VerifiedMoviesCount} çalışan)"
                    : $"Film: {s.DetectedMoviesCount}";
                string seriesText = s.VerifiedSeriesCount > 0
                    ? $"Dizi: {s.DetectedSeriesCount} algılandı ({s.VerifiedSeriesCount} çalışan)"
                    : $"Dizi: {s.DetectedSeriesCount}";
                string liveText = s.VerifiedLiveCount > 0
                    ? $"Canlı TV: {s.DetectedLiveCount} algılandı ({s.VerifiedLiveCount} çalışan)"
                    : $"Canlı TV: {s.DetectedLiveCount}";

                SelectedPluginSites.Add(new WebSiteDisplayItem
                {
                    SiteId = s.SiteId,
                    DisplayName = s.DisplayName,
                    BaseUrl = s.BaseUrl,
                    LanguageBadge = (s.DefaultLanguage ?? "tr").ToUpperInvariant(),
                    SourceTypeBadge = "Özel AI",
                    IsSiteEnabled = s.IsEnabled,
                    FilmCountText = filmText,
                    SeriesCountText = seriesText,
                    LiveCountText = liveText,
                    RejectedText = $"Elenen Ölü: {s.RejectedDeadCount}",
                    NotesText = string.IsNullOrWhiteSpace(s.AiNotes) ? "AI Web Site Profili" : s.AiNotes,
                    IsCustomSite = true
                });
            }

            var builtInStats = SmartSiteAnalyzerAi.LoadBuiltInSiteStats();
            var trSites = hubPlugin.GetBuiltInSitesWithOverrides("tr");
            var deSites = hubPlugin.GetBuiltInSitesWithOverrides("de");

            foreach (var prof in trSites.Concat(deSites))
            {
                builtInStats.TryGetValue(prof.SiteId, out var st);
                int detMovies = st?.DetectedMoviesCount ?? 0;
                int detSeries = st?.DetectedSeriesCount ?? 0;
                int detLive = st?.DetectedLiveCount ?? 0;
                int movies = st?.VerifiedMoviesCount ?? 0;
                int series = st?.VerifiedSeriesCount ?? 0;
                int live = st?.VerifiedLiveCount ?? 0;
                int rejected = st?.RejectedDeadCount ?? 0;
                bool hasSynced = st != null;
                string langCode = (prof.DefaultLanguage ?? "tr").ToUpperInvariant();

                string builtInFilmText = hasSynced
                    ? (detMovies > 0 ? $"Film: {detMovies:N0} algılandı ({movies:N0} çalışan)" : $"Film: {movies:N0} çalışan")
                    : (prof.SupportsMovies ? "Film: henüz taranmadı" : "Film: 0");
                string builtInSeriesText = hasSynced
                    ? (detSeries > 0 ? $"Dizi: {detSeries:N0} algılandı ({series:N0} çalışan)" : $"Dizi: {series:N0} çalışan")
                    : (prof.SupportsSeries ? "Dizi: henüz taranmadı" : "Dizi: 0");
                string builtInLiveText = hasSynced
                    ? (detLive > 0 ? $"Canlı TV: {detLive:N0} algılandı ({live:N0} çalışan)" : $"Canlı TV: {live:N0} çalışan")
                    : (prof.SupportsLiveTv ? "Canlı TV: henüz taranmadı" : "Canlı TV: 0");

                SelectedPluginSites.Add(new WebSiteDisplayItem
                {
                    SiteId = prof.SiteId,
                    DisplayName = prof.DisplayName,
                    BaseUrl = prof.BaseUrl,
                    LanguageBadge = langCode,
                    SourceTypeBadge = langCode == "TR" ? "Hazır TR" : "Hazır DE",
                    IsSiteEnabled = prof.IsEnabled,
                    FilmCountText = builtInFilmText,
                    SeriesCountText = builtInSeriesText,
                    LiveCountText = builtInLiveText,
                    RejectedText = hasSynced ? $"Elenen Ölü: {rejected}" : (prof.IsEnabled ? "Tarama bekliyor" : "Devre dışı"),
                    NotesText = prof.MirrorUrls.Count > 1
                        ? "Aynalar: " + string.Join(", ", prof.MirrorUrls)
                        : prof.AiNotes,
                    IsCustomSite = false
                });
            }
        }

        public void TogglePlugin(IPlugin? plugin)
        {
            if (plugin == null) return;
            bool newState = !plugin.IsEnabled;
            PluginManager.Instance.SetPluginEnabled(plugin.Id, newState);
            OnPropertyChanged(nameof(SelectedPluginStatusText));
            OnPropertyChanged(nameof(SelectedPluginStatusBadgeColor));
            RefreshCounters();
            RefreshSelectedPluginDetails();
        }

        public void EnableAllPlugins()
        {
            foreach (var p in PluginManager.Instance.Plugins)
            {
                PluginManager.Instance.SetPluginEnabled(p.Id, true);
            }
            RefreshCounters();
            RefreshSelectedPluginDetails();
        }

        public void DisableAllPlugins()
        {
            foreach (var p in PluginManager.Instance.Plugins)
            {
                PluginManager.Instance.SetPluginEnabled(p.Id, false);
            }
            RefreshCounters();
            RefreshSelectedPluginDetails();
        }

        public void SaveSelectedPluginSettings()
        {
            if (SelectedPlugin == null) return;
            PluginManager.Instance.SavePluginSettings(SelectedPlugin);
            PluginActionFeedback = $"💾 '{SelectedPlugin.Name}' ayarları başarıyla kaydedildi.";
            RefreshSelectedPluginDetails();
        }

        public void ResetSelectedPluginSettings()
        {
            if (SelectedPlugin == null) return;
            PluginManager.Instance.ResetPluginSettings(SelectedPlugin);
            PluginActionFeedback = $"↩️ '{SelectedPlugin.Name}' varsayılan fabrika ayarlarına döndürüldü.";
            RefreshSelectedPluginDetails();
        }

        public async Task ExecuteSelectedPluginActionAsync(string actionName, Dictionary<string, object>? parameters = null)
        {
            if (SelectedPlugin == null) return;
            var targetPlugin = SelectedPlugin;
            _isExecutingPluginAction = true;
            PluginActionFeedback = "🔄 İşlem başlatılıyor...";
            try
            {
                string result = await PluginManager.Instance.ExecutePluginActionAsync(targetPlugin.Id, actionName, parameters).ConfigureAwait(false);
                _isExecutingPluginAction = false;
                var disp = System.Windows.Application.Current?.Dispatcher;
                if (disp != null)
                {
                    await disp.InvokeAsync(() =>
                    {
                        _isExecutingPluginAction = false;
                        PluginActionFeedback = result;
                        OnPropertyChanged(nameof(SelectedPluginStatusText));
                        OnPropertyChanged(nameof(SelectedPluginStatusBadgeColor));
                        RefreshSelectedPluginDetails();
                    });
                }
            }
            catch (Exception ex)
            {
                _isExecutingPluginAction = false;
                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    PluginActionFeedback = $"❌ İşlem hatası: {ex.Message}";
                });
            }
        }

        public void RefreshCounters()
        {
            OnPropertyChanged(nameof(TotalPluginsCount));
            OnPropertyChanged(nameof(ActivePluginsCount));
        }

        private List<M3uSourceDisplay> LoadSourcesInternal()
        {
            var result = new List<M3uSourceDisplay>();
            try
            {
                var list = _db.GetAllM3uSources();
                string? defaultUrl = _db.GetDefaultM3uSource();
                if (string.IsNullOrEmpty(defaultUrl) && list.Count > 0)
                {
                    defaultUrl = list[0].Url;
                }

                // Batch fetch all channel counts in a single fast query
                var countsMap = _db.GetAllChannelCountsByPlaylist();

                foreach (var s in list)
                {
                    bool isCloud = s.Url.Contains("github") || s.Url.Contains("raw.githubusercontent");
                    bool isDef = s.IsDefault || (defaultUrl != null && string.Equals(s.Url, defaultUrl, StringComparison.OrdinalIgnoreCase));

                    int count = 0;
                    if (countsMap.TryGetValue(s.Url, out int directCount))
                    {
                        count = directCount;
                    }
                    else
                    {
                        string fileName = System.IO.Path.GetFileName(s.Url.Split('?')[0]);
                        foreach (var kvp in countsMap)
                        {
                            if (kvp.Key.Contains(s.Url, StringComparison.OrdinalIgnoreCase) ||
                                (!string.IsNullOrEmpty(fileName) && kvp.Key.Contains(fileName, StringComparison.OrdinalIgnoreCase)))
                            {
                                count += kvp.Value;
                            }
                        }
                    }

                    result.Add(new M3uSourceDisplay
                    {
                        Url = s.Url,
                        Origin = isCloud ? "Bulut" : "Yerel",
                        Color = isDef ? "#059669" : (isCloud ? "#0369a1" : "#1e293b"),
                        ChannelCount = count,
                        IsDefault = isDef
                    });
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("SettingsViewModel.LoadSourcesInternal error", ex);
            }
            return result;
        }

        private List<IptvAccount> LoadIptvAccountsInternal()
        {
            var result = new List<IptvAccount>();
            try
            {
                var raw = _db.GetAllIptvAccounts();
                if (raw != null)
                {
                    result.AddRange(raw);
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("SettingsViewModel.LoadIptvAccountsInternal error", ex);
            }
            return result;
        }

        public void RefreshSources()
        {
            _ = RefreshSourcesAsync();
        }

        public async Task RefreshSourcesAsync()
        {
            await Task.Run(() =>
            {
                var list = LoadSourcesInternal();
                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    Sources.Clear();
                    foreach (var s in list) Sources.Add(s);
                });
            }).ConfigureAwait(false);
        }

        public void RefreshIptvAccounts()
        {
            _ = RefreshIptvAccountsAsync();
        }

        public async Task RefreshIptvAccountsAsync()
        {
            await Task.Run(() =>
            {
                var list = LoadIptvAccountsInternal();
                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    IptvAccounts.Clear();
                    foreach (var a in list) IptvAccounts.Add(a);
                });
            }).ConfigureAwait(false);
        }

        public void ReAddProviderEpg(IptvAccount? account)
        {
            if (account == null) return;
            var info = IptvAccountInfo.FromAccount(account);
            bool success = IptvAccountHelper.AddOrRefreshProviderEpg(info);
            if (success)
            {
                string cleanHost = IptvAccountHelper.ExtractHostAndPort(account.ServerUrl);
                var mainWin = System.Windows.Application.Current?.MainWindow as StreamMesh.UI.Windows.MainWindow;
                if (mainWin != null)
                {
                    mainWin.ShowToast($"'{account.Name}' EPG kaynağı eklendi ({cleanHost}).");
                }
                else
                {
                    System.Windows.MessageBox.Show($"'{account.Name}' sağlayıcısının XMLTV EPG adresi EPG Rehberine eklendi.\n\nEPG Adresi: http://{cleanHost}/xmltv.php?username={account.Username}&password=***", "EPG Kaynağı Eklendi", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            else
            {
                System.Windows.MessageBox.Show("EPG adresi eklenirken bir hata oluştu.", "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        public async Task StartCloudSyncAsync()
        {
            await _sync.PullFromGitHubAsync();
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public class M3uSourceDisplay
    {
        public string Url { get; set; } = "";
        public string Origin { get; set; } = "Yerel";
        public string Color { get; set; } = "#1e293b";
        public int ChannelCount { get; set; } = 0;
        public bool IsDefault { get; set; } = false;

        public Visibility DefaultBadgeVisibility => IsDefault ? Visibility.Visible : Visibility.Collapsed;
        public Visibility MakeDefaultButtonVisibility => IsDefault ? Visibility.Collapsed : Visibility.Visible;
    }

    public class WebSiteDisplayItem
    {
        public string SiteId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string BaseUrl { get; set; } = "";
        public string LanguageBadge { get; set; } = "TR";
        public string SourceTypeBadge { get; set; } = "Özel AI";
        public bool IsSiteEnabled { get; set; } = true;
        public string FilmCountText { get; set; } = "";
        public string SeriesCountText { get; set; } = "";
        public string LiveCountText { get; set; } = "";
        public string RejectedText { get; set; } = "";
        public string NotesText { get; set; } = "";
        public bool IsCustomSite { get; set; }

        public Visibility RemoveButtonVisibility => IsCustomSite ? Visibility.Visible : Visibility.Collapsed;
        public Visibility NotesVisibility => string.IsNullOrWhiteSpace(NotesText) ? Visibility.Collapsed : Visibility.Visible;
    }
}
