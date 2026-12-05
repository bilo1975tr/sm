using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using StreamMesh.Core.Database;
using StreamMesh.Core.Media;
using StreamMesh.Core.Media.Ai;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Plugins
{
    public class MediaIntelligencePlugin : BasePlugin
    {
        public override string Id => "media_intelligence";
        public override string Name => "Birleşik Medya Zekâsı & Sınıflandırıcı";
        public override string Description => "Dış/internet AI API'si olmadan tüm M3U, Xtream, Stalker ve GEIL.TO içeriklerini 5 sınıfa (TV, Film, Dizi, Radyo, Kamera) ayırır; yerel iptv-org veritabanı + çok dilli NLP + opsiyonel yerel Ollama ile 'und' hatalarını çözer veya temizler.";
        public override string Category => "Meta Veri";
        public override string Author => "StreamMesh AI Core";
        public override string Version => "2.0.0";
        public override string Icon => "🧠";

        private int _lastScannedCount;
        private int _lastUpdatedCount;
        private int _lastCleanedUndCount;
        private int _isRunning;

        public MediaIntelligencePlugin()
        {
            AddSetting("AutoApplyOnSync", "Tam Otomatik Mod (Onaysız Uygula)", "false", PluginSettingType.Boolean,
                "Açıkken analiz ve senkronizasyon sonrası onay penceresi sormadan tüm değişiklikleri uygular. Kapalıyken (Varsayılan / Yarı Otomatik) önce Önizleme & Onay penceresi açılır.");
            AddSetting("ExcludeUnknownLanguage", "und (Dili Bilinmeyen) Yayınları Alma / Temizle", "true", PluginSettingType.Boolean,
                "Dili tespit edilemeyen ('und') yayınları yeni eklemelerde listeye almaz, analizde temizlik için işaretler (Favori ve Kilitli kanallar korunur).");
            AddSetting("AllowedLanguagesFilter", "İzin Verilen Diller Filtresi (Boş = Dili Bilinen Tümü)", "", PluginSettingType.Text,
                "Örneğin: tr, de, en (Virgülle ayırın. Boş bırakılırsa dili tespit edilen tüm yayınlar tutulur).");
            AddSetting("FixCategoriesAndSeries", "5 Tür Sınıflandırma (TV / Film / Dizi / Radyo / Kamera)", "true", PluginSettingType.Boolean,
                "Trafik/güvenlik kameralarını TV'den ayırır, radyoları Radyo altına taşır ve yanlış Film etiketlenmiş dizileri Dizi kategorisine düzeltir.");
            AddSetting("GroupMultiEpisodeSeries", "Çok Bölümlü Serileri Tek Dizi Kartında Topla", "true", PluginSettingType.Boolean,
                "#CNseninle - ... veya Turgay Başyayla İle Lezzet Yolculuğu gibi S01E01 etiketi olmayan serileri de grup/önek kümeleme ile tek Dizi kartında toplar.");
            AddSetting("UseIptvOrgDatabase", "Yerel iptv-org Bilgi Tabanını Kullan", "true", PluginSettingType.Boolean,
                "32.000+ resmi iptv-org kanal/ülke/dil/logo kaydı üzerinden çevrimdışı kimlik ve dil doğrulaması yapar.");
            AddSetting("UseLocalOllama", "Yerel Ollama LLM Desteği (Opsiyonel)", "false", PluginSettingType.Boolean,
                "Çevrimdışı motorun kararsız kaldığı (< güven eşiği veya und) kayıtları yerel bilgisayarınızdaki Ollama (localhost:11434) modeline toplu olarak sorar.");
            AddSetting("OllamaEndpoint", "Ollama Yerel Sunucu Adresi", "http://localhost:11434", PluginSettingType.Text,
                "Yalnızca yerel/LAN Ollama sunucu adresi (ör. http://localhost:11434).");
            AddSetting("OllamaModel", "Ollama Model Adı (Boş = İlk Yüklü Model)", "", PluginSettingType.Text,
                "Örneğin: qwen2.5:7b, llama3.2, mistral (Boş bırakılırsa kurulu ilk model otomatik seçilir).");
            AddSetting("ConfidenceThreshold", "Minimum Güven Eşiği (%40 - %98)", "78", PluginSettingType.Number,
                "Güven skoru bu değerin altında kalan belirsiz kanallar (Ollama açıksa) yerel modele yönlendirilir.");
        }

        public override Task InitializeAsync()
        {
            RecordExecution();
            if (!IsEnabled)
            {
                SetStatus("Devre Dışı", "Birleşik Medya Zekâsı eklentisi devre dışı.");
                return Task.CompletedTask;
            }

            string mode = GetBool("AutoApplyOnSync", false) ? "Tam Otomatik" : "Yarı Otomatik (Önizleme)";
            SetStatus("Aktif", $"Mod: {mode} • Yerel iptv-org: {DatabaseEngine.Instance.GetIptvOrgChannelCount():N0} kayıt");
            return Task.CompletedTask;
        }

        public override async Task<string> ExecuteActionAsync(string actionName, Dictionary<string, object>? parameters = null)
        {
            RecordExecution();

            if (!IsEnabled && actionName != "Rollback" && actionName != "TestOllama")
                return "⚠️ Birleşik Medya Zekâsı eklentisi devre dışı. Önce eklentiyi etkinleştirin.";

            try { SaveSettings(DatabaseEngine.Instance); } catch { }

            if (actionName == "SyncIptvOrg")
            {
                SetStatus("Senkronize Ediliyor", "iptv-org kanal/dil/logo bilgi tabanı güncelleniyor...");
                await new LogoSyncService().SyncNowAsync().ConfigureAwait(false);
                int count = DatabaseEngine.Instance.GetIptvOrgChannelCount();
                SetStatus("Aktif", $"iptv-org güncellendi ({count:N0} kanal).");
                return $"✅ Yerel iptv-org bilgi tabanı güncellendi: {count:N0} resmi kanal, dil, ülke ve logo SQLite'a kaydedildi.";
            }

            if (actionName == "TestOllama")
            {
                string endpoint = GetString("OllamaEndpoint", "http://localhost:11434");
                SetStatus("İşleniyor", $"Yerel Ollama bağlantısı test ediliyor ({endpoint})...");
                var probe = await new OllamaBridgeService().ProbeAsync(endpoint).ConfigureAwait(false);
                if (probe.ok)
                {
                    string modelsText = probe.models.Count > 0 ? string.Join(", ", probe.models.Take(8)) : "Kurulu model bulunamadı";
                    SetStatus("Aktif", $"Ollama hazır ({probe.models.Count} model)");
                    return $"✅ Yerel Ollama sunucusu erişilebilir ({endpoint}).\nYüklü modeller: {modelsText}";
                }
                SetStatus("Uyarı", "Yerel Ollama erişilemedi.");
                return $"⚠️ Yerel Ollama ({endpoint}) yanıt vermedi: {probe.message}";
            }

            if (actionName == "Rollback")
            {
                if (!DatabaseEngine.Instance.HasAnyClassificationBackup())
                    return "ℹ️ Geri alınabilecek kayıtlı bir AI değişiklik yedeği bulunamadı.";

                int restored = await DatabaseEngine.Instance.RollbackLastClassificationBatchAsync().ConfigureAwait(false);
                SetStatus("Aktif", $"Rollback tamamlandı ({restored:N0} kayıt).");
                return $"↩️ Son sınıflandırma işlemi başarıyla geri alındı ({restored:N0} kanal eski haline döndürüldü).";
            }

            if (actionName == "AutoApplyNow" || actionName == "AnalyzeLibrary" || actionName == "Test")
            {
                if (Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0)
                    return "⏳ Medya Zekâsı analizi zaten devam ediyor, lütfen bekleyin.";

                try
                {
                    SetStatus("İşleniyor", "Kütüphane çevrimdışı Medya Zekâsı ile analiz ediliyor...");
                    var report = await MediaIntelligenceEngine.Instance.AnalyzeLibraryAsync().ConfigureAwait(false);
                    _lastScannedCount = report.TotalScanned;

                    if (report.Changes.Count == 0)
                    {
                        SetStatus("Aktif", "Kütüphane temiz, düzeltme gerekmedi.");
                        return $"✅ {report.TotalScanned:N0} içerik tarandı. Düzeltilecek veya temizlenecek sorunlu kayıt bulunamadı.";
                    }

                    var (upd, del) = await MediaIntelligenceEngine.Instance.ApplyChangesAsync(report.Changes).ConfigureAwait(false);
                    _lastUpdatedCount = upd;
                    _lastCleanedUndCount = del;

                    SetStatus("Aktif", $"{upd:N0} düzeltildi, {del:N0} temizlendi.");
                    return $"✅ Tam Otomatik Medya Zekâsı tamamlandı ({report.TotalScanned:N0} tarandı):\n" +
                           $"• Güncellenen: {upd:N0} (Film→Dizi: {report.FilmToSeriesCount:N0}, Dil Çözülen: {report.LanguageResolvedCount:N0}, Kamera: {report.ToCameraCount:N0}, Radyo: {report.ToRadioCount:N0})\n" +
                           $"• Temizlenen (und/filtre dışı): {del:N0}";
                }
                catch (Exception ex)
                {
                    LogService.LogError("[MediaIntelligencePlugin] Analyze/Apply failed", ex);
                    SetStatus("Hata", ex.Message);
                    return $"❌ Medya Zekâsı hatası: {ex.Message}";
                }
                finally
                {
                    Interlocked.Exchange(ref _isRunning, 0);
                }
            }

            return await base.ExecuteActionAsync(actionName, parameters).ConfigureAwait(false);
        }

        public override Dictionary<string, string> GetStatistics()
        {
            var stats = base.GetStatistics();
            stats["Çalışma Modu"] = GetBool("AutoApplyOnSync", false) ? "Tam Otomatik" : "Yarı Otomatik (Önizleme)";
            stats["und Politikası"] = GetBool("ExcludeUnknownLanguage", true) ? "Bilinmeyenleri Temizle/Alma" : "Koru";
            stats["iptv-org DB"] = $"{DatabaseEngine.Instance.GetIptvOrgChannelCount():N0} kanal";
            stats["Ollama LLM"] = GetBool("UseLocalOllama", false) ? "Açık" : "Kapalı";
            if (_lastScannedCount > 0)
            {
                stats["Son Tarama"] = $"{_lastScannedCount:N0} / {_lastUpdatedCount:N0} Düzeltme / {_lastCleanedUndCount:N0} Silinen";
            }
            return stats;
        }
    }
}
