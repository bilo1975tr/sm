using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using StreamMesh.Core.Media.Ai;
using StreamMesh.Core.Media.Web;
using StreamMesh.Core.Network;
using StreamMesh.Core.Plugins;
using StreamMesh.Core.Utils;
using StreamMesh.Models;

namespace StreamMesh.Core.Media
{
    /// <summary>
    /// StreamMesh Global Harici Arama Motoru.
    /// Yerel veritabanı veya kütüphane TARANMAZ. Yalnızca harici internet kaynakları,
    /// açık IPTV havuzları ve AceStream motoru/web API'si taranır.
    /// </summary>
    public class GlobalSearchEngine
    {
        private readonly M3uEngine _m3uEngine = new M3uEngine();

        // In-memory thread-safe caches for public external catalogs to make repeated searches instant
        private static List<Channel>? _cachedFreeTuxChannels;
        private static DateTime _freeTuxCacheTime = DateTime.MinValue;

        private static List<Channel>? _cachedFreeTvChannels;
        private static DateTime _freeTvCacheTime = DateTime.MinValue;

        private static readonly SemaphoreSlim _freeTuxCacheLock = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim _freeTvCacheLock = new SemaphoreSlim(1, 1);
        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(2);

        private static readonly Regex AceHexRegex = new(@"\b[a-f0-9]{40}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex AceChannelIdRegex = new(@"(?:\?|&)channel_id=\d+\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HtmlRowRegex = new(@"<tr[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HtmlTagRegex = new("<.*?>", RegexOptions.Compiled);
        private static readonly Regex IptvCatBlockSplitRegex = new(@"<tr[^>]*class=[""'][^""']*border-solid[^""']*[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex IptvCatTitleWithPopoverRegex = new(@"class=[""']channel_name[""'][^>]*data-content=[""'][^""']*[""'][^>]*title=[""']([^""']+)[""']", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex IptvCatTitleSpanTextRegex = new(@"class=[""']channel_name[""'][^>]*data-content=[""'][^""']*[""'][^>]*>([^<]+)</span>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex IptvCatTitleAttrRegex = new(@"class=[""']channel_name[""'][^>]*title=[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex IptvCatTitleSpanRegex = new(@"class=[""']channel_name[""'][^>]*>(.*?)</span>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex IptvCatFlagRegex = new(@"flags/([a-z]{2})\.png[""'][^>]*alt=[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ClipboardAttrRegex = new(@"data-clipboard-text=[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex IptvCatDownloadHrefRegex = new(@"href=[""'](https?://list\.iptvcat\.[^""']+\.m3u8?)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex FreeTuxLinkRegex = new(@"(?:=>|=&gt;)\s*<a[^>]*href=[""']?([^""'>]+)[""']?[^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex FreeTuxUrlRegex = new(@"(?:=>|=&gt;)\s*(https?://[^\s<]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex FreeTuxNameRegex = new(@"<td[^>]*>(.*?)(?:<br\s*/?>|=>|=&gt;)", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex FreeTuxFlagRegex = new(@"flags/([a-z]{2})\.png", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Dictionary<string, (string Slug, string LangCode, string CountryName)> IptvCatCountryRoutes = new(StringComparer.OrdinalIgnoreCase)
        {
            ["de"] = ("germany", "de", "Germany"),
            ["deutsch"] = ("germany", "de", "Germany"),
            ["germany"] = ("germany", "de", "Germany"),
            ["almanya"] = ("germany", "de", "Germany"),
            ["tr"] = ("turkey", "tr", "Turkey"),
            ["turk"] = ("turkey", "tr", "Turkey"),
            ["turkey"] = ("turkey", "tr", "Turkey"),
            ["turkiye"] = ("turkey", "tr", "Turkey"),
            ["türkiye"] = ("turkey", "tr", "Turkey"),
            ["fr"] = ("france", "fr", "France"),
            ["france"] = ("france", "fr", "France"),
            ["es"] = ("spain", "es", "Spain"),
            ["spain"] = ("spain", "es", "Spain"),
            ["it"] = ("italy", "it", "Italy"),
            ["italy"] = ("italy", "it", "Italy"),
            ["uk"] = ("united_kingdom", "en", "United Kingdom"),
            ["gb"] = ("united_kingdom", "en", "United Kingdom"),
            ["us"] = ("united_states_of_america", "en", "United States"),
            ["usa"] = ("united_states_of_america", "en", "United States"),
            ["nl"] = ("netherlands", "nl", "Netherlands"),
            ["ru"] = ("russia", "ru", "Russia"),
            ["pl"] = ("poland", "pl", "Poland"),
            ["pt"] = ("portugal", "pt", "Portugal"),
            ["az"] = ("azerbaijan", "az", "Azerbaijan"),
            ["ro"] = ("romania", "ro", "Romania"),
            ["gr"] = ("greece", "el", "Greece"),
            ["el"] = ("greece", "el", "Greece"),
            ["ar"] = ("united_arab_emirates", "ar", "Arabia")
        };

        public Task<List<SearchResultItem>> SearchAsync(string query) => SearchGlobalAsync(query);

        public async Task<bool> StartAceEngineAsync()
        {
            return await AceEngine.Instance.StartEngineIfNotRunningAsync();
        }

        public async Task<bool> StartEngineAsync()
        {
            return await AceEngine.Instance.StartEngineIfNotRunningAsync();
        }

        /// <summary>
        /// Harici internet kaynaklarında yayın arar.
        /// Desteklenen filtreler: Tümü, AceStream P2P, AceStream (me), AceStream (org), AceStream (net), IPTVCat, FreeTuxTV, Free-TV, GEIL.TO (TV &amp; VOD), Türkçe Web Siteleri, Almanca Web Siteleri, Özel AI Web Siteleri
        /// </summary>
        public async Task<List<SearchResultItem>> SearchGlobalAsync(
            string query,
            string sourceFilter = "Tümü",
            string categoryFilter = "Tüm Kategoriler",
            string languageFilter = "Tüm Diller",
            CancellationToken ct = default)
        {
            string cleanQuery = (query ?? "").Trim();
            if (string.IsNullOrWhiteSpace(cleanQuery))
            {
                return new List<SearchResultItem>();
            }

            string searchKeyword = cleanQuery.ToLowerInvariant();
            var results = new ConcurrentBag<SearchResultItem>();

            string filter = (sourceFilter ?? "").Trim();
            bool runAll = string.IsNullOrEmpty(filter) ||
                          filter.Equals("Tümü", StringComparison.OrdinalIgnoreCase) ||
                          filter.Equals("All", StringComparison.OrdinalIgnoreCase) ||
                          filter.StartsWith("Tüm", StringComparison.OrdinalIgnoreCase);

            var searchPlugin = PluginManager.Instance.GetPluginById("global_search") as GlobalSearchPlugin;
            bool allowAceInAll = searchPlugin == null || !searchPlugin.IsEnabled || searchPlugin.GetBool("IncludeAceStreamSearch", true);
            bool allowPoolsInAll = searchPlugin == null || !searchPlugin.IsEnabled || searchPlugin.GetBool("IncludePublicPools", true);

            bool runAceP2p = (runAll && allowAceInAll) || filter.Contains("P2P", StringComparison.OrdinalIgnoreCase);
            bool runAceMe = !runAll && filter.Contains("(me)", StringComparison.OrdinalIgnoreCase);
            bool runAceOrg = !runAll && filter.Contains("(org)", StringComparison.OrdinalIgnoreCase);
            bool runAceNet = !runAll && filter.Contains("(net)", StringComparison.OrdinalIgnoreCase);
            bool runIptvCat = (runAll && allowPoolsInAll) || filter.Contains("IPTVCat", StringComparison.OrdinalIgnoreCase);
            bool runFreeTux = (runAll && allowPoolsInAll) || filter.Contains("FreeTux", StringComparison.OrdinalIgnoreCase);
            bool runFreeTv = (runAll && allowPoolsInAll) || filter.Contains("Free-TV", StringComparison.OrdinalIgnoreCase);
            bool runGeilTo = filter.Contains("GEIL", StringComparison.OrdinalIgnoreCase) ||
                             (runAll && GeilToService.Instance.IsGlobalSearchEnabled());
            bool runTrWeb = runAll ||
                            filter.Contains("Türkçe Web", StringComparison.OrdinalIgnoreCase) ||
                            filter.Equals("Web Siteleri", StringComparison.OrdinalIgnoreCase);
            bool runDeWeb = runAll ||
                            filter.Contains("Almanca Web", StringComparison.OrdinalIgnoreCase) ||
                            filter.Equals("Web Siteleri", StringComparison.OrdinalIgnoreCase);
            bool runAiWeb = runAll ||
                            filter.Contains("Özel AI", StringComparison.OrdinalIgnoreCase) ||
                            filter.Equals("Web Siteleri", StringComparison.OrdinalIgnoreCase);

            var tasks = new List<Task>();

            // 1. AceStream P2P + Web İndeksi (Tümü modunda tek bir birleşik tarama yaparak api.acestream.me'ye mükerrer istek atmaz)
            if (runAceP2p)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await AceEngine.Instance.SearchAceStreamP2pAsync(cleanQuery).ConfigureAwait(false);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] AceStream P2P Search hatası: {ex.Message}");
                    }
                }, ct));
            }

            // 2. AceStream (me) API (yalnızca tekil seçildiğinde)
            if (runAceMe)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await AceEngine.Instance.SearchAceStreamWebAsync(cleanQuery, "me").ConfigureAwait(false);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] AceStream (me) Search hatası: {ex.Message}");
                    }
                }, ct));
            }

            // 3. AceStream (org) API (yalnızca tekil seçildiğinde)
            if (runAceOrg)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await AceEngine.Instance.SearchAceStreamWebAsync(cleanQuery, "org").ConfigureAwait(false);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] AceStream (org) Search hatası: {ex.Message}");
                    }
                }, ct));
            }

            // 4. AceStream (net) API (yalnızca tekil seçildiğinde)
            if (runAceNet)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await AceEngine.Instance.SearchAceStreamWebAsync(cleanQuery, "net").ConfigureAwait(false);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] AceStream (net) Search hatası: {ex.Message}");
                    }
                }, ct));
            }

            // 5. IPTVCat Web Arama Servisi
            if (runIptvCat)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await SearchIptvCatAsync(cleanQuery, ct).ConfigureAwait(false);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] IPTVCat Search hatası: {ex.Message}");
                    }
                }, ct));
            }

            // 6. FreeTuxTV Web Veritabanı ve Havuz Arama Servisi
            if (runFreeTux)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await SearchFreeTuxTvWebAsync(searchKeyword, ct).ConfigureAwait(false);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] FreeTuxTV Web Search hatası: {ex.Message}");
                    }
                }, ct));

                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await SearchFreeTuxTvM3uAsync(searchKeyword, ct).ConfigureAwait(false);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] FreeTuxTV M3U Pool hatası: {ex.Message}");
                    }
                }, ct));
            }

            // 7. Free-TV Açık IPTV Veritabanı
            if (runFreeTv)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await SearchFreeTvAsync(searchKeyword, ct).ConfigureAwait(false);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] Free-TV Search hatası: {ex.Message}");
                    }
                }, ct));
            }

            // 8. GEIL.TO (Canlı TV, Film & Dizi)
            if (runGeilTo)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await GeilToService.Instance.SearchAsync(cleanQuery, runAll ? 40 : 80, ct).ConfigureAwait(false);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] GEIL.TO Search hatası: {ex.Message}");
                    }
                }, ct));
            }

            // 9. Türkçe / Almanca & Özel AI Web Siteleri (Yalnızca Canlı Testi Geçen Videolar)
            if (runTrWeb || runDeWeb || runAiWeb)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await WebStreamingService.Instance.SearchEnabledSitesAsync(
                            cleanQuery,
                            languageFilter,
                            maxResultsPerSite: 4,
                            verifyBeforeShowing: true,
                            ct: ct,
                            includeTr: runTrWeb,
                            includeDe: runDeWeb,
                            includeCustomAi: runAiWeb).ConfigureAwait(false);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] WebStreaming Search hatası: {ex.Message}");
                    }
                }, ct));
            }

            // Tüm paralel harici aramaları bekle
            await Task.WhenAll(tasks).ConfigureAwait(false);

            // Sonuçları temizle, doğrula ve ayıkla
            var finalResults = results
                .Where(x => !string.IsNullOrWhiteSpace(x.Name) && !string.IsNullOrWhiteSpace(x.Url) && IsValidStreamUrl(x.Url))
                .Where(x => string.Equals(x.SourceType, "GEILTO", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(x.SourceType, "WEBSTREAM", StringComparison.OrdinalIgnoreCase) ||
                            ChannelUtils.MatchesQueryFilter(x.Name, x.Category, x.GroupTitle, x.Url, cleanQuery, x.Language, x.Source))
                .ToList();

            // Dil filtresi uygulanmışsa
            if (!string.IsNullOrWhiteSpace(languageFilter) && !languageFilter.Contains("Tüm"))
            {
                finalResults = finalResults.Where(x => ChannelUtils.MatchesLanguageFilter(x.Name, languageFilter)).ToList();
            }

            // Kategori filtresi uygulanmışsa
            if (!string.IsNullOrWhiteSpace(categoryFilter) && !categoryFilter.Contains("Tüm"))
            {
                string catLower = categoryFilter.ToLowerInvariant();
                finalResults = finalResults.Where(x =>
                    x.Category.ToLowerInvariant().Contains(catLower) ||
                    x.GroupTitle.ToLowerInvariant().Contains(catLower) ||
                    x.Name.ToLowerInvariant().Contains(catLower)
                ).ToList();
            }

            // URL tekilleştirme (aynı akış adreslerini birleştir)
            return finalResults
                .GroupBy(x => NormalizeStreamUrl(x.Url))
                .Select(g => g.First())
                .OrderByDescending(x => x.Source.Contains("AceStream") ? 2 : 1)
                .ThenBy(x => x.Name)
                .ToList();
        }

        private static bool IsValidStreamUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            string u = url.Trim().ToLowerInvariant();
            if (u.StartsWith("geil://") || u.StartsWith("webstream://")) return true;
            if (u.StartsWith("acestream://") || u.Contains(":6878/ace/") || u.Contains(":6878/content_id/"))
            {
                return AceHexRegex.IsMatch(u) || AceChannelIdRegex.IsMatch(u);
            }
            if (u.Contains(".m3u8") || u.Contains(".ts") || u.Contains(".mpd") || u.Contains(".mp4")) return true;
            if (u.Contains("/live/") || u.Contains("get_stream") || u.Contains("playlist") || u.Contains("/stream/") || u.Contains("chunk")) return true;
            return u.StartsWith("http://") || u.StartsWith("https://") ||
                   u.StartsWith("rtmp://") || u.StartsWith("rtmps://") || u.StartsWith("rtsp://");
        }

        private static string NormalizeStreamUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "";
            string trimmed = url.Trim();
            int queryIndex = trimmed.IndexOf('?');
            if (queryIndex > 0 && !trimmed.StartsWith("acestream://", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed.Substring(0, queryIndex).ToLowerInvariant();
            }
            return trimmed.ToLowerInvariant();
        }

        private async Task<List<SearchResultItem>> SearchIptvCatAsync(string query, CancellationToken ct)
        {
            var list = new List<SearchResultItem>();
            string clean = (query ?? "").Trim();
            if (string.IsNullOrWhiteSpace(clean)) return list;

            string strippedTag = clean.Trim('[', ']', '(', ')', '{', '}').Trim();
            bool isCountryRoute = IptvCatCountryRoutes.TryGetValue(strippedTag, out var countryRoute);
            string targetUrl = isCountryRoute
                ? $"https://iptvcat.net/{countryRoute.Slug}"
                : $"https://iptvcat.net/s/{Uri.EscapeDataString(strippedTag)}?state=working";

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, targetUrl);
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                req.Headers.TryAddWithoutValidation("Accept-Language", "tr-TR,tr;q=0.9,en-US;q=0.8,en;q=0.7");
                using var resp = await MediaHttpClient.Client.SendAsync(req, linkedCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return list;

                var html = await resp.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);
                var blocks = IptvCatBlockSplitRegex.Split(html);

                for (int i = 1; i < blocks.Length; i++)
                {
                    string blockHtml = blocks[i];

                    string title = "";
                    var titleMatch = IptvCatTitleWithPopoverRegex.Match(blockHtml);
                    if (!titleMatch.Success) titleMatch = IptvCatTitleSpanTextRegex.Match(blockHtml);
                    if (!titleMatch.Success) titleMatch = IptvCatTitleAttrRegex.Match(blockHtml);
                    if (!titleMatch.Success) titleMatch = IptvCatTitleSpanRegex.Match(blockHtml);
                    if (titleMatch.Success)
                    {
                        title = System.Net.WebUtility.HtmlDecode(HtmlTagRegex.Replace(titleMatch.Groups[1].Value, "").Trim());
                    }

                    string link = "";
                    var urlMatch = ClipboardAttrRegex.Match(blockHtml);
                    if (!urlMatch.Success) urlMatch = IptvCatDownloadHrefRegex.Match(blockHtml);
                    if (urlMatch.Success)
                    {
                        link = urlMatch.Groups[1].Value.Trim();
                        if (link.StartsWith("/")) link = $"https://iptvcat.net{link}";
                    }

                    string langCode = isCountryRoute ? countryRoute.LangCode : "und";
                    string groupName = isCountryRoute ? $"IPTVCat · {countryRoute.CountryName}" : "IPTVCat";
                    var flagMatch = IptvCatFlagRegex.Match(blockHtml);
                    if (flagMatch.Success)
                    {
                        string flagIso = flagMatch.Groups[1].Value.Trim().ToLowerInvariant();
                        string countryLabel = System.Net.WebUtility.HtmlDecode(flagMatch.Groups[2].Value.Trim());
                        if (!string.IsNullOrWhiteSpace(countryLabel))
                            groupName = $"IPTVCat · {countryLabel}";
                        if (langCode == "und" && flagIso.Length == 2)
                        {
                            langCode = flagIso switch
                            {
                                "gb" or "uk" or "us" or "au" or "ca" or "ie" => "en",
                                "at" or "ch" => "de",
                                _ => flagIso
                            };
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(link) && !string.IsNullOrWhiteSpace(title) && title.Length >= 2)
                    {
                        if (IsValidStreamUrl(link) &&
                            !list.Any(x => x.Url.Equals(link, StringComparison.OrdinalIgnoreCase)) &&
                            ChannelUtils.MatchesQueryFilter(title, "Canlı TV", groupName, link, clean, langCode, "M3U"))
                        {
                            list.Add(new SearchResultItem
                            {
                                Name = title,
                                Url = link,
                                Source = "IPTVCat Arama Motoru",
                                SourceType = "M3U",
                                Category = "Canlı TV",
                                GroupTitle = groupName,
                                Language = langCode,
                                PeersOrDetails = isCountryRoute ? $"{countryRoute.CountryName} • Çalışan Akış" : "Durum: Çalışan Akış"
                            });
                        }
                    }

                    if (list.Count >= 500) break;
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[GlobalSearch] IPTVCat sorgu hatası: {ex.Message}");
            }

            return list;
        }

        private async Task<List<SearchResultItem>> SearchFreeTuxTvWebAsync(string queryLower, CancellationToken ct)
        {
            var list = new List<SearchResultItem>();
            string stripped = (queryLower ?? "").Trim('[', ']', '(', ')', '{', '}').Trim();
            if (string.IsNullOrWhiteSpace(stripped)) return list;

            // 2-letter country/tag queries like [de] / de are handled accurately by the FreeTuxTV M3U pool
            if (stripped.Length <= 2 && IptvCatCountryRoutes.ContainsKey(stripped))
                return list;

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(7));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            try
            {
                string encoded = Uri.EscapeDataString(stripped);
                string searchUrl = $"https://database.freetuxtv.net/WebStream/index?WebStreamSearchForm%5BName%5D={encoded}&WebStreamSearchForm%5BEditPending%5D=0&yt0=Search";
                using var req = new HttpRequestMessage(HttpMethod.Get, searchUrl);
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml,*/*;q=0.8");
                req.Headers.TryAddWithoutValidation("Accept-Language", "tr-TR,tr;q=0.9,en-US;q=0.8,en;q=0.7");
                using var resp = await MediaHttpClient.Client.SendAsync(req, linkedCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return list;

                string html = await resp.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);
                foreach (Match row in HtmlRowRegex.Matches(html))
                {
                    string rowHtml = row.Groups[1].Value;
                    if (!rowHtml.Contains("http") && !rowHtml.Contains("m3u8") && !rowHtml.Contains("=>") && !rowHtml.Contains("=&gt;")) continue;
                    if (rowHtml.Contains(">Dead<") || rowHtml.Contains(">Invalid<") || rowHtml.Contains("Test failed")) continue;

                    var linkMatch = FreeTuxLinkRegex.Match(rowHtml);
                    if (!linkMatch.Success) linkMatch = FreeTuxUrlRegex.Match(rowHtml);
                    string streamUrl = linkMatch.Success ? linkMatch.Groups[1].Value.Trim() : "";

                    var nameMatch = FreeTuxNameRegex.Match(rowHtml);
                    string name = nameMatch.Success
                        ? System.Net.WebUtility.HtmlDecode(HtmlTagRegex.Replace(nameMatch.Groups[1].Value, "").Trim())
                        : "";

                    string lang = "und";
                    var flagMatch = FreeTuxFlagRegex.Match(rowHtml);
                    if (flagMatch.Success)
                    {
                        lang = flagMatch.Groups[1].Value.Trim().ToLowerInvariant();
                    }

                    if (!string.IsNullOrWhiteSpace(streamUrl) && !string.IsNullOrWhiteSpace(name) && name.Length >= 2 && IsValidStreamUrl(streamUrl))
                    {
                        if (!list.Any(x => x.Url.Equals(streamUrl, StringComparison.OrdinalIgnoreCase)) &&
                            ChannelUtils.MatchesQueryFilter(name, "Canlı TV", "FreeTuxTV", streamUrl, queryLower, lang, "M3U"))
                        {
                            list.Add(new SearchResultItem
                            {
                                Name = name,
                                Url = streamUrl,
                                Source = "FreeTuxTV Veritabanı",
                                SourceType = "M3U",
                                Category = "Canlı TV",
                                GroupTitle = "FreeTuxTV",
                                Language = lang,
                                PeersOrDetails = "Web Kaynağı"
                            });
                        }
                    }
                    if (list.Count >= 500) break;
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[GlobalSearch] FreeTuxTV Web arama uyarısı: {ex.Message}");
            }

            return list;
        }

        private async Task<List<SearchResultItem>> SearchFreeTuxTvM3uAsync(string queryLower, CancellationToken ct)
        {
            try
            {
                if (_cachedFreeTuxChannels == null || (DateTime.Now - _freeTuxCacheTime) > CacheTtl)
                {
                    await _freeTuxCacheLock.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (_cachedFreeTuxChannels == null || (DateTime.Now - _freeTuxCacheTime) > CacheTtl)
                        {
                            var searchOpts = new M3uImportOptions
                            {
                                ContentTypeHint = "TV",
                                ExcludeUnknownLanguage = false,
                                EnrichWithIptvOrg = false,
                                GroupMultiEpisodeSeries = false
                            };

                            var merged = new List<Channel>();
                            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                            var poolSources = new (string Url, string LangHint, string GroupLabel)[]
                            {
                                ("https://database.freetuxtv.net/playlists/playlist_webtv_de.m3u", "de", "FreeTuxTV · Germany"),
                                ("https://database.freetuxtv.net/playlists/playlist_webtv_tr.m3u", "tr", "FreeTuxTV · Turkey"),
                                ("https://database.freetuxtv.net/playlists/playlist_webtv_all.m3u", "und", "FreeTuxTV")
                            };

                            foreach (var pool in poolSources)
                            {
                                ct.ThrowIfCancellationRequested();
                                var parsed = await _m3uEngine.ParseM3uAsync(pool.Url, searchOpts).ConfigureAwait(false);
                                foreach (var ch in parsed)
                                {
                                    if (string.IsNullOrWhiteSpace(ch.Url) || !seenUrls.Add(ch.Url)) continue;
                                    if (pool.LangHint != "und")
                                    {
                                        ch.Language = pool.LangHint;
                                        ch.GroupTitle = pool.GroupLabel;
                                    }
                                    else if (string.IsNullOrWhiteSpace(ch.GroupTitle) || ch.GroupTitle == "Genel")
                                    {
                                        ch.GroupTitle = pool.GroupLabel;
                                    }
                                    merged.Add(ch);
                                }
                            }

                            _cachedFreeTuxChannels = merged;
                            _freeTuxCacheTime = DateTime.Now;
                        }
                    }
                    finally { _freeTuxCacheLock.Release(); }
                }

                return FilterCachedCatalog(_cachedFreeTuxChannels, queryLower, "FreeTuxTV Havuzu", "FreeTuxTV", "Açık Liste");
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[GlobalSearch] FreeTuxTV M3U havuz uyarısı: {ex.Message}");
                return new List<SearchResultItem>();
            }
        }

        private async Task<List<SearchResultItem>> SearchFreeTvAsync(string queryLower, CancellationToken ct)
        {
            try
            {
                if (_cachedFreeTvChannels == null || (DateTime.Now - _freeTvCacheTime) > CacheTtl)
                {
                    await _freeTvCacheLock.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (_cachedFreeTvChannels == null || (DateTime.Now - _freeTvCacheTime) > CacheTtl)
                        {
                            var searchOpts = new M3uImportOptions
                            {
                                ContentTypeHint = "TV",
                                ExcludeUnknownLanguage = false,
                                EnrichWithIptvOrg = false,
                                GroupMultiEpisodeSeries = false
                            };
                            _cachedFreeTvChannels = await _m3uEngine.ParseM3uAsync("https://raw.githubusercontent.com/Free-TV/IPTV/master/playlist.m3u8", searchOpts).ConfigureAwait(false);
                            _freeTvCacheTime = DateTime.Now;
                        }
                    }
                    finally { _freeTvCacheLock.Release(); }
                }

                return FilterCachedCatalog(_cachedFreeTvChannels, queryLower, "Free-TV Kataloğu", "Free-TV", "Açık Yayın");
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[GlobalSearch] Free-TV arama hatası: {ex.Message}");
                return new List<SearchResultItem>();
            }
        }

        private static List<SearchResultItem> FilterCachedCatalog(List<Channel>? catalog, string queryLower, string sourceName, string defaultGroup, string detailsLabel)
        {
            var list = new List<SearchResultItem>();
            if (catalog == null) return list;

            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ch in catalog)
            {
                string url = ch.Url ?? "";
                if (!ChannelUtils.MatchesQueryFilter(ch.Name, ch.Category ?? "", ch.GroupTitle ?? "", url, queryLower, ch.Language ?? "", ch.SourceType ?? "M3U"))
                    continue;
                if (!seenUrls.Add(url))
                    continue;

                list.Add(new SearchResultItem
                {
                    Name = ch.Name,
                    Url = url,
                    Source = sourceName,
                    SourceType = "M3U",
                    Category = string.IsNullOrWhiteSpace(ch.Category) ? "Canlı TV" : ch.Category,
                    GroupTitle = string.IsNullOrWhiteSpace(ch.GroupTitle) ? defaultGroup : ch.GroupTitle,
                    LogoUrl = ch.LogoUrl ?? "",
                    Language = string.IsNullOrWhiteSpace(ch.Language) ? "und" : ch.Language,
                    PeersOrDetails = detailsLabel
                });
                if (list.Count >= 500) break;
            }
            return list;
        }
    }
}
