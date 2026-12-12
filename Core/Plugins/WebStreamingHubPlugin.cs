using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using StreamMesh.Core.Media.Web;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Plugins
{
    public class WebStreamingHubPlugin : BasePlugin
    {
        public override string Id => "web_streaming_hub";
        public override string Name => "Web Yayın Siteleri & AI Site Ayrıştırıcı";
        public override string Description => "HDFilmCehennemi, FilmMakinesi, SerienStream, MegaKino gibi Türkçe/Almanca siteler ile eklediğiniz herhangi bir film/dizi/canlı TV sitesini AI ile tarar; yalnızca canlı testi geçen Türkçe ve Almanca videoları kütüphaneye ekler.";
        public override string Category => "Veri & Senkron";
        public override string Author => "StreamMesh Web & AI Engine";
        public override string Version => "2.0.0";
        public override string Icon => "🌐";

        private int _isRunning;
        private int _lastAdded;
        private int _lastRejected;
        private string _lastSummary = "Henüz taranmadı";

        public WebStreamingHubPlugin()
        {
            AddSetting("NewSiteUrl", "Yeni Web Sitesi Adresi (https://...)", "", PluginSettingType.Text,
                "Eklemek istediğiniz film, dizi veya canlı TV sitesinin adresini yazın (ör: https://yeni-site.com) ve sağdaki butona basın. Kutu boşken butona basarsanız kayıtlı tüm siteler taranır.");
            AddSetting("IncludeTurkishSites", "Türkçe Hazır Siteleri Dahil Et (HDFilmCehennemi, FilmMakinesi vb.)", "true", PluginSettingType.Boolean,
                "Yerleşik Türkçe film ve dizi web sitelerini tarama ve Küresel Arama kapsamına alır.");
            AddSetting("IncludeGermanSites", "Almanca Hazır Siteleri Dahil Et (SerienStream, Filmo, MegaKino vb.)", "true", PluginSettingType.Boolean,
                "Yerleşik Almanca (GerDub / GerSub) film ve dizi web sitelerini tarama ve Küresel Arama kapsamına alır.");
            AddSetting("VerifyVideosBeforeAdding", "Yalnızca Canlı Testi Geçen Videoları Ekle", "true", PluginSettingType.Boolean,
                "Açılmayan veya bot korumalı ölü oynatıcıları kütüphaneye kesinlikle eklemez.");
            AddSetting("StrictTrDeOnly", "Sadece Türkçe ve Almanca Kaynakları Kabul Et", "true", PluginSettingType.Boolean,
                "Yabancı (İngilizce/Rusça/vb.) yalnızca alt-dilli akışları filtreler.");
            AddSetting("UseLocalOllama", "Yerel Ollama AI Sınıflandırmasını Kullan", "true", PluginSettingType.Boolean,
                "Varsa yerel Ollama modeliyle düşük güvenli başlıkları Film / Dizi / Canlı TV olarak rafine eder.");
            AddSetting("IncludeInGlobalSearch", "Küresel Arama'da Web Sitelerini Tara", "true", PluginSettingType.Boolean,
                "Küresel Arama ekranında kayıtlı özel AI sitelerini ve Türkçe/Almanca web sitelerini anlık sorgular.");
            AddSetting("MaxItemsPerSite", "Site Başına Maksimum İçerik (0 = Tümü)", "0", PluginSettingType.Number,
                "Her siteden canlı video testi yapılıp kütüphaneye eklenecek maksimum video sayfası (1-25000, 0 yazarsanız keşfedilen tüm içerikler taranır).");
            AddSetting("MirrorOverrides", "Güncel Ayna Adresleri / Domain Güncellemeleri (Opsiyonel)", "", PluginSettingType.Text,
                "Engellenen veya adres değiştiren siteler için yeni adresleri virgülle yazın (ör: https://www.hdfilmcehennemi.cx).");
            AddSetting("UseCloudflareBrowserSolver", "Cloudflare / Bot Çözücü (WebView2 & FlareSolverr)", "true", PluginSettingType.Boolean,
                "Standart HTTP isteklerinde 403/Cloudflare engeline takılan siteleri (ör. HDFilmCehennemi) yerleşik WebView2 tarayıcı motoru veya FlareSolverr ile otomatik çözer.");
            AddSetting("AllowInteractiveCloudflarePrompt", "Gerekirse Etkileşimli Doğrulama Penceresi Aç", "true", PluginSettingType.Boolean,
                "Arka plan WebView2 çözümü Turnstile/insan doğrulamasına takılırsa tek seferlik doğrulama penceresi gösterir ve çerezleri önbelleğe alır.");
            AddSetting("FlareSolverrEndpoint", "FlareSolverr API Adresi (Opsiyonel)", "http://localhost:8191/v1", PluginSettingType.Text,
                "Sistemde FlareSolverr çalışıyorsa öncelikli olarak kullanılır; erişilemez veya boş bırakılırsa doğrudan yerleşik WebView2 kullanılır.");
        }

        public override void LoadSettings(Core.Database.DatabaseEngine db)
        {
            base.LoadSettings(db);
            string cur = GetString("MaxItemsPerSite", "500").Trim();
            if (cur == "15")
            {
                SetSettingValue("MaxItemsPerSite", "500");
                try { db.SetSetting($"Plugin_{Id}_MaxItemsPerSite", "500"); } catch { }
            }
        }

        private int GetEffectiveMaxItems()
        {
            int raw = GetInt("MaxItemsPerSite", 500);
            if (raw <= 0) return 25000;
            return Math.Clamp(raw, 1, 25000);
        }

        public List<WebStreamingSiteProfile> GetBuiltInSitesWithOverrides(string languageFilter)
        {
            var builtins = string.Equals(languageFilter, "tr", StringComparison.OrdinalIgnoreCase)
                ? WebStreamingSiteCatalog.GetBuiltInTurkishSites()
                : WebStreamingSiteCatalog.GetBuiltInGermanSites();

            var disabledIds = SmartSiteAnalyzerAi.LoadDisabledBuiltInSiteIds();
            var customMirrors = (GetString("MirrorOverrides", "") ?? "")
                .Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(SmartSiteAnalyzerAi.NormalizeRootUrl)
                .Where(x => !string.IsNullOrEmpty(x))
                .ToList();

            foreach (var site in builtins)
            {
                site.IsEnabled = !disabledIds.Contains(site.SiteId);
                if (customMirrors.Count > 0)
                {
                    foreach (var ov in customMirrors)
                    {
                        string hostKey = site.DisplayName.Split(' ')[0].Replace(".to", "").Replace("-", "").ToLowerInvariant();
                        string cleanOv = ov.Replace("-", "").ToLowerInvariant();
                        if (cleanOv.Contains(hostKey, StringComparison.OrdinalIgnoreCase) &&
                            !site.MirrorUrls.Contains(ov, StringComparer.OrdinalIgnoreCase))
                        {
                            site.MirrorUrls.Insert(0, ov);
                            site.BaseUrl = ov;
                        }
                    }
                }
            }

            return builtins;
        }

        public List<WebStreamingSiteProfile> GetEnabledTurkishSites()
        {
            if (!GetBool("IncludeTurkishSites", true)) return new List<WebStreamingSiteProfile>();
            return GetBuiltInSitesWithOverrides("tr").Where(s => s.IsEnabled).ToList();
        }

        public List<WebStreamingSiteProfile> GetEnabledGermanSites()
        {
            if (!GetBool("IncludeGermanSites", true)) return new List<WebStreamingSiteProfile>();
            return GetBuiltInSitesWithOverrides("de").Where(s => s.IsEnabled).ToList();
        }

        public List<WebStreamingSiteProfile> GetEnabledCustomSites() =>
            SmartSiteAnalyzerAi.LoadCustomSites().Where(s => s.IsEnabled).ToList();

        public List<WebStreamingSiteProfile> GetEnabledAllSites()
        {
            var all = new List<WebStreamingSiteProfile>();
            all.AddRange(GetEnabledCustomSites());
            all.AddRange(GetEnabledTurkishSites());
            all.AddRange(GetEnabledGermanSites());
            return all;
        }

        public override Task InitializeAsync()
        {
            RecordExecution();
            if (!IsEnabled)
            {
                SetStatus("Devre Dışı", "Web yayın siteleri ve AI ayrıştırıcı devre dışı.");
                return Task.CompletedTask;
            }

            int customCount = SmartSiteAnalyzerAi.LoadCustomSites().Count;
            int builtInCount = GetEnabledTurkishSites().Count + GetEnabledGermanSites().Count;
            SetStatus("Aktif", $"{customCount} özel AI sitesi + {builtInCount} hazır TR/DE sitesi hazır.");
            return Task.CompletedTask;
        }

        public override async Task<string> ExecuteActionAsync(string actionName, Dictionary<string, object>? parameters = null)
        {
            RecordExecution();
            if (!IsEnabled)
                return "⚠️ Web Yayın Siteleri eklentisi devre dışı. Önce etkinleştirin.";

            if (actionName == "ClearDeadQuarantine")
            {
                int prev = VideoSourceVerifier.DeadQuarantineCount;
                VideoSourceVerifier.ClearQuarantine();
                SetStatus("Aktif", "Ölü video önbelleği temizlendi.");
                return $"🧹 Ölü video ve oynatıcı önbelleği temizlendi ({prev} karantina kaydı sıfırlandı).";
            }

            if (actionName == "ToggleSiteEnabled")
            {
                string siteId = parameters != null && parameters.TryGetValue("siteId", out var idObj) ? idObj?.ToString() ?? "" : "";
                bool enabled = parameters != null && parameters.TryGetValue("enabled", out var enObj) && enObj is bool b ? b : true;

                var custom = SmartSiteAnalyzerAi.LoadCustomSites();
                var customTarget = custom.FirstOrDefault(s => string.Equals(s.SiteId, siteId, StringComparison.OrdinalIgnoreCase));
                if (customTarget != null)
                {
                    customTarget.IsEnabled = enabled;
                    SmartSiteAnalyzerAi.UpsertCustomSite(customTarget);
                    return enabled
                        ? $"✅ '{customTarget.DisplayName}' etkinleştirildi."
                        : $"⏸️ '{customTarget.DisplayName}' devre dışı bırakıldı.";
                }

                SmartSiteAnalyzerAi.SetBuiltInSiteEnabled(siteId, enabled);
                return enabled ? "✅ Site tarama listesine dahil edildi." : "⏸️ Site tarama listesinden geçici olarak çıkarıldı.";
            }

            if (actionName == "RemoveCustomSite")
            {
                string siteId = parameters != null && parameters.TryGetValue("siteId", out var idObj) ? idObj?.ToString() ?? "" : "";
                bool removed = SmartSiteAnalyzerAi.RemoveCustomSite(siteId);
                if (removed)
                {
                    int remaining = SmartSiteAnalyzerAi.LoadCustomSites().Count;
                    SetStatus("Aktif", $"{remaining} özel AI web sitesi kayıtlı.");
                    return "🗑️ Seçilen özel web sitesi listeden kaldırıldı.";
                }
                return "⚠️ Kaldırılacak özel site bulunamadı.";
            }

            if (actionName == "SyncSingleSite" || actionName == "SyncSingleCustomSite")
            {
                string siteId = parameters != null && parameters.TryGetValue("siteId", out var idObj) ? idObj?.ToString() ?? "" : "";
                return await SyncSingleSiteAsync(siteId).ConfigureAwait(false);
            }

            if (actionName == "SyncAllSites" || actionName == "SyncAllCustomSites")
            {
                return await SyncMultipleSitesAsync(customOnly: actionName == "SyncAllCustomSites").ConfigureAwait(false);
            }

            if (actionName == "AnalyzeOrSync" || actionName == "AnalyzeAndAddSite" || actionName == "Test")
            {
                string rawUrl = (GetString("NewSiteUrl", "") ?? "").Trim();
                if (string.IsNullOrWhiteSpace(rawUrl))
                {
                    return await SyncMultipleSitesAsync(customOnly: false).ConfigureAwait(false);
                }

                return await AnalyzeAndAddSiteAsync(rawUrl).ConfigureAwait(false);
            }

            return await base.ExecuteActionAsync(actionName, parameters);
        }

        private async Task<string> AnalyzeAndAddSiteAsync(string rawUrl)
        {
            string normalizedInput = SmartSiteAnalyzerAi.NormalizeRootUrl(rawUrl);
            var existingBuiltIn = GetBuiltInSitesWithOverrides("tr")
                .Concat(GetBuiltInSitesWithOverrides("de"))
                .FirstOrDefault(b =>
                    string.Equals(SmartSiteAnalyzerAi.NormalizeRootUrl(b.BaseUrl), normalizedInput, StringComparison.OrdinalIgnoreCase) ||
                    b.MirrorUrls.Any(m => string.Equals(SmartSiteAnalyzerAi.NormalizeRootUrl(m), normalizedInput, StringComparison.OrdinalIgnoreCase)));

            if (existingBuiltIn != null)
            {
                SmartSiteAnalyzerAi.SetBuiltInSiteEnabled(existingBuiltIn.SiteId, true);
                SetSettingValue("NewSiteUrl", "");
                try { SaveSettings(Core.Database.DatabaseEngine.Instance); } catch { }
                return await SyncSingleSiteAsync(existingBuiltIn.SiteId).ConfigureAwait(false);
            }

            if (Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0)
                return "⏳ AI site analizi veya tarama zaten devam ediyor, lütfen bekleyin.";

            try
            {
                try { SaveSettings(Core.Database.DatabaseEngine.Instance); } catch { }

                bool useOllama = GetBool("UseLocalOllama", true);
                bool verifyLive = GetBool("VerifyVideosBeforeAdding", true);
                int maxItems = GetEffectiveMaxItems();

                SetStatus("İşleniyor", $"[1/1] {rawUrl}: site yapısı AI ile inceleniyor...");
                var analysis = await SmartSiteAnalyzerAi.AnalyzeSiteAsync(rawUrl, useOllama, 25000, CancellationToken.None).ConfigureAwait(false);
                if (!analysis.Success)
                {
                    SetStatus("Uyarı", analysis.SummaryMessage);
                    return $"❌ {analysis.SummaryMessage}";
                }

                SmartSiteAnalyzerAi.UpsertCustomSite(analysis.Profile);

                SetStatus("Senkronize Ediliyor", $"[1/1] {analysis.Profile.DisplayName}: videolar canlı test ediliyor...");
                var syncReport = await WebStreamingService.Instance.SyncSitesAsync(
                    new[] { analysis.Profile },
                    maxItems,
                    verifyLive,
                    msg => SetStatus("Senkronize Ediliyor", msg),
                    CancellationToken.None).ConfigureAwait(false);

                _lastAdded = syncReport.VerifiedItemsAdded;
                _lastRejected = syncReport.RejectedDeadItems;
                _lastSummary = $"{analysis.DetectedMoviesCount} Film / {analysis.DetectedSeriesCount} Dizi / {analysis.DetectedLiveCount} Canlı TV";

                SetSettingValue("NewSiteUrl", "");
                try { SaveSettings(Core.Database.DatabaseEngine.Instance); } catch { }

                SetStatus("Aktif", $"{analysis.Profile.DisplayName}: {syncReport.VerifiedItemsAdded} çalışan video eklendi.");
                return $"✅ {analysis.SummaryMessage} ({analysis.Profile.BaseUrl})\n🎬 Canlı Video Testi: {syncReport.VerifiedItemsAdded} çalışan video kütüphaneye eklendi ({syncReport.VerifiedMoviesCount} Film, {syncReport.VerifiedEpisodesCount} Dizi, {syncReport.VerifiedLiveCount} Canlı TV) • {syncReport.RejectedDeadItems} açılmayan video elendi.";
            }
            catch (Exception ex)
            {
                LogService.LogError("[WebStreamingHubPlugin] AnalyzeAndAddSite error", ex);
                SetStatus("Hata", ex.Message);
                return $"❌ Site analiz hatası: {ex.Message}";
            }
            finally
            {
                Interlocked.Exchange(ref _isRunning, 0);
            }
        }

        private async Task<string> SyncSingleSiteAsync(string siteId)
        {
            var customTarget = SmartSiteAnalyzerAi.LoadCustomSites().FirstOrDefault(s => string.Equals(s.SiteId, siteId, StringComparison.OrdinalIgnoreCase));
            WebStreamingSiteProfile? builtInTarget = null;
            if (customTarget == null)
            {
                builtInTarget = GetBuiltInSitesWithOverrides("tr").FirstOrDefault(s => string.Equals(s.SiteId, siteId, StringComparison.OrdinalIgnoreCase))
                    ?? GetBuiltInSitesWithOverrides("de").FirstOrDefault(s => string.Equals(s.SiteId, siteId, StringComparison.OrdinalIgnoreCase));
            }

            if (customTarget == null && builtInTarget == null)
                return "⚠️ Seçilen web sitesi bulunamadı.";

            if (Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0)
                return "⏳ Web sitesi taraması zaten devam ediyor, lütfen bekleyin.";

            try
            {
                bool useOllama = GetBool("UseLocalOllama", true);
                bool verifyLive = GetBool("VerifyVideosBeforeAdding", true);
                int maxItems = GetEffectiveMaxItems();

                WebStreamingSiteProfile siteToSync;
                if (customTarget != null)
                {
                    SetStatus("İşleniyor", $"[1/1] {customTarget.DisplayName} ({customTarget.BaseUrl}): AI site yapısı güncelleniyor...");
                    var reAnalysis = await SmartSiteAnalyzerAi.AnalyzeSiteAsync(customTarget.BaseUrl, useOllama, 25000, CancellationToken.None).ConfigureAwait(false);
                    siteToSync = reAnalysis.Success ? reAnalysis.Profile : customTarget;
                    siteToSync.IsEnabled = customTarget.IsEnabled;
                    if (reAnalysis.Success) SmartSiteAnalyzerAi.UpsertCustomSite(siteToSync);
                }
                else
                {
                    siteToSync = builtInTarget!;
                    siteToSync.IsEnabled = true;
                }

                SetStatus("Senkronize Ediliyor", $"[1/1] {siteToSync.DisplayName}: tarama ve canlı test başlatılıyor...");
                var report = await WebStreamingService.Instance.SyncSitesAsync(
                    new[] { siteToSync },
                    maxItems,
                    verifyLive,
                    msg => SetStatus("Senkronize Ediliyor", msg),
                    CancellationToken.None).ConfigureAwait(false);

                _lastAdded = report.VerifiedItemsAdded;
                _lastRejected = report.RejectedDeadItems;
                _lastSummary = $"{report.VerifiedMoviesCount} Film / {report.VerifiedEpisodesCount} Dizi / {report.VerifiedLiveCount} Canlı TV";

                SetStatus("Aktif", $"{siteToSync.DisplayName}: {report.VerifiedItemsAdded} çalışan video eklendi.");
                return $"✅ {siteToSync.DisplayName} ({siteToSync.BaseUrl}) güncellendi: {report.VerifiedMoviesCount} Film, {report.VerifiedEpisodesCount} Dizi, {report.VerifiedLiveCount} Canlı TV doğrulandı • {report.RejectedDeadItems} açılmayan elendi.";
            }
            catch (Exception ex)
            {
                LogService.LogError("[WebStreamingHubPlugin] SyncSingleSite error", ex);
                SetStatus("Hata", ex.Message);
                return $"❌ Site taranırken hata: {ex.Message}";
            }
            finally
            {
                Interlocked.Exchange(ref _isRunning, 0);
            }
        }

        private async Task<string> SyncMultipleSitesAsync(bool customOnly)
        {
            var targets = customOnly ? GetEnabledCustomSites() : GetEnabledAllSites();
            if (targets.Count == 0)
                return "⚠️ Taranacak aktif web sitesi bulunamadı. Yeni bir site adresi ekleyin veya hazır Türkçe/Almanca siteleri etkinleştirin.";

            if (Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0)
                return "⏳ Web sitesi taraması zaten devam ediyor, lütfen bekleyin.";

            try
            {
                try { SaveSettings(Core.Database.DatabaseEngine.Instance); } catch { }
                int maxItems = GetEffectiveMaxItems();
                bool verifyLive = GetBool("VerifyVideosBeforeAdding", true);

                SetStatus("Senkronize Ediliyor", $"[0/{targets.Count}] {targets.Count} web sitesi taranmak üzere hazırlanıyor...");
                var report = await WebStreamingService.Instance.SyncSitesAsync(
                    targets,
                    maxItems,
                    verifyLive,
                    msg => SetStatus("Senkronize Ediliyor", msg),
                    CancellationToken.None).ConfigureAwait(false);

                _lastAdded = report.VerifiedItemsAdded;
                _lastRejected = report.RejectedDeadItems;
                _lastSummary = $"{report.VerifiedMoviesCount} Film / {report.VerifiedEpisodesCount} Dizi / {report.VerifiedLiveCount} Canlı TV";

                SetStatus("Aktif", $"{report.VerifiedItemsAdded} çalışan video eklendi ({report.RejectedDeadItems} ölü elendi).");
                string notesJoined = report.SiteNotes.Count > 0 ? "\n" + string.Join("\n", report.SiteNotes) : "";
                return $"✅ {report.SitesReachable}/{report.SitesScanned} web sitesi tarandı: {report.VerifiedItemsAdded} çalışan video eklendi ({report.VerifiedMoviesCount} Film, {report.VerifiedEpisodesCount} Dizi, {report.VerifiedLiveCount} Canlı TV) • {report.RejectedDeadItems} açılmayan video elendi.{notesJoined}";
            }
            catch (Exception ex)
            {
                LogService.LogError("[WebStreamingHubPlugin] SyncMultipleSites error", ex);
                SetStatus("Hata", ex.Message);
                return $"❌ Siteler taranırken hata: {ex.Message}";
            }
            finally
            {
                Interlocked.Exchange(ref _isRunning, 0);
            }
        }

        public override Dictionary<string, string> GetStatistics()
        {
            var stats = base.GetStatistics();
            stats["Özel AI Siteler"] = SmartSiteAnalyzerAi.LoadCustomSites().Count.ToString();
            stats["Hazır TR / DE Siteler"] = $"{GetEnabledTurkishSites().Count} TR / {GetEnabledGermanSites().Count} DE";
            stats["Çalışan Video"] = _lastAdded.ToString("N0");
            stats["Elenen Ölü Video"] = _lastRejected.ToString("N0");
            stats["Son Dağılım"] = _lastSummary;
            stats["Ölü Önbellek"] = VideoSourceVerifier.DeadQuarantineCount.ToString("N0");
            stats["CF / Bot Çözücü"] = GetBool("UseCloudflareBrowserSolver", true) ? "WebView2 + FlareSolverr" : "Kapalı";
            return stats;
        }
    }
}
