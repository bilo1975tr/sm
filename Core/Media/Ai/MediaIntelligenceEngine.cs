using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using StreamMesh.Core.Database;
using StreamMesh.Core.Database.Repositories;
using StreamMesh.Core.Plugins;
using StreamMesh.Core.Utils;
using StreamMesh.Models;

namespace StreamMesh.Core.Media.Ai
{
    public class M3uImportOptions
    {
        public string ContentTypeHint { get; set; } = "MIXED"; // MIXED, TV, Film, Dizi, Radyo, Kamera
        public string LanguageMode { get; set; } = "AUTO_MIXED"; // AUTO_MIXED, SINGLE_LANGUAGE
        public string SingleLanguageCode { get; set; } = "tr";
        public HashSet<string> AllowedLanguages { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public bool ExcludeUnknownLanguage { get; set; } = true;
        public bool EnrichWithIptvOrg { get; set; } = true;
        public bool GroupMultiEpisodeSeries { get; set; } = true;

        public bool HasForcedCategory =>
            !string.IsNullOrWhiteSpace(ContentTypeHint) &&
            !string.Equals(ContentTypeHint, "MIXED", StringComparison.OrdinalIgnoreCase);

        public bool HasForcedLanguage =>
            string.Equals(LanguageMode, "SINGLE_LANGUAGE", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(SingleLanguageCode) &&
            !string.Equals(SingleLanguageCode, "und", StringComparison.OrdinalIgnoreCase);
    }

    public class ChannelClassificationChange
    {
        public Channel TargetChannel { get; set; } = null!;
        public string ChannelId { get; set; } = "";
        public string ChannelName { get; set; } = "";
        public string PlaylistUrl { get; set; } = "";

        public string OldCategory { get; set; } = "";
        public string NewCategory { get; set; } = "";

        public string OldLanguage { get; set; } = "";
        public string NewLanguage { get; set; } = "";

        public string OldGroupTitle { get; set; } = "";
        public string NewGroupTitle { get; set; } = "";

        public string OldLogoUrl { get; set; } = "";
        public string NewLogoUrl { get; set; } = "";

        public string OldEpgId { get; set; } = "";
        public string NewEpgId { get; set; } = "";

        public int Confidence { get; set; }
        public string DecisionSource { get; set; } = "";
        public bool IsMarkedForRemoval { get; set; }
        public bool IsProtected { get; set; }
        public bool IsSelected { get; set; } = true;

        public bool CategoryChanged => !string.Equals(OldCategory, NewCategory, StringComparison.OrdinalIgnoreCase);
        public bool LanguageChanged => !string.Equals(OldLanguage, NewLanguage, StringComparison.OrdinalIgnoreCase);
        public bool GroupChanged => !string.Equals(OldGroupTitle, NewGroupTitle, StringComparison.OrdinalIgnoreCase);
        public bool LogoChanged => string.IsNullOrWhiteSpace(OldLogoUrl) && !string.IsNullOrWhiteSpace(NewLogoUrl);
        public bool EpgChanged => string.IsNullOrWhiteSpace(OldEpgId) && !string.IsNullOrWhiteSpace(NewEpgId);

        public bool HasAnyEffect => IsMarkedForRemoval || CategoryChanged || LanguageChanged || GroupChanged || LogoChanged || EpgChanged;

        public string ChangeTypeBadge
        {
            get
            {
                if (IsMarkedForRemoval) return "SİLİNECEK (und)";
                if (CategoryChanged) return $"{OldCategory} → {NewCategory}";
                if (LanguageChanged) return $"DİL: {OldLanguage} → {NewLanguage}";
                if (GroupChanged) return "DİZİ GRUBU";
                if (LogoChanged) return "LOGO + EPG";
                return "GÜNCELLEME";
            }
        }

        public string SummaryDetail
        {
            get
            {
                var parts = new List<string>();
                if (IsMarkedForRemoval)
                {
                    parts.Add($"Kaldırılacak ({OldLanguage})");
                }
                else
                {
                    if (CategoryChanged) parts.Add($"Tür: {OldCategory} → {NewCategory}");
                    if (LanguageChanged) parts.Add($"Dil: {OldLanguage} → {NewLanguage}");
                    if (GroupChanged) parts.Add($"Grup: {OldGroupTitle} → {NewGroupTitle}");
                    if (LogoChanged) parts.Add("Resmi Logo Eklendi");
                    if (EpgChanged) parts.Add($"EPG: {NewEpgId}");
                }
                return string.Join("  •  ", parts);
            }
        }
    }

    public class ClassificationAnalysisReport
    {
        public int TotalScanned { get; set; }
        public int FilmToSeriesCount { get; set; }
        public int LanguageResolvedCount { get; set; }
        public int ToCameraCount { get; set; }
        public int ToRadioCount { get; set; }
        public int ToMovieCount { get; set; }
        public int ToTvCount { get; set; }
        public int UnknownToRemoveCount { get; set; }
        public int IptvOrgMatchedCount { get; set; }
        public int OllamaRefinedCount { get; set; }
        public List<ChannelClassificationChange> Changes { get; set; } = new();
    }

    public sealed class MediaIntelligenceEngine
    {
        private static readonly Lazy<MediaIntelligenceEngine> _lazy = new(() => new MediaIntelligenceEngine());
        public static MediaIntelligenceEngine Instance => _lazy.Value;

        private MediaIntelligenceEngine() { }

        private static readonly Regex EpisodePatternRegex = new(
            @"(?i)\bs\d+\s*e\d+\b|\b\d+x\d+\b|(?:^|[\s\-_\.])(?:sezon|staffel)\s*\d+|(?:^|[\s\-_\.])(?:bölüm|bolum|folge|episode|ep|part|kısım|kisim)\s*\d+|\b\d+\.\s*(?:sezon|bölüm|bolum|folge)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex StrongSeriesEpisodeRegex = new(
            @"(?i)\bs\d+\s*e\d+\b|(?:^|[\s\-_\.])(?:sezon|staffel)\s*\d+|(?:^|[\s\-_\.])(?:folge|episode|\bep\b)\s*\d+|(?:^|[\s\-_\.])(?:bölüm|bolum)\s*(?:[3-9]|\d{2,})\b|\b\d+\.\s*(?:sezon|bölüm|bolum|folge)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MovieReleaseTokenRegex = new(
            @"(?i)\b(dublaj|türkçe\s*dublaj|turkce\s*dublaj|altyaz[ıi]l?[ıi]?|tr\s*dublaj|tek\s*par[çc]a|bluray|bdrip|brrip|webrip|web-dl|dvdrip|hdrip|camrip|serisi|boxset|koleksiyon)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MovieFranchiseRegex = new(
            @"(?i)\b(harry\s*potter|fantastik\s*canavarlar|fantastic\s*beasts|y[üu]z[üu]klerin\s*efendisi|lord\s*of\s*the\s*rings|hobbit|h[ıi]zl[ıi]\s*ve\s*[öo]fkeli|fast\s*(?:&|and)?\s*furious|john\s*wick|matrix|karayip\s*korsanlar[ıi]|pirates\s*of\s*the\s*caribbean|recep\s*ivedik|hababam\s*s[ıi]n[ıi]f[ıi]|kolpa[çc]ino|[çc]akallarla\s*dans|d[üu][ğg][üu]n\s*dernek|organize\s*[iİ]şler|[öo]l[üu]ml[üu]\s*d[üu]nya|kutsal\s*damacana|maskeli\s*beşler|dabbe|siccin|musallat|kemal\s*sunal|tosun\s*paşa|s[üu]t\s*kardeşler|malko[çc]o[ğg]lu|kara\s*murat|battal\s*gazi|[öo]r[üu]mcek\s*adam|spider-?man|batman|dark\s*knight|kara\s*[şs][öo]valye|superman|avengers|yenilmezler|iron\s*man|captain\s*america|thor|x-?men|wolverine|deadpool|venom|joker|guardians\s*of\s*the\s*galaxy|transformers|mission\s*:?\s*impossible|g[öo]revimiz\s*tehlike|terminat[öo]r|terminator|rocky|creed|rambo|die\s*hard|zor\s*[öo]l[üu]m|james\s*bond|jason\s*bourne|bourne|star\s*wars|y[ıi]ld[ıi]z\s*savaşlar[ıi]|jurassic\s*(?:park|world)|indiana\s*jones|shrek|buz\s*devri|ice\s*age|oyuncak\s*hikayesi|toy\s*story|kung\s*fu\s*panda|madagaskar|madagascar|minions|minyonlar|[çc][ıi]lg[ıi]n\s*h[ıi]rs[ıi]z|despicable\s*me|alacakaranl[ıi]k|twilight|a[çc]l[ıi]k\s*oyunlar[ıi]|hunger\s*games|maze\s*runner|divergent|testere|son\s*durak|final\s*destination|[çc][ıi][ğg]l[ıi]k|korku\s*seans[ıi]|conjuring|ruhlar\s*b[öo]lgesi|insidious|annabelle|chucky|halloween|friday\s*the\s*13th|[öo]l[üu]mc[üu]l\s*deney|resident\s*evil|underworld|godfather|taken|96\s*saat|equalizer|expendables|cehennem\s*melekleri|dune|avatar|narnia|percy\s*jackson|sherlock\s*holmes|men\s*in\s*black|ghostbusters|back\s*to\s*the\s*future|gelece[ğg]e\s*d[öo]n[üu][şs]|hangover|felekten\s*bir\s*gece|home\s*alone|evde\s*tek\s*baş[ıi]na|scary\s*movie|american\s*pie|ip\s*man|rush\s*hour|bitirim\s*ikili|bad\s*boys|police\s*academy|mad\s*max|planet\s*of\s*the\s*apes|maymunlar\s*cehennemi|predator|godzilla|king\s*kong|ters\s*y[üu]z|inside\s*out|moana|karlar\s*[üu]lkesi|frozen|aslan\s*kral|lion\s*king|how\s*to\s*train\s*your\s*dragon|hotel\s*transylvania|sonic|kill\s*bill|ocean'?s|top\s*gun|gladiator|gladyat[öo]r|jumanji|kingsman|aquaman|wonder\s*woman|black\s*panther|doctor\s*strange|step\s*up|transporter|ta[şs][ıi]y[ıi]c[ıi])\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ExplicitSeriesShowKeywordRegex = new(
            @"(?i)\b(dizi|diziler|dizisi|series|sezon|staffel|b[öo]l[üu]m|bolum|folge|episode|program|programlar|şark[ıi]lar[ıi]|sarkilari|masal|masallar|konuşanlar|konusanlar|[çc]izgi\s*dizi|anime|sitcom|tiyatro|g[öo]steri|belgesel)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CameraPatternRegex = new(
            @"(?i)\b(traffic\s*cam|traffic\s*camera|traffic\s*cameras|traffic\s*cams|webcam|webcams|web\s*cam|cctv|dot\s*cam|highway\s*cam|live\s*cam|security\s*cam|ip\s*cam|earthcam|road\s*cam|intersection\s*cam)\b|\.mjpg\b|\.mjpeg\b|axis-cgi|mjpg/video\.cgi",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RadioPatternRegex = new(
            @"(?i)\b(?:radyo(?:su|lar|m)?|radio(?:s)?|fm|am|classic\s*rock|web\s*radio|internet\s*radio|webradio|rdmix|radiodimensionemix)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AudioOnlyUrlRegex = new(
            @"(?i)\.(mp3|aac|ogg|oga|flac|wav|pls|m3u)(\?|$)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex XtreamLiveUrlRegex = new(
            @"^https?://[^/]+/[^/]+/[^/]+/\d+(?:\?.*)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex YearParenRegex = new(@"\((19\d{2}|20\d{2})\)", RegexOptions.Compiled);

        private static readonly Regex TrailingEpisodeNumberRegex = new(
            @"^(.{4,}?)\s+(\d{1,3})$",
            RegexOptions.Compiled);

        private static readonly Regex LiveTvTokenRegex = new(
            @"(?i)\b(tv|kanal|channel|sport|sports|haber|news|hd|fhd|uhd|4k|sd|raw|backup|720p|1080p|trt|show|star|fox|atv|bein|sky|dazn|eurosport|cnn|bbc|rtl|zdf|ard|pro7|sat1|vox)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly HashSet<string> GenericGroupNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "", "genel", "general", "all", "tümü", "undefined", "tv", "canlı tv", "canli tv", "live", "live tv",
            "film", "filmler", "movie", "movies", "vod", "vod filmler", "dizi", "diziler", "series",
            "radyo", "radio", "kamera", "kameralar", "camera", "cameras", "yerli dizi", "yabancı dizi",
            "yabanci dizi", "çizgi dizi", "cizgi dizi", "anime", "belgesel", "program", "programlar"
        };

        private static readonly string[] MovieGroupKeywords =
        {
            "film", "filmler", "filmleri", "movie", "movies", "sinema", "cinema", "vod", "boxset",
            "yeşilçam", "yesilcam", "kemal sunal", "bollywood", "hollywood", "western",
            "korku", "horror", "çizgi film", "cizgi film", "imdb", "top rated", "tr db",
            "yerli film", "yabancı film", "yabanci film", "aile filmleri",
            "seri film", "seri filmler", "film serisi", "film serileri", "serisi",
            "koleksiyon", "collection", "türkçe dublaj", "turkce dublaj", "altyazılı", "altyazili",
            "tek parça", "tek parca", "yerli sinema", "yabancı sinema", "yabanci sinema"
        };

        private static readonly string[] GenreOrCollectionVodKeywords =
        {
            "belgesel", "animasyon", "komedi", "aksiyon", "macera", "gerilim",
            "bilim kurgu", "fantastik", "dram", "romantik", "suç", "gizem",
            "savaş", "tarih", "biyografi", "müzikal", "aile", "yerli", "yabancı", "yabanci",
            "marvel", "dc comics", "disney", "pixar", "dublaj", "altyazı", "altyazi"
        };

        private static readonly string[] ExplicitSeriesGroupKeywords =
        {
            "dizi", "diziler", "series", "yerli dizi", "yabancı dizi", "yabanci dizi",
            "çizgi dizi", "cizgi dizi", "anime", "sitcom", "telenovela", "mini dizi",
            "arşiv diziler", "arsiv diziler", "dizi arşivi", "dizi arsivi"
        };

        private static readonly string[] ExplicitMovieGroupKeywords =
        {
            "vod", "film", "filmler", "movie", "movies", "sinema", "cinema", "yerli film", "yabancı film", "yabanci film",
            "boxset", "4k film", "kemal sunal", "bollywood", "western", "korku", "animasyon", "imdb top", "tr db",
            "seri film", "film serisi", "serisi", "koleksiyon", "türkçe dublaj", "altyazılı"
        };

        public static string StripDecorativeGroupText(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string cleaned = Regex.Replace(raw, @"[❖★☆◆◇●•▶►┃\|\[\]\(\)\{\}\*✨🔥🎬📺🎵📷]+", " ");
            cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
            return cleaned;
        }

        private static bool HasDecorativeSymbols(string? raw)
        {
            if (string.IsNullOrEmpty(raw)) return false;
            return raw.IndexOfAny(new[] { '❖', '★', '☆', '◆', '◇', '●', '▶', '►' }) >= 0;
        }

        public static bool IsMovieGroupTitle(string? groupTitle)
        {
            string stripped = StripDecorativeGroupText(groupTitle).ToLowerInvariant();
            if (string.IsNullOrEmpty(stripped)) return false;

            // Never override explicit series groups (e.g. "Yerli Dizi", "Çizgi Dizi", "Sürekli Dizi")
            foreach (var sk in ExplicitSeriesGroupKeywords)
            {
                if (stripped.Contains(sk)) return false;
            }
            if (stripped.Contains("sezon") || stripped.Contains("bölüm") || stripped.Contains("bolum")) return false;

            foreach (var mk in MovieGroupKeywords)
            {
                if (stripped.Contains(mk)) return true;
            }

            if (MovieFranchiseRegex.IsMatch(stripped)) return true;

            // Decorated genre/movie collections like "❖ BELGESEL ❖", "❖ ANIMASYON ❖", "❖ KOMEDİ ❖"
            if (HasDecorativeSymbols(groupTitle))
            {
                foreach (var gk in GenreOrCollectionVodKeywords)
                {
                    if (stripped.Contains(gk)) return true;
                }
            }

            return false;
        }

        public static bool IsGenreOrCollectionVodGroup(string? groupTitle)
        {
            string stripped = StripDecorativeGroupText(groupTitle).ToLowerInvariant();
            if (string.IsNullOrEmpty(stripped)) return false;
            if (IsMovieGroupTitle(groupTitle)) return true;

            foreach (var sk in ExplicitSeriesGroupKeywords)
            {
                if (stripped.Contains(sk)) return false;
            }
            if (stripped.Contains("sezon") || stripped.Contains("bölüm") || stripped.Contains("bolum")) return false;
            if (LiveTvTokenRegex.IsMatch(stripped) || stripped.Contains("canlı") || stripped.Contains("canli")) return false;

            foreach (var gk in GenreOrCollectionVodKeywords)
            {
                if (stripped.Contains(gk)) return true;
            }

            return false;
        }

        public static bool IsLikelyMovieFranchiseOrSequel(string? name, string? groupTitle)
        {
            string cleanName = StripDecorativeGroupText(name);
            string cleanGroup = StripDecorativeGroupText(groupTitle);
            if (string.IsNullOrEmpty(cleanName) && string.IsNullOrEmpty(cleanGroup)) return false;

            string combined = $"{cleanName} {cleanGroup}".Trim();
            if (StrongSeriesEpisodeRegex.IsMatch(cleanName)) return false;

            string grpLower = cleanGroup.ToLowerInvariant();
            foreach (var sk in ExplicitSeriesGroupKeywords)
            {
                if (grpLower.Contains(sk)) return false;
            }

            return MovieFranchiseRegex.IsMatch(combined) || MovieReleaseTokenRegex.IsMatch(combined);
        }

        public static bool IsGenericOrMovieGroupTitle(string? groupTitle)
        {
            string rawTrim = (groupTitle ?? "").Trim();
            if (string.IsNullOrEmpty(rawTrim)) return true;
            if (GenericGroupNames.Contains(rawTrim)) return true;
            string stripped = StripDecorativeGroupText(rawTrim);
            if (GenericGroupNames.Contains(stripped)) return true;
            return IsGenreOrCollectionVodGroup(rawTrim);
        }

        /// <summary>
        /// Fast single-channel classification replacement for legacy SmartNormalizationEngine / EditChannelWindow.
        /// </summary>
        public void ClassifySingle(Channel channel, M3uImportOptions? options = null)
        {
            if (channel == null) return;
            var list = new List<Channel> { channel };
            var plan = AnalyzeBatchSync(list, options, excludeUnknownOnPolicy: false);
            foreach (var chg in plan.Changes)
            {
                if (!chg.IsMarkedForRemoval)
                {
                    ApplyChangeToMemory(chg);
                }
            }
        }

        /// <summary>
        /// Processes an incoming list (M3U / Xtream / Stalker / GEIL.TO / GitHubSync) through the unified pipeline.
        /// Honors Tam Otomatik / M3uImportOptions, enriches via local iptv-org, clusters series, and enforces und/language gates.
        /// </summary>
        public async Task<(List<Channel> keptChannels, int skippedUnd, int skippedLangFilter)> ProcessIncomingBatchAsync(
            List<Channel> channels,
            M3uImportOptions? importOptions = null,
            bool? useOllamaOverride = null,
            CancellationToken ct = default)
        {
            if (channels == null || channels.Count == 0)
            {
                return (new List<Channel>(), 0, 0);
            }

            var plugin = PluginManager.Instance.GetPluginById("media_intelligence") as MediaIntelligencePlugin;
            bool pluginEnabled = plugin?.IsEnabled ?? true;

            bool useIptvOrg = importOptions?.EnrichWithIptvOrg ?? (plugin?.GetBool("UseIptvOrgDatabase", true) ?? true);
            bool excludeUnd = importOptions != null
                ? importOptions.ExcludeUnknownLanguage
                : (pluginEnabled && (plugin?.GetBool("ExcludeUnknownLanguage", true) ?? true));
            bool groupSeries = importOptions?.GroupMultiEpisodeSeries ?? (plugin?.GetBool("GroupMultiEpisodeSeries", true) ?? true);
            bool useOllama = useOllamaOverride ?? (pluginEnabled && (plugin?.GetBool("UseLocalOllama", false) ?? false));
            string ollamaUrl = plugin?.GetString("OllamaEndpoint", "http://localhost:11434") ?? "http://localhost:11434";
            string ollamaModel = plugin?.GetString("OllamaModel", "") ?? "";
            int confThreshold = Math.Clamp(plugin?.GetInt("ConfidenceThreshold", 78) ?? 78, 40, 98);

            var allowedLangs = (importOptions != null && importOptions.AllowedLanguages.Count > 0)
                ? importOptions.AllowedLanguages
                : ParseAllowedLanguagesSetting(plugin?.GetString("AllowedLanguagesFilter", ""));

            var report = await AnalyzeBatchInternalAsync(
                channels,
                importOptions,
                useIptvOrg,
                groupSeries,
                fixCategories: true,
                excludeUnd,
                allowedLangs,
                useOllama,
                ollamaUrl,
                ollamaModel,
                confThreshold,
                isImportMode: true,
                ct).ConfigureAwait(false);

            var dropSet = new HashSet<Channel>(
                report.Changes.Where(c => c.IsMarkedForRemoval).Select(c => c.TargetChannel));

            foreach (var chg in report.Changes.Where(c => !c.IsMarkedForRemoval))
            {
                ApplyChangeToMemory(chg);
            }

            var kept = new List<Channel>(channels.Count);
            int skippedUnd = 0;
            int skippedLang = 0;

            foreach (var ch in channels)
            {
                if (dropSet.Contains(ch))
                {
                    if (string.Equals(ch.Language, "und", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(ch.Language))
                        skippedUnd++;
                    else
                        skippedLang++;
                    continue;
                }

                // Double check language gate for incoming items
                string resolvedLang = string.IsNullOrWhiteSpace(ch.Language) ? "und" : ch.Language;
                if (excludeUnd && string.Equals(resolvedLang, "und", StringComparison.OrdinalIgnoreCase))
                {
                    skippedUnd++;
                    continue;
                }
                if (allowedLangs.Count > 0 && !ChannelMatchesAllowedLanguages(resolvedLang, allowedLangs))
                {
                    skippedLang++;
                    continue;
                }

                kept.Add(ch);
            }

            return (kept, skippedUnd, skippedLang);
        }

        /// <summary>
        /// Analyzes existing library channels and returns a full Diff Report for Preview Window or Auto Apply.
        /// </summary>
        public async Task<ClassificationAnalysisReport> AnalyzeLibraryAsync(CancellationToken ct = default)
        {
            var channels = await DatabaseEngine.Instance.GetLightweightChannelsAsync().ConfigureAwait(false);
            var plugin = PluginManager.Instance.GetPluginById("media_intelligence") as MediaIntelligencePlugin;

            bool useIptvOrg = plugin?.GetBool("UseIptvOrgDatabase", true) ?? true;
            bool excludeUnd = plugin?.GetBool("ExcludeUnknownLanguage", true) ?? true;
            bool fixCategories = plugin?.GetBool("FixCategoriesAndSeries", true) ?? true;
            bool groupSeries = plugin?.GetBool("GroupMultiEpisodeSeries", true) ?? true;
            bool useOllama = plugin?.GetBool("UseLocalOllama", false) ?? false;
            string ollamaUrl = plugin?.GetString("OllamaEndpoint", "http://localhost:11434") ?? "http://localhost:11434";
            string ollamaModel = plugin?.GetString("OllamaModel", "") ?? "";
            int confThreshold = Math.Clamp(plugin?.GetInt("ConfidenceThreshold", 78) ?? 78, 40, 98);
            var allowedLangs = ParseAllowedLanguagesSetting(plugin?.GetString("AllowedLanguagesFilter", ""));

            return await AnalyzeBatchInternalAsync(
                channels,
                importOptions: null,
                useIptvOrg,
                groupSeries,
                fixCategories,
                excludeUnd,
                allowedLangs,
                useOllama,
                ollamaUrl,
                ollamaModel,
                confThreshold,
                isImportMode: false,
                ct).ConfigureAwait(false);
        }

        public async Task<(int updated, int deleted)> ApplyChangesAsync(IEnumerable<ChannelClassificationChange> approvedChanges)
        {
            var selected = approvedChanges.Where(c => c.IsSelected && c.HasAnyEffect && !c.IsProtected).ToList();
            if (selected.Count == 0) return (0, 0);

            var updated = new List<Channel>();
            var deleteIds = new List<string>();

            foreach (var chg in selected)
            {
                if (chg.IsMarkedForRemoval)
                {
                    deleteIds.Add(chg.ChannelId);
                }
                else
                {
                    ApplyChangeToMemory(chg);
                    updated.Add(chg.TargetChannel);
                }
            }

            string batchId = $"ai_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}"[..24];
            var (updCount, delCount) = await DatabaseEngine.Instance
                .ApplyClassificationBatchAsync(batchId, updated, deleteIds, createBackup: true)
                .ConfigureAwait(false);

            LogService.LogInfo($"[MediaIntelligence] Uygulanan değişiklikler -> Güncellenen: {updCount}, Temizlenen: {delCount} (Yedek: {batchId})");
            return (updCount, delCount);
        }

        public ClassificationAnalysisReport AnalyzeBatchSync(List<Channel> channels, M3uImportOptions? importOptions, bool excludeUnknownOnPolicy)
        {
            return AnalyzeBatchInternalAsync(
                channels,
                importOptions,
                useIptvOrg: importOptions?.EnrichWithIptvOrg ?? true,
                groupSeries: importOptions?.GroupMultiEpisodeSeries ?? true,
                fixCategories: true,
                excludeUnd: excludeUnknownOnPolicy,
                allowedLangs: importOptions?.AllowedLanguages ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                useOllama: false,
                ollamaUrl: "",
                ollamaModel: "",
                confThreshold: 78,
                isImportMode: true,
                CancellationToken.None).GetAwaiter().GetResult();
        }

        private async Task<ClassificationAnalysisReport> AnalyzeBatchInternalAsync(
            List<Channel> channels,
            M3uImportOptions? importOptions,
            bool useIptvOrg,
            bool groupSeries,
            bool fixCategories,
            bool excludeUnd,
            HashSet<string> allowedLangs,
            bool useOllama,
            string ollamaUrl,
            string ollamaModel,
            int confThreshold,
            bool isImportMode,
            CancellationToken ct)
        {
            var report = new ClassificationAnalysisReport { TotalScanned = channels.Count };
            if (channels.Count == 0) return report;

            // Step 1: Detect cross-channel series clusters (e.g. "#CNseninle - ...", "Turgay Başyayla İle Lezzet Yolculuğu")
            var clusterSeriesTitles = groupSeries
                ? DetectSeriesClusters(channels)
                : new Dictionary<Channel, string>();

            // Working proposals per channel
            var proposals = new List<ChannelClassificationChange>(channels.Count);
            var groupLangVotes = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);

            foreach (var ch in channels)
            {
                ct.ThrowIfCancellationRequested();

                string oldCat = NormalizeCategoryLabel(ch.Category);
                string oldLang = string.IsNullOrWhiteSpace(ch.Language) ? "und" : ch.Language.Trim().ToLowerInvariant();
                string oldGroup = (ch.GroupTitle ?? "Genel").Trim();
                string oldLogo = ch.LogoUrl ?? "";
                string oldEpg = ch.EpgId ?? "";

                bool isProtected = !isImportMode && ch.IsLocked;

                string proposedCat = oldCat;
                string proposedLang = oldLang;
                string proposedGroup = oldGroup;
                string proposedLogo = oldLogo;
                string proposedEpg = oldEpg;
                int confidence = 60;
                var reasons = new List<string>();

                // Explicit M3U Wizard overrides
                bool forcedCategoryApplied = false;
                if (importOptions != null && importOptions.HasForcedCategory)
                {
                    proposedCat = NormalizeCategoryLabel(importOptions.ContentTypeHint);
                    forcedCategoryApplied = true;
                    confidence = 99;
                    reasons.Add("Sihirbaz Türü");
                }

                bool forcedLangApplied = false;
                if (importOptions != null && importOptions.HasForcedLanguage)
                {
                    proposedLang = OfflineLanguageDetector.NormalizeLanguageInput(importOptions.SingleLanguageCode);
                    forcedLangApplied = true;
                    confidence = 99;
                    reasons.Add("Sihirbaz Dili");
                }

                // Source profile check (auto_update / known M3U repository URLs)
                var srcProfile = SourceProfileResolver.Resolve(ch.PlaylistUrl);
                bool hasStrictSourceCategory = !forcedCategoryApplied &&
                                               srcProfile != null &&
                                               srcProfile.IsStrictCategory &&
                                               !string.IsNullOrWhiteSpace(srcProfile.DefaultCategory);

                // Stage A: Local iptv-org metadata lookup (skipped for obvious traffic cams or explicit VOD files)
                bool looksCamera = IsCameraCandidate(ch);
                bool isExplicitVodFile = IsExplicitVodFileOrPath(ch);
                IptvOrgChannelRecord? iptvMatch = null;
                if (useIptvOrg && !looksCamera && !isExplicitVodFile)
                {
                    string? hint = forcedLangApplied ? proposedLang : srcProfile?.DefaultLanguage;
                    iptvMatch = IptvOrgReferenceIndex.MatchChannel(ch, hint);
                    if (iptvMatch != null)
                    {
                        report.IptvOrgMatchedCount++;
                        if (string.IsNullOrWhiteSpace(proposedLogo) && !string.IsNullOrWhiteSpace(iptvMatch.LogoUrl))
                            proposedLogo = iptvMatch.LogoUrl;
                        if (string.IsNullOrWhiteSpace(proposedEpg) && !string.IsNullOrWhiteSpace(iptvMatch.ChannelId))
                            proposedEpg = iptvMatch.ChannelId;
                        if (!forcedLangApplied && !string.IsNullOrWhiteSpace(iptvMatch.Languages))
                        {
                            string orgLang = iptvMatch.Languages.Split(',')[0].Trim().ToLowerInvariant();
                            if (!string.IsNullOrEmpty(orgLang) && orgLang != "und")
                            {
                                proposedLang = orgLang;
                                confidence = Math.Max(confidence, 96);
                                reasons.Add($"iptv-org ({iptvMatch.CountryCode})");
                            }
                        }
                        if (!forcedCategoryApplied)
                        {
                            proposedCat = iptvMatch.IsRadio ? "Radyo" : "TV";
                            confidence = Math.Max(confidence, 95);
                            reasons.Add("iptv-org Tür");
                        }
                    }
                }

                // Stage B: 5-Class Classification (Kamera > Radyo > Strict Kaynak / Film Grubu & Seri Film Koruması > Dizi Kümesi > Film > TV)
                if (fixCategories && !forcedCategoryApplied && !isProtected)
                {
                    string rawName = ch.PrimaryName ?? ch.Name ?? "";
                    string rawUrl = ch.PrimaryUrl ?? ch.Url ?? "";
                    bool isMovieFranchise = IsLikelyMovieFranchiseOrSequel(rawName, oldGroup);
                    bool hasStrongSeriesSignal = StrongSeriesEpisodeRegex.IsMatch(rawName) ||
                                                 rawUrl.Contains("/series/", StringComparison.OrdinalIgnoreCase) ||
                                                 rawUrl.StartsWith("geil://series/", StringComparison.OrdinalIgnoreCase);
                    bool isSquareMovieTitle = Regex.IsMatch(rawName, @"(?i)(?:^|\s)(\d+)x\1(?:\s|$)");
                    bool hasExplicitEpisodeSignal = hasStrongSeriesSignal ||
                                                    (!isMovieFranchise && !isSquareMovieTitle && !IsMovieGroupTitle(oldGroup) && !YearParenRegex.IsMatch(rawName) &&
                                                     (ch.SeasonNumber > 0 || ch.EpisodeNumber > 0 || EpisodePatternRegex.IsMatch(rawName)));

                    if (looksCamera)
                    {
                        proposedCat = "Kamera";
                        confidence = Math.Max(confidence, 95);
                        reasons.Add("Kamera Sinyali");
                    }
                    else if (IsRadioCandidate(ch, iptvMatch))
                    {
                        proposedCat = "Radyo";
                        confidence = Math.Max(confidence, 93);
                        reasons.Add("Radyo Sinyali");
                    }
                    else if (hasStrictSourceCategory && (srcProfile!.DefaultCategory == "Film" || srcProfile.DefaultCategory == "Dizi" || srcProfile.DefaultCategory == "Radyo"))
                    {
                        proposedCat = srcProfile.DefaultCategory!;
                        confidence = Math.Max(confidence, 96);
                        reasons.Add($"Kaynak Profili ({srcProfile.ProfileName})");
                    }
                    else if (isMovieFranchise &&
                             !hasStrongSeriesSignal &&
                             iptvMatch == null &&
                             string.IsNullOrWhiteSpace(ch.EpgId) &&
                             (isExplicitVodFile || !IsDefinitelyLiveBroadcastUrl(ch)))
                    {
                        proposedCat = "Film";
                        confidence = Math.Max(confidence, 95);
                        reasons.Add("Seri Film Koruması");
                    }
                    else if ((IsMovieGroupTitle(oldGroup) || (srcProfile?.DisableSeriesClustering == true)) &&
                             !hasExplicitEpisodeSignal &&
                             iptvMatch == null &&
                             string.IsNullOrWhiteSpace(ch.EpgId) &&
                             (isExplicitVodFile || !IsDefinitelyLiveBroadcastUrl(ch) || HasDecorativeSymbols(oldGroup) || YearParenRegex.IsMatch(rawName)))
                    {
                        proposedCat = "Film";
                        confidence = Math.Max(confidence, 94);
                        reasons.Add("Film Kategorisi Koruması");
                    }
                    else if (IsSeriesCandidate(ch, clusterSeriesTitles, out string? clusterTitle))
                    {
                        proposedCat = "Dizi";
                        confidence = Math.Max(confidence, 92);
                        reasons.Add(string.IsNullOrEmpty(clusterTitle) ? "Bölüm/Dizi Sinyali" : $"Dizi Kümesi ({clusterTitle})");

                        if (!string.IsNullOrEmpty(clusterTitle) &&
                            (GenericGroupNames.Contains(oldGroup) || GenericGroupNames.Contains(StripDecorativeGroupText(oldGroup)) || oldGroup.Length < 2))
                        {
                            proposedGroup = clusterTitle;
                        }
                    }
                    else if (IsMovieCandidate(ch, iptvMatch))
                    {
                        proposedCat = "Film";
                        confidence = Math.Max(confidence, 88);
                        reasons.Add("VOD Sinema");
                    }
                    else if (oldCat == "Film" &&
                             iptvMatch == null &&
                             string.IsNullOrWhiteSpace(ch.EpgId) &&
                             !IsDefinitelyLiveBroadcastUrl(ch) &&
                             !LiveTvTokenRegex.IsMatch(rawName))
                    {
                        proposedCat = "Film";
                        confidence = Math.Max(confidence, 85);
                        reasons.Add("Mevcut Film Koruması");
                    }
                    else
                    {
                        proposedCat = "TV";
                        confidence = Math.Max(confidence, iptvMatch != null ? 95 : 82);
                        if (reasons.Count == 0) reasons.Add("Canlı Yayın");
                    }
                }

                // Stage C: Multilingual Language Detection (if not yet resolved at high confidence)
                if (!forcedLangApplied && !isProtected)
                {
                    var detected = OfflineLanguageDetector.Detect(
                        ch.PrimaryName ?? ch.Name,
                        proposedGroup,
                        ch.PrimaryUrl ?? ch.Url,
                        ch.PlaylistUrl,
                        proposedEpg,
                        oldLang);

                    // Override wrong "und" OR clearly misclassified "tr" on e.g. Turkmenistan / US cams
                    bool shouldAcceptDetected =
                        proposedLang == "und" ||
                        string.IsNullOrWhiteSpace(proposedLang) ||
                        (detected.Confidence >= 88 && !string.Equals(proposedLang, detected.IsoCode, StringComparison.OrdinalIgnoreCase) && iptvMatch == null);

                    if (shouldAcceptDetected && detected.IsoCode != "und")
                    {
                        proposedLang = detected.IsoCode;
                        confidence = Math.Max(confidence, detected.Confidence);
                        if (!reasons.Contains(detected.Reason)) reasons.Add(detected.Reason);
                    }
                }

                // Collect language vote per non-generic group for dominance propagation
                if (!GenericGroupNames.Contains(proposedGroup) && !string.IsNullOrWhiteSpace(proposedLang) && proposedLang != "und")
                {
                    if (!groupLangVotes.TryGetValue(proposedGroup, out var votes))
                    {
                        votes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        groupLangVotes[proposedGroup] = votes;
                    }
                    string primaryL = proposedLang.Split(',')[0].Trim().ToLowerInvariant();
                    votes[primaryL] = votes.TryGetValue(primaryL, out int cnt) ? cnt + 1 : 1;
                }

                proposals.Add(new ChannelClassificationChange
                {
                    TargetChannel = ch,
                    ChannelId = ch.Id,
                    ChannelName = ch.PrimaryName ?? ch.Name ?? "",
                    PlaylistUrl = ch.PlaylistUrl ?? "",
                    OldCategory = oldCat,
                    NewCategory = proposedCat,
                    OldLanguage = oldLang,
                    NewLanguage = string.IsNullOrWhiteSpace(proposedLang) ? "und" : proposedLang,
                    OldGroupTitle = oldGroup,
                    NewGroupTitle = proposedGroup,
                    OldLogoUrl = oldLogo,
                    NewLogoUrl = proposedLogo,
                    OldEpgId = oldEpg,
                    NewEpgId = proposedEpg,
                    Confidence = confidence,
                    DecisionSource = string.Join(" + ", reasons.Distinct()),
                    IsProtected = isProtected
                });
            }

            // Stage D: Group Dominance Propagation (>= 65% consensus in same group fills remaining 'und')
            var dominantGroupLang = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in groupLangVotes)
            {
                int totalVotes = kvp.Value.Values.Sum();
                if (totalVotes < 2) continue;
                var top = kvp.Value.OrderByDescending(x => x.Value).First();
                if ((double)top.Value / totalVotes >= 0.65)
                {
                    dominantGroupLang[kvp.Key] = top.Key;
                }
            }

            foreach (var p in proposals)
            {
                if (p.IsProtected) continue;
                if (p.NewLanguage == "und" && dominantGroupLang.TryGetValue(p.NewGroupTitle, out var domLang))
                {
                    p.NewLanguage = domLang;
                    p.Confidence = Math.Max(p.Confidence, 80);
                    p.DecisionSource = string.IsNullOrEmpty(p.DecisionSource)
                        ? "Grup Hakimiyeti"
                        : $"{p.DecisionSource} + Grup Hakimiyeti";
                }
            }

            // Stage E: Optional Local Ollama Batch Refinement for remaining ambiguous / und items
            if (useOllama)
            {
                var ambiguous = proposals
                    .Where(p => !p.IsProtected && (p.NewLanguage == "und" || p.Confidence < confThreshold))
                    .Take(150)
                    .ToList();

                if (ambiguous.Count > 0)
                {
                    var prompts = ambiguous.Select(p => new OllamaItemPrompt
                    {
                        Id = p.ChannelId,
                        Name = p.ChannelName,
                        GroupTitle = p.NewGroupTitle,
                        UrlHint = ShortUrlHint(p.TargetChannel.PrimaryUrl),
                        CurrentCategory = p.NewCategory,
                        CurrentLanguage = p.NewLanguage
                    }).ToList();

                    var ollama = new OllamaBridgeService();
                    var aiResults = await ollama.ClassifyBatchAsync(ollamaUrl, ollamaModel, prompts, ct).ConfigureAwait(false);
                    var lookup = ambiguous.ToDictionary(x => x.ChannelId, StringComparer.OrdinalIgnoreCase);

                    foreach (var kvp in aiResults)
                    {
                        if (!lookup.TryGetValue(kvp.Key, out var prop)) continue;
                        var dec = kvp.Value;
                        bool refined = false;

                        if (fixCategories && !string.IsNullOrWhiteSpace(dec.Category) &&
                            !string.Equals(dec.Category, prop.NewCategory, StringComparison.OrdinalIgnoreCase))
                        {
                            prop.NewCategory = dec.Category;
                            refined = true;
                        }
                        if (!string.IsNullOrWhiteSpace(dec.Language) && dec.Language != "und" &&
                            (prop.NewLanguage == "und" || prop.Confidence < confThreshold))
                        {
                            prop.NewLanguage = dec.Language;
                            refined = true;
                        }
                        if (prop.NewCategory == "Dizi" && !string.IsNullOrWhiteSpace(dec.SeriesName) && GenericGroupNames.Contains(prop.NewGroupTitle))
                        {
                            prop.NewGroupTitle = dec.SeriesName;
                            refined = true;
                        }

                        if (refined)
                        {
                            report.OllamaRefinedCount++;
                            prop.Confidence = Math.Max(prop.Confidence, 84);
                            prop.DecisionSource = string.IsNullOrEmpty(prop.DecisionSource)
                                ? "Yerel Ollama AI"
                                : $"{prop.DecisionSource} + Yerel Ollama";
                        }
                    }
                }
            }

            // Stage F: Enforce 'und' exclusion & AllowedLanguages policy + build final Diff Report
            foreach (var p in proposals)
            {
                if (!p.IsProtected)
                {
                    bool isUnd = string.IsNullOrWhiteSpace(p.NewLanguage) || string.Equals(p.NewLanguage, "und", StringComparison.OrdinalIgnoreCase);
                    bool shouldRemoveForUnd = excludeUnd && isUnd && (isImportMode || !p.TargetChannel.IsFavorite);
                    bool shouldRemoveForAllowedLang = allowedLangs.Count > 0 && !isUnd && !ChannelMatchesAllowedLanguages(p.NewLanguage, allowedLangs) && (isImportMode || !p.TargetChannel.IsFavorite);

                    if (shouldRemoveForUnd)
                    {
                        p.IsMarkedForRemoval = true;
                        p.DecisionSource = string.IsNullOrEmpty(p.DecisionSource) ? "und Politikası (Dili Bilinmiyor)" : $"{p.DecisionSource} • und Temizliği";
                    }
                    else if (shouldRemoveForAllowedLang)
                    {
                        p.IsMarkedForRemoval = true;
                        p.DecisionSource = $"Dil Filtresi Dışı ({p.NewLanguage})";
                    }
                }

                if (!p.HasAnyEffect) continue;

                // Summarize statistics
                if (p.IsMarkedForRemoval) report.UnknownToRemoveCount++;
                else
                {
                    if (p.CategoryChanged)
                    {
                        if (p.OldCategory == "Film" && p.NewCategory == "Dizi") report.FilmToSeriesCount++;
                        if (p.NewCategory == "Kamera") report.ToCameraCount++;
                        else if (p.NewCategory == "Radyo") report.ToRadioCount++;
                        else if (p.NewCategory == "Film") report.ToMovieCount++;
                        else if (p.NewCategory == "TV") report.ToTvCount++;
                    }
                    if (p.LanguageChanged && p.OldLanguage == "und" && p.NewLanguage != "und")
                    {
                        report.LanguageResolvedCount++;
                    }
                }

                report.Changes.Add(p);
            }

            return report;
        }

        private Dictionary<Channel, string> DetectSeriesClusters(List<Channel> channels)
        {
            var result = new Dictionary<Channel, string>();

            var prefixBuckets = new Dictionary<string, List<Channel>>(StringComparer.OrdinalIgnoreCase);
            var numberedBuckets = new Dictionary<string, List<(Channel ch, int num, string prefix)>>(StringComparer.OrdinalIgnoreCase);
            var groupBuckets = new Dictionary<string, List<Channel>>(StringComparer.OrdinalIgnoreCase);

            foreach (var ch in channels)
            {
                if (IsCameraCandidate(ch) || IsRadioCandidate(ch, null)) continue;

                var srcProfile = SourceProfileResolver.Resolve(ch.PlaylistUrl);
                if (srcProfile != null && (srcProfile.DisableSeriesClustering || (srcProfile.IsStrictCategory && srcProfile.DefaultCategory == "Film")))
                    continue;

                string grp = (ch.GroupTitle ?? "").Trim();
                if (IsMovieGroupTitle(grp) || IsGenreOrCollectionVodGroup(grp)) continue;

                string urlLower = (ch.PrimaryUrl ?? ch.Url ?? "").ToLowerInvariant();
                if (urlLower.Contains("/movie/") || urlLower.Contains("/movies/") || urlLower.StartsWith("geil://movie/", StringComparison.OrdinalIgnoreCase))
                    continue;

                string name = (ch.PrimaryName ?? ch.Name ?? "").Trim();
                if (IsLikelyMovieFranchiseOrSequel(name, grp)) continue;

                bool hasYearParen = YearParenRegex.IsMatch(name) && !StrongSeriesEpisodeRegex.IsMatch(name);
                if (hasYearParen) continue;

                bool hasEpg = !string.IsNullOrWhiteSpace(ch.EpgId);
                bool isStrictLiveTvSource = srcProfile != null && srcProfile.IsStrictCategory && srcProfile.DefaultCategory == "TV";

                // 1. Cluster by "#CNseninle - EpisodeTitle" / "Prefix - EpisodeTitle"
                if (!hasEpg && !isStrictLiveTvSource && !urlLower.StartsWith("acestream://", StringComparison.OrdinalIgnoreCase))
                {
                    string? prefix = ExtractSeriesPrefixFromName(name);
                    if (!string.IsNullOrEmpty(prefix) && prefix.Length >= 3 && !IsLikelyMovieFranchiseOrSequel(prefix, grp))
                    {
                        string bucketKey = $"{grp}||{prefix}".ToLowerInvariant();
                        if (!prefixBuckets.TryGetValue(bucketKey, out var list))
                        {
                            list = new List<Channel>();
                            prefixBuckets[bucketKey] = list;
                        }
                        list.Add(ch);
                    }

                    // 1b. Trailing sequential numbers (e.g. "TRT Çocuk Şarkıları 1" .. "TRT Çocuk Şarkıları 23")
                    var mNum = TrailingEpisodeNumberRegex.Match(name);
                    if (mNum.Success)
                    {
                        string numPrefix = mNum.Groups[1].Value.Trim();
                        if (int.TryParse(mNum.Groups[2].Value, out int num) && num >= 1 && num <= 999 &&
                            numPrefix.Length >= 5 && !LiveTvTokenRegex.IsMatch(numPrefix) &&
                            !IsLikelyMovieFranchiseOrSequel(numPrefix, grp))
                        {
                            string nKey = $"{grp}||{numPrefix}".ToLowerInvariant();
                            if (!numberedBuckets.TryGetValue(nKey, out var nList))
                            {
                                nList = new List<(Channel, int, string)>();
                                numberedBuckets[nKey] = nList;
                            }
                            nList.Add((ch, num, numPrefix));
                        }
                    }
                }

                // 2. Group-level clusters for dedicated show groups (e.g. "Turgay Başyayla İle Lezzet Yolculuğu", "Kuaförüm Sensin", "TRT Çocuk Kitaplık")
                if (!string.IsNullOrWhiteSpace(grp) &&
                    !IsGenericOrMovieGroupTitle(grp) &&
                    !HasDecorativeSymbols(grp) &&
                    !grp.Contains("Traffic", StringComparison.OrdinalIgnoreCase) &&
                    !grp.StartsWith("GEIL.TO ·", StringComparison.OrdinalIgnoreCase) &&
                    !LiveTvTokenRegex.IsMatch(grp))
                {
                    if (!groupBuckets.TryGetValue(grp, out var gList))
                    {
                        gList = new List<Channel>();
                        groupBuckets[grp] = gList;
                    }
                    gList.Add(ch);
                }
            }

            // Commit prefix clusters ("#CNseninle - ..." or 10+ items or explicit series/show cues; protects 3-9 item movie franchises)
            foreach (var kvp in prefixBuckets)
            {
                if (kvp.Value.Count < 3) continue;
                int liveBadgeCount = kvp.Value.Count(c => LiveTvTokenRegex.IsMatch(c.PrimaryName ?? c.Name ?? ""));
                if (liveBadgeCount > kvp.Value.Count * 0.4) continue;

                string firstName = kvp.Value[0].PrimaryName ?? kvp.Value[0].Name ?? "";
                string? title = ExtractSeriesPrefixFromName(firstName);
                if (string.IsNullOrWhiteSpace(title)) continue;

                string grp = kvp.Value[0].GroupTitle ?? "";
                bool hasHashPrefix = title.StartsWith("#");
                bool hasExplicitShowCue = ExplicitSeriesShowKeywordRegex.IsMatch(title) ||
                                          ExplicitSeriesShowKeywordRegex.IsMatch(grp) ||
                                          kvp.Value.Any(c => StrongSeriesEpisodeRegex.IsMatch(c.PrimaryName ?? c.Name ?? ""));

                if (!hasHashPrefix && !hasExplicitShowCue && kvp.Value.Count < 10)
                    continue;

                foreach (var ch in kvp.Value)
                {
                    result[ch] = title;
                }
            }

            // Commit trailing-number clusters ("TRT Çocuk Şarkıları 1..23"):
            // Require >= 10 numbered parts (to protect 4-9 movie sequels like Harry Potter 1..8, John Wick 1..4)
            // OR explicit show/series/song keywords for smaller counts.
            foreach (var kvp in numberedBuckets)
            {
                if (kvp.Value.Count < 4) continue;
                int maxNum = kvp.Value.Max(x => x.num);
                int distinctNums = kvp.Value.Select(x => x.num).Distinct().Count();
                string title = kvp.Value[0].prefix;
                string grp = kvp.Value[0].ch.GroupTitle ?? "";
                bool hasShowCue = ExplicitSeriesShowKeywordRegex.IsMatch(title) || ExplicitSeriesShowKeywordRegex.IsMatch(grp);

                if (distinctNums < 4 || maxNum < 4) continue;
                if (!hasShowCue && distinctNums < 10) continue;

                foreach (var item in kvp.Value)
                {
                    if (!result.ContainsKey(item.ch))
                        result[item.ch] = title;
                }
            }

            // Commit non-generic show groups (skip country/language groups, EPG-backed TV groups, or Year/franchise movie collections)
            foreach (var kvp in groupBuckets)
            {
                if (kvp.Value.Count < 3) continue;
                string grp = kvp.Key;
                if (OfflineLanguageDetector.NormalizeLanguageInput(grp) != "und") continue;
                if (grp.Contains(';')) continue;

                int epgCount = kvp.Value.Count(c => !string.IsNullOrWhiteSpace(c.EpgId));
                if (epgCount > kvp.Value.Count * 0.2) continue;

                int movieSignalCount = kvp.Value.Count(c =>
                    YearParenRegex.IsMatch(c.Name ?? "") ||
                    IsLikelyMovieFranchiseOrSequel(c.Name, grp) ||
                    (c.PrimaryUrl ?? c.Url ?? "").Contains("/movie/", StringComparison.OrdinalIgnoreCase));
                if (movieSignalCount >= kvp.Value.Count * 0.2) continue;

                int vodOrArchiveCount = kvp.Value.Count(c =>
                    IsExplicitVodFileOrPath(c) ||
                    StrongSeriesEpisodeRegex.IsMatch(c.Name ?? "") ||
                    (string.IsNullOrWhiteSpace(c.EpgId) && !LiveTvTokenRegex.IsMatch(c.PrimaryName ?? c.Name ?? "")));

                if (vodOrArchiveCount >= kvp.Value.Count * 0.7)
                {
                    foreach (var ch in kvp.Value)
                    {
                        if (!result.ContainsKey(ch)) result[ch] = grp;
                    }
                }
            }

            return result;
        }

        private static string? ExtractSeriesPrefixFromName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;

            var mEp = StrongSeriesEpisodeRegex.Match(name);
            if (mEp.Success && mEp.Index > 2)
            {
                string pre = name.Substring(0, mEp.Index).Trim(' ', '-', '_', ':', '|', '.', '\'', '"');
                if (pre.Length >= 2) return pre;
            }

            int dashIdx = name.IndexOf(" - ", StringComparison.Ordinal);
            if (dashIdx >= 3)
            {
                string left = name.Substring(0, dashIdx).Trim();
                if (!left.Equals("GEIL.TO", StringComparison.OrdinalIgnoreCase) &&
                    !LiveTvTokenRegex.IsMatch(left) &&
                    left.Length <= 65)
                {
                    return left;
                }
            }

            return null;
        }

        private static bool IsCameraCandidate(Channel ch)
        {
            string combined = $"{ch.GroupTitle} {ch.Name} {ch.PrimaryUrl}".Trim();
            if (CameraPatternRegex.IsMatch(combined)) return true;

            string grp = (ch.GroupTitle ?? "").ToLowerInvariant();
            if (grp.Contains("traffic camera") || grp.Contains("traffic cam") || grp.Contains("webcams") || grp.Contains("cctv"))
                return true;

            return false;
        }

        private static bool IsRadioCandidate(Channel ch, IptvOrgChannelRecord? iptvMatch)
        {
            if (iptvMatch != null && iptvMatch.IsRadio) return true;
            string url = (ch.PrimaryUrl ?? ch.Url ?? "").Trim();
            if (AudioOnlyUrlRegex.IsMatch(url)) return true;

            string cat = (ch.Category ?? "").ToLowerInvariant();
            string grp = (ch.GroupTitle ?? "").ToLowerInvariant();
            string name = (ch.PrimaryName ?? ch.Name ?? "").ToLowerInvariant();

            if (cat == "radyo" || cat == "radio") return true;
            if (RadioPatternRegex.IsMatch(grp) || RadioPatternRegex.IsMatch(name))
            {
                if (name.Contains("radio tv") && !grp.Contains("radyo") && !grp.Contains("radio"))
                    return false;
                return true;
            }

            return false;
        }

        private static bool IsSeriesCandidate(Channel ch, Dictionary<Channel, string> clusters, out string? clusterTitle)
        {
            if (clusters.TryGetValue(ch, out clusterTitle))
            {
                return true;
            }
            clusterTitle = null;

            string urlLower = (ch.PrimaryUrl ?? ch.Url ?? "").ToLowerInvariant();
            if (urlLower.Contains("/series/") || urlLower.StartsWith("geil://series/", StringComparison.OrdinalIgnoreCase))
                return true;

            string name = ch.PrimaryName ?? ch.Name ?? "";
            bool hasStrongSeries = StrongSeriesEpisodeRegex.IsMatch(name);

            if (IsLikelyMovieFranchiseOrSequel(name, ch.GroupTitle) && !hasStrongSeries)
                return false;

            if (IsMovieGroupTitle(ch.GroupTitle) && !hasStrongSeries)
                return false;

            string grpLower = StripDecorativeGroupText(ch.GroupTitle).ToLowerInvariant();
            bool isSquareMovieTitle = Regex.IsMatch(name, @"(?i)(?:^|\s)(\d+)x\1(?:\s|$)");

            if (hasStrongSeries ||
                (!isSquareMovieTitle && !YearParenRegex.IsMatch(name) && (ch.SeasonNumber > 0 || ch.EpisodeNumber > 0 || EpisodePatternRegex.IsMatch(name))))
            {
                if (!IsDefinitelyLiveBroadcastUrl(ch) || string.IsNullOrWhiteSpace(ch.EpgId))
                    return true;
            }

            if (!IsDefinitelyLiveBroadcastUrl(ch))
            {
                foreach (var kw in ExplicitSeriesGroupKeywords)
                {
                    if (grpLower.Contains(kw) && string.IsNullOrWhiteSpace(ch.EpgId))
                        return true;
                }
            }

            return false;
        }

        private static bool IsMovieCandidate(Channel ch, IptvOrgChannelRecord? iptvMatch)
        {
            if (iptvMatch != null) return false;
            string urlLower = (ch.PrimaryUrl ?? ch.Url ?? "").ToLowerInvariant();
            if (urlLower.StartsWith("geil://movie/", StringComparison.OrdinalIgnoreCase)) return true;
            if (urlLower.Contains("/movie/") || urlLower.Contains("/movies/") || urlLower.Contains("/vod/")) return true;

            if (IsMovieGroupTitle(ch.GroupTitle)) return true;

            string name = ch.PrimaryName ?? ch.Name ?? "";
            if (IsLikelyMovieFranchiseOrSequel(name, ch.GroupTitle) && !IsDefinitelyLiveBroadcastUrl(ch) && string.IsNullOrWhiteSpace(ch.EpgId))
                return true;

            bool hasMovieExt = urlLower.EndsWith(".mkv") || urlLower.EndsWith(".mp4") || urlLower.EndsWith(".avi") ||
                               urlLower.EndsWith(".mov") || urlLower.Contains(".mkv?") || urlLower.Contains(".mp4?") || urlLower.Contains(".avi?");
            if (hasMovieExt) return true;

            if (IsDefinitelyLiveBroadcastUrl(ch) || !string.IsNullOrWhiteSpace(ch.EpgId)) return false;

            if (IsGenreOrCollectionVodGroup(ch.GroupTitle) && !LiveTvTokenRegex.IsMatch(name))
                return true;

            string grpLower = StripDecorativeGroupText(ch.GroupTitle).ToLowerInvariant();
            foreach (var kw in ExplicitMovieGroupKeywords)
            {
                if (grpLower.Contains(kw)) return true;
            }

            if (YearParenRegex.IsMatch(name) && !grpLower.Contains("canli") && !grpLower.Contains("canlı") && !grpLower.Contains("live"))
            {
                return true;
            }

            return false;
        }

        private static bool IsExplicitVodFileOrPath(Channel ch)
        {
            string urlLower = (ch.PrimaryUrl ?? ch.Url ?? "").ToLowerInvariant();
            return urlLower.Contains("/movie/") || urlLower.Contains("/movies/") || urlLower.Contains("/vod/") ||
                   urlLower.Contains("/series/") || urlLower.StartsWith("geil://movie/", StringComparison.OrdinalIgnoreCase) ||
                   urlLower.StartsWith("geil://series/", StringComparison.OrdinalIgnoreCase) ||
                   urlLower.EndsWith(".mkv") || urlLower.EndsWith(".mp4") || urlLower.EndsWith(".avi") ||
                   urlLower.Contains(".mkv?") || urlLower.Contains(".mp4?") || urlLower.Contains(".avi?");
        }

        private static bool IsDefinitelyLiveBroadcastUrl(Channel ch)
        {
            string urlLower = (ch.PrimaryUrl ?? ch.Url ?? "").ToLowerInvariant();
            if (IsExplicitVodFileOrPath(ch)) return false;

            return urlLower.Contains("/live/") || urlLower.EndsWith(".ts") || urlLower.Contains(".ts?") ||
                   urlLower.EndsWith(".m3u8") || urlLower.Contains(".m3u8?") ||
                   urlLower.StartsWith("acestream://") || urlLower.StartsWith("geil://live/") ||
                   urlLower.StartsWith("stalker://") ||
                   XtreamLiveUrlRegex.IsMatch(urlLower) ||
                   string.Equals(ch.SourceType, "ACESTREAM", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ch.SourceType, "STALKER", StringComparison.OrdinalIgnoreCase);
        }

        public static string NormalizeCategoryLabel(string? raw)
        {
            string c = (raw ?? "").Trim().ToLowerInvariant();
            if (c is "kamera" or "camera" or "kameralar" or "cameras" or "webcam" or "cctv") return "Kamera";
            if (c is "radyo" or "radio" or "music" || c.Contains("radyo") || c.Contains("radio")) return "Radyo";
            if (c is "dizi" or "diziler" or "series" || c.Contains("dizi") || c.Contains("series")) return "Dizi";
            if (c is "film" or "filmler" or "movie" or "movies" or "vod" || c.Contains("film") || c.Contains("movie")) return "Film";
            return "TV";
        }

        public static HashSet<string> ParseAllowedLanguagesSetting(string? raw)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(raw)) return set;
            foreach (var tok in raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string iso = OfflineLanguageDetector.NormalizeLanguageInput(tok);
                if (iso != "und")
                {
                    foreach (var part in iso.Split(','))
                    {
                        if (!string.IsNullOrWhiteSpace(part)) set.Add(part.Trim().ToLowerInvariant());
                    }
                }
            }
            return set;
        }

        public static bool ChannelMatchesAllowedLanguages(string? channelLang, HashSet<string> allowedLangs)
        {
            if (allowedLangs == null || allowedLangs.Count == 0) return true;
            if (string.IsNullOrWhiteSpace(channelLang) || string.Equals(channelLang, "und", StringComparison.OrdinalIgnoreCase))
                return false;

            foreach (var part in channelLang.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (allowedLangs.Contains(part.Trim().ToLowerInvariant())) return true;
            }
            return false;
        }

        private static void ApplyChangeToMemory(ChannelClassificationChange chg)
        {
            var ch = chg.TargetChannel;
            if (ch == null) return;
            if (chg.CategoryChanged) ch.Category = chg.NewCategory;
            if (chg.LanguageChanged) ch.Language = chg.NewLanguage;
            if (chg.GroupChanged && !string.IsNullOrWhiteSpace(chg.NewGroupTitle)) ch.GroupTitle = chg.NewGroupTitle;
            if (chg.LogoChanged) ch.LogoUrl = chg.NewLogoUrl;
            if (chg.EpgChanged) ch.EpgId = chg.NewEpgId;
        }

        private static string ShortUrlHint(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "";
            try
            {
                if (url.Contains(".mp4", StringComparison.OrdinalIgnoreCase)) return "mp4";
                if (url.Contains(".mkv", StringComparison.OrdinalIgnoreCase)) return "mkv";
                if (url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)) return "m3u8";
                if (url.Contains(".ts", StringComparison.OrdinalIgnoreCase)) return "ts";
                if (url.Contains("/series/", StringComparison.OrdinalIgnoreCase)) return "/series/";
                if (url.Contains("/movie/", StringComparison.OrdinalIgnoreCase)) return "/movie/";
                if (url.Contains("/live/", StringComparison.OrdinalIgnoreCase)) return "/live/";
            }
            catch { }
            return "";
        }
    }
}
