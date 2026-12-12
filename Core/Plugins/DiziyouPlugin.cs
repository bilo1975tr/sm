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
    public class DiziyouPlugin : BasePlugin
    {
        public override string Id => "diziyou_site";
        public override string Name => "Diziyou (Türkçe Yabancı Diziler)";
        public override string Description => "Diziyou web sitesinden Türkçe dublaj ve altyazılı yabancı dizi bölümlerini tarar; yalnızca çalışan HLS akışlarını kütüphaneye ekler.";
        public override string Category => "Veri & Senkron";
        public override string Author => "StreamMesh Web Engine";
        public override string Version => "2.1.0";
        public override string Icon => "📺";

        private int _isRunning;
        private int _lastAdded;
        private int _lastRejected;
        private string _lastSummary = "Henüz taranmadı";

        public DiziyouPlugin()
        {
            AddSetting("BaseUrl", "Site Adresi / Ayna", "https://www.diziyou.love", PluginSettingType.Text, "Diziyou güncel domain veya ayna adresi.");
            AddSetting("MaxItems", "Maksimum İçerik (0 = Tümü)", "0", PluginSettingType.Number, "Taranacak maksimum dizi/bölüm limiti (0 = Sınırsız).");
            AddSetting("VerifyLive", "Yalnızca Canlı Testi Geçenleri Ekle", "true", PluginSettingType.Boolean, "Açılmayan ölü oynatıcıları kesinlikle ele.");
        }

        public override Task InitializeAsync()
        {
            RecordExecution();
            if (!IsEnabled)
            {
                SetStatus("Devre Dışı", "Diziyou eklentisi devre dışı.");
                return Task.CompletedTask;
            }
            SetStatus("Aktif", "Diziyou modülü hazır.");
            return Task.CompletedTask;
        }

        public override async Task<string> ExecuteActionAsync(string actionName, Dictionary<string, object>? parameters = null)
        {
            RecordExecution();
            if (!IsEnabled) return "⚠️ Diziyou eklentisi devre dışı.";

            if (actionName == "Sync" || actionName == "SyncAll" || actionName == "AnalyzeAndAddSite" || actionName == "Test")
            {
                if (Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0)
                    return "⏳ Diziyou taraması zaten devam ediyor...";

                try
                {
                    SaveSettings(DatabaseEngine.Instance);
                    string baseUrl = GetString("BaseUrl", "https://www.diziyou.love").Trim();
                    int maxItems = GetInt("MaxItems", 0);
                    if (maxItems <= 0) maxItems = 25000;
                    bool verifyLive = GetBool("VerifyLive", true);

                    var profile = new WebStreamingSiteProfile
                    {
                        SiteId = "tr_diziyou",
                        DisplayName = "Diziyou",
                        BaseUrl = baseUrl,
                        MirrorUrls = new List<string> { baseUrl, "https://www.diziyou.love", "https://www.diziyou.co" },
                        DefaultLanguage = "tr",
                        AdapterKey = "tr_diziyou",
                        IsBuiltIn = true,
                        SupportsMovies = false,
                        SupportsSeries = true,
                        SeriesPaths = new List<string> { "/", "/dizi-arsivi/" },
                        SearchPathTemplate = "/?s={query}"
                    };

                    SetStatus("İşleniyor", "Diziyou taranıyor...");
                    var report = await WebStreamingService.Instance.SyncSitesAsync(
                        new[] { profile },
                        maxItems,
                        verifyLive,
                        msg => SetStatus("Senkronize Ediliyor", msg),
                        CancellationToken.None).ConfigureAwait(false);

                    _lastAdded = report.VerifiedItemsAdded;
                    _lastRejected = report.RejectedDeadItems;
                    _lastSummary = $"{report.VerifiedEpisodesCount} Dizi Bölümü";

                    SetStatus("Aktif", $"{report.VerifiedItemsAdded} çalışan dizi eklendi.");
                    return $"✅ Diziyou tarandı: {report.VerifiedEpisodesCount} Dizi bölümü eklendi • {report.RejectedDeadItems} ölü elendi.";
                }
                catch (Exception ex)
                {
                    LogService.LogError("[DiziyouPlugin] Sync error", ex);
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
            stats["Çalışan Bölüm"] = _lastAdded.ToString("N0");
            stats["Elenen Ölü"] = _lastRejected.ToString("N0");
            stats["Son Dağılım"] = _lastSummary;
            return stats;
        }
    }
}
