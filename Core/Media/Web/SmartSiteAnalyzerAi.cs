using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StreamMesh.Core.Database;
using StreamMesh.Core.Media.Ai;
using StreamMesh.Core.Plugins;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Media.Web
{
    public sealed class WebStreamingSiteProfile
    {
        public string SiteId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string BaseUrl { get; set; } = "";
        public List<string> MirrorUrls { get; set; } = new();
        public string DefaultLanguage { get; set; } = "tr"; // "tr" or "de"
        public string AdapterKey { get; set; } = "generic_ai"; // specialized adapter or "generic_ai"
        public bool IsBuiltIn { get; set; }
        public bool IsEnabled { get; set; } = true;
        public bool SupportsMovies { get; set; } = true;
        public bool SupportsSeries { get; set; } = true;
        public bool SupportsLiveTv { get; set; } = false;
        public List<string> MoviePaths { get; set; } = new();
        public List<string> SeriesPaths { get; set; } = new();
        public List<string> LivePaths { get; set; } = new();
        public string SearchPathTemplate { get; set; } = "/?s={query}";
        public string AiNotes { get; set; } = "";
        public int DetectedMoviesCount { get; set; }
        public int DetectedSeriesCount { get; set; }
        public int DetectedLiveCount { get; set; }
        public int VerifiedMoviesCount { get; set; }
        public int VerifiedSeriesCount { get; set; }
        public int VerifiedLiveCount { get; set; }
        public int RejectedDeadCount { get; set; }
        public DateTime LastAnalyzedUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class SiteVerificationStats
    {
        public int DetectedMoviesCount { get; set; }
        public int DetectedSeriesCount { get; set; }
        public int DetectedLiveCount { get; set; }
        public int VerifiedMoviesCount { get; set; }
        public int VerifiedSeriesCount { get; set; }
        public int VerifiedLiveCount { get; set; }
        public int RejectedDeadCount { get; set; }
        public DateTime LastSyncedUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class DiscoveredWebPageItem
    {
        public string Title { get; set; } = "";
        public string PageUrl { get; set; } = "";
        public string PosterUrl { get; set; } = "";
        public string Category { get; set; } = "Film"; // "Film", "Dizi", "TV"
        public string Language { get; set; } = "tr";
        public string ReleaseYear { get; set; } = "";
        public string Overview { get; set; } = "";
        public string SeriesName { get; set; } = "";
        public int Season { get; set; }
        public int Episode { get; set; }
        public int Confidence { get; set; }
        public string GroupLabel { get; set; } = "";
    }

    public sealed class SiteAnalysisResult
    {
        public bool Success { get; set; }
        public WebStreamingSiteProfile Profile { get; set; } = new();
        public List<DiscoveredWebPageItem> DiscoveredItems { get; set; } = new();
        public string SummaryMessage { get; set; } = "";
        public int DetectedMoviesCount => DiscoveredItems.Count(x => x.Category == "Film");
        public int DetectedSeriesCount => DiscoveredItems.Count(x => x.Category == "Dizi");
        public int DetectedLiveCount => DiscoveredItems.Count(x => x.Category == "TV");
    }

    /// <summary>
    /// Lightweight AI site analyzer & classifier:
    /// inspects any user-supplied streaming site URL, detects language (TR/DE),
    /// discovers movie/series/live routes & search endpoints, separates Film vs Dizi vs Canlı TV
    /// via JSON-LD + URL/DOM feature scoring (+ optional local Ollama LLM), and saves profiles.
    /// </summary>
    public static class SmartSiteAnalyzerAi
    {
        private const string CustomSitesDbKey = "WebStreaming_CustomSites_v1";
        private const string BuiltInStatsDbKey = "WebStreaming_BuiltInSiteStats_v1";

        private static readonly Regex AnchorRegex = new(
            @"<a\b[^>]*href=[""']([^""'#]+)[""'][^>]*>((?:(?!<a\b)[\s\S]){0,8000}?)</a>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex JsonLdRegex = new(
            @"<script[^>]*type=[""']application/ld\+json[""'][^>]*>([\s\S]*?)</script>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex TitleTagRegex = new(
            @"<title[^>]*>([\s\S]*?)</title>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MetaDescRegex = new(
            @"<meta[^>]*name=[""']description[""'][^>]*content=[""']([^""']*)[""']",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex H1TagRegex = new(
            @"<h1[^>]*>([\s\S]{0,200}?)</h1>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex HtmlLangRegex = new(
            @"<html[^>]*\blang=[""']([a-zA-Z\-]+)[""']",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ImgSrcRegex = new(
            @"<img[^>]*(?:data-src|data-lazy-src|src)=[""']([^""']+)[""']",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SeasonEpisodeUrlRegex = new(
            @"(?i)(?:/(?:sezon|staffel)-?(\d{1,3})/(?:bolum|bölüm|episode|folge)-?(\d{1,4})|s(\d{1,2})e(\d{1,3})|(\d{1,2})-sezon-(\d{1,3})-bolum|staffel-(\d{1,2})/episode-(\d{1,3}))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex YearRegex = new(@"\b(19[5-9]\d|20[0-3]\d)\b", RegexOptions.Compiled);

        private static readonly Regex KnownTvChannelRegex = new(
            @"(?i)\b(?:trt\s*(?:1|2|haber|spor|çocuk|cocuk|belgesel|müzik|muzik|avaz|türk|turk|kurdi|dünya|dunya|eba)?|atv|show\s*tv|star\s*tv|kanal\s*d|now\s*tv|fox\s*tv|tv\s*8|tv8|tv\s*8\.?5|ntv|cnn\s*t[üu]rk|habert[üu]rk|haber\s*global|a\s*haber|halk\s*tv|tele\s*1|krt|tv\s*100|beyaz\s*tv|teve\s*2|tlc|dmax|a2|kanal\s*7|[üu]lke\s*tv|tvnet|bloomberg\s*ht|cnbc|bein\s*sports?|s\s*sport|tivibu\s*spor|trt\s*spor|eurosport|discovery\s*channel|nat\s*geo|national\s*geographic|cartoon\s*network|minika\s*(?:go|cocuk|çocuk)|disney\s*channel|ard|das\s*erste|zdf|zdfneo|zdfinfo|rtl|rtl\s*(?:2|zwei|up|nitro)|sat\.?\s*1|prosieben|pro\s*7|vox|kabel\s*eins|arte|3sat|kika|n-tv|welt|phoenix|sport\s*1|dazn|sky\s*sport|orf\s*\d*|srf\s*\d*|servus\s*tv)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static List<WebStreamingSiteProfile> LoadCustomSites()
        {
            try
            {
                string raw = DatabaseEngine.Instance.GetSetting(CustomSitesDbKey, "");
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var list = JsonConvert.DeserializeObject<List<WebStreamingSiteProfile>>(raw);
                    if (list != null)
                    {
                        var builtInRoots = new HashSet<string>(
                            WebStreamingSiteCatalog.GetBuiltInTurkishSites()
                                .Concat(WebStreamingSiteCatalog.GetBuiltInGermanSites())
                                .SelectMany(b => new[] { b.BaseUrl }.Concat(b.MirrorUrls))
                                .Select(NormalizeRootUrl)
                                .Where(x => !string.IsNullOrEmpty(x)),
                            StringComparer.OrdinalIgnoreCase);

                        int beforeCount = list.Count;
                        list.RemoveAll(s => builtInRoots.Contains(NormalizeRootUrl(s.BaseUrl)));
                        bool fixedAny = list.Count != beforeCount;

                        foreach (var s in list)
                        {
                            if (IsGenericSiteTitle(s.DisplayName) && Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u))
                            {
                                s.DisplayName = FormatDomainBrandName(u.Host);
                                fixedAny = true;
                            }
                        }
                        if (fixedAny) SaveCustomSites(list);
                        return list;
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[SmartSiteAnalyzerAi] LoadCustomSites error: {ex.Message}");
            }
            return new List<WebStreamingSiteProfile>();
        }

        public static void SaveCustomSites(List<WebStreamingSiteProfile> profiles)
        {
            try
            {
                string json = JsonConvert.SerializeObject(profiles ?? new List<WebStreamingSiteProfile>(), Formatting.None);
                DatabaseEngine.Instance.SetSetting(CustomSitesDbKey, json);
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[SmartSiteAnalyzerAi] SaveCustomSites error: {ex.Message}");
            }
        }

        public static void UpsertCustomSite(WebStreamingSiteProfile profile)
        {
            var list = LoadCustomSites();
            int idx = list.FindIndex(x =>
                string.Equals(x.SiteId, profile.SiteId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(NormalizeRootUrl(x.BaseUrl), NormalizeRootUrl(profile.BaseUrl), StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) list[idx] = profile;
            else list.Add(profile);
            SaveCustomSites(list);
        }

        public static bool RemoveCustomSite(string siteId)
        {
            if (string.IsNullOrWhiteSpace(siteId)) return false;
            var list = LoadCustomSites();
            int removed = list.RemoveAll(x => string.Equals(x.SiteId, siteId, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveCustomSites(list);
                return true;
            }
            return false;
        }

        private const string DisabledBuiltInDbKey = "WebStreaming_DisabledBuiltInIds_v1";

        public static HashSet<string> LoadDisabledBuiltInSiteIds()
        {
            try
            {
                string raw = DatabaseEngine.Instance.GetSetting(DisabledBuiltInDbKey, "");
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var list = JsonConvert.DeserializeObject<List<string>>(raw);
                    if (list != null) return new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch { }
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        public static void SetBuiltInSiteEnabled(string siteId, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(siteId)) return;
            var disabled = LoadDisabledBuiltInSiteIds();
            if (enabled) disabled.Remove(siteId);
            else disabled.Add(siteId);
            try
            {
                string json = JsonConvert.SerializeObject(disabled.ToList(), Formatting.None);
                DatabaseEngine.Instance.SetSetting(DisabledBuiltInDbKey, json);
            }
            catch { }
        }

        public static Dictionary<string, SiteVerificationStats> LoadBuiltInSiteStats()
        {
            try
            {
                string raw = DatabaseEngine.Instance.GetSetting(BuiltInStatsDbKey, "");
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var map = JsonConvert.DeserializeObject<Dictionary<string, SiteVerificationStats>>(raw);
                    if (map != null) return new Dictionary<string, SiteVerificationStats>(map, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch { }
            return new Dictionary<string, SiteVerificationStats>(StringComparer.OrdinalIgnoreCase);
        }

        public static void SaveBuiltInSiteStats(Dictionary<string, SiteVerificationStats> map)
        {
            try
            {
                string json = JsonConvert.SerializeObject(map ?? new Dictionary<string, SiteVerificationStats>(), Formatting.None);
                DatabaseEngine.Instance.SetSetting(BuiltInStatsDbKey, json);
            }
            catch { }
        }

        public static async Task<SiteAnalysisResult> AnalyzeSiteAsync(
            string rawUrl,
            bool useOllamaIfAvailable = true,
            int maxSampleItems = 25000,
            CancellationToken ct = default)
        {
            string normalized = NormalizeRootUrl(rawUrl);
            if (string.IsNullOrEmpty(normalized))
            {
                return new SiteAnalysisResult
                {
                    Success = false,
                    SummaryMessage = "Geçerli bir web sitesi adresi (https://...) girin."
                };
            }

            var (ok, html, finalUrl) = await UniversalHosterResolver.FetchHtmlAsync(normalized, normalized + "/", 14000, ct).ConfigureAwait(false);
            if (!ok || string.IsNullOrWhiteSpace(html))
            {
                return new SiteAnalysisResult
                {
                    Success = false,
                    SummaryMessage = $"Siteye erişilemedi veya bot koruması nedeniyle HTML alınamadı: {normalized}"
                };
            }

            string effectiveRoot = NormalizeRootUrl(finalUrl);
            if (string.IsNullOrEmpty(effectiveRoot)) effectiveRoot = normalized;
            var rootUri = new Uri(effectiveRoot);

            string siteTitle = ExtractCleanSiteTitle(html, rootUri.Host);
            string detectedLang = InferSiteLanguage(html, effectiveRoot);
            string searchTemplate = InferSearchTemplate(html);

            var moviePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seriesPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var livePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Discover navigation category routes
            foreach (Match am in AnchorRegex.Matches(html))
            {
                string href = WebUtility.HtmlDecode(am.Groups[1].Value.Trim());
                string innerText = CleanInnerText(am.Groups[2].Value);
                if (!Uri.TryCreate(rootUri, href, out var absUri)) continue;
                if (!string.Equals(absUri.Host, rootUri.Host, StringComparison.OrdinalIgnoreCase)) continue;

                string path = absUri.PathAndQuery;
                if (path.Length < 2 || path == "/") continue;
                string signal = $"{path} {innerText}".ToLowerInvariant();

                if (IsLikelyCategoryLink(path))
                {
                    if (ContainsAny(signal, "canlı tv", "canli tv", "canli-tv", "live-tv", "live tv", "kanallar", "tv-kanallari", "haber-kanallari", "spor-kanallari", "cocuk-kanallari", "belgesel-kanallari", "sender", "tv-izle", "tv izle", "tv-streams", "live-stream"))
                        livePaths.Add(path);
                    else if (ContainsAny(signal, "dizi", "diziler", "serie", "serien", "yabanci-dizi", "yerli-dizi", "tv-shows", "anime"))
                        seriesPaths.Add(path);
                    else if (ContainsAny(signal, "film", "filmler", "filme", "kino", "movie", "movies", "sinema"))
                        moviePaths.Add(path);
                }
            }

            string? siteCategoryBias = InferSiteCategoryBias(html, effectiveRoot, moviePaths.Count, seriesPaths.Count, livePaths.Count);

            var discovered = new List<DiscoveredWebPageItem>();
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void CollectFromHtml(string pageHtml, string pageBaseUrl, string? categoryHint)
            {
                Uri.TryCreate(pageBaseUrl, UriKind.Absolute, out var pUri);
                pUri ??= rootUri;

                var jsonLdHints = ParseJsonLdMap(pageHtml, pUri);

                foreach (Match am in AnchorRegex.Matches(pageHtml))
                {
                    string href = WebUtility.HtmlDecode(am.Groups[1].Value.Trim());
                    if (href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) || href.Length < 2) continue;
                    if (!Uri.TryCreate(pUri, href, out var itemUri)) continue;
                    if (!string.Equals(itemUri.Host, rootUri.Host, StringComparison.OrdinalIgnoreCase)) continue;

                    string abs = itemUri.GetLeftPart(UriPartial.Path);
                    if (abs.TrimEnd('/') == effectiveRoot.TrimEnd('/')) continue;
                    if (!IsLikelyContentDetailUrl(itemUri.AbsolutePath)) continue;

                    string innerHtml = am.Groups[2].Value;
                    string title = ExtractTitleFromAnchor(innerHtml, itemUri.AbsolutePath);
                    if (string.IsNullOrWhiteSpace(title) || title.Length < 2) continue;
                    if (!seenUrls.Add(abs)) continue;

                    string poster = "";
                    var imgMatch = ImgSrcRegex.Match(innerHtml);
                    if (imgMatch.Success)
                    {
                        if (Uri.TryCreate(pUri, WebUtility.HtmlDecode(imgMatch.Groups[1].Value.Trim()), out var imgUri))
                            poster = imgUri.ToString();
                    }

                    jsonLdHints.TryGetValue(abs, out var schemaType);
                    var classified = ClassifyItemHeuristically(title, abs, innerHtml, schemaType, categoryHint, detectedLang, siteCategoryBias);
                    classified.PosterUrl = poster;
                    discovered.Add(classified);
                    if (discovered.Count >= maxSampleItems) break;
                }
            }

            CollectFromHtml(html, effectiveRoot, null);

            // Probe discovered movie/series/live routes if homepage didn't fill quota
            var probeTargets = new List<(string Path, string Hint)>();
            probeTargets.AddRange(livePaths.Take(3).Select(p => (p, "TV")));
            probeTargets.AddRange(moviePaths.Take(2).Select(p => (p, "Film")));
            probeTargets.AddRange(seriesPaths.Take(2).Select(p => (p, "Dizi")));

            foreach (var (path, hint) in probeTargets)
            {
                if (ct.IsCancellationRequested || discovered.Count >= maxSampleItems) break;
                if (!Uri.TryCreate(rootUri, path, out var catUri)) continue;
                var (cOk, cHtml, cFinal) = await UniversalHosterResolver.FetchHtmlAsync(catUri.ToString(), effectiveRoot + "/", 10000, ct).ConfigureAwait(false);
                if (cOk && !string.IsNullOrWhiteSpace(cHtml))
                {
                    CollectFromHtml(cHtml, cFinal, hint);
                }
            }

            // Dominant Live TV Audit: if the site/links clearly represent Live TV channels and almost none carry release years or explicit film slugs,
            // do not leave default fallback items mislabeled as "Film".
            int explicitTvHits = discovered.Count(x => x.Category == "TV" || KnownTvChannelRegex.IsMatch(x.Title));
            int explicitMovieSignals = discovered.Count(x =>
                !string.IsNullOrEmpty(x.ReleaseYear) ||
                ContainsAny($"{x.PageUrl} {x.Title}", "film", "movie", "kino", "sinema", "fragman"));

            if (discovered.Count > 0 &&
                (siteCategoryBias == "TV" || (explicitTvHits >= 4 && explicitTvHits >= explicitMovieSignals)))
            {
                foreach (var d in discovered)
                {
                    if (d.Category == "Film" &&
                        string.IsNullOrEmpty(d.ReleaseYear) &&
                        !ContainsAny($"{d.PageUrl} {d.Title}", "/film", "/movie", "/kino", "sinema"))
                    {
                        d.Category = "TV";
                        d.SeriesName = "";
                        d.Confidence = Math.Max(d.Confidence, 82);
                    }
                }
            }

            // Optional local Ollama batch refinement for low-confidence items
            if (useOllamaIfAvailable && discovered.Count > 0)
            {
                await RefineDiscoveredItemsWithLocalOllamaAsync(discovered, ct).ConfigureAwait(false);
            }

            int movCount = discovered.Count(x => x.Category == "Film");
            int serCount = discovered.Count(x => x.Category == "Dizi");
            int tvCount = discovered.Count(x => x.Category == "TV");

            var existing = LoadCustomSites().FirstOrDefault(x =>
                string.Equals(NormalizeRootUrl(x.BaseUrl), effectiveRoot, StringComparison.OrdinalIgnoreCase));

            var profile = new WebStreamingSiteProfile
            {
                SiteId = "custom_" + ComputeShortHash(rootUri.Host),
                DisplayName = siteTitle,
                BaseUrl = effectiveRoot,
                MirrorUrls = new List<string> { effectiveRoot },
                DefaultLanguage = detectedLang,
                AdapterKey = "generic_ai",
                IsBuiltIn = false,
                IsEnabled = true,
                SupportsMovies = movCount > 0 || moviePaths.Count > 0 || (serCount == 0 && tvCount == 0),
                SupportsSeries = serCount > 0 || seriesPaths.Count > 0,
                SupportsLiveTv = tvCount > 0 || livePaths.Count > 0 || siteCategoryBias == "TV",
                MoviePaths = moviePaths.Take(5).ToList(),
                SeriesPaths = seriesPaths.Take(5).ToList(),
                LivePaths = livePaths.Take(5).ToList(),
                SearchPathTemplate = searchTemplate,
                DetectedMoviesCount = movCount,
                DetectedSeriesCount = serCount,
                DetectedLiveCount = tvCount,
                VerifiedMoviesCount = existing?.VerifiedMoviesCount ?? 0,
                VerifiedSeriesCount = existing?.VerifiedSeriesCount ?? 0,
                VerifiedLiveCount = existing?.VerifiedLiveCount ?? 0,
                RejectedDeadCount = existing?.RejectedDeadCount ?? 0,
                AiNotes = $"AI Analizi ({detectedLang.ToUpperInvariant()}): {movCount} Film, {serCount} Dizi, {tvCount} Canlı TV örneği ayrıştırıldı.",
                LastAnalyzedUtc = DateTime.UtcNow
            };

            return new SiteAnalysisResult
            {
                Success = true,
                Profile = profile,
                DiscoveredItems = discovered,
                SummaryMessage = $"{siteTitle} ({detectedLang.ToUpperInvariant()}) analiz edildi: {movCount} Film, {serCount} Dizi, {tvCount} Canlı TV algılandı."
            };
        }

        private static string? InferSiteCategoryBias(
            string html,
            string effectiveRoot,
            int moviePathCount,
            int seriesPathCount,
            int livePathCount)
        {
            string titleRaw = TitleTagRegex.Match(html) is { Success: true } tm ? CleanInnerText(tm.Groups[1].Value) : "";
            string descRaw = MetaDescRegex.Match(html) is { Success: true } dm ? CleanInnerText(dm.Groups[1].Value) : "";
            string h1Raw = H1TagRegex.Match(html) is { Success: true } hm ? CleanInnerText(hm.Groups[1].Value) : "";

            string headerSignal = $"{effectiveRoot} {titleRaw} {descRaw} {h1Raw}".ToLowerInvariant();

            int liveSiteScore = 0;
            int movieSiteScore = 0;
            int seriesSiteScore = 0;

            if (ContainsAny(headerSignal, "canlı tv", "canli tv", "canlı yayın", "canli yayin", "tv kanalları", "tv kanallari",
                "tv izle", "kesintisiz tv", "canlitv", "live tv", "livetv", "fernsehen", "tv sender", "iptv"))
                liveSiteScore += 3;
            if (ContainsAny(effectiveRoot, "tv", "canli", "kanal", "sender", "fernsehen") &&
                !ContainsAny(effectiveRoot, "film", "movie", "kino", "dizi", "serie"))
                liveSiteScore += 2;
            if (livePathCount > moviePathCount + seriesPathCount)
                liveSiteScore += 2;

            if (ContainsAny(headerSignal, "film izle", "hd film", "filmler", "sinema", "filme", "kino", "movies"))
                movieSiteScore += 2;
            if (moviePathCount > 0) movieSiteScore += 1;

            if (ContainsAny(headerSignal, "dizi izle", "diziler", "serien", "tv shows", "staffel"))
                seriesSiteScore += 2;
            if (seriesPathCount > 0) seriesSiteScore += 1;

            // Count TV channel mentions on homepage
            int channelNameHits = KnownTvChannelRegex.Matches(html).Count;
            if (channelNameHits >= 8) liveSiteScore += 3;

            if (liveSiteScore >= 3 && liveSiteScore > movieSiteScore && liveSiteScore > seriesSiteScore)
                return "TV";
            if (seriesSiteScore > movieSiteScore && seriesSiteScore >= 3 && moviePathCount == 0)
                return "Dizi";
            if (movieSiteScore >= 3 && liveSiteScore == 0 && seriesSiteScore == 0)
                return "Film";
            return null;
        }

        public static DiscoveredWebPageItem ClassifyItemHeuristically(
            string? title,
            string? url,
            string? contextHtml,
            string? schemaType,
            string? categoryHint,
            string siteLang,
            string? siteCategoryBias = null)
        {
            string safeTitle = title ?? "";
            string safeUrl = url ?? "";
            string safeContext = contextHtml ?? "";
            string lowerTitle = safeTitle.ToLowerInvariant();
            string lowerUrl = safeUrl.ToLowerInvariant();
            string lowerCtx = Regex.Replace(safeContext, "<.*?>", " ").ToLowerInvariant();
            string combined = $"{lowerTitle} {lowerCtx}";

            int filmScore = 0;
            int seriesScore = 0;
            int liveScore = 0;

            if (!string.IsNullOrWhiteSpace(schemaType))
            {
                string st = schemaType.ToLowerInvariant();
                if (st.Contains("tvseries") || st.Contains("tvepisode")) seriesScore += 80;
                else if (st.Contains("movie")) filmScore += 80;
                else if (st.Contains("broadcast") || st.Contains("television")) liveScore += 85;
            }

            if (categoryHint == "Dizi") seriesScore += 35;
            else if (categoryHint == "Film") filmScore += 35;
            else if (categoryHint == "TV") liveScore += 55;

            if (siteCategoryBias == "TV") liveScore += 40;
            else if (siteCategoryBias == "Dizi") seriesScore += 25;
            else if (siteCategoryBias == "Film") filmScore += 20;

            if (ContainsAny(lowerUrl, "/dizi/", "/diziler/", "/serie/", "/serien/", "/series/", "/serial/", "/serials/", "/staffel", "/sezon", "/episode", "/bolum", "/folge"))
                seriesScore += 55;
            if (ContainsAny(lowerUrl, "/film/", "/filmler/", "/films/", "/movie/", "/movies/", "/kino/", "/sinema/"))
                filmScore += 45;
            else if (lowerUrl.Contains("/izle/") && siteCategoryBias != "TV")
                filmScore += 15;

            if (ContainsAny(lowerUrl, "/canli", "-canli", "/kanal", "-kanal", "/tv/", "-tv", "/live", "-live", "/tv-izle", "-tv-izle", "/yayin", "/channel/", "/sender/", "/livestream"))
                liveScore += 55;

            if (KnownTvChannelRegex.IsMatch(safeTitle) || KnownTvChannelRegex.IsMatch(lowerCtx))
                liveScore += 65;

            if (Regex.IsMatch(lowerTitle, @"(?i)(?:\btv\b|canlı|canli|haber|spor|radyo|belgesel|müzik|sender|live)$"))
                liveScore += 45;

            if (SeasonEpisodeUrlRegex.IsMatch(lowerUrl) || SeasonEpisodeUrlRegex.IsMatch(lowerTitle))
                seriesScore += 65;

            if (ContainsAny(combined, "sezon", "bölüm", "bolum", "staffel", "folge", "episode", "tüm bölümler", "alle folgen"))
                seriesScore += 40;
            if (ContainsAny(combined, "canlı izle", "canli izle", "canlı yayın", "canli yayin", "canlı tv", "canli tv", "live stream", "hd yayın", "7/24 canlı", "kesintisiz izle", "tv izle", "fernsehen"))
                liveScore += 55;

            var yMatch = YearRegex.Match($"{safeTitle} {safeContext}");
            string year = yMatch.Success ? yMatch.Groups[1].Value : "";
            if (!string.IsNullOrEmpty(year) && seriesScore < 40 && liveScore < 40)
                filmScore += 25;

            string finalCat;
            int confidence;
            if (liveScore >= seriesScore && liveScore >= filmScore && liveScore >= 35)
            {
                finalCat = "TV";
                confidence = Math.Min(98, 55 + liveScore / 2);
            }
            else if (seriesScore > filmScore && seriesScore >= 35)
            {
                finalCat = "Dizi";
                confidence = Math.Min(98, 55 + seriesScore / 2);
            }
            else
            {
                finalCat = "Film";
                confidence = Math.Min(95, 50 + filmScore / 2);
            }

            int season = 0;
            int episode = 0;
            var epMatch = SeasonEpisodeUrlRegex.Match($"{safeUrl} {safeTitle}");
            if (epMatch.Success)
            {
                string sStr = epMatch.Groups[1].Success ? epMatch.Groups[1].Value
                    : (epMatch.Groups[3].Success ? epMatch.Groups[3].Value
                    : (epMatch.Groups[5].Success ? epMatch.Groups[5].Value : epMatch.Groups[7].Value));
                string eStr = epMatch.Groups[2].Success ? epMatch.Groups[2].Value
                    : (epMatch.Groups[4].Success ? epMatch.Groups[4].Value
                    : (epMatch.Groups[6].Success ? epMatch.Groups[6].Value : epMatch.Groups[8].Value));
                int.TryParse(sStr, out season);
                int.TryParse(eStr, out episode);
            }

            string cleanTitle = CleanDisplayTitle(safeTitle);
            string lang = VideoSourceVerifier.NormalizeToTrOrDe(null, $"{safeTitle} {lowerCtx}", siteLang);

            return new DiscoveredWebPageItem
            {
                Title = cleanTitle,
                PageUrl = safeUrl,
                Category = finalCat,
                Language = lang == "und" ? siteLang : lang,
                ReleaseYear = year,
                SeriesName = finalCat == "Dizi" ? ExtractBaseSeriesTitle(cleanTitle) : "",
                Season = season,
                Episode = episode,
                Confidence = confidence
            };
        }

        private static async Task RefineDiscoveredItemsWithLocalOllamaAsync(List<DiscoveredWebPageItem> items, CancellationToken ct)
        {
            try
            {
                var aiPlugin = PluginManager.Instance.GetPluginById("media_intelligence") as MediaIntelligencePlugin;
                bool useOllama = aiPlugin?.GetBool("UseLocalOllama", false) ?? false;
                if (!useOllama) return;

                string endpoint = aiPlugin?.GetString("OllamaEndpoint", "http://localhost:11434") ?? "http://localhost:11434";
                string model = aiPlugin?.GetString("OllamaModel", "") ?? "";

                var ambiguous = items.Where(x => x.Confidence < 78).Take(25).ToList();
                if (ambiguous.Count == 0) return;

                var prompts = ambiguous.Select((it, idx) => new OllamaItemPrompt
                {
                    Id = idx.ToString(),
                    Name = it.Title,
                    GroupTitle = it.Category,
                    UrlHint = it.PageUrl,
                    CurrentCategory = it.Category,
                    CurrentLanguage = it.Language
                }).ToList();

                var decisions = await new OllamaBridgeService().ClassifyBatchAsync(endpoint, model, prompts, ct).ConfigureAwait(false);
                foreach (var kv in decisions)
                {
                    if (!int.TryParse(kv.Key, out int i) || i < 0 || i >= ambiguous.Count) continue;
                    var target = ambiguous[i];
                    if (kv.Value.Category is "Film" or "Dizi" or "TV")
                    {
                        target.Category = kv.Value.Category;
                        target.Confidence = 90;
                    }
                    if (kv.Value.Language is "tr" or "de")
                    {
                        target.Language = kv.Value.Language;
                    }
                    if (!string.IsNullOrWhiteSpace(kv.Value.SeriesName) && target.Category == "Dizi")
                    {
                        target.SeriesName = kv.Value.SeriesName;
                    }
                }
            }
            catch { }
        }

        private static Dictionary<string, string> ParseJsonLdMap(string html, Uri baseUri)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in JsonLdRegex.Matches(html))
            {
                try
                {
                    string json = m.Groups[1].Value.Trim();
                    if (string.IsNullOrEmpty(json)) continue;
                    var token = JToken.Parse(json);
                    WalkJsonLd(token, baseUri, map);
                }
                catch { }
            }
            return map;
        }

        private static void WalkJsonLd(JToken token, Uri baseUri, Dictionary<string, string> map)
        {
            if (token is JArray arr)
            {
                foreach (var item in arr) WalkJsonLd(item, baseUri, map);
                return;
            }
            if (token is not JObject obj) return;

            string type = obj["@type"]?.ToString() ?? "";
            string url = obj["url"]?.ToString() ?? "";
            if (!string.IsNullOrWhiteSpace(type) && !string.IsNullOrWhiteSpace(url))
            {
                if (Uri.TryCreate(baseUri, url, out var abs))
                {
                    map[abs.GetLeftPart(UriPartial.Path)] = type;
                }
            }

            foreach (var prop in obj.Properties())
            {
                if (prop.Value is JObject || prop.Value is JArray)
                    WalkJsonLd(prop.Value, baseUri, map);
            }
        }

        public static string NormalizeRootUrl(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();
            if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                s = "https://" + s;
            }
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return "";
            return $"{uri.Scheme}://{uri.Authority}".TrimEnd('/');
        }

        private static string InferSiteLanguage(string html, string url)
        {
            string lowerUrl = url.ToLowerInvariant();
            if (lowerUrl.EndsWith(".gen.tr") || lowerUrl.Contains("hdfilm") || lowerUrl.Contains("filmmakinesi") ||
                lowerUrl.Contains("filmiizle") || lowerUrl.Contains("filmdozu") || lowerUrl.Contains("dizi"))
                return "tr";

            if (lowerUrl.Contains("serienstream") || lowerUrl.Contains("streamkiste") || lowerUrl.Contains("megakino") ||
                lowerUrl.Contains("hd-filme") || lowerUrl.Contains("streamcloud") || lowerUrl.Contains("filmo.to"))
                return "de";

            var langAttr = HtmlLangRegex.Match(html);
            if (langAttr.Success)
            {
                string l = langAttr.Groups[1].Value.ToLowerInvariant();
                if (l.StartsWith("tr")) return "tr";
                if (l.StartsWith("de")) return "de";
            }

            string lower = Regex.Replace(html, "<script[\\s\\S]*?</script>|<style[\\s\\S]*?</style>", " ", RegexOptions.IgnoreCase).ToLowerInvariant();
            int trScore = Regex.Matches(lower, @"[ğışöüç]|\b(türkçe|dublaj|altyazı|izle|bölüm|sezon|filmler|diziler)\b").Count;
            int deScore = Regex.Matches(lower, @"[äöß]|\b(deutsch|staffel|folge|filme|serien|kostenlos|streamen|ganze)\b").Count;

            return deScore > trScore ? "de" : "tr";
        }

        private static string InferSearchTemplate(string html)
        {
            var formMatch = Regex.Match(html, @"<form[^>]*action=[""']([^""']*)[""'][^>]*>([\s\S]{0,600}?)</form>", RegexOptions.IgnoreCase);
            if (formMatch.Success)
            {
                string action = formMatch.Groups[1].Value.Trim();
                string body = formMatch.Groups[2].Value;
                var inputMatch = Regex.Match(body, @"<input[^>]*name=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                string param = inputMatch.Success ? inputMatch.Groups[1].Value.Trim() : "s";
                if (string.IsNullOrEmpty(action) || action == "/") return $"/?{param}={{query}}";
                if (action.StartsWith("/"))
                {
                    return action.Contains("?") ? $"{action}&{param}={{query}}" : $"{action}?{param}={{query}}";
                }
            }
            return "/?s={query}";
        }

        private static bool IsGenericSiteTitle(string? title)
        {
            if (string.IsNullOrWhiteSpace(title)) return true;
            string t = title.Trim().ToLowerInvariant();
            return t is "kanallar" or "canlı tv" or "canli tv" or "filmler" or "diziler" or "ana sayfa" or "anasayfa"
                or "home" or "index" or "watch" or "movies" or "series" or "katalog" or "archive" or "tv izle"
                or "canlı yayın" or "canli yayin" or "welcome" or "hoşgeldiniz" or "startseite" or "filme" or "serien";
        }

        public static string FormatDomainBrandName(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return "web-site";
            string clean = host.Trim().ToLowerInvariant();
            if (clean.StartsWith("www.")) clean = clean.Substring(4);
            var parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3 && parts[^2] is "gen" or "com" or "co" or "net" or "org" or "web")
                return parts[0];
            if (parts.Length >= 2)
                return parts[0];
            return clean;
        }

        private static string ExtractCleanSiteTitle(string html, string fallbackHost)
        {
            string domainBrand = FormatDomainBrandName(fallbackHost);
            var m = TitleTagRegex.Match(html);
            if (m.Success)
            {
                string raw = WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, @"\s+", " ").Trim());
                foreach (var seg in raw.Split(new[] { " - ", " | ", " – ", " » ", " : " }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string candidate = seg.Trim();
                    if (candidate.Length < 3 || candidate.Length > 45 || IsGenericSiteTitle(candidate)) continue;
                    string compact = Regex.Replace(candidate.ToLowerInvariant(), @"[^a-z0-9çğıöşü]", "");
                    string compactDomain = Regex.Replace(domainBrand.ToLowerInvariant(), @"[^a-z0-9]", "");
                    if (compact.Contains(compactDomain, StringComparison.Ordinal) || compactDomain.Contains(compact, StringComparison.Ordinal))
                        return domainBrand;
                }
            }
            return domainBrand;
        }

        private static bool IsLikelyCategoryLink(string path)
        {
            string lower = path.ToLowerInvariant();
            if (lower.Contains("wp-content") || lower.Contains("wp-json") || lower.Contains("/tag/") ||
                lower.Contains("login") || lower.Contains("register") || lower.Contains("iletisim") || lower.Contains("impressum"))
                return false;
            return lower.Length <= 80;
        }

        private static bool IsLikelyContentDetailUrl(string path)
        {
            string lower = path.ToLowerInvariant().Trim('/');
            if (string.IsNullOrEmpty(lower)) return false;
            if (lower.Contains(".") && !lower.EndsWith(".html") && !lower.EndsWith(".htm") && !lower.EndsWith(".php") && !lower.EndsWith(".asp")) return false;
            if (ContainsAny(lower, "wp-content", "wp-login", "register", "registrierung", "giris", "kayit", "iletisim", "dmca",
                "impressum", "privacy", "gizlilik", "hakkimizda", "kurumsal", "rss", "feed", "page/", "sayfa/", "yorum",
                "actor", "oyuncu", "aktor", "aktris", "schauspieler", "tur/", "genre/", "kategori/", "category/",
                "tag/", "etiket/", "letters/", "letter/", "lang/", "katalog/", "kesfet", "trend", "popular",
                "yakinda", "dns-sperre", "cerez", "kullanim", "kinofilme-online", "serienstream-deutsch",
                "mystery", "sci-fi", "erotikfilme", "lastnews", "documentary", "uye-ol", "sitene-tv-ekle", "uygulamalar", "sayfalar/", "rastgele"))
                return false;

            // Allow short TV channel slugs such as /atv, /tv8, /ntv (min length 3)
            if (lower.Length < 3) return false;
            return true;
        }

        private static string ExtractTitleFromAnchor(string innerHtml, string pathFallback)
        {
            var altMatch = Regex.Match(innerHtml, @"(?:title|alt)=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
            if (altMatch.Success)
            {
                string t = CleanDisplayTitle(altMatch.Groups[1].Value);
                if (t.Length >= 2) return t;
            }

            string text = CleanInnerText(innerHtml);
            if (text.Length >= 2 && text.Length <= 120) return CleanDisplayTitle(text);

            string slug = pathFallback.Trim('/').Split('/').LastOrDefault() ?? "";
            slug = Regex.Replace(slug, @"\.html?$", "", RegexOptions.IgnoreCase).Replace('-', ' ').Replace('_', ' ');
            return CleanDisplayTitle(slug);
        }

        private static string CleanInnerText(string html)
        {
            string noTags = Regex.Replace(html ?? "", "<.*?>", " ");
            return WebUtility.HtmlDecode(Regex.Replace(noTags, @"\s+", " ").Trim());
        }

        public static string CleanDisplayTitle(string? raw)
        {
            string s = WebUtility.HtmlDecode(Regex.Replace(raw ?? "", "<.*?>", " "));
            s = Regex.Replace(s, @"(?i)\b(izle|hd izle|türkçe dublaj izle|altyazılı izle|full hd izle|kostenlos streamen|stream deutsch|ganzer film)\b", " ");
            s = Regex.Replace(s, @"\s+", " ").Trim(' ', '-', '|', '•', ':');
            return s;
        }

        private static string ExtractBaseSeriesTitle(string title)
        {
            string s = Regex.Replace(title ?? "", @"(?i)\b(?:s\d+\s*e\d+|\d+\.\s*sezon.*|\d+\.\s*bölüm.*|staffel\s*\d+.*|episode\s*\d+.*)\b", "");
            return s.Trim(' ', '-', '|', ':');
        }

        private static bool ContainsAny(string haystack, params string[] needles)
        {
            foreach (var n in needles)
            {
                if (haystack.Contains(n, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static string ComputeShortHash(string input)
        {
            byte[] bytes = System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(input.ToLowerInvariant()));
            return Convert.ToHexString(bytes).Substring(0, 10).ToLowerInvariant();
        }
    }
}
