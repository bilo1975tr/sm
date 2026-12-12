using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using StreamMesh.Core.Database;
using StreamMesh.Core.Media.Web;
using StreamMesh.Core.Utils;
using StreamMesh.Models;

namespace StreamMesh.Core.Plugins
{
    public class HdFilmCehennemiPlugin : BasePlugin
    {
        public override string Id => "hdfilmcehennemi_site";
        public override string Name => "HDFilmCehennemi (Türkçe Film & Dizi)";
        public override string Description => "HDFilmCehennemi web sitesinden Türkçe dublaj ve altyazılı film ve dizi içeriklerini tarar; yalnızca canlı testi geçen çalışan videoları kütüphaneye ekler.";
        public override string Category => "Veri & Senkron";
        public override string Author => "StreamMesh Web Engine";
        public override string Version => "2.1.0";
        public override string Icon => "🎬";

        private int _isRunning;
        private int _lastAdded;
        private int _lastRejected;
        private string _lastSummary = "Henüz taranmadı";

        public HdFilmCehennemiPlugin()
        {
            AddSetting("BaseUrl", "Site Adresi / Ayna", "https://www.hdfilmcehennemi.nl", PluginSettingType.Text, "HDFilmCehennemi güncel domain veya ayna adresi.");
            AddSetting("MaxItems", "Maksimum İçerik (0 = Tümü)", "0", PluginSettingType.Number, "Taranacak maksimum sayfa/içerik limiti (0 = Sınırsız).");
            AddSetting("VerifyLive", "Yalnızca Canlı Testi Geçenleri Ekle", "true", PluginSettingType.Boolean, "Açılmayan ölü oynatıcıları kesinlikle ele.");
        }

        public override Task InitializeAsync()
        {
            RecordExecution();
            if (!IsEnabled)
            {
                SetStatus("Devre Dışı", "HDFilmCehennemi eklentisi devre dışı.");
                return Task.CompletedTask;
            }
            SetStatus("Aktif", "HDFilmCehennemi modülü hazır.");
            return Task.CompletedTask;
        }

        public override async Task<string> ExecuteActionAsync(string actionName, Dictionary<string, object>? parameters = null)
        {
            RecordExecution();
            if (!IsEnabled) return "⚠️ HDFilmCehennemi eklentisi devre dışı.";

            if (actionName == "Sync" || actionName == "SyncAll" || actionName == "AnalyzeAndAddSite" || actionName == "Test")
            {
                if (Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0)
                    return "⏳ HDFilmCehennemi taraması zaten devam ediyor...";

                try
                {
                    SaveSettings(DatabaseEngine.Instance);
                    string baseUrl = GetString("BaseUrl", "https://www.hdfilmcehennemi.nl").Trim();
                    int maxItems = GetInt("MaxItems", 0);
                    if (maxItems <= 0) maxItems = 25000;
                    bool verifyLive = GetBool("VerifyLive", true);

                    var mirrorUrls = new List<string> { baseUrl, "https://www.hdfilmcehennemi.nl", "https://www.hdfilmcehennemi.ws", "https://www.hdfilmcehennemi.sh", "https://www.hdfilmcehennemi.cx" };
                    if (PluginManager.Instance.GetPluginById("web_streaming_hub") is WebStreamingHubPlugin hub)
                    {
                        var overrides = (hub.GetString("MirrorOverrides", "") ?? "")
                            .Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(SmartSiteAnalyzerAi.NormalizeRootUrl)
                            .Where(x => !string.IsNullOrEmpty(x) && x.Contains("hdfilmcehennemi", StringComparison.OrdinalIgnoreCase));
                        foreach (var ov in overrides)
                        {
                            if (!mirrorUrls.Contains(ov, StringComparer.OrdinalIgnoreCase))
                                mirrorUrls.Insert(0, ov);
                        }
                    }

                    var profile = new WebStreamingSiteProfile
                    {
                        SiteId = "tr_hdfilmcehennemi",
                        DisplayName = "HDFilmCehennemi",
                        BaseUrl = baseUrl,
                        MirrorUrls = mirrorUrls.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                        DefaultLanguage = "tr",
                        AdapterKey = "tr_wordpress",
                        IsBuiltIn = true,
                        SupportsMovies = true,
                        SupportsSeries = true,
                        MoviePaths = new List<string> { "/", "/yabanci-film-izle/", "/turkce-dublaj-izle/" },
                        SeriesPaths = new List<string> { "/dizi/", "/yabanci-dizi-izle/" },
                        SearchPathTemplate = "/arama?q={query}"
                    };

                    SetStatus("İşleniyor", "HDFilmCehennemi taranıyor (Cloudflare koruması varsa WebView2/FlareSolverr devreye girer)...");
                    var report = await WebStreamingService.Instance.SyncSitesAsync(
                        new[] { profile },
                        maxItems,
                        verifyLive,
                        msg => SetStatus("Senkronize Ediliyor", msg),
                        CancellationToken.None).ConfigureAwait(false);

                    _lastAdded = report.VerifiedItemsAdded;
                    _lastRejected = report.RejectedDeadItems;
                    _lastSummary = $"{report.VerifiedMoviesCount} Film / {report.VerifiedEpisodesCount} Dizi";

                    if (report.SitesReachable == 0)
                    {
                        string reason = report.SiteNotes.FirstOrDefault() ?? "Siteye erişilemedi veya Cloudflare/bot korumasına takıldı.";
                        SetStatus("Uyarı", reason);
                        return $"❌ HDFilmCehennemi açılamadı: {reason}";
                    }

                    SetStatus("Aktif", $"{report.VerifiedItemsAdded} çalışan video eklendi.");
                    return $"✅ HDFilmCehennemi tarandı: {report.VerifiedMoviesCount} Film, {report.VerifiedEpisodesCount} Dizi eklendi • {report.RejectedDeadItems} ölü elendi.";
                }
                catch (Exception ex)
                {
                    LogService.LogError("[HdFilmCehennemiPlugin] Sync error", ex);
                    SetStatus("Hata", ex.Message);
                    return $"❌ Hata: {ex.Message}";
                }
                finally
                {
                    Interlocked.Exchange(ref _isRunning, 0);
                }
            }

            return await base.ExecuteActionAsync(actionName, parameters);
        }

        public override Dictionary<string, string> GetStatistics()
        {
            var stats = base.GetStatistics();
            stats["Çalışan Video"] = _lastAdded.ToString("N0");
            stats["Elenen Ölü"] = _lastRejected.ToString("N0");
            stats["Son Dağılım"] = _lastSummary;
            return stats;
        }
    }
}
