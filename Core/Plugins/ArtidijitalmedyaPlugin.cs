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
    public class ArtidijitalmedyaPlugin : BasePlugin
    {
        public override string Id => "artidijitalmedya_site";
        public override string Name => "Artı Dijital Medya (Canlı TV Kanalları)";
        public override string Description => "Artı Dijital Medya (artidijitalmedya.com) üzerinden tüm ulusal ve yerel Canlı TV kanallarını doğrudan ve hızlı .m3u8 akışlarıyla kütüphaneye aktarır.";
        public override string Category => "Veri & Senkron";
        public override string Author => "StreamMesh Web Engine";
        public override string Version => "2.1.0";
        public override string Icon => "📡";

        private int _isRunning;
        private int _lastAdded;
        private int _lastRejected;
        private string _lastSummary = "Henüz taranmadı";

        public ArtidijitalmedyaPlugin()
        {
            AddSetting("BaseUrl", "Site Adresi", "https://artidijitalmedya.com", PluginSettingType.Text, "Artı Dijital Medya web adresi.");
            AddSetting("VerifyLive", "Yalnızca Canlı Testi Geçenleri Ekle", "true", PluginSettingType.Boolean, "Açılmayan kanalları ele.");
        }

        public override Task InitializeAsync()
        {
            RecordExecution();
            if (!IsEnabled)
            {
                SetStatus("Devre Dışı", "Artı Dijital Medya eklentisi devre dışı.");
                return Task.CompletedTask;
            }
            SetStatus("Aktif", "Artı Dijital Medya modülü hazır.");
            return Task.CompletedTask;
        }

        public override async Task<string> ExecuteActionAsync(string actionName, Dictionary<string, object>? parameters = null)
        {
            RecordExecution();
            if (!IsEnabled) return "⚠️ Artı Dijital Medya eklentisi devre dışı.";

            if (actionName == "Sync" || actionName == "SyncAll" || actionName == "AnalyzeAndAddSite" || actionName == "Test")
            {
                if (Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0)
                    return "⏳ Artı Dijital Medya taraması zaten devam ediyor...";

                try
                {
                    SaveSettings(DatabaseEngine.Instance);
                    string baseUrl = GetString("BaseUrl", "https://artidijitalmedya.com").Trim();
                    bool verifyLive = GetBool("VerifyLive", true);

                    var profile = new WebStreamingSiteProfile
                    {
                        SiteId = "tr_artidijitalmedya",
                        DisplayName = "Artı Dijital Medya",
                        BaseUrl = baseUrl,
                        MirrorUrls = new List<string> { baseUrl },
                        DefaultLanguage = "tr",
                        AdapterKey = "tr_livetv_spa",
                        IsBuiltIn = true,
                        SupportsMovies = false,
                        SupportsSeries = false,
                        SupportsLiveTv = true,
                        LivePaths = new List<string> { "/", "/kanallar" }
                    };

                    SetStatus("İşleniyor", "Artı Dijital Medya kanalları taranıyor...");
                    var report = await WebStreamingService.Instance.SyncSitesAsync(
                        new[] { profile },
                        500,
                        verifyLive,
                        msg => SetStatus("Senkronize Ediliyor", msg),
                        CancellationToken.None).ConfigureAwait(false);

                    _lastAdded = report.VerifiedItemsAdded;
                    _lastRejected = report.RejectedDeadItems;
                    _lastSummary = $"{report.VerifiedLiveCount} Canlı TV Kanalı";

                    SetStatus("Aktif", $"{report.VerifiedLiveCount} çalışan kanal eklendi.");
                    return $"✅ Artı Dijital Medya tarandı: {report.VerifiedLiveCount} Canlı TV kanalı eklendi • {report.RejectedDeadItems} ölü elendi.";
                }
                catch (Exception ex)
                {
                    LogService.LogError("[ArtidijitalmedyaPlugin] Sync error", ex);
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
            stats["Çalışan Kanal"] = _lastAdded.ToString("N0");
            stats["Elenen Ölü"] = _lastRejected.ToString("N0");
            stats["Son Dağılım"] = _lastSummary;
            return stats;
        }
    }
}
