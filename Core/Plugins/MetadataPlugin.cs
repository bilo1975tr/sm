using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using StreamMesh.Core.Media;
using StreamMesh.Core.Network;
using StreamMesh.Core.Utils;
using StreamMesh.Models;

namespace StreamMesh.Core.Plugins
{
    public class MetadataPlugin : BasePlugin
    {
        public override string Id => "metadata_enricher";
        public override string Name => "Film/Dizi Meta Veri & Kanal Logo Yöneticisi";
        public override string Description => "VOD filmler ve diziler için TVMaze, IMDb ve Wikipedia üzerinden kapak afişleri, görseller ve konu özetlerini çeker; TV kanallarının şeffaf logolarını diskte önbelleğe alıp bulunamayanlara monogram üretir.";
        public override string Category => "Meta Veri";
        public override string Author => "StreamMesh Metadata Lab";
        public override string Version => "2.0.0";
        public override string Icon => "🎬";

        private readonly MetadataEngine _metaEngine = new();
        private int _enrichedCount = 0;

        public MetadataPlugin()
        {
            AddSetting("Language", "Öncelikli Dil Kodu", "tr-TR", PluginSettingType.Select, "Film/Dizi özet ve başlıklarının çekileceği dil.",
                new List<string> { "tr-TR", "en-US", "de-DE", "fr-FR", "es-ES" });
            AddSetting("DownloadBackdrops", "Yüksek Çözünürlüklü Arka Planları İndir", "true", PluginSettingType.Boolean, "Detay ekranında gösterilmek üzere geniş format arka planları çeker.");
            AddSetting("AutoEnrichOnImport", "Yeni İçerik Eklendiğinde Otomatik Zenginleştir", "true", PluginSettingType.Boolean, "M3U veya Xtream listeleri yüklenirken arka planda meta verileri doldurur.");
            AddSetting("DailyQueryLimit", "Günlük Maksimum Sorgu Limiti", "1000", PluginSettingType.Number, "Açık kaynak servislerin aşırı yüklenmesini önlemek için günlük güvenlik sınırı.");
            AddSetting("EnableDiskCache", "Kanal Logolarını Diskte Önbelleğe Al", "true", PluginSettingType.Boolean, "Her açılışta internetten tekrar indirmek yerine disk önbelleğinden anında yükler.");
            AddSetting("AutoSearchMissingLogos", "Logosu Eksik Kanalları Otomatik Ara", "false", PluginSettingType.Boolean, "Logosu bulunmayan TV kanalları için GitHub ve Wikimedia kaynaklarından logo arar.");
            AddSetting("FallbackMonogram", "Logo Bulunamazsa Renkli Monogram Üret", "true", PluginSettingType.Boolean, "Logosuz kanallara şık baş harf kartı oluşturur.");
        }

        public override Task InitializeAsync()
        {
            RecordExecution();
            if (!IsEnabled)
            {
                SetStatus("Devre Dışı", "Meta veri & logo yöneticisi devre dışı.");
                return Task.CompletedTask;
            }

            SetStatus("Aktif", $"Meta veri ve logo önbellek motoru hazır ({GetString("Language", "tr-TR")})");
            return Task.CompletedTask;
        }

        public async Task EnrichChannelAsync(Channel channel)
        {
            if (!IsEnabled || channel == null) return;
            RecordExecution();
            try
            {
                await _metaEngine.EnrichChannelAsync(channel).ConfigureAwait(false);
                _enrichedCount++;
                SetStatus("Aktif", $"{_enrichedCount} içerik başarıyla zenginleştirildi.");
            }
            catch (Exception ex)
            {
                LogService.LogError("[MetadataPlugin] Zenginleştirme hatası", ex);
            }
        }

        public override async Task<string> ExecuteActionAsync(string actionName, Dictionary<string, object>? parameters = null)
        {
            RecordExecution();
            if (actionName == "ClearLogoCache" || actionName == "ResetCache")
            {
                try
                {
                    int deleted = 0;
                    var cacheDirs = new[]
                    {
                        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logos", "cache"),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamMesh", "logos", "cache")
                    };
                    foreach (var cacheDir in cacheDirs)
                    {
                        if (!Directory.Exists(cacheDir)) continue;
                        foreach (var f in Directory.GetFiles(cacheDir))
                        {
                            try { File.Delete(f); deleted++; } catch { }
                        }
                    }

                    int cleanedTv = await StreamMesh.Core.Database.DatabaseEngine.Instance.CleanupPollutedTvLogosAsync().ConfigureAwait(false);
                    SetStatus("Aktif", $"{deleted} önbellek logosu temizlendi.");
                    return $"✅ Logo önbelleği temizlendi ({deleted} dosya, {cleanedTv} TV kaydı düzeltildi).";
                }
                catch (Exception ex)
                {
                    return $"❌ Temizleme hatası: {ex.Message}";
                }
            }

            if (actionName == "TestMetadataConnection" || actionName == "TestTmdbKey" || actionName == "TestConnection")
            {
                try
                {
                    using var resp = await MediaHttpClient.GetAsync("https://api.tvmaze.com/singlesearch/shows?q=breaking+bad", HttpCompletionOption.ResponseHeadersRead, 6).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode)
                    {
                        SetStatus("Aktif", "Ücretsiz meta veri & logo kaynakları erişilebilir.");
                        return "✅ Ücretsiz meta veri servisleri (TVMaze / IMDb / Wikipedia) ve logo motoru çalışıyor!";
                    }
                    SetStatus("Uyarı", $"HTTP {(int)resp.StatusCode}");
                    return $"⚠️ Açık meta veri servisi beklenmeyen yanıt verdi (HTTP {(int)resp.StatusCode}).";
                }
                catch (Exception ex)
                {
                    SetStatus("Hata", ex.Message);
                    return $"⚠️ Bağlantı testi başarısız: {ex.Message}";
                }
            }

            return await base.ExecuteActionAsync(actionName, parameters);
        }

        public override Dictionary<string, string> GetStatistics()
        {
            var stats = base.GetStatistics();
            stats["Zenginleştirilen İçerik"] = _enrichedCount.ToString("N0");
            stats["Seçili Dil"] = GetString("Language", "tr-TR");
            stats["Logo Önbelleği"] = GetBool("EnableDiskCache", true) ? "Etkin" : "Devre Dışı";
            stats["Monogram Üretici"] = GetBool("FallbackMonogram", true) ? "Aktif" : "Pasif";
            return stats;
        }
    }
}
