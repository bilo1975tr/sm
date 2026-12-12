using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using StreamMesh.Models;
using StreamMesh.Core.Media.Web;
using StreamMesh.Core.Network;
using StreamMesh.Core.Utils;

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

        private static readonly SemaphoreSlim _cacheLock = new SemaphoreSlim(1, 1);
        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(2);

        private static readonly Regex AceHexRegex = new(@"\b[a-f0-9]{40}\b", RegexOptions.Compiled);
        private static readonly Regex HtmlRowRegex = new(@"<tr[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HtmlTagRegex = new("<.*?>", RegexOptions.Compiled);
        private static readonly Regex IptvCatTitleAttrRegex = new(@"class=[""']channel_name[""'][^>]*title=[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex IptvCatTitleSpanRegex = new(@"class=[""']channel_name[""'][^>]*>(.*?)</span>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ClipboardAttrRegex = new(@"data-clipboard-text=[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HrefAbsRegex = new(@"href=[""'](https?://[^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HrefRelRegex = new(@"href=[""'](/[^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex FreeTuxLinkRegex = new(@"(?:=>|=&gt;)\s*<a[^>]*href=[""']?([^""'>]+)[""']?[^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex FreeTuxUrlRegex = new(@"(?:=>|=&gt;)\s*(https?://[^\s<]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex FreeTuxNameRegex = new(@"<td[^>]*>(.*?)(?:<br\s*/?>|=>|=&gt;)", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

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
        /// Desteklenen filtreler: Tümü, AceStream P2P, AceStream (me), AceStream (org), AceStream (net), IPTVCat, FreeTuxTV, Free-TV
        /// </summary>
        public async Task<List<SearchResultItem>> SearchGlobalAsync(
            string query,
            string sourceFilter = "Tümü",
            string categoryFilter = "Tüm Kategoriler",
            string languageFilter = "Tüm Diller")
        {
            string cleanQuery = (query ?? "").Trim();
            if (string.IsNullOrWhiteSpace(cleanQuery))
            {
                return new List<SearchResultItem>();
            }

            string searchKeyword = cleanQuery.ToLowerInvariant();
            var results = new ConcurrentBag<SearchResultItem>();

            string filter = (sourceFilter ?? "").Trim();
            bool runAll = string.IsNullOrEmpty(filter) || filter.Equals("Tümü", StringComparison.OrdinalIgnoreCase) || filter.Contains("Tüm");

            bool runAceP2p = runAll || filter.Contains("P2P");
            bool runAceMe = runAll || filter.Contains("(me)");
            bool runAceOrg = runAll || filter.Contains("(org)");
            bool runAceNet = runAll || filter.Contains("(net)");
            bool runIptvCat = runAll || filter.Contains("IPTVCat");
            bool runFreeTux = runAll || filter.Contains("FreeTux");
            bool runFreeTv = runAll || filter.Contains("Free-TV");
            bool runGeilTo = (runAll || filter.Contains("GEIL", StringComparison.OrdinalIgnoreCase)) &&
                             GeilToService.Instance.IsGlobalSearchEnabled();
            bool runTrWeb = runAll || filter.Contains("Türkçe Web", StringComparison.OrdinalIgnoreCase) || filter.Contains("Web Siteleri", StringComparison.OrdinalIgnoreCase);
            bool runDeWeb = runAll || filter.Contains("Almanca Web", StringComparison.OrdinalIgnoreCase) || filter.Contains("Web Siteleri", StringComparison.OrdinalIgnoreCase);
            bool runAiWeb = runAll || filter.Contains("Özel AI", StringComparison.OrdinalIgnoreCase) || filter.Contains("Web Siteleri", StringComparison.OrdinalIgnoreCase);

            var tasks = new List<Task>();

            // 1. AceStream Yerel P2P Motor Arama Servisi (127.0.0.1:6878)
            if (runAceP2p)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await AceEngine.Instance.SearchAceStreamP2pAsync(cleanQuery);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] AceStream P2P Search hatası: {ex.Message}");
                    }
                }));
            }

            // 2. AceStream (me) API
            if (runAceMe)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await AceEngine.Instance.SearchAceStreamWebAsync(cleanQuery, "me");
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] AceStream (me) Search hatası: {ex.Message}");
                    }
                }));
            }

            // 3. AceStream (org) API
            if (runAceOrg)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await AceEngine.Instance.SearchAceStreamWebAsync(cleanQuery, "org");
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] AceStream (org) Search hatası: {ex.Message}");
                    }
                }));
            }

            // 4. AceStream (net) API
            if (runAceNet)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await AceEngine.Instance.SearchAceStreamWebAsync(cleanQuery, "net");
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] AceStream (net) Search hatası: {ex.Message}");
                    }
                }));
            }

            // 5. IPTVCat Web Arama Servisi
            if (runIptvCat)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await SearchIptvCatAsync(searchKeyword);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] IPTVCat Search hatası: {ex.Message}");
                    }
                }));
            }

            // 6. FreeTuxTV Web Veritabanı ve Havuz Arama Servisi
            if (runFreeTux)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await SearchFreeTuxTvWebAsync(searchKeyword);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] FreeTuxTV Web Search hatası: {ex.Message}");
                    }
                }));

                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await SearchFreeTuxTvM3uAsync(searchKeyword);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] FreeTuxTV M3U Pool hatası: {ex.Message}");
                    }
                }));
            }

            // 7. Free-TV Açık IPTV Veritabanı
            if (runFreeTv)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await SearchFreeTvAsync(searchKeyword);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] Free-TV Search hatası: {ex.Message}");
                    }
                }));
            }

            // 8. GEIL.TO (Canlı TV, Film & Dizi)
            if (runGeilTo)
            {
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var items = await GeilToService.Instance.SearchAsync(cleanQuery, runAll ? 40 : 80);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] GEIL.TO Search hatası: {ex.Message}");
                    }
                }));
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
                            ct: CancellationToken.None,
                            includeTr: runTrWeb,
                            includeDe: runDeWeb,
                            includeCustomAi: runAiWeb).ConfigureAwait(false);
                        foreach (var itm in items) results.Add(itm);
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[GlobalSearch] WebStreaming Search hatası: {ex.Message}");
                    }
                }));
            }

            // Tüm paralel harici aramaları bekle
            await Task.WhenAll(tasks);

            // Sonuçları temizle, doğrula ve ayıkla
            var finalResults = results
                .Where(x => !string.IsNullOrWhiteSpace(x.Name) && !string.IsNullOrWhiteSpace(x.Url) && IsValidStreamUrl(x.Url))
                .Where(x => string.Equals(x.SourceType, "GEILTO", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(x.SourceType, "WEBSTREAM", StringComparison.OrdinalIgnoreCase) ||
                            ChannelUtils.MatchesQueryFilter(x.Name, x.Category, x.GroupTitle, x.Url, cleanQuery, sourceType: x.Source))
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
                return AceHexRegex.IsMatch(u);
            }
            if (u.Contains(".m3u8") || u.Contains(".ts") || u.Contains(".mpd") || u.Contains(".mp4")) return true;
            if (u.Contains("/live/") || u.Contains("get_stream") || u.Contains("playlist") || u.Contains("/stream/") || u.Contains("chunk")) return true;
            return u.StartsWith("http://") || u.StartsWith("https://");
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

        private async Task<List<SearchResultItem>> SearchIptvCatAsync(string query)
        {
            var list = new List<SearchResultItem>();
            string encoded = Uri.EscapeDataString(query);
            string targetUrl = $"https://iptvcat.com/s/{encoded}?state=working";

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(7));
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, targetUrl);
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml,application/json,*/*;q=0.8");
                req.Headers.TryAddWithoutValidation("Accept-Language", "tr-TR,tr;q=0.9,en-US;q=0.8,en;q=0.7");
                using var resp = await MediaHttpClient.Client.SendAsync(req, cts.Token);
                if (!resp.IsSuccessStatusCode) return list;

                var html = await resp.Content.ReadAsStringAsync();
                foreach (Match row in HtmlRowRegex.Matches(html))
                {
                    string rowHtml = row.Groups[1].Value;

                    string title = "";
                    var titleMatch = IptvCatTitleAttrRegex.Match(rowHtml);
                    if (!titleMatch.Success) titleMatch = IptvCatTitleSpanRegex.Match(rowHtml);
                    if (titleMatch.Success)
                    {
                        title = System.Net.WebUtility.HtmlDecode(HtmlTagRegex.Replace(titleMatch.Groups[1].Value, "").Trim());
                    }

                    string link = "";
                    var urlMatch = ClipboardAttrRegex.Match(rowHtml);
                    if (!urlMatch.Success) urlMatch = HrefAbsRegex.Match(rowHtml);
                    if (!urlMatch.Success) urlMatch = HrefRelRegex.Match(rowHtml);

                    if (urlMatch.Success)
                    {
                        link = urlMatch.Groups[1].Value.Trim();
                        if (link.StartsWith("/")) link = $"https://iptvcat.com{link}";
                    }

                    if (!string.IsNullOrWhiteSpace(link) && !string.IsNullOrWhiteSpace(title) && title.Length >= 2)
                    {
                        if (IsValidStreamUrl(link) && !list.Any(x => x.Url == link) && ChannelUtils.MatchesQueryFilter(title, "Canlı TV", "Çalışan", link, query))
                        {
                            list.Add(new SearchResultItem
                            {
                                Name = title,
                                Url = link,
                                Source = "IPTVCat Arama Motoru",
                                Category = "Canlı TV",
                                GroupTitle = "IPTVCat",
                                PeersOrDetails = "Durum: Çalışan Akış"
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

        private async Task<List<SearchResultItem>> SearchFreeTuxTvWebAsync(string queryLower)
        {
            var list = new List<SearchResultItem>();
            if (string.IsNullOrWhiteSpace(queryLower)) return list;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try
            {
                string encoded = Uri.EscapeDataString(queryLower);
                string searchUrl = $"https://database.freetuxtv.net/WebStream/index?WebStreamSearchForm%5BName%5D={encoded}&WebStreamSearchForm%5BEditPending%5D=0&yt0=Search";
                using var req = new HttpRequestMessage(HttpMethod.Get, searchUrl);
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml,application/json,*/*;q=0.8");
                req.Headers.TryAddWithoutValidation("Accept-Language", "tr-TR,tr;q=0.9,en-US;q=0.8,en;q=0.7");
                using var resp = await MediaHttpClient.Client.SendAsync(req, cts.Token);
                if (!resp.IsSuccessStatusCode) return list;

                string html = await resp.Content.ReadAsStringAsync();
                foreach (Match row in HtmlRowRegex.Matches(html))
                {
                    string rowHtml = row.Groups[1].Value;
                    if (!rowHtml.Contains("http") && !rowHtml.Contains("m3u8") && !rowHtml.Contains("=>") && !rowHtml.Contains("=&gt;")) continue;
                    if (rowHtml.Contains("Dead") || rowHtml.Contains("Invalid")) continue;

                    var linkMatch = FreeTuxLinkRegex.Match(rowHtml);
                    if (!linkMatch.Success) linkMatch = FreeTuxUrlRegex.Match(rowHtml);
                    string streamUrl = linkMatch.Success ? linkMatch.Groups[1].Value.Trim() : "";

                    var nameMatch = FreeTuxNameRegex.Match(rowHtml);
                    string name = nameMatch.Success
                        ? System.Net.WebUtility.HtmlDecode(HtmlTagRegex.Replace(nameMatch.Groups[1].Value, "").Trim())
                        : "";

                    if (!string.IsNullOrWhiteSpace(streamUrl) && !string.IsNullOrWhiteSpace(name) && name.Length >= 2)
                    {
                        if (!list.Any(x => x.Url == streamUrl) && ChannelUtils.MatchesQueryFilter(name, "Canlı TV", "Çalışan", streamUrl, queryLower))
                        {
                            list.Add(new SearchResultItem
                            {
                                Name = name,
                                Url = streamUrl,
                                Source = "FreeTuxTV Veritabanı",
                                Category = "Canlı TV",
                                GroupTitle = "FreeTuxTV",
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

        private async Task<List<SearchResultItem>> SearchFreeTuxTvM3uAsync(string queryLower)
        {
            try
            {
                if (_cachedFreeTuxChannels == null || (DateTime.Now - _freeTuxCacheTime) > CacheTtl)
                {
                    await _cacheLock.WaitAsync();
                    try
                    {
                        if (_cachedFreeTuxChannels == null || (DateTime.Now - _freeTuxCacheTime) > CacheTtl)
                        {
                            _cachedFreeTuxChannels = await _m3uEngine.ParseM3uAsync("https://raw.githubusercontent.com/FreeTuxTV/FreeTuxTV/master/m3u/free_tv.m3u", "FreeTuxTV");
                            _freeTuxCacheTime = DateTime.Now;
                        }
                    }
                    finally { _cacheLock.Release(); }
                }

                return FilterCachedCatalog(_cachedFreeTuxChannels, queryLower, "FreeTuxTV Havuzu", "FreeTuxTV", "Açık Liste");
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[GlobalSearch] FreeTuxTV M3U havuz uyarısı: {ex.Message}");
                return new List<SearchResultItem>();
            }
        }

        private async Task<List<SearchResultItem>> SearchFreeTvAsync(string queryLower)
        {
            try
            {
                if (_cachedFreeTvChannels == null || (DateTime.Now - _freeTvCacheTime) > CacheTtl)
                {
                    await _cacheLock.WaitAsync();
                    try
                    {
                        if (_cachedFreeTvChannels == null || (DateTime.Now - _freeTvCacheTime) > CacheTtl)
                        {
                            _cachedFreeTvChannels = await _m3uEngine.ParseM3uAsync("https://raw.githubusercontent.com/Free-TV/IPTV/master/playlist.m3u8", "Free-TV");
                            _freeTvCacheTime = DateTime.Now;
                        }
                    }
                    finally { _cacheLock.Release(); }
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
                if (!ChannelUtils.MatchesQueryFilter(ch.Name, ch.Category ?? "", ch.GroupTitle ?? "", url, queryLower))
                    continue;
                if (!seenUrls.Add(url))
                    continue;

                list.Add(new SearchResultItem
                {
                    Name = ch.Name,
                    Url = url,
                    Source = sourceName,
                    Category = string.IsNullOrWhiteSpace(ch.Category) ? "Canlı TV" : ch.Category,
                    GroupTitle = ch.GroupTitle ?? defaultGroup,
                    LogoUrl = ch.LogoUrl ?? "",
                    PeersOrDetails = detailsLabel
                });
                if (list.Count >= 500) break;
            }
            return list;
        }
    }
}
