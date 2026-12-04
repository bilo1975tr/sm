using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using StreamMesh.Core.Media;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Plugins
{
    public class GeilToPlugin : BasePlugin
    {
        public override string Id => "geil_to_provider";
        public override string Name => "GEIL.TO Çoklu Medya Sağlayıcı";
        public override string Description => "GEIL.TO (mhub v2) üzerinden seçtiğiniz ülkelerin Canlı TV kanallarının tamamını, TMDB tabanlı popüler Filmleri, sezon/bölüm yapılı Dizileri ve otomatik Türkçe altyazı akışlarını tek tıkla kütüphaneye aktarır ve Küresel Arama'da sunar.";
        public override string Category => "Veri & Senkron";
        public override string Author => "StreamMesh Integration";
        public override string Version => "1.1.0";
        public override string Icon => "🎬";

        private int _lastLiveCount;
        private int _lastMovieCount;
        private int _lastEpisodeCount;
        private int _lastRemovedLiveCount;
        private string _lastMirror = "https://geil.to";
        private int _isSyncing;

        public GeilToPlugin()
        {
            AddSetting("MirrorDomains", "Ayna Alan Adları (Yedek Önceliği)", "https://geil.to, https://geil.app, https://geil.win", PluginSettingType.Text, "Birincil sunucu yanıt vermezse sırasıyla denenecek GEIL.TO ayna adresleri (virgülle ayırın).");
            AddSetting("SyncLiveTv", "Canlı TV Kanallarını Aktar", "true", PluginSettingType.Boolean, "Aşağıda seçilen dil ve ülkelerdeki GEIL.TO Canlı TV kanallarının tamamını (tüm sayfalar) EPG kimlikleriyle aktarır.");
            AddSetting("LiveSyncAllLanguages", "Canlı TV: Tüm Diller / Ülkeleri Aktar (Filtresiz)", "false", PluginSettingType.Boolean, "İşaretlenirse dil seçimine bakılmaksızın sitedeki tüm ülke ve dillerdeki 10.300+ canlı kanalın tamamını aktarır.");
            AddSetting("LiveLang_tr", "Canlı TV Dili: Türkçe (Turkey)", "true", PluginSettingType.Boolean, "Turkey / Türkçe canlı TV kanallarının tamamını aktarır.");
            AddSetting("LiveLang_de", "Canlı TV Dili: Almanca (Germany)", "true", PluginSettingType.Boolean, "Germany / Almanca canlı TV kanallarının tamamını aktarır.");
            AddSetting("LiveLang_en", "Canlı TV Dili: İngilizce (United Kingdom / USA)", "false", PluginSettingType.Boolean, "United Kingdom / İngilizce canlı TV kanallarının tamamını aktarır.");
            AddSetting("LiveLang_fr", "Canlı TV Dili: Fransızca (France)", "false", PluginSettingType.Boolean, "France / France Sport canlı TV kanallarının tamamını aktarır.");
            AddSetting("LiveLang_it", "Canlı TV Dili: İtalyanca (Italy)", "false", PluginSettingType.Boolean, "Italy / İtalyanca canlı TV kanallarının tamamını aktarır.");
            AddSetting("LiveLang_es", "Canlı TV Dili: İspanyolca (Spain)", "false", PluginSettingType.Boolean, "Spain / İspanyolca canlı TV kanallarının tamamını aktarır.");
            AddSetting("LiveLang_ru", "Canlı TV Dili: Rusça (Russia)", "false", PluginSettingType.Boolean, "Russia / Rusça canlı TV kanallarının tamamını aktarır.");
            AddSetting("LiveLang_ar", "Canlı TV Dili: Arapça (Arabia)", "false", PluginSettingType.Boolean, "Arabia / Arapça canlı TV kanallarının tamamını aktarır.");
            AddSetting("LiveLang_al", "Canlı TV Dili: Arnavutça / Balkanlar (Albania / Balkans)", "false", PluginSettingType.Boolean, "Albania ve Balkans canlı TV kanallarının tamamını aktarır.");
            AddSetting("LiveCustomLangFilter", "Canlı TV Ek Ülke / Dil Filtresi (Opsiyonel)", "", PluginSettingType.Text, "Virgülle ayırarak ekstra ülke veya dil kodu ekleyin (ör: Poland, Romania, Portugal, Netherlands, Bulgaria, Croatia).");
            AddSetting("PruneUnselectedGeilLiveOnSync", "Seçilmeyen Dildeki Eski GEIL.TO Canlı Kanallarını Temizle", "true", PluginSettingType.Boolean, "Aktarım sırasında önceki GEIL.TO Canlı TV kayıtlarından seçili diller dışındakileri kütüphaneden kaldırır (Favoriler, M3U/Xtream ve Film/Diziler korunur).");
            AddSetting("SyncMovies", "Film Kataloğunu Aktar", "true", PluginSettingType.Boolean, "TMDB tabanlı popüler ve güncel filmleri poster ve özetleriyle kütüphaneye ekler.");
            AddSetting("SyncSeries", "Dizi Kataloğunu (Sezon/Bölüm) Aktar", "true", PluginSettingType.Boolean, "TMDB dizilerini bölüm yapısıyla gruplanmış halde kütüphaneye ekler.");
            AddSetting("VodCatalogPages", "Film / Dizi Katalog Sayfa Limiti", "5", PluginSettingType.Number, "Her aktarımda çekilecek katalog sayfası sayısı (1-25 arası, her sayfa ~20 içerik).");
            AddSetting("SeriesDetailLimit", "Dizi Bölüm Çekim Limiti", "25", PluginSettingType.Number, "Aktarımda bölüm listesi çekilecek maksimum dizi sayısı (1-120 arası).");
            AddSetting("LanguagePreference", "VOD Kaynak Dil Önceliği", "Tümü (TR Altyazı Öncelikli)", PluginSettingType.Select, "Film ve dizilerdeki akış sunucularının sıralama ve filtreleme tercihini belirler.", new List<string>
            {
                "Tümü (TR Altyazı Öncelikli)",
                "İngilizce + Almanca",
                "Yalnızca Almanca"
            });
            AddSetting("AutoTurkishSubtitle", "Otomatik Türkçe Altyazı Ekle", "true", PluginSettingType.Boolean, "Film ve diziler başlatıldığında Türkçe (.srt/.vtt) altyazıyı otomatik indirip oynatıcıya yükler.");
            AddSetting("IncludeInGlobalSearch", "Küresel Arama'da GEIL.TO'yu Tara", "true", PluginSettingType.Boolean, "Küresel Arama ekranında anlık GEIL.TO Canlı TV, Film ve Dizi araması yapar.");
        }

        public GeilLiveLanguageFilter GetSelectedLiveLanguageFilter()
        {
            bool syncAll = GetBool("LiveSyncAllLanguages", false);
            if (syncAll)
            {
                return new GeilLiveLanguageFilter
                {
                    IncludeAll = true,
                    SummaryText = "Tümü (Filtresiz)"
                };
            }

            var allowedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allowedIso = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var labels = new List<string>();

            if (GetBool("LiveLang_tr", true))
            {
                allowedTags.Add("Turkey");
                allowedTags.Add("Türkiye");
                allowedTags.Add("Turkiye");
                allowedIso.Add("tr");
                labels.Add("Türkçe");
            }
            if (GetBool("LiveLang_de", true))
            {
                allowedTags.Add("Germany");
                allowedTags.Add("Deutschland");
                allowedTags.Add("Austria");
                allowedTags.Add("Switzerland");
                allowedIso.Add("de");
                labels.Add("Almanca");
            }
            if (GetBool("LiveLang_en", false))
            {
                allowedTags.Add("United Kingdom");
                allowedTags.Add("USA");
                allowedTags.Add("United States");
                allowedTags.Add("Canada");
                allowedTags.Add("Australia");
                allowedIso.Add("en");
                labels.Add("İngilizce");
            }
            if (GetBool("LiveLang_fr", false))
            {
                allowedTags.Add("France");
                allowedTags.Add("France Sport");
                allowedIso.Add("fr");
                labels.Add("Fransızca");
            }
            if (GetBool("LiveLang_it", false))
            {
                allowedTags.Add("Italy");
                allowedTags.Add("Italia");
                allowedIso.Add("it");
                labels.Add("İtalyanca");
            }
            if (GetBool("LiveLang_es", false))
            {
                allowedTags.Add("Spain");
                allowedTags.Add("España");
                allowedIso.Add("es");
                labels.Add("İspanyolca");
            }
            if (GetBool("LiveLang_ru", false))
            {
                allowedTags.Add("Russia");
                allowedIso.Add("ru");
                labels.Add("Rusça");
            }
            if (GetBool("LiveLang_ar", false))
            {
                allowedTags.Add("Arabia");
                allowedIso.Add("ar");
                labels.Add("Arapça");
            }
            if (GetBool("LiveLang_al", false))
            {
                allowedTags.Add("Albania");
                allowedTags.Add("Balkans");
                allowedIso.Add("sq");
                allowedIso.Add("bs");
                labels.Add("Arnavutça/Balkanlar");
            }

            string customRaw = GetString("LiveCustomLangFilter", "");
            if (!string.IsNullOrWhiteSpace(customRaw))
            {
                foreach (var rawToken in customRaw.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string token = rawToken.Trim();
                    if (string.IsNullOrEmpty(token)) continue;
                    string lower = token.ToLowerInvariant();

                    if (lower == "all" || lower == "tümü" || lower == "tumu" || lower == "*")
                    {
                        return new GeilLiveLanguageFilter
                        {
                            IncludeAll = true,
                            SummaryText = "Tümü (Filtresiz)"
                        };
                    }

                    if (lower == "uk")
                    {
                        allowedTags.Add("United Kingdom");
                        allowedIso.Add("en");
                    }
                    else if (token.Length <= 3 && token.All(char.IsLetter))
                    {
                        allowedIso.Add(lower);
                    }
                    else
                    {
                        allowedTags.Add(token);
                        string iso = GeilToService.InferLanguageFromTag(token);
                        if (!string.IsNullOrEmpty(iso) && iso != "und")
                            allowedIso.Add(iso);
                    }

                    if (!labels.Contains(token, StringComparer.OrdinalIgnoreCase))
                        labels.Add(token);
                }
            }

            return new GeilLiveLanguageFilter
            {
                IncludeAll = false,
                AllowedTags = allowedTags,
                AllowedIsoCodes = allowedIso,
                SummaryText = labels.Count > 0 ? string.Join(", ", labels) : "Seçilmedi"
            };
        }

        public override Task InitializeAsync()
        {
            RecordExecution();
            if (!IsEnabled)
            {
                SetStatus("Devre Dışı", "GEIL.TO medya sağlayıcı eklentisi devre dışı.");
                return Task.CompletedTask;
            }

            SetStatus("Aktif", "GEIL.TO sağlayıcısı hazır (Canlı TV, Film, Dizi & Altyazı).");
            return Task.CompletedTask;
        }

        public override async Task<string> ExecuteActionAsync(string actionName, Dictionary<string, object>? parameters = null)
        {
            RecordExecution();

            if (!IsEnabled)
                return "⚠️ GEIL.TO eklentisi şu anda devre dışı. Önce eklentiyi etkinleştirin.";

            if (actionName == "SyncAll" || actionName == "Test")
            {
                if (Interlocked.CompareExchange(ref _isSyncing, 1, 0) != 0)
                    return "⏳ GEIL.TO aktarımı zaten devam ediyor, lütfen bekleyin.";

                try
                {
                    // Persist checkbox/text changes automatically when user clicks Sync
                    try { SaveSettings(Core.Database.DatabaseEngine.Instance); } catch { }

                    bool syncLive = GetBool("SyncLiveTv", true);
                    bool syncMovies = GetBool("SyncMovies", true);
                    bool syncSeries = GetBool("SyncSeries", true);

                    if (!syncLive && !syncMovies && !syncSeries)
                    {
                        SetStatus("Uyarı", "Tüm içerik türleri kapalı.");
                        return "⚠️ Canlı TV, Film ve Dizi seçeneklerinin tamamı kapalı. En az birini etkinleştirin.";
                    }

                    var liveLangFilter = GetSelectedLiveLanguageFilter();
                    if (syncLive && !liveLangFilter.IncludeAll &&
                        liveLangFilter.AllowedTags.Count == 0 && liveLangFilter.AllowedIsoCodes.Count == 0)
                    {
                        SetStatus("Uyarı", "Canlı TV için dil seçilmedi.");
                        return "⚠️ Canlı TV aktarımı için en az bir dil seçin veya 'Canlı TV: Tüm Diller / Ülkeleri Aktar' seçeneğini etkinleştirin.";
                    }

                    bool pruneUnselectedLive = GetBool("PruneUnselectedGeilLiveOnSync", true);
                    int vodPages = Math.Clamp(GetInt("VodCatalogPages", 5), 1, 25);
                    int seriesLimit = Math.Clamp(GetInt("SeriesDetailLimit", 25), 1, 120);

                    SetStatus("Senkronize Ediliyor", $"GEIL.TO katalogları çekiliyor ({liveLangFilter.SummaryText})...");
                    var summary = await GeilToService.Instance.SyncToDatabaseAsync(
                        syncLive,
                        syncMovies,
                        syncSeries,
                        vodPages,
                        seriesLimit,
                        liveLangFilter,
                        pruneUnselectedLive,
                        msg => SetStatus("Senkronize Ediliyor", msg),
                        CancellationToken.None).ConfigureAwait(false);

                    _lastLiveCount = summary.LiveCount;
                    _lastMovieCount = summary.MovieCount;
                    _lastEpisodeCount = summary.EpisodeCount;
                    _lastRemovedLiveCount = summary.RemovedLiveCount;
                    _lastMirror = summary.MirrorUsed;

                    string prunedInfo = summary.RemovedLiveCount > 0
                        ? $" ({summary.RemovedLiveCount:N0} eski dil kanalı temizlendi)"
                        : "";
                    string resultMsg = $"✅ GEIL.TO aktarımı tamamlandı ({summary.MirrorUsed} • Diller: {liveLangFilter.SummaryText}): {summary.LiveCount:N0} Canlı TV, {summary.MovieCount:N0} Film, {summary.SeriesCount} Dizi ({summary.EpisodeCount:N0} Bölüm) kütüphaneye eklendi/güncellendi{prunedInfo}.";
                    SetStatus("Aktif", $"{summary.LiveCount + summary.MovieCount + summary.EpisodeCount:N0} içerik aktarıldı.");
                    return resultMsg;
                }
                catch (Exception ex)
                {
                    LogService.LogError("[GeilToPlugin] SyncAll failed", ex);
                    SetStatus("Hata", ex.Message);
                    return $"❌ GEIL.TO aktarımı sırasında hata: {ex.Message}";
                }
                finally
                {
                    Interlocked.Exchange(ref _isSyncing, 0);
                }
            }

            return await base.ExecuteActionAsync(actionName, parameters);
        }

        public override Dictionary<string, string> GetStatistics()
        {
            var stats = base.GetStatistics();
            var langFilter = GetSelectedLiveLanguageFilter();
            stats["Aktif Ayna"] = _lastMirror;
            stats["Canlı TV Dilleri"] = langFilter.SummaryText;
            stats["Son Canlı TV"] = _lastLiveCount > 0 ? _lastLiveCount.ToString("N0") : "Henüz çekilmedi";
            stats["Son Film / Bölüm"] = (_lastMovieCount + _lastEpisodeCount) > 0
                ? $"{_lastMovieCount:N0} Film / {_lastEpisodeCount:N0} Bölüm"
                : "Henüz çekilmedi";
            if (_lastRemovedLiveCount > 0)
                stats["Temizlenen Eski TV"] = _lastRemovedLiveCount.ToString("N0");
            stats["TR Altyazı"] = GetBool("AutoTurkishSubtitle", true) ? "Otomatik" : "Manuel";
            stats["Küresel Arama"] = GetBool("IncludeInGlobalSearch", true) ? "Açık" : "Kapalı";
            return stats;
        }
    }
}
