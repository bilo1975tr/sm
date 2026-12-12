using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using StreamMesh.Core.Database;
using StreamMesh.Core.Plugins;
using StreamMesh.Core.Utils;
using StreamMesh.Models;

namespace StreamMesh.Core.Media.Web
{
    public sealed class WebSyncReport
    {
        public int SitesScanned { get; set; }
        public int SitesReachable { get; set; }
        public int CandidatesInspected { get; set; }
        public int VerifiedItemsAdded { get; set; }
        public int VerifiedMoviesCount { get; set; }
        public int VerifiedEpisodesCount { get; set; }
        public int VerifiedLiveCount { get; set; }
        public int RejectedDeadItems { get; set; }
        public List<string> SiteNotes { get; set; } = new();
    }

    /// <summary>
    /// Crawls Turkish/German streaming websites and custom AI-analyzed sites, extracts embeds/hosters,
    /// performs strict live video byte probing, and saves ONLY items with >=1 working playable TR/DE video.
    /// </summary>
    public sealed class WebStreamingService
    {
        private static readonly Lazy<WebStreamingService> _lazy = new(() => new WebStreamingService());
        public static WebStreamingService Instance => _lazy.Value;

        private WebStreamingService() { }

        private static readonly Regex SToEpisodeRegex = new(
            @"href=[""']([^""']*?/staffel-\d+/episode-\d+[^""']*)[""'][^>]*>((?:(?!<a\b)[\s\S]){0,800}?)</a>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SToHosterLiRegex = new(
            @"<li[^>]*data-lang-key=[""'](\d+)[""'][^>]*>([\s\S]*?)</li>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex GenericEpisodeHrefRegex = new(
            @"href=[""']([^""']*(?:sezon-\d+/(?:bolum|bölüm)-\d+|staffel-\d+/episode-\d+|\d+-sezon-\d+-bolum(?:\.html)?|s\d+e\d+)[^""']*)[""'][^>]*>((?:(?!<a\b)[\s\S]){0,800}?)</a>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CardAnchorRegex = new(
            @"<a\b[^>]*href=[""']([^""'#]+)[""'][^>]*>((?:(?!<a\b)[\s\S]){0,8000}?)</a>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex YearRegex = new(
            @"\b(19[5-9]\d|20[0-3]\d)\b",
            RegexOptions.Compiled);

        public static bool IsWebStreamUrl(string? url) =>
            !string.IsNullOrWhiteSpace(url) &&
            url.TrimStart().StartsWith("webstream://", StringComparison.OrdinalIgnoreCase);

        public static string BuildWebStreamSourceUrl(
            string embedUrl,
            string pageReferer,
            string hosterName,
            string language,
            string quality,
            string siteName)
        {
            var qs = new List<string>
            {
                $"u={Uri.EscapeDataString(embedUrl ?? "")}",
                $"ref={Uri.EscapeDataString(pageReferer ?? "")}",
                $"host={Uri.EscapeDataString(hosterName ?? "Web")}",
                $"lang={Uri.EscapeDataString(language ?? "und")}",
                $"q={Uri.EscapeDataString(quality ?? "")}",
                $"site={Uri.EscapeDataString(siteName ?? "")}"
            };
            return "webstream://src?" + string.Join("&", qs);
        }

        public static bool TryParseWebStreamSourceUrl(
            string? url,
            out string embedUrl,
            out string referer,
            out string hosterName,
            out string language,
            out string quality,
            out string siteName)
        {
            embedUrl = "";
            referer = "";
            hosterName = "Web";
            language = "und";
            quality = "";
            siteName = "";

            if (!IsWebStreamUrl(url)) return false;
            try
            {
                string trimmed = url!.Trim();
                int qIdx = trimmed.IndexOf('?');
                if (qIdx < 0) return false;
                string qs = trimmed.Substring(qIdx + 1);
                var map = ParseQueryString(qs);
                embedUrl = map.TryGetValue("u", out var u) ? u : "";
                referer = map.TryGetValue("ref", out var r) ? r : "";
                hosterName = map.TryGetValue("host", out var h) ? h : "Web";
                language = map.TryGetValue("lang", out var l) ? l : "und";
                quality = map.TryGetValue("q", out var q) ? q : "";
                siteName = map.TryGetValue("site", out var s) ? s : "";
                return !string.IsNullOrWhiteSpace(embedUrl);
            }
            catch
            {
                return false;
            }
        }

        public async Task<ResolvedWebStream> ResolveWebStreamUrlAsync(
            string webStreamUrl,
            bool requirePlayableProbe = false,
            CancellationToken ct = default)
        {
            if (!TryParseWebStreamSourceUrl(webStreamUrl, out string embedUrl, out string referer, out string hoster, out string lang, out string quality, out _))
            {
                return new ResolvedWebStream { Success = false, ErrorMessage = "Geçersiz WebStream kaynağı." };
            }

            var resolved = await UniversalHosterResolver.ResolveAndVerifyAsync(
                embedUrl,
                referer,
                lang,
                hoster,
                requirePlayableProbe,
                ct).ConfigureAwait(false);

            if (resolved.Success && string.IsNullOrWhiteSpace(resolved.Quality))
                resolved.Quality = quality;
            return resolved;
        }

        public async Task<WebSyncReport> SyncSitesAsync(
            IEnumerable<WebStreamingSiteProfile> sites,
            int maxItemsPerSite = 15,
            bool verifyVideosLive = true,
            Action<string>? onProgress = null,
            CancellationToken ct = default)
        {
            var report = new WebSyncReport();
            var verifiedChannels = new ConcurrentBag<Channel>();
            var builtInStatsMap = SmartSiteAnalyzerAi.LoadBuiltInSiteStats();
            bool builtInStatsDirty = false;

            var enabledSites = sites.Where(s => s != null && s.IsEnabled).ToList();
            int totalSites = enabledSites.Count;
            int siteOrder = 0;

            foreach (var site in enabledSites)
            {
                if (ct.IsCancellationRequested) break;

                siteOrder++;
                report.SitesScanned++;
                onProgress?.Invoke($"[{siteOrder}/{totalSites}] {site.DisplayName}: siteye bağlanılıyor ve katalog taranıyor...");

                var (siteReachable, effectiveRoot, homeHtml) = await TryOpenBestMirrorAsync(site, ct).ConfigureAwait(false);
                if (!siteReachable || string.IsNullOrWhiteSpace(homeHtml))
                {
                    if (!site.IsBuiltIn)
                    {
                        SmartSiteAnalyzerAi.RemoveCustomSite(site.SiteId);
                        report.SiteNotes.Add($"⚠️ {site.DisplayName} ({site.BaseUrl}): bot korumasına takıldı veya erişilemediği için özel siteler listesinden otomatik olarak kaldırıldı.");
                        onProgress?.Invoke($"[{siteOrder}/{totalSites}] {site.DisplayName}: erişilemedi veya bot korumasına takıldı, listeden silindi.");
                    }
                    else
                    {
                        SmartSiteAnalyzerAi.SetBuiltInSiteEnabled(site.SiteId, false);
                        report.SiteNotes.Add($"⚠️ {site.DisplayName} ({site.BaseUrl}): ulaşılamadı veya bot koruması (hazır listeden devre dışı bırakıldı).");
                        onProgress?.Invoke($"[{siteOrder}/{totalSites}] {site.DisplayName}: ulaşılamadı, devre dışı bırakıldı.");
                    }
                    continue;
                }

                report.SitesReachable++;
                int crawlQuota = Math.Max(maxItemsPerSite, 25000);
                onProgress?.Invoke($"[{siteOrder}/{totalSites}] {site.DisplayName}: içerik bağlantıları keşfediliyor...");
                var discoveredPages = await CollectDiscoveredItemsForSiteAsync(
                    site,
                    effectiveRoot,
                    homeHtml,
                    crawlQuota,
                    discoveredCount => onProgress?.Invoke($"[{siteOrder}/{totalSites}] {site.DisplayName}: katalog ve sitemap taranıyor ({discoveredCount:N0} bağlantı keşfedildi)..."),
                    ct).ConfigureAwait(false);
                if (discoveredPages.Count == 0)
                {
                    if (!site.IsBuiltIn)
                    {
                        SmartSiteAnalyzerAi.RemoveCustomSite(site.SiteId);
                        report.SiteNotes.Add($"ℹ️ {site.DisplayName} ({effectiveRoot}): liste öğesi çıkarılamadı (listeden silindi).");
                    }
                    else
                    {
                        SmartSiteAnalyzerAi.SetBuiltInSiteEnabled(site.SiteId, false);
                        report.SiteNotes.Add($"ℹ️ {site.DisplayName} ({effectiveRoot}): liste öğesi bulunamadı (devre dışı bırakıldı).");
                    }
                    onProgress?.Invoke($"[{siteOrder}/{totalSites}] {site.DisplayName}: liste öğesi bulunamadı.");
                    continue;
                }

                int detMovies = discoveredPages.Count(x => string.Equals(x.Category, "Film", StringComparison.OrdinalIgnoreCase));
                int detSeries = discoveredPages.Count(x => string.Equals(x.Category, "Dizi", StringComparison.OrdinalIgnoreCase));
                int detLive = discoveredPages.Count(x => string.Equals(x.Category, "TV", StringComparison.OrdinalIgnoreCase));

                if (!site.IsBuiltIn)
                {
                    site.DetectedMoviesCount = detMovies;
                    site.DetectedSeriesCount = detSeries;
                    site.DetectedLiveCount = detLive;
                }

                var itemsToVerify = discoveredPages.Take(maxItemsPerSite).ToList();
                onProgress?.Invoke($"[{siteOrder}/{totalSites}] {site.DisplayName}: {discoveredPages.Count:N0} sayfa bulundu, {itemsToVerify.Count:N0} içerik canlı test ediliyor (0/{itemsToVerify.Count})...");
                var siteChannels = new ConcurrentBag<Channel>();

                int siteVerified = 0;
                int siteVerifiedMovies = 0;
                int siteVerifiedSeries = 0;
                int siteVerifiedLive = 0;
                int siteRejected = 0;
                int processed = 0;
                int progressStep = itemsToVerify.Count <= 80 ? 2 : 10;
                using var gate = new SemaphoreSlim(10, 10);

                var tasks = itemsToVerify.Select(async item =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        report.CandidatesInspected++;
                        var built = await BuildVerifiedChannelsForItemAsync(site, effectiveRoot, item, verifyVideosLive, ct).ConfigureAwait(false);
                        if (built.Count > 0)
                        {
                            foreach (var ch in built)
                            {
                                verifiedChannels.Add(ch);
                                siteChannels.Add(ch);
                                Interlocked.Increment(ref siteVerified);
                                if (string.Equals(ch.Category, "TV", StringComparison.OrdinalIgnoreCase))
                                    Interlocked.Increment(ref siteVerifiedLive);
                                else if (string.Equals(ch.Category, "Dizi", StringComparison.OrdinalIgnoreCase))
                                    Interlocked.Increment(ref siteVerifiedSeries);
                                else
                                    Interlocked.Increment(ref siteVerifiedMovies);
                            }

                            // Real-time per-item immediate database sync
                            try
                            {
                                await DatabaseEngine.Instance.SyncIncomingChannelsAsync(built).ConfigureAwait(false);
                                DatabaseEngine.NotifyDatabaseUpdated();
                            }
                            catch { }
                        }
                        else
                        {
                            Interlocked.Increment(ref siteRejected);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        Interlocked.Increment(ref siteRejected);
                    }
                    finally
                    {
                        int done = Interlocked.Increment(ref processed);
                        if (done == 1 || done % progressStep == 0 || done == itemsToVerify.Count)
                        {
                            onProgress?.Invoke($"[{siteOrder}/{totalSites}] {site.DisplayName}: {done}/{itemsToVerify.Count} test edildi • {siteVerified} çalışan bulundu, {siteRejected} ölü elendi (Keşfedilen: {discoveredPages.Count:N0})");
                        }
                        gate.Release();
                    }
                });

                await Task.WhenAll(tasks).ConfigureAwait(false);
                report.RejectedDeadItems += siteRejected;

                if (siteVerified == 0)
                {
                    if (!site.IsBuiltIn)
                    {
                        SmartSiteAnalyzerAi.RemoveCustomSite(site.SiteId);
                        report.SiteNotes.Add($"⚠️ {site.DisplayName}: 0 çalışan video ürettiği veya bot korumasına takıldığı için özel siteler listesinden otomatik olarak kaldırıldı.");
                    }
                    else
                    {
                        SmartSiteAnalyzerAi.SetBuiltInSiteEnabled(site.SiteId, false);
                        report.SiteNotes.Add($"⚠️ {site.DisplayName}: çalışan video bulunamadığı için hazır tarama listesinden devre dışı bırakıldı.");
                    }
                }

                if (!site.IsBuiltIn)
                {
                    SmartSiteAnalyzerAi.UpsertCustomSite(site);
                }
                else
                {
                    builtInStatsMap[site.SiteId] = new SiteVerificationStats
                    {
                        DetectedMoviesCount = detMovies,
                        DetectedSeriesCount = detSeries,
                        DetectedLiveCount = detLive,
                        VerifiedMoviesCount = siteVerifiedMovies,
                        VerifiedSeriesCount = siteVerifiedSeries,
                        VerifiedLiveCount = siteVerifiedLive,
                        RejectedDeadCount = siteRejected,
                        LastSyncedUtc = DateTime.UtcNow
                    };
                    builtInStatsDirty = true;
                }

                report.SiteNotes.Add($"✅ {site.DisplayName} ({effectiveRoot}): {discoveredPages.Count:N0} keşfedildi → {siteVerifiedMovies} Film, {siteVerifiedSeries} Dizi, {siteVerifiedLive} Canlı TV eklendi ({siteRejected} açılmayan elendi)");
                onProgress?.Invoke($"[{siteOrder}/{totalSites}] {site.DisplayName}: tamamlandı ({siteVerified} çalışan eklendi, {siteRejected} ölü elendi).");
            }

            if (builtInStatsDirty)
            {
                SmartSiteAnalyzerAi.SaveBuiltInSiteStats(builtInStatsMap);
            }

            var finalList = verifiedChannels
                .GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            report.VerifiedItemsAdded = finalList.Count;
            report.VerifiedMoviesCount = finalList.Count(c => string.Equals(c.Category, "Film", StringComparison.OrdinalIgnoreCase));
            report.VerifiedEpisodesCount = finalList.Count(c => string.Equals(c.Category, "Dizi", StringComparison.OrdinalIgnoreCase));
            report.VerifiedLiveCount = finalList.Count(c => string.Equals(c.Category, "TV", StringComparison.OrdinalIgnoreCase));
            return report;
        }

        public async Task<List<SearchResultItem>> SearchEnabledSitesAsync(
            string query,
            string? languageFilter = null,
            int maxResultsPerSite = 5,
            bool verifyBeforeShowing = true,
            CancellationToken ct = default,
            bool includeTr = true,
            bool includeDe = true,
            bool includeCustomAi = true)
        {
            var results = new ConcurrentBag<SearchResultItem>();
            if (string.IsNullOrWhiteSpace(query)) return new List<SearchResultItem>();

            var activeSites = new List<WebStreamingSiteProfile>();

            var hubPlugin = PluginManager.Instance.GetPluginById("web_streaming_hub") as WebStreamingHubPlugin;
            bool hubEnabled = hubPlugin == null || hubPlugin.IsEnabled;
            bool allowSearch = hubEnabled && (hubPlugin == null || hubPlugin.GetBool("IncludeInGlobalSearch", true));

            if (allowSearch)
            {
                if (includeTr)
                {
                    activeSites.AddRange(hubPlugin != null
                        ? hubPlugin.GetEnabledTurkishSites()
                        : WebStreamingSiteCatalog.GetBuiltInTurkishSites());
                }

                if (includeDe)
                {
                    activeSites.AddRange(hubPlugin != null
                        ? hubPlugin.GetEnabledGermanSites()
                        : WebStreamingSiteCatalog.GetBuiltInGermanSites());
                }

                if (includeCustomAi)
                {
                    activeSites.AddRange(hubPlugin != null
                        ? hubPlugin.GetEnabledCustomSites()
                        : SmartSiteAnalyzerAi.LoadCustomSites().Where(s => s.IsEnabled));
                }
            }

            // Filter by requested language (strictly TR/DE)
            string langReq = (languageFilter ?? "").Trim().ToLowerInvariant();
            if (langReq.Contains("türk") || langReq == "tr")
                activeSites = activeSites.Where(s => s.DefaultLanguage == "tr").ToList();
            else if (langReq.Contains("alm") || langReq == "de")
                activeSites = activeSites.Where(s => s.DefaultLanguage == "de").ToList();

            using var gate = new SemaphoreSlim(4, 4);
            var tasks = activeSites.Select(async site =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var (ok, root, _) = await TryOpenBestMirrorAsync(site, ct).ConfigureAwait(false);
                    if (!ok) return;

                    string template = string.IsNullOrWhiteSpace(site.SearchPathTemplate) ? "/?s={query}" : site.SearchPathTemplate;
                    string searchRel = template.Replace("{query}", Uri.EscapeDataString(query.Trim()));
                    if (!searchRel.StartsWith("/")) searchRel = "/" + searchRel;
                    string searchUrl = root.TrimEnd('/') + searchRel;

                    var (sOk, sHtml, sFinal) = await UniversalHosterResolver.FetchHtmlAsync(searchUrl, root + "/", 9000, ct).ConfigureAwait(false);
                    if (!sOk || string.IsNullOrWhiteSpace(sHtml)) return;

                    var candidates = ExtractCandidateItemsFromHtml(site, root, sHtml, sFinal, null)
                        .Where(x => x.Title.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))
                        .Take(maxResultsPerSite)
                        .ToList();

                    foreach (var item in candidates)
                    {
                        var built = await BuildVerifiedChannelsForItemAsync(site, root, item, verifyBeforeShowing, ct).ConfigureAwait(false);
                        foreach (var ch in built)
                        {
                            results.Add(new SearchResultItem
                            {
                                Name = ch.Name,
                                Url = ch.Url,
                                Source = site.DisplayName,
                                SourceType = "WEBSTREAM",
                                Category = ch.Category,
                                GroupTitle = ch.GroupTitle,
                                LogoUrl = ch.LogoUrl,
                                ReleaseYear = ch.ReleaseYear,
                                Language = ch.Language,
                                PeersOrDetails = $"{ch.LanguageDisplayName} • {ch.SourcesCount} Çalışan Kaynak (Doğrulandı)"
                            });
                        }
                    }
                }
                catch { }
                finally { gate.Release(); }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
            return results.Take(100).ToList();
        }

        private async Task<(bool Ok, string EffectiveRoot, string Html)> TryOpenBestMirrorAsync(
            WebStreamingSiteProfile site,
            CancellationToken ct)
        {
            var urls = new List<string>();
            if (!string.IsNullOrWhiteSpace(site.BaseUrl)) urls.Add(site.BaseUrl.TrimEnd('/'));
            foreach (var m in site.MirrorUrls)
            {
                string clean = (m ?? "").Trim().TrimEnd('/');
                if (!string.IsNullOrEmpty(clean) && !urls.Contains(clean, StringComparer.OrdinalIgnoreCase))
                    urls.Add(clean);
            }

            foreach (var baseUrl in urls)
            {
                if (ct.IsCancellationRequested) break;
                var (ok, html, finalUrl) = await UniversalHosterResolver.FetchHtmlAsync(baseUrl + "/", baseUrl + "/", 9500, ct).ConfigureAwait(false);
                if (ok && !string.IsNullOrWhiteSpace(html) && !LooksLikeCloudflareChallenge(html))
                {
                    string root = SmartSiteAnalyzerAi.NormalizeRootUrl(finalUrl);
                    return (true, string.IsNullOrEmpty(root) ? baseUrl : root, html);
                }
            }

            return (false, site.BaseUrl, "");
        }

        private async Task<List<DiscoveredWebPageItem>> CollectDiscoveredItemsForSiteAsync(
            WebStreamingSiteProfile site,
            string effectiveRoot,
            string homeHtml,
            int maxItems,
            Action<int>? onDiscoveryProgress,
            CancellationToken ct)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var movieBucket = new List<DiscoveredWebPageItem>();
            var seriesBucket = new List<DiscoveredWebPageItem>();
            var liveBucket = new List<DiscoveredWebPageItem>();

            void AddBatch(IEnumerable<DiscoveredWebPageItem> batch)
            {
                foreach (var it in batch)
                {
                    if (!seen.Add(it.PageUrl)) continue;
                    if (string.Equals(it.Category, "TV", StringComparison.OrdinalIgnoreCase))
                        liveBucket.Add(it);
                    else if (string.Equals(it.Category, "Dizi", StringComparison.OrdinalIgnoreCase))
                        seriesBucket.Add(it);
                    else
                        movieBucket.Add(it);
                }
            }

            string? homeHint = (site.SupportsLiveTv && !site.SupportsMovies && !site.SupportsSeries)
                ? "TV"
                : ((site.SupportsSeries && !site.SupportsMovies && !site.SupportsLiveTv) ? "Dizi" : null);

            AddBatch(ExtractCandidateItemsFromHtml(site, effectiveRoot, homeHtml, effectiveRoot, homeHint));
            if (seen.Count > 0) onDiscoveryProgress?.Invoke(seen.Count);

            // Explicitly fetch MoviePaths, SeriesPaths, and LivePaths independently (+ pagination!) so homepage never starves series or deep pages!
            var categoryTargets = new List<(string Path, string Hint)>();
            if (site.SupportsLiveTv) categoryTargets.AddRange(site.LivePaths.Take(3).Select(p => (p, "TV")));
            if (site.SupportsSeries) categoryTargets.AddRange(site.SeriesPaths.Take(3).Select(p => (p, "Dizi")));
            if (site.SupportsMovies) categoryTargets.AddRange(site.MoviePaths.Take(3).Select(p => (p, "Film")));

            foreach (var (path, hint) in categoryTargets)
            {
                if (ct.IsCancellationRequested || seen.Count >= maxItems) break;
                string rel = path.StartsWith("/") ? path : "/" + path;
                if (rel == "/") continue;

                int addedFromRoute = 0;
                for (int page = 1; page <= 12 && !ct.IsCancellationRequested && seen.Count < maxItems; page++)
                {
                    string pageRel = rel;
                    if (page > 1)
                    {
                        if (rel.Contains("?page=", StringComparison.OrdinalIgnoreCase))
                            pageRel = Regex.Replace(rel, @"page=\d+", $"page={page}", RegexOptions.IgnoreCase);
                        else if (site.AdapterKey == "de_filmo" || rel.Contains("?"))
                            pageRel = rel + (rel.Contains("?") ? "&" : "?") + $"page={page}";
                        else
                            pageRel = rel.TrimEnd('/') + $"/page/{page}/";
                    }

                    string catUrl = effectiveRoot.TrimEnd('/') + pageRel;
                    var (ok, html, finalUrl) = await UniversalHosterResolver.FetchHtmlAsync(catUrl, effectiveRoot + "/", 9500, ct).ConfigureAwait(false);
                    if (!ok || string.IsNullOrWhiteSpace(html) || LooksLikeCloudflareChallenge(html))
                        break;

                    int beforeCount = seen.Count;
                    AddBatch(ExtractCandidateItemsFromHtml(site, effectiveRoot, html, finalUrl, hint));
                    int newlyAdded = seen.Count - beforeCount;
                    addedFromRoute += newlyAdded;
                    if (newlyAdded > 0) onDiscoveryProgress?.Invoke(seen.Count);
                    if (newlyAdded == 0) break;

                    // Do not paginate archive single-page dumps like /serien or /animes
                    if (page == 1 && newlyAdded >= 200) break;
                }
            }

            // Sitemap & Sub-Sitemap Discovery (unlocks full 1,000 - 25,000 movie & series catalogs on FilmDozu, KinoGer, MegaKino, StreamKiste, Diziyou, FilmPalast, etc.)
            if (seen.Count < maxItems && !ct.IsCancellationRequested)
            {
                await DiscoverFromSitemapsAsync(site, effectiveRoot, batch =>
                {
                    int prev = seen.Count;
                    AddBatch(batch);
                    if (seen.Count > prev) onDiscoveryProgress?.Invoke(seen.Count);
                }, maxItems - seen.Count, ct).ConfigureAwait(false);
            }

            // Dominant Live TV Audit: prevent fallback Film labeling on pure Live TV pages
            if (site.SupportsLiveTv && !site.SupportsMovies && movieBucket.Count > 0)
            {
                foreach (var it in movieBucket.ToList())
                {
                    if (string.IsNullOrEmpty(it.ReleaseYear))
                    {
                        it.Category = "TV";
                        it.SeriesName = "";
                        it.GroupLabel = $"{site.DisplayName} · TV";
                        liveBucket.Add(it);
                        movieBucket.Remove(it);
                    }
                }
            }

            // Interleave buckets round-robin so both Film AND Dizi are verified even when maxItemsPerSite is smaller than total catalog
            var balanced = new List<DiscoveredWebPageItem>(Math.Min(maxItems, seen.Count));
            int maxLen = Math.Max(liveBucket.Count, Math.Max(movieBucket.Count, seriesBucket.Count));
            for (int i = 0; i < maxLen && balanced.Count < maxItems; i++)
            {
                if (i < seriesBucket.Count && balanced.Count < maxItems) balanced.Add(seriesBucket[i]);
                if (i < movieBucket.Count && balanced.Count < maxItems) balanced.Add(movieBucket[i]);
                if (i < liveBucket.Count && balanced.Count < maxItems) balanced.Add(liveBucket[i]);
            }

            return balanced;
        }

        private async Task DiscoverFromSitemapsAsync(
            WebStreamingSiteProfile site,
            string effectiveRoot,
            Action<IEnumerable<DiscoveredWebPageItem>> addBatch,
            int remainingQuota,
            CancellationToken ct)
        {
            if (remainingQuota <= 0 || !Uri.TryCreate(effectiveRoot, UriKind.Absolute, out var rootUri)) return;

            var sitemapQueue = new List<string>();
            var visitedSitemaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var (robOk, robTxt, _) = await UniversalHosterResolver.FetchHtmlAsync(effectiveRoot.TrimEnd('/') + "/robots.txt", effectiveRoot + "/", 5000, ct).ConfigureAwait(false);
            if (robOk && !string.IsNullOrWhiteSpace(robTxt))
            {
                foreach (Match sm in Regex.Matches(robTxt, @"Sitemap:\s*(\S+)", RegexOptions.IgnoreCase))
                {
                    if (Uri.TryCreate(rootUri, sm.Groups[1].Value.Trim(), out var su) && su.AbsoluteUri.Contains(".xml", StringComparison.OrdinalIgnoreCase))
                    {
                        var ub = new UriBuilder(su) { Host = rootUri.Host, Scheme = rootUri.Scheme, Port = rootUri.IsDefaultPort ? -1 : rootUri.Port };
                        sitemapQueue.Add(ub.Uri.ToString());
                    }
                }
            }

            foreach (var fallbackSm in new[] { "/sitemap.xml", "/sitemap_index.xml", "/wp-sitemap.xml" })
            {
                string smUrl = effectiveRoot.TrimEnd('/') + fallbackSm;
                if (!sitemapQueue.Contains(smUrl, StringComparer.OrdinalIgnoreCase))
                    sitemapQueue.Add(smUrl);
            }

            string? siteBias = (site.SupportsLiveTv && !site.SupportsMovies && !site.SupportsSeries)
                ? "TV"
                : ((site.SupportsSeries && !site.SupportsMovies && !site.SupportsLiveTv) ? "Dizi" : null);

            int collected = 0;
            int fetches = 0;
            for (int qIdx = 0; qIdx < sitemapQueue.Count && fetches < 32 && collected < remainingQuota && !ct.IsCancellationRequested; qIdx++)
            {
                string smUrl = sitemapQueue[qIdx];
                if (!visitedSitemaps.Add(smUrl)) continue;

                fetches++;
                var (ok, xml, _) = await UniversalHosterResolver.FetchHtmlAsync(smUrl, effectiveRoot + "/", 9000, ct).ConfigureAwait(false);
                if (!ok || string.IsNullOrWhiteSpace(xml) || (!xml.Contains("<loc>", StringComparison.OrdinalIgnoreCase) && !xml.Contains("<urlset", StringComparison.OrdinalIgnoreCase) && !xml.Contains("<sitemapindex", StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (xml.Contains("<sitemapindex", StringComparison.OrdinalIgnoreCase))
                {
                    var subLocs = Regex.Matches(xml, @"<loc>\s*([^<\s]+)\s*</loc>", RegexOptions.IgnoreCase)
                        .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value.Trim()))
                        .Where(u => !u.Contains("tax-", StringComparison.OrdinalIgnoreCase) &&
                                    !u.Contains("misc", StringComparison.OrdinalIgnoreCase) &&
                                    !u.Contains("category", StringComparison.OrdinalIgnoreCase) &&
                                    !u.Contains("static_", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(u => u.Contains("2026") || u.Contains("2025") || u.Contains("news") || u.Contains("post") || u.Contains("film") || u.Contains("movie") || u.Contains("series") ? 1 : 0)
                        .Take(28)
                        .ToList();

                    foreach (var sub in subLocs)
                    {
                        if (Uri.TryCreate(rootUri, sub, out var subUri))
                        {
                            var ub = new UriBuilder(subUri) { Host = rootUri.Host, Scheme = rootUri.Scheme, Port = rootUri.IsDefaultPort ? -1 : rootUri.Port };
                            string normSub = ub.Uri.ToString();
                            if (!visitedSitemaps.Contains(normSub))
                                sitemapQueue.Add(normSub);
                        }
                    }
                    continue;
                }

                var batch = new List<DiscoveredWebPageItem>();
                foreach (Match locM in Regex.Matches(xml, @"<loc>\s*([^<\s]+)\s*</loc>", RegexOptions.IgnoreCase))
                {
                    if (collected + batch.Count >= remainingQuota) break;
                    string rawLoc = WebUtility.HtmlDecode(locM.Groups[1].Value.Trim());
                    if (!Uri.TryCreate(rootUri, rawLoc, out var itemUri)) continue;

                    // Rewrite legacy mirror hosts in sitemap URLs (e.g. megakino3.com -> megakino31.com)
                    var ub = new UriBuilder(itemUri) { Host = rootUri.Host, Scheme = rootUri.Scheme, Port = rootUri.IsDefaultPort ? -1 : rootUri.Port };
                    string abs = ub.Uri.GetLeftPart(UriPartial.Path);
                    if (abs.TrimEnd('/') == effectiveRoot.TrimEnd('/')) continue;

                    string path = ub.Uri.AbsolutePath.ToLowerInvariant();
                    if (!IsLikelyDetailPath(path, site.AdapterKey)) continue;

                    string title = ExtractTitle("", path);
                    if (string.IsNullOrWhiteSpace(title) || title.Length < 2) continue;

                    var item = SmartSiteAnalyzerAi.ClassifyItemHeuristically(title, abs, "", null, siteBias, site.DefaultLanguage, siteBias);
                    item.GroupLabel = $"{site.DisplayName} · {item.Category}";
                    batch.Add(item);
                }

                if (batch.Count > 0)
                {
                    addBatch(batch);
                    collected += batch.Count;
                }
            }
        }

        private static List<DiscoveredWebPageItem> ExtractCandidateItemsFromHtml(
            WebStreamingSiteProfile site,
            string effectiveRoot,
            string html,
            string pageUrl,
            string? categoryHint)
        {
            var list = new List<DiscoveredWebPageItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!Uri.TryCreate(effectiveRoot, UriKind.Absolute, out var rootUri)) return list;

            string? siteBias = (site.SupportsLiveTv && !site.SupportsMovies && !site.SupportsSeries)
                ? "TV"
                : ((site.SupportsSeries && !site.SupportsMovies && !site.SupportsLiveTv) ? "Dizi" : null);

            foreach (Match m in CardAnchorRegex.Matches(html))
            {
                string href = WebUtility.HtmlDecode(m.Groups[1].Value.Trim());
                if (href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) || href.Length < 3) continue;
                if (!Uri.TryCreate(rootUri, href, out var itemUri)) continue;
                if (!string.Equals(itemUri.Host, rootUri.Host, StringComparison.OrdinalIgnoreCase)) continue;

                string abs = itemUri.GetLeftPart(UriPartial.Path);
                if (abs.TrimEnd('/') == effectiveRoot.TrimEnd('/')) continue;

                string path = itemUri.AbsolutePath.ToLowerInvariant();
                if (!IsLikelyDetailPath(path, site.AdapterKey)) continue;
                if (categoryHint == "Dizi" && (path.StartsWith("/films/") || path.StartsWith("/film/"))) continue;
                if (categoryHint == "Film" && (path.StartsWith("/serials/") || path.StartsWith("/serial/"))) continue;
                if (!seen.Add(abs)) continue;

                string inner = m.Groups[2].Value;
                string title = ExtractTitle(inner, path);
                if (string.IsNullOrWhiteSpace(title) || title.Length < 2) continue;

                string poster = "";
                var imgM = Regex.Match(inner, @"<img[^>]*(?:data-src|data-lazy-src|src)=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                if (imgM.Success && Uri.TryCreate(rootUri, WebUtility.HtmlDecode(imgM.Groups[1].Value.Trim()), out var imgUri))
                    poster = imgUri.ToString();

                var item = SmartSiteAnalyzerAi.ClassifyItemHeuristically(title, abs, inner, null, categoryHint, site.DefaultLanguage, siteBias);
                item.PosterUrl = poster;
                item.GroupLabel = $"{site.DisplayName} · {item.Category}";
                list.Add(item);
                if (list.Count >= 25000) break;
            }

            return list;
        }

        private async Task<List<Channel>> BuildVerifiedChannelsForItemAsync(
            WebStreamingSiteProfile site,
            string effectiveRoot,
            DiscoveredWebPageItem item,
            bool verifyVideosLive,
            CancellationToken ct)
        {
            var result = new List<Channel>();
            var (ok, pageHtml, finalPageUrl) = await UniversalHosterResolver.FetchHtmlAsync(item.PageUrl, effectiveRoot + "/", 10500, ct).ConfigureAwait(false);
            if (!ok || string.IsNullOrWhiteSpace(pageHtml) || LooksLikeCloudflareChallenge(pageHtml))
                return result;

            // If this is a series overview page (no direct episode in URL), crawl up to 4 sample/recent episodes
            if (item.Category == "Dizi" && item.Episode == 0)
            {
                var epLinks = ExtractEpisodeLinksFromSeriesPage(site, finalPageUrl, pageHtml, item.Title);

                // For SerienStream/AniWorld series root page (/serie/<slug>), hop once into first season link if needed
                if (epLinks.Count == 0 && site.AdapterKey == "de_serienstream")
                {
                    var seasonM = Regex.Match(pageHtml, @"href=[""']([^""']*?/staffel-\d+)[""']", RegexOptions.IgnoreCase);
                    if (seasonM.Success && Uri.TryCreate(new Uri(finalPageUrl), WebUtility.HtmlDecode(seasonM.Groups[1].Value), out var seasonUri))
                    {
                        var (sOk, sHtml, sFinal) = await UniversalHosterResolver.FetchHtmlAsync(seasonUri.ToString(), finalPageUrl, 9000, ct).ConfigureAwait(false);
                        if (sOk && !string.IsNullOrWhiteSpace(sHtml))
                            epLinks = ExtractEpisodeLinksFromSeriesPage(site, sFinal, sHtml, item.Title);
                    }
                }

                if (epLinks.Count > 0)
                {
                    foreach (var ep in epLinks.Take(4))
                    {
                        if (ct.IsCancellationRequested) break;
                        var ch = await BuildSingleVerifiedWatchChannelAsync(site, ep, null, verifyVideosLive, ct).ConfigureAwait(false);
                        if (ch != null) result.Add(ch);
                    }
                    return result;
                }
            }

            var single = await BuildSingleVerifiedWatchChannelAsync(site, item, pageHtml, verifyVideosLive, ct).ConfigureAwait(false);
            if (single != null) result.Add(single);
            return result;
        }

        private async Task<Channel?> BuildSingleVerifiedWatchChannelAsync(
            WebStreamingSiteProfile site,
            DiscoveredWebPageItem item,
            string? prefetchedHtml,
            bool verifyVideosLive,
            CancellationToken ct)
        {
            string html = prefetchedHtml ?? "";
            string finalUrl = item.PageUrl;

            if (string.IsNullOrWhiteSpace(html))
            {
                var fetched = await UniversalHosterResolver.FetchHtmlAsync(item.PageUrl, site.BaseUrl + "/", 10500, ct).ConfigureAwait(false);
                if (!fetched.Ok || string.IsNullOrWhiteSpace(fetched.Html) || LooksLikeCloudflareChallenge(fetched.Html))
                    return null;
                html = fetched.Html;
                finalUrl = fetched.FinalUrl;
            }

            if (string.IsNullOrWhiteSpace(item.Overview))
            {
                var descM = Regex.Match(html, @"<meta[^>]+name=[""']description[""'][^>]+content=[""']([^""']*)[""']", RegexOptions.IgnoreCase);
                if (descM.Success) item.Overview = WebUtility.HtmlDecode(descM.Groups[1].Value.Trim());
                if (string.IsNullOrWhiteSpace(item.Overview))
                {
                    var ogM = Regex.Match(html, @"<meta[^>]+property=[""']og:description[""'][^>]+content=[""']([^""']*)[""']", RegexOptions.IgnoreCase);
                    if (ogM.Success) item.Overview = WebUtility.HtmlDecode(ogM.Groups[1].Value.Trim());
                }
                if (string.IsNullOrWhiteSpace(item.Overview))
                {
                    var boxM = Regex.Match(html, @"<div[^>]*class=[""'][^""']*con-text[^""']*[""'][^>]*>([\s\S]*?)</div>", RegexOptions.IgnoreCase);
                    if (!boxM.Success)
                        boxM = Regex.Match(html, @"<div[^>]*class=[""'][^""']*sinopsis[^""']*[""'][^>]*>([\s\S]*?)</div>", RegexOptions.IgnoreCase);
                    if (boxM.Success) item.Overview = WebUtility.HtmlDecode(Regex.Replace(boxM.Groups[1].Value, "<.*?>", " ").Trim());
                }
            }
            if (string.IsNullOrWhiteSpace(item.ReleaseYear))
            {
                var yM = YearRegex.Match(html);
                if (yM.Success) item.ReleaseYear = yM.Groups[1].Value;
            }

            var embeds = ExtractFilteredEmbeds(site, html, finalUrl);

            // Specialized Filmo.to openMint API (POST {"p": data-p} with X-CSRF-TOKEN -> {"x": token} -> {openMint}/{x})
            if (embeds.Count == 0 && site.AdapterKey == "de_filmo")
            {
                var csrfM = Regex.Match(html, @"<meta[^>]+name=[""']csrf-token[""'][^>]+content=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                var mintM = Regex.Match(html, @"""openMint""\s*:\s*""([^""]+)""", RegexOptions.IgnoreCase);
                if (csrfM.Success && mintM.Success)
                {
                    string mintUrl = mintM.Groups[1].Value.Replace("\\/", "/").Trim();
                    string csrf = csrfM.Groups[1].Value.Trim();
                    var pTokens = Regex.Matches(html, @"data-p=[""']([^""']+)[""']", RegexOptions.IgnoreCase)
                        .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value.Trim()))
                        .Where(x => !string.IsNullOrEmpty(x))
                        .Distinct()
                        .Take(4)
                        .ToList();

                    foreach (var pTok in pTokens)
                    {
                        string payload = Newtonsoft.Json.JsonConvert.SerializeObject(new { p = pTok });
                        var (jOk, jBody) = await UniversalHosterResolver.PostJsonAsync(
                            mintUrl,
                            payload,
                            new Dictionary<string, string> { ["X-CSRF-TOKEN"] = csrf },
                            finalUrl,
                            8000,
                            ct).ConfigureAwait(false);
                        if (jOk && !string.IsNullOrWhiteSpace(jBody))
                        {
                            var xm = Regex.Match(jBody, @"""x""\s*:\s*""([^""]+)""");
                            if (xm.Success)
                            {
                                string playUrl = $"{mintUrl.TrimEnd('/')}/{Uri.EscapeDataString(xm.Groups[1].Value)}";
                                embeds.Add(new ExtractedEmbedCandidate
                                {
                                    EmbedUrl = playUrl,
                                    Label = "Filmo · DE",
                                    Language = "de",
                                    PageReferer = finalUrl
                                });
                            }
                        }
                    }
                }
            }

            // Specialized SezonlukDizi dynamic AJAX player lookup when initial HTML has bid="12345"
            if (embeds.Count == 0 && site.AdapterKey == "tr_sezonlukdizi" && Uri.TryCreate(finalUrl, UriKind.Absolute, out var szUri))
            {
                var bidM = Regex.Match(html, @"(?:data-id|bid)\s*=\s*[""'](\d+)[""']", RegexOptions.IgnoreCase);
                if (bidM.Success)
                {
                    string bid = bidM.Groups[1].Value;
                    string altEndpoint = $"{szUri.Scheme}://{szUri.Host}/ajax/dataAlternatif22.asp";
                    string embEndpoint = $"{szUri.Scheme}://{szUri.Host}/ajax/dataEmbed22.asp";
                    foreach (string dil in new[] { "0", "1" })
                    {
                        var (aOk, aBody) = await UniversalHosterResolver.PostFormAsync(
                            altEndpoint,
                            new Dictionary<string, string> { ["bid"] = bid, ["dil"] = dil },
                            finalUrl,
                            8000,
                            ct).ConfigureAwait(false);
                        if (!aOk || string.IsNullOrWhiteSpace(aBody)) continue;

                        foreach (Match idM in Regex.Matches(aBody, @"""id""\s*:\s*[""']?(\d+)[""']?"))
                        {
                            var (eOk, eBody) = await UniversalHosterResolver.PostFormAsync(
                                embEndpoint,
                                new Dictionary<string, string> { ["id"] = idM.Groups[1].Value },
                                finalUrl,
                                8000,
                                ct).ConfigureAwait(false);
                            if (eOk && !string.IsNullOrWhiteSpace(eBody))
                            {
                                string dilLabel = dil == "0" ? "TR Dublaj" : "TR Altyazı";
                                var dyn = UniversalHosterResolver.ExtractEmbedsFromWatchHtml(eBody, finalUrl, "tr");
                                foreach (var d in dyn)
                                {
                                    d.Language = "tr";
                                    d.Label = $"{d.Label} · {dilLabel}";
                                    embeds.Add(d);
                                }
                            }
                            if (embeds.Count >= 6) break;
                        }
                    }
                }
            }

            if (embeds.Count == 0) return null;

            var verifiedSourceUrls = new List<string>();
            string chosenLang = site.DefaultLanguage;
            bool isLiveTv = string.Equals(item.Category, "TV", StringComparison.OrdinalIgnoreCase);
            int maxSourcesPerItem = isLiveTv ? 1 : 4;
            string directUserAgent = "";
            string directReferer = "";
            string directOrigin = "";
            string directCookie = "";
            bool hasDirectMediaUrl = false;

            foreach (var emb in embeds.Take(8))
            {
                ct.ThrowIfCancellationRequested();

                string embUrl = emb.EmbedUrl ?? "";
                if (string.IsNullOrWhiteSpace(embUrl)) continue;

                // Strictly enforce TR / DE language gate
                if (!VideoSourceVerifier.IsAllowedTurkishOrGerman(new[] { emb.Language }, emb.Label, site.DefaultLanguage, allowUnknownIfSiteIsTrDe: true))
                    continue;

                if (verifyVideosLive)
                {
                    var resolved = await UniversalHosterResolver.ResolveAndVerifyAsync(
                        embUrl,
                        emb.PageReferer,
                        emb.Language,
                        emb.Label,
                        requirePlayableProbe: true,
                        ct).ConfigureAwait(false);

                    if (!resolved.Success) continue;

                    string sourceLang = VideoSourceVerifier.NormalizeToTrOrDe(
                        new[] { resolved.Language, emb.Language },
                        emb.Label,
                        site.DefaultLanguage);

                    if (sourceLang != "tr" && sourceLang != "de") continue;

                    string streamLower = (resolved.StreamUrl ?? "").ToLowerInvariant();
                    string embLower = embUrl.ToLowerInvariant();
                    bool isDirectStaticMedia =
                        (embLower.Contains(".m3u8") || embLower.Contains(".mp4") || embLower.Contains(".ts") ||
                         resolved.HosterName is "Direct" or "Direct Stream" or "Direct Video" ||
                         (isLiveTv && (streamLower.Contains(".m3u8") || streamLower.Contains(".ts"))));

                    if (isLiveTv && isDirectStaticMedia && !string.IsNullOrWhiteSpace(resolved.StreamUrl))
                    {
                        verifiedSourceUrls.Add(resolved.StreamUrl.Trim());
                        hasDirectMediaUrl = true;
                        if (resolved.Headers != null)
                        {
                            resolved.Headers.TryGetValue("User-Agent", out directUserAgent!);
                            resolved.Headers.TryGetValue("Referer", out directReferer!);
                            resolved.Headers.TryGetValue("Origin", out directOrigin!);
                            resolved.Headers.TryGetValue("Cookie", out directCookie!);
                        }
                    }
                    else
                    {
                        string quality = !string.IsNullOrWhiteSpace(resolved.Quality) ? resolved.Quality : emb.Quality;
                        verifiedSourceUrls.Add(BuildWebStreamSourceUrl(
                            embUrl,
                            emb.PageReferer,
                            resolved.HosterName,
                            sourceLang,
                            quality,
                            site.DisplayName));
                    }

                    chosenLang = sourceLang;
                    if (verifiedSourceUrls.Count >= maxSourcesPerItem) break;
                }
                else
                {
                    verifiedSourceUrls.Add(BuildWebStreamSourceUrl(
                        embUrl,
                        emb.PageReferer,
                        emb.Label,
                        emb.Language,
                        emb.Quality,
                        site.DisplayName));
                    if (isLiveTv) break;
                }
            }

            // FAIL-CLOSED: Never add movie/episode/channel with 0 working verified videos!
            if (verifiedSourceUrls.Count == 0)
                return null;

            string displayName = item.Category == "Dizi" && item.Season > 0 && item.Episode > 0 && !item.Title.Contains("S0", StringComparison.OrdinalIgnoreCase)
                ? $"{(string.IsNullOrWhiteSpace(item.SeriesName) ? item.Title : item.SeriesName)} S{item.Season:D2}E{item.Episode:D2}"
                : item.Title;

            return new Channel
            {
                Id = ComputeDeterministicId($"{site.SiteId}:{item.PageUrl}"),
                Name = displayName,
                Url = string.Join(",", verifiedSourceUrls),
                LogoUrl = item.PosterUrl,
                ReleaseYear = item.ReleaseYear,
                Overview = item.Overview,
                Category = item.Category,
                GroupTitle = string.IsNullOrWhiteSpace(item.GroupLabel) ? $"{site.DisplayName} · {item.Category}" : item.GroupLabel,
                Language = chosenLang,
                SourceType = hasDirectMediaUrl ? "M3U" : "WEBSTREAM",
                PlaylistUrl = $"webstream://{site.SiteId}",
                HttpUserAgent = directUserAgent ?? "",
                HttpReferer = directReferer ?? "",
                HttpOrigin = directOrigin ?? "",
                HttpCookie = directCookie ?? "",
                IsVerified = verifyVideosLive,
                CreatedAt = DateTime.Now
            };
        }

        private static List<ExtractedEmbedCandidate> ExtractFilteredEmbeds(
            WebStreamingSiteProfile site,
            string html,
            string pageUrl)
        {
            var embeds = new List<ExtractedEmbedCandidate>();
            Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri);

            // Specialized SerenStream / AniWorld handler:
            // 1) Legacy <li data-lang-key="1|3">
            // 2) Modern #episode-links sections (<h5>Deutsch|GerSub|Englisch</h5> + <button data-play-url="/r?t=...">)
            if (site.AdapterKey == "de_serienstream")
            {
                foreach (Match li in SToHosterLiRegex.Matches(html))
                {
                    string langKey = li.Groups[1].Value;
                    if (langKey != "1" && langKey != "3") continue; // 1 = Deutsch, 3 = GerSub

                    var hrefM = Regex.Match(li.Groups[2].Value, @"href=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                    if (!hrefM.Success || pageUri == null) continue;
                    if (!Uri.TryCreate(pageUri, WebUtility.HtmlDecode(hrefM.Groups[1].Value), out var abs)) continue;

                    var hosterM = Regex.Match(li.Groups[2].Value, @"<h4[^>]*>([^<]+)</h4>", RegexOptions.IgnoreCase);
                    string hLabel = hosterM.Success ? hosterM.Groups[1].Value.Trim() : "Hoster";
                    string langTag = langKey == "1" ? "DE (GerDub)" : "DE (GerSub)";

                    embeds.Add(new ExtractedEmbedCandidate
                    {
                        EmbedUrl = abs.ToString(),
                        Label = $"{hLabel} · {langTag}",
                        Language = "de",
                        PageReferer = pageUrl
                    });
                }

                // Modern SerienStream & AniWorld layout: parse <h5> headings or data-track-key tokens inside #episode-links so Deutsch/GerSub (de, ja+de) are kept and Englisch is skipped!
                int epLinksIdx = html.IndexOf("id=\"episode-links\"", StringComparison.OrdinalIgnoreCase);
                if (epLinksIdx >= 0 && pageUri != null)
                {
                    string epSection = html.Substring(epLinksIdx, Math.Min(24000, html.Length - epLinksIdx));
                    string currentLang = "en";
                    foreach (Match tok in Regex.Matches(epSection, @"<h5[^>]*>([\s\S]{0,120}?)</h5>|data-track-key=[""']([^""']+)[""']|<button\b([^>]*data-play-url=[""']([^""']+)[""'][^>]*)>([\s\S]{0,300}?)</button>", RegexOptions.IgnoreCase))
                    {
                        if (tok.Groups[1].Success)
                        {
                            string hdr = WebUtility.HtmlDecode(Regex.Replace(tok.Groups[1].Value, "<.*?>", " ").Trim()).ToLowerInvariant();
                            if (hdr.Contains("deutsch") || hdr.Contains("gerdub") || hdr.Contains("gersub"))
                                currentLang = "de";
                            else
                                currentLang = "en";
                            continue;
                        }

                        if (tok.Groups[2].Success)
                        {
                            string track = tok.Groups[2].Value.Trim().ToLowerInvariant();
                            currentLang = (track == "de" || track.EndsWith("+de") || track.Contains("ger")) ? "de" : "en";
                            continue;
                        }

                        string btnAttrs = tok.Groups[3].Value;
                        var inlineTrackM = Regex.Match(btnAttrs, @"data-track-key=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                        string effLang = currentLang;
                        if (inlineTrackM.Success)
                        {
                            string itrack = inlineTrackM.Groups[1].Value.Trim().ToLowerInvariant();
                            effLang = (itrack == "de" || itrack.EndsWith("+de") || itrack.Contains("ger")) ? "de" : "en";
                        }

                        if (effLang != "de") continue;
                        string playRel = WebUtility.HtmlDecode(tok.Groups[4].Value.Trim());
                        if (!Uri.TryCreate(pageUri, playRel, out var abs)) continue;

                        var provM = Regex.Match(btnAttrs, @"data-provider-name=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                        string btnText = provM.Success
                            ? WebUtility.HtmlDecode(provM.Groups[1].Value.Trim())
                            : WebUtility.HtmlDecode(Regex.Replace(tok.Groups[5].Value, "<.*?>", " ").Trim());
                        btnText = Regex.Replace(btnText, @"\s+", " ").Trim();
                        embeds.Add(new ExtractedEmbedCandidate
                        {
                            EmbedUrl = abs.ToString(),
                            Label = string.IsNullOrWhiteSpace(btnText) ? "DE Hoster" : $"{btnText} · DE",
                            Language = "de",
                            PageReferer = pageUrl
                        });
                    }
                }

                if (embeds.Count > 0)
                {
                    return embeds
                        .GroupBy(e => e.EmbedUrl, StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.First())
                        .ToList();
                }

                // If SerienStream page had #episode-links with ONLY Englisch (no Deutsch/GerSub), do NOT fall back to generic player-iframe!
                if (epLinksIdx >= 0) return embeds;
            }

            if (site.AdapterKey == "tr_diziyou")
            {
                var rawEmbeds = UniversalHosterResolver.ExtractEmbedsFromWatchHtml(html, pageUrl, site.DefaultLanguage);
                foreach (var e in rawEmbeds)
                {
                    e.Language = "tr";
                    if (html.Contains("Türkçe Dublaj", StringComparison.OrdinalIgnoreCase) || html.Contains("Dublaj", StringComparison.OrdinalIgnoreCase))
                    {
                        e.Label = e.Label.Contains("Dublaj") ? e.Label : $"{e.Label} · Türkçe Dublaj";
                    }
                    else
                    {
                        e.Label = $"{e.Label} · Türkçe Altyazı";
                    }
                    embeds.Add(e);
                }
                if (embeds.Count > 0)
                {
                    return embeds
                        .GroupBy(e => e.EmbedUrl, StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.First())
                        .OrderByDescending(e => e.Label.Contains("Dublaj", StringComparison.OrdinalIgnoreCase) ? 4 : 3)
                        .ToList();
                }
            }

            embeds.AddRange(UniversalHosterResolver.ExtractEmbedsFromWatchHtml(html, pageUrl, site.DefaultLanguage));

            // Rank Turkish > German > direct HLS > others
            return embeds
                .GroupBy(e => e.EmbedUrl, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderByDescending(e => e.Language == "tr" ? 3 : (e.Language == "de" ? 2 : 1))
                .ThenByDescending(e => e.EmbedUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ? 2 : 1)
                .ToList();
        }

        private static List<DiscoveredWebPageItem> ExtractEpisodeLinksFromSeriesPage(
            WebStreamingSiteProfile site,
            string seriesPageUrl,
            string html,
            string seriesTitle)
        {
            var list = new List<DiscoveredWebPageItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!Uri.TryCreate(seriesPageUrl, UriKind.Absolute, out var baseUri)) return list;

            var regex = site.AdapterKey == "de_serienstream" ? SToEpisodeRegex : GenericEpisodeHrefRegex;
            foreach (Match m in regex.Matches(html))
            {
                string rawHref = WebUtility.HtmlDecode(m.Groups[1].Value.Trim());
                if (!Uri.TryCreate(baseUri, rawHref, out var absUri)) continue;
                string abs = absUri.GetLeftPart(UriPartial.Path);
                if (!seen.Add(abs)) continue;

                var item = SmartSiteAnalyzerAi.ClassifyItemHeuristically(seriesTitle, abs, m.Groups[2].Value, "TVEpisode", "Dizi", site.DefaultLanguage);
                item.SeriesName = seriesTitle;
                item.Category = "Dizi";
                item.GroupLabel = $"{site.DisplayName} · Dizi";
                list.Add(item);
            }

            return list;
        }

        private static bool IsLikelyDetailPath(string path, string adapterKey)
        {
            if (string.IsNullOrWhiteSpace(path) || path == "/") return false;
            string p = path.ToLowerInvariant().TrimEnd('/');
            if (p.Length < 4) return false;

            if (p.StartsWith("/wp-") || p.StartsWith("/category/") || p.StartsWith("/kategori/") ||
                p.StartsWith("/genre/") || p.StartsWith("/tur/") || p.StartsWith("/tag/") ||
                p.StartsWith("/etiket/") || p.StartsWith("/oyuncu") || p.StartsWith("/aktor") ||
                p.StartsWith("/aktris") || p.StartsWith("/schauspieler") || p.StartsWith("/ulke") ||
                p.StartsWith("/yil/") || p.StartsWith("/yillar") || p.StartsWith("/year/") ||
                p.StartsWith("/page/") || p.StartsWith("/sayfa/") || p.StartsWith("/letters/") ||
                p.StartsWith("/letter/") || p.StartsWith("/lang/") || p.StartsWith("/katalog/") ||
                p.StartsWith("/search/") || p.StartsWith("/arama") || p.StartsWith("/yakinda") ||
                p.StartsWith("/iletisim") || p.StartsWith("/dmca") || p.StartsWith("/account") ||
                p.StartsWith("/support") || p.StartsWith("/login") || p.StartsWith("/registrierung") ||
                p.StartsWith("/kayit") || p.StartsWith("/giris") || p.StartsWith("/hakkimizda") ||
                p.StartsWith("/kurumsal") || p.StartsWith("/gizlilik") || p.StartsWith("/privacy") ||
                p.StartsWith("/terms") || p.StartsWith("/imprint") || p.StartsWith("/contact") ||
                p.StartsWith("/sport/") || p.StartsWith("/sayfalar/") || p.StartsWith("/uye") || p.StartsWith("/feed") ||
                p.StartsWith("/comments") || p.StartsWith("/cdn-cgi"))
                return false;

            if (p.EndsWith(".css") || p.EndsWith(".js") || p.EndsWith(".png") || p.EndsWith(".jpg") || p.EndsWith(".webp") || p.EndsWith(".svg"))
                return false;

            // Reject top-level archive/navigation/legal hub slugs so crawler slots go to real titles
            if (p is "/kesfet" or "/trend" or "/dublaj" or "/altyazili" or "/turkce-dublaj" or "/turkce-altyazili"
                or "/filmler" or "/diziler" or "/yabanci-filmler" or "/yerli-filmler" or "/yabanci-film-izle"
                or "/sinemalar" or "/yeni-filmler" or "/canli-hd-tv" or "/kanallar" or "/canli-tv" or "/ulkeler" or "/aktorler" or "/aktristler"
                or "/film-turleri" or "/film-istekleri" or "/ne-izlesek" or "/sss" or "/oneriler" or "/hata-bildir"
                or "/kullanim-kosullari" or "/cerezler" or "/imdb-7" or "/dizi-arsivi" or "/movies" or "/popular"
                or "/films" or "/serials" or "/serien" or "/serien/view" or "/movies/new" or "/movies/top"
                or "/animes" or "/beliebte-serien" or "/beliebte-animes" or "/serienkalender" or "/serienwuensche"
                or "/animekalender" or "/animewuensche" or "/random" or "/faqs" or "/anleitung" or "/sammlungen"
                or "/neue-episoden" or "/dns-sperre.html" or "/kinofilme-online" or "/serienstream-deutsch"
                or "/aktuelle-kinofilme-im-kino" or "/demnachst" or "/action" or "/abenteuer" or "/animation"
                or "/biographie" or "/dokumentation" or "/drama" or "/familie" or "/fantasy" or "/historien"
                or "/horror" or "/komodie" or "/krieg" or "/krimi" or "/musikfilme" or "/romantik" or "/scifi"
                or "/sport" or "/thriller" or "/western" or "/zeichentrick" or "/mystery" or "/sci-fi"
                or "/erotikfilme" or "/lastnews" or "/documentary" or "/beliebte-filme" or "/uye-ol" or "/sifremi-unuttum"
                or "/sitene-tv-ekle" or "/uygulamalar" or "/rastgele" or "/tutorials.html" or "/top100.html"
                or "/top-100-filme-und-serien.html" or "/sichere-dns-server.html" or "/deutsche-tv-live-stream.html"
                or "/das-erste-live-stream.html" or "/disclaimer-kinoger.html" or "/dmca-ganzerfilm.html")
                return false;

            if (adapterKey == "de_serienstream")
            {
                return p.Contains("/serie/", StringComparison.OrdinalIgnoreCase) ||
                       p.Contains("/anime/", StringComparison.OrdinalIgnoreCase);
            }

            if (adapterKey == "de_kinoger")
            {
                return p.StartsWith("/stream/", StringComparison.OrdinalIgnoreCase) &&
                       p.Length > 10 &&
                       !p.Contains("dns-sperre", StringComparison.OrdinalIgnoreCase);
            }

            return true;
        }

        private static string ExtractTitle(string innerHtml, string pathFallback)
        {
            if (!string.IsNullOrWhiteSpace(innerHtml))
            {
                var altM = Regex.Match(innerHtml, @"(?:title|alt)=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                if (altM.Success)
                {
                    string t = SmartSiteAnalyzerAi.CleanDisplayTitle(altM.Groups[1].Value);
                    if (t.Length >= 2) return t;
                }
                var hM = Regex.Match(innerHtml, @"<(?:h[1-6]|div|span)[^>]*class=[""'][^""']*title[^""']*[""'][^>]*>([\s\S]{1,120}?)</(?:h[1-6]|div|span)>", RegexOptions.IgnoreCase);
                if (hM.Success)
                {
                    string t = SmartSiteAnalyzerAi.CleanDisplayTitle(hM.Groups[1].Value);
                    if (t.Length >= 2 && t.Length <= 100) return t;
                }
                string plain = WebUtility.HtmlDecode(Regex.Replace(innerHtml, "<.*?>", " ").Trim());
                plain = Regex.Replace(plain, @"\s+", " ").Trim();
                if (plain.Length >= 2 && plain.Length <= 100) return SmartSiteAnalyzerAi.CleanDisplayTitle(plain);
            }

            string slug = pathFallback.Trim('/').Split('/').LastOrDefault() ?? "";
            slug = Regex.Replace(slug, @"\.html?$", "", RegexOptions.IgnoreCase);
            slug = Regex.Replace(slug, @"^\d+-", "");
            slug = Regex.Replace(slug, @"-stream(?:-deutsch-kostenlos(?:-hd-online)?)?$", "", RegexOptions.IgnoreCase);
            slug = slug.Replace('-', ' ').Replace('_', ' ');
            return SmartSiteAnalyzerAi.CleanDisplayTitle(slug);
        }

        private static bool LooksLikeCloudflareChallenge(string html)
        {
            if (string.IsNullOrWhiteSpace(html)) return true;
            return CloudflareBrowserSolver.IsCloudflareOrBotChallenge(html);
        }

        private static Dictionary<string, string> ParseQueryString(string query)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string k = Uri.UnescapeDataString(part.Substring(0, eq).Replace('+', ' '));
                string v = Uri.UnescapeDataString(part.Substring(eq + 1).Replace('+', ' '));
                dict[k] = v;
            }
            return dict;
        }

        private static string ComputeDeterministicId(string key)
        {
            byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(key));
            return "web_" + Convert.ToHexString(hash).ToLowerInvariant();
        }
    }
}
