using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StreamMesh.Core.Media.Web;
using StreamMesh.Core.Network;
using StreamMesh.Core.Plugins;
using StreamMesh.Core.Utils;
using StreamMesh.Models;

namespace StreamMesh.Core.Media
{
    public enum GeilUrlKind
    {
        None,
        Live,
        Movie,
        SeriesEpisode,
        VodSource
    }

    public class GeilUrlInfo
    {
        public GeilUrlKind Kind { get; set; } = GeilUrlKind.None;
        public string LiveId { get; set; } = "";
        public string LiveName { get; set; } = "";
        public string TmdbId { get; set; } = "";
        public int Season { get; set; }
        public int Episode { get; set; }
        public string EmbedUrl { get; set; } = "";
        public string SourceLabel { get; set; } = "";
        public string SourceLanguage { get; set; } = "";
        public string SourceQuality { get; set; } = "";
        public string MediaType { get; set; } = ""; // "video" or "series"
    }

    public class GeilVodSourceItem
    {
        public string EmbedUrl { get; set; } = "";
        public string Name { get; set; } = "";
        public string Quality { get; set; } = "";
        public List<string> Languages { get; set; } = new();
        public string PrimaryLanguage => Languages.FirstOrDefault() ?? "und";

        public string DisplayLabel
        {
            get
            {
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(Name)) parts.Add(Name.Trim());
                else parts.Add("GEIL.TO");

                if (Languages.Count > 0)
                    parts.Add(string.Join("/", Languages.Select(l => l.ToUpperInvariant())));
                if (!string.IsNullOrWhiteSpace(Quality))
                    parts.Add(Quality.Trim());

                return string.Join(" · ", parts);
            }
        }
    }

    public class GeilResolvedStream
    {
        public bool Success { get; set; }
        public string Url { get; set; } = "";
        public string Format { get; set; } = "";
        public bool IsLive { get; set; }
        public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string ErrorMessage { get; set; } = "";
    }

    public class GeilSubtitleItem
    {
        public string Url { get; set; } = "";
        public string Language { get; set; } = "und";
        public string Format { get; set; } = "srt";
        public string Name { get; set; } = "";
        public string LocalFilePath { get; set; } = "";

        public bool IsTurkish =>
            string.Equals(Language, "tr", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Language, "tur", StringComparison.OrdinalIgnoreCase) ||
            (Name ?? "").Contains("türk", StringComparison.OrdinalIgnoreCase) ||
            (Name ?? "").Contains("turk", StringComparison.OrdinalIgnoreCase);

        public string DisplayTitle
        {
            get
            {
                string langName = Channel.GetLanguageDisplayName(Language);
                string tag = IsTurkish ? "🇹🇷 " : "";
                if (!string.IsNullOrWhiteSpace(Name))
                    return $"{tag}GEIL.TO · {langName} ({Name.Trim()})";
                return $"{tag}GEIL.TO · {langName}";
            }
        }
    }

    public class GeilLiveLanguageFilter
    {
        public bool IncludeAll { get; set; } = true;
        public HashSet<string> AllowedTags { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> AllowedIsoCodes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string SummaryText { get; set; } = "Tümü";
    }

    public class GeilSyncSummary
    {
        public int LiveCount { get; set; }
        public int MovieCount { get; set; }
        public int SeriesCount { get; set; }
        public int EpisodeCount { get; set; }
        public int RemovedLiveCount { get; set; }
        public string MirrorUsed { get; set; } = "https://geil.to";
    }

    public class GeilToService
    {
        private static readonly Lazy<GeilToService> _lazy = new(() => new GeilToService());
        public static GeilToService Instance => _lazy.Value;

        public const string TmdbAddonBase = "https://www.mhub.mx/tmdb";
        private static readonly string[] DefaultMirrors = { "https://geil.to", "https://geil.app", "https://geil.win" };

        private static readonly HttpClient _handshakeClient;
        private static readonly HttpClient _handshakeNoRedirectClient;

        private readonly SemaphoreSlim _liveCacheLock = new(1, 1);
        private List<Channel> _cachedLiveChannels = new();
        private DateTime _liveCacheExpiresAt = DateTime.MinValue;
        private string? _lastHealthyMirror;
        private DateTime _lastHealthyMirrorUntilUtc = DateTime.MinValue;

        private readonly ConcurrentDictionary<string, (List<GeilVodSourceItem> Items, DateTime ExpiresAt)> _vodSourcesCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (List<GeilSubtitleItem> Items, DateTime ExpiresAt)> _subtitleCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (GeilResolvedStream Stream, DateTime ExpiresAt)> _resolvedVodCache = new(StringComparer.OrdinalIgnoreCase);

        static GeilToService()
        {
            var followCookies = new CookieContainer();
            var followHandler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 8,
                UseCookies = true,
                CookieContainer = followCookies
            };
            _handshakeClient = new HttpClient(followHandler) { Timeout = TimeSpan.FromSeconds(12) };

            var noRedirectCookies = new CookieContainer();
            var noRedirectHandler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                AllowAutoRedirect = false,
                UseCookies = true,
                CookieContainer = noRedirectCookies
            };
            _handshakeNoRedirectClient = new HttpClient(noRedirectHandler) { Timeout = TimeSpan.FromSeconds(12) };
        }

        public void InvalidateVodEmbedCache(string? embedUrl)
        {
            if (string.IsNullOrWhiteSpace(embedUrl)) return;
            _resolvedVodCache.TryRemove(embedUrl.Trim(), out _);
        }

        private GeilToService() { }

        #region Canonical URL Helpers

        public static bool IsGeilUrl(string? url)
        {
            return !string.IsNullOrWhiteSpace(url) &&
                   url.TrimStart().StartsWith("geil://", StringComparison.OrdinalIgnoreCase);
        }

        public static string NormalizeTmdbId(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();
            if (s.StartsWith("tmdb:", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(5);
            return s.Trim();
        }

        public static string BuildLiveUrl(string liveId, string? name)
        {
            string safeId = Uri.EscapeDataString((liveId ?? "").Trim());
            string safeName = Uri.EscapeDataString((name ?? "").Trim());
            return string.IsNullOrEmpty(safeName)
                ? $"geil://live/{safeId}"
                : $"geil://live/{safeId}?name={safeName}";
        }

        public static string BuildMovieUrl(string tmdbId)
        {
            return $"geil://movie/tmdb:{Uri.EscapeDataString(NormalizeTmdbId(tmdbId))}";
        }

        public static string BuildSeriesEpisodeUrl(string tmdbId, int season, int episode)
        {
            return $"geil://series/tmdb:{Uri.EscapeDataString(NormalizeTmdbId(tmdbId))}/{season}/{episode}";
        }

        public static string BuildVodSourceCandidateUrl(
            string embedUrl,
            string label,
            string language,
            string quality,
            string mediaType,
            string tmdbId,
            int? season = null,
            int? episode = null)
        {
            var qs = new List<string>
            {
                $"u={Uri.EscapeDataString(embedUrl ?? "")}",
                $"name={Uri.EscapeDataString(label ?? "GEIL.TO")}",
                $"lang={Uri.EscapeDataString(language ?? "und")}",
                $"q={Uri.EscapeDataString(quality ?? "")}",
                $"type={Uri.EscapeDataString(mediaType ?? "video")}",
                $"tmdb={Uri.EscapeDataString(NormalizeTmdbId(tmdbId))}"
            };
            if (season.HasValue && season.Value > 0) qs.Add($"s={season.Value}");
            if (episode.HasValue && episode.Value > 0) qs.Add($"e={episode.Value}");
            return "geil://vodsrc?" + string.Join("&", qs);
        }

        public static bool TryParseGeilUrl(string? url, out GeilUrlInfo info)
        {
            info = new GeilUrlInfo();
            if (string.IsNullOrWhiteSpace(url)) return false;
            string trimmed = url.Trim();
            if (!trimmed.StartsWith("geil://", StringComparison.OrdinalIgnoreCase)) return false;

            try
            {
                string withoutScheme = trimmed.Substring("geil://".Length);
                string query = "";
                int qIdx = withoutScheme.IndexOf('?');
                if (qIdx >= 0)
                {
                    query = withoutScheme.Substring(qIdx + 1);
                    withoutScheme = withoutScheme.Substring(0, qIdx);
                }

                var queryMap = ParseQueryString(query);
                var segments = withoutScheme.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length == 0) return false;

                string kind = segments[0].ToLowerInvariant();
                if (kind == "live" && segments.Length >= 2)
                {
                    info.Kind = GeilUrlKind.Live;
                    info.LiveId = Uri.UnescapeDataString(segments[1]);
                    info.LiveName = queryMap.TryGetValue("name", out var n) ? n : info.LiveId;
                    return !string.IsNullOrWhiteSpace(info.LiveId);
                }
                if (kind == "movie" && segments.Length >= 2)
                {
                    info.Kind = GeilUrlKind.Movie;
                    info.TmdbId = NormalizeTmdbId(Uri.UnescapeDataString(segments[1]));
                    info.MediaType = "video";
                    return !string.IsNullOrWhiteSpace(info.TmdbId);
                }
                if (kind == "series" && segments.Length >= 4)
                {
                    info.Kind = GeilUrlKind.SeriesEpisode;
                    info.TmdbId = NormalizeTmdbId(Uri.UnescapeDataString(segments[1]));
                    info.MediaType = "series";
                    if (int.TryParse(segments[2], out int s) && int.TryParse(segments[3], out int e))
                    {
                        info.Season = s;
                        info.Episode = e;
                        return !string.IsNullOrWhiteSpace(info.TmdbId);
                    }
                    return false;
                }
                if (kind == "vodsrc")
                {
                    info.Kind = GeilUrlKind.VodSource;
                    info.EmbedUrl = queryMap.TryGetValue("u", out var u) ? u : "";
                    info.SourceLabel = queryMap.TryGetValue("name", out var lbl) ? lbl : "GEIL.TO";
                    info.SourceLanguage = queryMap.TryGetValue("lang", out var lg) ? lg : "und";
                    info.SourceQuality = queryMap.TryGetValue("q", out var q) ? q : "";
                    info.MediaType = queryMap.TryGetValue("type", out var t) ? t : "video";
                    info.TmdbId = queryMap.TryGetValue("tmdb", out var tid) ? NormalizeTmdbId(tid) : "";
                    if (queryMap.TryGetValue("s", out var sv) && int.TryParse(sv, out int sn)) info.Season = sn;
                    if (queryMap.TryGetValue("e", out var ev) && int.TryParse(ev, out int en)) info.Episode = en;
                    return !string.IsNullOrWhiteSpace(info.EmbedUrl);
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[GeilToService] URL parse error ({url}): {ex.Message}");
            }

            return false;
        }

        private static Dictionary<string, string> ParseQueryString(string query)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(query)) return dict;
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
            return "geil_" + Convert.ToHexString(hash).ToLowerInvariant();
        }

        #endregion

        #region Plugin Settings & Mirror Management

        private GeilToPlugin? GetPlugin() => PluginManager.Instance.GetPluginById("geil_to_provider") as GeilToPlugin;

        public List<string> GetMirrors()
        {
            var plugin = GetPlugin();
            string raw = plugin?.GetString("MirrorDomains", "https://geil.to, https://geil.app, https://geil.win")
                         ?? "https://geil.to, https://geil.app, https://geil.win";

            var list = new List<string>();
            foreach (var part in raw.Split(new[] { ',', ';', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = part.Trim().TrimEnd('/');
                if (string.IsNullOrWhiteSpace(trimmed)) continue;
                if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    trimmed = "https://" + trimmed;
                }
                if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    list.Add(trimmed);
            }

            foreach (var def in DefaultMirrors)
            {
                if (!list.Contains(def, StringComparer.OrdinalIgnoreCase))
                    list.Add(def);
            }
            return list;
        }

        public string GetLanguagePreference()
        {
            return GetPlugin()?.GetString("LanguagePreference", "Tümü (TR Altyazı Öncelikli)")
                   ?? "Tümü (TR Altyazı Öncelikli)";
        }

        public bool IsAutoTurkishSubtitleEnabled()
        {
            return GetPlugin()?.GetBool("AutoTurkishSubtitle", true) ?? true;
        }

        public bool IsGlobalSearchEnabled()
        {
            var p = GetPlugin();
            if (p != null && !p.IsEnabled) return false;
            return p?.GetBool("IncludeInGlobalSearch", true) ?? true;
        }

        private async Task<(string Body, string Mirror)> GetJsonFromMirrorsAsync(string relativePath, CancellationToken ct, int timeoutSec = 4)
        {
            var mirrors = GetMirrors();
            string? cached = _lastHealthyMirror;
            if (!string.IsNullOrEmpty(cached) && DateTime.UtcNow < _lastHealthyMirrorUntilUtc &&
                mirrors.RemoveAll(m => string.Equals(m, cached, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                mirrors.Insert(0, cached);
            }

            Exception? lastEx = null;
            string rel = relativePath.StartsWith("/") ? relativePath : "/" + relativePath;

            foreach (var mirror in mirrors)
            {
                ct.ThrowIfCancellationRequested();
                string url = mirror + rel;
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.TryAddWithoutValidation("Accept", "application/json");
                    req.Headers.TryAddWithoutValidation("Referer", mirror + "/");
                    req.Headers.TryAddWithoutValidation("Origin", mirror);

                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

                    using var resp = await MediaHttpClient.Client.SendAsync(req, cts.Token).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        if (string.Equals(_lastHealthyMirror, mirror, StringComparison.OrdinalIgnoreCase))
                            _lastHealthyMirror = null;
                        lastEx = new HttpRequestException($"HTTP {(int)resp.StatusCode} ({mirror})");
                        continue;
                    }

                    string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        _lastHealthyMirror = mirror;
                        _lastHealthyMirrorUntilUtc = DateTime.UtcNow.AddSeconds(60);
                        return (body, mirror);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (string.Equals(_lastHealthyMirror, mirror, StringComparison.OrdinalIgnoreCase))
                        _lastHealthyMirror = null;
                    lastEx = ex;
                    LogService.LogWarning($"[GeilToService] Mirror failed ({url}): {ex.Message}");
                }
            }

            throw lastEx ?? new HttpRequestException("Tüm GEIL.TO ayna sunucularına ulaşılamadı.");
        }

        private async Task<string> GetJsonAbsoluteAsync(string url, CancellationToken ct, int timeoutSec = 15)
        {
            const int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("Accept", "application/json");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                using var resp = await MediaHttpClient.Client.SendAsync(req, cts.Token).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.TooManyRequests && attempt < maxAttempts)
                {
                    TimeSpan delay = TimeSpan.FromMilliseconds(1500 * attempt);
                    if (resp.Headers.RetryAfter?.Delta is TimeSpan delta && delta > TimeSpan.Zero)
                    {
                        delay = delta > TimeSpan.FromSeconds(12) ? TimeSpan.FromSeconds(12) : delta;
                    }
                    else if (resp.Headers.RetryAfter?.Date is DateTimeOffset retryDate)
                    {
                        var diff = retryDate - DateTimeOffset.UtcNow;
                        if (diff > TimeSpan.Zero)
                            delay = diff > TimeSpan.FromSeconds(12) ? TimeSpan.FromSeconds(12) : diff;
                    }

                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    continue;
                }

                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            }

            throw new HttpRequestException("Rate limit exceeded (429 Too Many Requests).", null, HttpStatusCode.TooManyRequests);
        }

        #endregion

        #region Catalog Fetching (Live TV, TMDB Movies & Series)

        public async Task<(List<Channel> Channels, string MirrorUsed)> FetchLiveChannelsAsync(
            int maxPages = 150,
            GeilLiveLanguageFilter? languageFilter = null,
            Action<string>? onProgress = null,
            CancellationToken ct = default)
        {
            var result = new List<Channel>();
            var allScanned = new List<Channel>();
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? cursor = null;
            string mirrorUsed = "https://geil.to";
            bool filterActive = languageFilter != null && !languageFilter.IncludeAll;

            for (int page = 1; page <= maxPages; page++)
            {
                ct.ThrowIfCancellationRequested();
                string rel = string.IsNullOrEmpty(cursor)
                    ? "/live/catalog/live/channels.json"
                    : $"/live/catalog/live/channels.json?cursor={Uri.EscapeDataString(cursor)}";

                onProgress?.Invoke(filterActive
                    ? $"Canlı TV taranıyor (Sayfa {page}, eşleşen: {result.Count:N0})..."
                    : $"Canlı TV kataloğu alınıyor (Sayfa {page}, {result.Count:N0} kanal)...");

                var (json, mirror) = await GetJsonFromMirrorsAsync(rel, ct, 8).ConfigureAwait(false);
                mirrorUsed = mirror;

                var root = JObject.Parse(json);
                if (root["items"] is not JArray items || items.Count == 0)
                    break;

                foreach (var token in items.OfType<JObject>())
                {
                    string rawId = token["id"]?.ToString()?.Trim() ?? "";
                    string rawName = token["name"]?.ToString()?.Trim() ?? "";
                    if (string.IsNullOrEmpty(rawId) && string.IsNullOrEmpty(rawName)) continue;
                    if (string.IsNullOrEmpty(rawId)) rawId = rawName;
                    if (string.IsNullOrEmpty(rawName)) rawName = rawId;
                    if (!seenIds.Add(rawId)) continue;

                    var tags = (token["tags"] as JArray)?.Select(t => t.ToString().Trim()).Where(t => !string.IsNullOrEmpty(t)).ToList()
                               ?? new List<string>();
                    string primaryTag = tags.FirstOrDefault() ?? "Genel";
                    string tvgId = token["ids"]?["tvg"]?.ToString()?.Trim() ?? "";
                    string poster = token["images"]?["poster"]?.ToString()?.Trim()
                                    ?? token["images"]?["logo"]?.ToString()?.Trim()
                                    ?? "";

                    string tagLang = InferLanguageFromTag(primaryTag);
                    string inferredLang = !string.IsNullOrEmpty(tagLang) && tagLang != "und"
                        ? tagLang
                        : InferLanguageFromTagAndName(primaryTag, rawName);

                    var ch = new Channel
                    {
                        Id = ComputeDeterministicId("live:" + rawId),
                        Name = rawName,
                        Url = BuildLiveUrl(rawId, rawName),
                        LogoUrl = poster,
                        Category = "TV",
                        GroupTitle = $"GEIL.TO · {primaryTag}",
                        Language = inferredLang,
                        SourceType = "GEILTO",
                        PlaylistUrl = "geil://live",
                        EpgId = tvgId,
                        CreatedAt = DateTime.Now
                    };
                    allScanned.Add(ch);

                    if (!filterActive || MatchesLiveLanguageFilter(tags, inferredLang, languageFilter!))
                    {
                        result.Add(ch);
                    }
                }

                string? nextCursor = root["nextCursor"]?.ToString()?.Trim();
                if (string.IsNullOrEmpty(nextCursor) || !seenCursors.Add(nextCursor))
                    break;

                cursor = nextCursor;
            }

            // Keep full scanned live catalog cached for fast offline global search fallback
            await _liveCacheLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (allScanned.Count > 0)
                {
                    _cachedLiveChannels = allScanned;
                    _liveCacheExpiresAt = DateTime.UtcNow.AddMinutes(20);
                }
            }
            finally { _liveCacheLock.Release(); }

            return (result, mirrorUsed);
        }

        private static bool MatchesLiveLanguageFilter(List<string> tags, string inferredLang, GeilLiveLanguageFilter filter)
        {
            if (filter.IncludeAll) return true;

            foreach (var tag in tags)
            {
                if (string.IsNullOrWhiteSpace(tag)) continue;

                if (filter.AllowedTags.Contains(tag))
                    return true;

                foreach (var allowed in filter.AllowedTags)
                {
                    if (allowed.Length >= 4 && tag.Contains(allowed, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                string tagIso = InferLanguageFromTag(tag);
                if (!string.IsNullOrEmpty(tagIso) && tagIso != "und" && filter.AllowedIsoCodes.Contains(tagIso))
                    return true;
            }

            if (!string.IsNullOrEmpty(inferredLang) && inferredLang != "und" && filter.AllowedIsoCodes.Contains(inferredLang))
                return true;

            return false;
        }

        public async Task<List<Channel>> FetchVodMoviesAsync(
            int maxPages = 500,
            Action<string>? onProgress = null,
            CancellationToken ct = default)
        {
            var movies = new List<Channel>();
            var seenTmdb = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? cursor = null;
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);

            int safePages = maxPages <= 0 ? 9999 : Math.Clamp(maxPages, 1, 2000);
            for (int page = 1; page <= safePages; page++)
            {
                ct.ThrowIfCancellationRequested();
                string url = string.IsNullOrEmpty(cursor)
                    ? $"{TmdbAddonBase}/catalog/video/movie.json"
                    : $"{TmdbAddonBase}/catalog/video/movie.json?cursor={Uri.EscapeDataString(cursor)}";

                onProgress?.Invoke($"Film kataloğu çekiliyor (Sayfa {page}, toplam: {movies.Count:N0})...");
                string json = await GetJsonAbsoluteAsync(url, ct, 18).ConfigureAwait(false);
                var root = JObject.Parse(json);
                if (root["items"] is not JArray items || items.Count == 0)
                    break;

                int addedInPage = 0;
                foreach (var obj in items.OfType<JObject>())
                {
                    var ch = MapTmdbMovieObjectToChannel(obj);
                    if (ch == null) continue;
                    if (!seenTmdb.Add(ch.Url)) continue;
                    movies.Add(ch);
                    addedInPage++;
                }

                string? nextCursor = root["nextCursor"]?.ToString()?.Trim();
                if (string.IsNullOrEmpty(nextCursor) || !seenCursors.Add(nextCursor) || addedInPage == 0)
                    break;

                cursor = nextCursor;
            }

            return movies;
        }

        public async Task<(List<Channel> EpisodeChannels, int SeriesCount)> FetchVodSeriesWithEpisodesAsync(
            int maxSeriesPages = 200,
            int maxSeriesDetails = 2000,
            Action<string>? onProgress = null,
            CancellationToken ct = default)
        {
            var seriesStubs = new List<JObject>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;

            int safePages = maxSeriesPages <= 0 ? 9999 : Math.Clamp(maxSeriesPages, 1, 2000);
            int safeDetails = maxSeriesDetails <= 0 ? 9999 : Math.Clamp(maxSeriesDetails, 1, 5000);

            for (int page = 1; page <= safePages && seriesStubs.Count < safeDetails; page++)
            {
                ct.ThrowIfCancellationRequested();
                string url = string.IsNullOrEmpty(cursor)
                    ? $"{TmdbAddonBase}/catalog/series/series.json"
                    : $"{TmdbAddonBase}/catalog/series/series.json?cursor={Uri.EscapeDataString(cursor)}";

                onProgress?.Invoke($"Dizi listesi çekiliyor (Sayfa {page}, bulunan dizi: {seriesStubs.Count:N0})...");
                string json = await GetJsonAbsoluteAsync(url, ct, 18).ConfigureAwait(false);
                var root = JObject.Parse(json);
                if (root["items"] is not JArray items || items.Count == 0)
                    break;

                int addedInPage = 0;
                foreach (var obj in items.OfType<JObject>())
                {
                    string tid = NormalizeTmdbId(obj["id"]?.ToString());
                    if (string.IsNullOrEmpty(tid) || !seenIds.Add(tid)) continue;
                    seriesStubs.Add(obj);
                    addedInPage++;
                    if (seriesStubs.Count >= safeDetails) break;
                }

                string? nextCursor = root["nextCursor"]?.ToString()?.Trim();
                if (string.IsNullOrEmpty(nextCursor) || !seenCursors.Add(nextCursor) || addedInPage == 0)
                    break;

                cursor = nextCursor;
            }

            var allEpisodes = new ConcurrentBag<Channel>();
            int processedSeries = 0;
            int skippedRateLimit = 0;
            int consecutive429 = 0;
            int logged429Warnings = 0;
            long cooldownUntilTicks = 0;
            int rateLimitTripped = 0;
            int totalSeries = seriesStubs.Count;
            using var gate = new SemaphoreSlim(2, 2);
            using var rateLimitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var effectiveCt = rateLimitCts.Token;

            var tasks = seriesStubs.Select(async stub =>
            {
                try
                {
                    await gate.WaitAsync(effectiveCt).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) throw;
                    Interlocked.Increment(ref skippedRateLimit);
                    return;
                }
                try
                {
                    effectiveCt.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref rateLimitTripped) == 1)
                    {
                        Interlocked.Increment(ref skippedRateLimit);
                        return;
                    }

                    long waitTicks = Interlocked.Read(ref cooldownUntilTicks) - DateTime.UtcNow.Ticks;
                    if (waitTicks > 0)
                    {
                        await Task.Delay(TimeSpan.FromTicks(waitTicks), effectiveCt).ConfigureAwait(false);
                    }

                    await Task.Delay(120, effectiveCt).ConfigureAwait(false);

                    string tid = NormalizeTmdbId(stub["id"]?.ToString());
                    var eps = await GetSeriesEpisodeChannelsAsync(tid, stub, effectiveCt).ConfigureAwait(false);
                    Interlocked.Exchange(ref consecutive429, 0);
                    foreach (var ep in eps) allEpisodes.Add(ep);
                    int done = Interlocked.Increment(ref processedSeries);
                    if (done % 3 == 0 || done == totalSeries)
                        onProgress?.Invoke($"Dizi bölümleri çözümleniyor ({done}/{totalSeries})...");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (rateLimitCts.IsCancellationRequested)
                {
                    Interlocked.Increment(ref skippedRateLimit);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    int hits = Interlocked.Increment(ref consecutive429);
                    Interlocked.Increment(ref skippedRateLimit);
                    long nextCooldown = DateTime.UtcNow.AddSeconds(Math.Min(6, 2 + hits)).Ticks;
                    Interlocked.Exchange(ref cooldownUntilTicks, nextCooldown);

                    if (Interlocked.Increment(ref logged429Warnings) <= 3)
                    {
                        LogService.LogWarning($"[GeilToService] Sunucu hız limiti (429), bekleme uygulanıyor ({hits}/6).");
                    }

                    if (hits >= 6 && Interlocked.Exchange(ref rateLimitTripped, 1) == 0)
                    {
                        try { rateLimitCts.Cancel(); } catch { }
                    }
                }
                catch (Exception ex)
                {
                    LogService.LogWarning($"[GeilToService] Series detail fetch skipped: {ex.Message}");
                }
                finally { gate.Release(); }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
            if (skippedRateLimit > 0)
            {
                LogService.LogWarning($"[GeilToService] Hız limiti (429) nedeniyle {skippedRateLimit}/{totalSeries} dizi detayı bu turda atlandı.");
            }
            var ordered = allEpisodes
                .OrderBy(e => e.SeriesBaseName)
                .ThenBy(e => e.SeasonNumber)
                .ThenBy(e => e.EpisodeNumber)
                .ToList();

            return (ordered, processedSeries);
        }

        public async Task<List<Channel>> GetSeriesEpisodeChannelsAsync(
            string tmdbId,
            JObject? catalogStub = null,
            CancellationToken ct = default)
        {
            string cleanId = NormalizeTmdbId(tmdbId);
            if (string.IsNullOrEmpty(cleanId)) return new List<Channel>();

            string detailUrl = $"{TmdbAddonBase}/item/series/tmdb:{Uri.EscapeDataString(cleanId)}.json";
            string json = await GetJsonAbsoluteAsync(detailUrl, ct, 18).ConfigureAwait(false);
            var root = JObject.Parse(json);
            var itemObj = (root["item"] as JObject) ?? root;

            string seriesName = itemObj["name"]?.ToString()?.Trim()
                                ?? catalogStub?["name"]?.ToString()?.Trim()
                                ?? $"Dizi #{cleanId}";
            string seriesOverview = itemObj["description"]?.ToString()?.Trim()
                                    ?? itemObj["overview"]?.ToString()?.Trim()
                                    ?? catalogStub?["description"]?.ToString()?.Trim()
                                    ?? "";
            string poster = ExtractPosterUrl(itemObj) ?? ExtractPosterUrl(catalogStub) ?? "";
            string backdrop = ExtractBackdropUrl(itemObj) ?? ExtractBackdropUrl(catalogStub) ?? "";
            string year = ExtractYear(itemObj["releaseDate"]?.ToString() ?? catalogStub?["releaseDate"]?.ToString());
            string rating = ExtractRating(itemObj, catalogStub);
            string imdbId = itemObj["ids"]?["imdb"]?.ToString()?.Trim() ?? "";
            string genre = (itemObj["genres"] as JArray)?.FirstOrDefault()?.ToString()?.Trim()
                           ?? (catalogStub?["genres"] as JArray)?.FirstOrDefault()?.ToString()?.Trim()
                           ?? "Diziler";

            var episodesArray = itemObj["episodes"] as JArray ?? new JArray();
            var episodes = new List<Channel>();

            foreach (var epToken in episodesArray.OfType<JObject>())
            {
                int season = epToken["season"]?.Value<int?>() ?? 0;
                int episode = epToken["episode"]?.Value<int?>() ?? 0;
                if (season <= 0 || episode <= 0) continue;

                string epTitle = epToken["name"]?.ToString()?.Trim() ?? "";
                string epOverview = epToken["overview"]?.ToString()?.Trim()
                                    ?? epToken["description"]?.ToString()?.Trim()
                                    ?? "";

                string formattedName = string.IsNullOrWhiteSpace(epTitle)
                    ? $"{seriesName} S{season:D2}E{episode:D2}"
                    : $"{seriesName} S{season:D2}E{episode:D2} - {epTitle}";

                string epUrl = BuildSeriesEpisodeUrl(cleanId, season, episode);
                var ch = new Channel
                {
                    Id = ComputeDeterministicId($"series:{cleanId}:s{season}:e{episode}"),
                    Name = formattedName,
                    Url = epUrl,
                    LogoUrl = poster,
                    BackdropUrl = backdrop,
                    Overview = !string.IsNullOrWhiteSpace(seriesOverview) ? seriesOverview : epOverview,
                    ReleaseYear = year,
                    ImdbRatingValue = rating,
                    ImdbId = imdbId,
                    Category = "Dizi",
                    GroupTitle = $"GEIL.TO · {genre}",
                    Language = "und",
                    SourceType = "GEILTO",
                    PlaylistUrl = $"geil://series/tmdb:{cleanId}",
                    Notes = epOverview,
                    CreatedAt = DateTime.Now
                };
                episodes.Add(ch);
            }

            return episodes;
        }

        public async Task<GeilSyncSummary> SyncToDatabaseAsync(
            bool syncLive,
            bool syncMovies,
            bool syncSeries,
            int vodPages,
            int seriesDetailLimit,
            GeilLiveLanguageFilter? liveLanguageFilter = null,
            bool pruneUnselectedLive = true,
            Action<string>? onProgress = null,
            CancellationToken ct = default)
        {
            var summary = new GeilSyncSummary();
            var incoming = new List<Channel>();
            var liveList = new List<Channel>();

            if (syncLive)
            {
                var (fetchedLive, mirror) = await FetchLiveChannelsAsync(150, liveLanguageFilter, onProgress, ct).ConfigureAwait(false);
                if (fetchedLive.Count > 0)
                {
                    var (keptLive, _, _) = await Ai.MediaIntelligenceEngine.Instance
                        .ProcessIncomingBatchAsync(fetchedLive, null, null, ct)
                        .ConfigureAwait(false);
                    liveList = keptLive;
                }
                else
                {
                    liveList = fetchedLive;
                }
                summary.LiveCount = liveList.Count;
                summary.MirrorUsed = mirror;
                incoming.AddRange(liveList);
            }

            if (syncMovies)
            {
                var movieList = await FetchVodMoviesAsync(vodPages, onProgress, ct).ConfigureAwait(false);
                if (movieList.Count > 0)
                {
                    var (keptMovies, _, _) = await Ai.MediaIntelligenceEngine.Instance
                        .ProcessIncomingBatchAsync(movieList, new Ai.M3uImportOptions
                        {
                            ContentTypeHint = "Film",
                            ExcludeUnknownLanguage = false,
                            EnrichWithIptvOrg = false,
                            GroupMultiEpisodeSeries = false
                        }, false, ct)
                        .ConfigureAwait(false);
                    movieList = keptMovies;
                }
                summary.MovieCount = movieList.Count;
                incoming.AddRange(movieList);
            }

            if (syncSeries)
            {
                var (episodes, scount) = await FetchVodSeriesWithEpisodesAsync(
                    Math.Min(vodPages, 10),
                    seriesDetailLimit,
                    onProgress,
                    ct).ConfigureAwait(false);
                if (episodes.Count > 0)
                {
                    var (keptEpisodes, _, _) = await Ai.MediaIntelligenceEngine.Instance
                        .ProcessIncomingBatchAsync(episodes, new Ai.M3uImportOptions
                        {
                            ContentTypeHint = "Dizi",
                            ExcludeUnknownLanguage = false,
                            EnrichWithIptvOrg = false,
                            GroupMultiEpisodeSeries = true
                        }, false, ct)
                        .ConfigureAwait(false);
                    episodes = keptEpisodes;
                }
                summary.SeriesCount = scount;
                summary.EpisodeCount = episodes.Count;
                incoming.AddRange(episodes);
            }

            var idsToRemove = new List<string>();
            if (syncLive && pruneUnselectedLive && liveLanguageFilter != null && !liveLanguageFilter.IncludeAll && liveList.Count > 0)
            {
                try
                {
                    var keepIds = new HashSet<string>(liveList.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
                    var existingAll = await Core.Database.DatabaseEngine.Instance.GetAllChannelsAsync().ConfigureAwait(false);
                    idsToRemove = existingAll
                        .Where(c =>
                            string.Equals(c.SourceType, "GEILTO", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(c.Category, "TV", StringComparison.OrdinalIgnoreCase) &&
                            (string.Equals(c.PlaylistUrl, "geil://live", StringComparison.OrdinalIgnoreCase) ||
                             (c.Url ?? "").TrimStart().StartsWith("geil://live/", StringComparison.OrdinalIgnoreCase)) &&
                            !c.IsFavorite &&
                            !keepIds.Contains(c.Id))
                        .Select(c => c.Id)
                        .Where(id => !string.IsNullOrEmpty(id))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                catch (Exception ex)
                {
                    LogService.LogWarning($"[GeilToService] Prune scan warning: {ex.Message}");
                }
            }

            if (idsToRemove.Count > 0 || incoming.Count > 0)
            {
                Core.Database.DatabaseEngine.SuppressEvents = true;
                try
                {
                    if (idsToRemove.Count > 0)
                    {
                        onProgress?.Invoke($"Seçilmeyen dillerdeki {idsToRemove.Count:N0} eski GEIL.TO kanalı temizleniyor...");
                        await Core.Database.DatabaseEngine.Instance.DeleteChannelsAsync(idsToRemove).ConfigureAwait(false);
                        summary.RemovedLiveCount = idsToRemove.Count;
                    }

                    if (incoming.Count > 0)
                    {
                        onProgress?.Invoke($"Kütüphane güncelleniyor ({incoming.Count:N0} içerik birleştiriliyor)...");
                        await Core.Database.DatabaseEngine.Instance
                            .SyncIncomingChannelsAsync(incoming, (msg, pct) => onProgress?.Invoke($"{msg} (%{pct:F0})"))
                            .ConfigureAwait(false);
                    }
                }
                finally
                {
                    Core.Database.DatabaseEngine.SuppressEvents = false;
                }

                if (idsToRemove.Count == 0 && incoming.Count > 0)
                {
                    Core.Database.DatabaseEngine.NotifyDatabaseUpdated();
                }
            }

            return summary;
        }

        private Channel? MapTmdbMovieObjectToChannel(JObject? obj)
        {
            if (obj == null) return null;
            string tid = NormalizeTmdbId(obj["id"]?.ToString());
            string title = obj["name"]?.ToString()?.Trim() ?? obj["title"]?.ToString()?.Trim() ?? "";
            if (string.IsNullOrEmpty(tid) || string.IsNullOrEmpty(title)) return null;

            string overview = obj["description"]?.ToString()?.Trim() ?? obj["overview"]?.ToString()?.Trim() ?? "";
            string poster = ExtractPosterUrl(obj) ?? "";
            string backdrop = ExtractBackdropUrl(obj) ?? "";
            string year = ExtractYear(obj["releaseDate"]?.ToString());
            string rating = ExtractRating(obj, null);
            string imdbId = obj["ids"]?["imdb"]?.ToString()?.Trim() ?? "";
            string genre = (obj["genres"] as JArray)?.FirstOrDefault()?.ToString()?.Trim() ?? "Filmler";

            return new Channel
            {
                Id = ComputeDeterministicId("movie:" + tid),
                Name = title,
                Url = BuildMovieUrl(tid),
                LogoUrl = poster,
                BackdropUrl = backdrop,
                Overview = overview,
                ReleaseYear = year,
                ImdbRatingValue = rating,
                ImdbId = imdbId,
                Category = "Film",
                GroupTitle = $"GEIL.TO · {genre}",
                Language = "und",
                SourceType = "GEILTO",
                PlaylistUrl = "geil://vod/movie",
                CreatedAt = DateTime.Now
            };
        }

        #endregion

        #region VOD Sources & Subtitles Fetching

        public async Task<List<GeilVodSourceItem>> GetVodSourcesAsync(
            string mediaType,
            string tmdbId,
            int? season = null,
            int? episode = null,
            CancellationToken ct = default)
        {
            string cleanId = NormalizeTmdbId(tmdbId);
            if (string.IsNullOrEmpty(cleanId)) return new List<GeilVodSourceItem>();

            string normalizedType = string.Equals(mediaType, "series", StringComparison.OrdinalIgnoreCase) ? "series" : "video";
            string cacheKey = normalizedType == "series"
                ? $"series:{cleanId}:s{season ?? 1}:e{episode ?? 1}"
                : $"video:{cleanId}";

            if (_vodSourcesCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
                return SortSourcesByPreference(cached.Items);

            string rel = normalizedType == "series"
                ? $"/vod/source/series/tmdb:{Uri.EscapeDataString(cleanId)}.json?season={season ?? 1}&episode={episode ?? 1}"
                : $"/vod/source/video/tmdb:{Uri.EscapeDataString(cleanId)}.json";

            var result = new List<GeilVodSourceItem>();
            try
            {
                var (json, _) = await GetJsonFromMirrorsAsync(rel, ct, 5).ConfigureAwait(false);
                var root = JObject.Parse(json);
                var arr = root["sources"] as JArray;
                if (arr != null)
                {
                    foreach (var s in arr.OfType<JObject>())
                    {
                        string embedUrl = s["url"]?.ToString()?.Trim() ?? "";
                        if (string.IsNullOrWhiteSpace(embedUrl)) continue;

                        var langs = (s["languages"] as JArray)?.Select(x => x.ToString().Trim().ToLowerInvariant())
                                    .Where(x => !string.IsNullOrEmpty(x)).ToList()
                                    ?? new List<string>();
                        if (langs.Count == 0 && s["language"] != null)
                        {
                            string single = s["language"]!.ToString().Trim().ToLowerInvariant();
                            if (!string.IsNullOrEmpty(single)) langs.Add(single);
                        }

                        result.Add(new GeilVodSourceItem
                        {
                            EmbedUrl = embedUrl,
                            Name = s["name"]?.ToString()?.Trim() ?? "GEIL.TO",
                            Quality = s["quality"]?.ToString()?.Trim() ?? "",
                            Languages = langs
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[GeilToService] GetVodSources failed ({cacheKey}): {ex.Message}");
            }

            if (result.Count > 0)
            {
                _vodSourcesCache[cacheKey] = (result, DateTime.UtcNow.AddMinutes(10));
            }

            return SortSourcesByPreference(result);
        }

        public async Task<List<GeilVodSourceItem>> GetVerifiedVodSourcesAsync(
            string mediaType,
            string tmdbId,
            int? season = null,
            int? episode = null,
            int maxToVerify = 6,
            CancellationToken ct = default)
        {
            var candidates = await GetVodSourcesAsync(mediaType, tmdbId, season, episode, ct).ConfigureAwait(false);
            if (candidates.Count == 0) return candidates;

            int desiredWorking = Math.Clamp(maxToVerify, 1, 10);
            var activeCandidates = candidates
                .Where(c => !string.IsNullOrWhiteSpace(c.EmbedUrl) && !VideoSourceVerifier.IsEmbedQuarantined(c.EmbedUrl))
                .ToList();

            if (activeCandidates.Count == 0)
                activeCandidates = candidates.Where(c => !string.IsNullOrWhiteSpace(c.EmbedUrl)).ToList();

            var verifiedMap = new ConcurrentDictionary<int, GeilVodSourceItem>();
            using var gate = new SemaphoreSlim(3, 3);
            using var searchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var tasks = activeCandidates.Select(async (src, idx) =>
            {
                if (searchCts.IsCancellationRequested || verifiedMap.Count >= desiredWorking) return;

                bool acquired = false;
                try
                {
                    await gate.WaitAsync(searchCts.Token).ConfigureAwait(false);
                    acquired = true;
                    if (searchCts.IsCancellationRequested || verifiedMap.Count >= desiredWorking) return;

                    var resolved = await ResolveVodEmbedUrlAsync(src.EmbedUrl, searchCts.Token).ConfigureAwait(false);
                    if (!resolved.Success || string.IsNullOrWhiteSpace(resolved.Url))
                        return;

                    var probe = await VideoSourceVerifier.VerifyPlayableMediaAsync(
                        resolved.Url,
                        resolved.Headers,
                        4500,
                        searchCts.Token).ConfigureAwait(false);

                    // Keep when playable OR when probe hit CDN 403/timeout despite valid resolved URL+Referer (MPV often plays it)
                    bool looksDeadServer = probe.Reason.Contains("HTTP 404", StringComparison.OrdinalIgnoreCase) ||
                                           probe.Reason.Contains("HTTP 410", StringComparison.OrdinalIgnoreCase) ||
                                           probe.Reason.Contains("HTTP 500", StringComparison.OrdinalIgnoreCase) ||
                                           probe.Reason.Contains("HTTP 502", StringComparison.OrdinalIgnoreCase) ||
                                           probe.Reason.Contains("HTTP 503", StringComparison.OrdinalIgnoreCase) ||
                                           probe.Reason.Contains("Geçersiz HLS", StringComparison.OrdinalIgnoreCase) ||
                                           probe.Reason.Contains("Boş HLS", StringComparison.OrdinalIgnoreCase) ||
                                           probe.Reason.Contains("HTML sayfası", StringComparison.OrdinalIgnoreCase) ||
                                           probe.Reason.Contains("0 bayt", StringComparison.OrdinalIgnoreCase);

                    if (probe.IsPlayable || !looksDeadServer)
                    {
                        verifiedMap[idx] = src;
                        if (verifiedMap.Count >= desiredWorking)
                            searchCts.Cancel();
                    }
                    else
                    {
                        VideoSourceVerifier.MarkEmbedDead(src.EmbedUrl, 15);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Early exit once desired working sources are found
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                }
                finally
                {
                    if (acquired) gate.Release();
                }
            });

            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

            return verifiedMap
                .OrderBy(kv => kv.Key)
                .Select(kv => kv.Value)
                .Take(desiredWorking)
                .ToList();
        }

        private List<GeilVodSourceItem> SortSourcesByPreference(List<GeilVodSourceItem> items)
        {
            if (items.Count == 0) return items;
            string pref = GetLanguagePreference();

            IEnumerable<GeilVodSourceItem> filtered = items;
            if (pref.Contains("Yalnızca Almanca", StringComparison.OrdinalIgnoreCase))
            {
                var deOnly = items.Where(x => x.Languages.Any(l => l == "de" || l == "ger" || l == "deu")).ToList();
                if (deOnly.Count > 0) filtered = deOnly;
            }
            else if (pref.Contains("İngilizce + Almanca", StringComparison.OrdinalIgnoreCase))
            {
                var enDe = items.Where(x => x.Languages.Any(l => l == "en" || l == "eng" || l == "de" || l == "ger" || l == "deu")).ToList();
                if (enDe.Count > 0) filtered = enDe;
            }

            int ScoreLang(GeilVodSourceItem item)
            {
                var langs = item.Languages;
                if (pref.Contains("İngilizce + Almanca", StringComparison.OrdinalIgnoreCase))
                {
                    if (langs.Contains("en") || langs.Contains("eng")) return 100;
                    if (langs.Contains("de") || langs.Contains("ger")) return 90;
                }
                else
                {
                    if (langs.Contains("tr") || langs.Contains("tur")) return 120;
                    if (langs.Contains("en") || langs.Contains("eng")) return 100;
                    if (langs.Contains("de") || langs.Contains("ger")) return 85;
                }
                return 50;
            }

            int ScoreHosterReliability(GeilVodSourceItem item)
            {
                string u = (item.EmbedUrl ?? "").ToLowerInvariant();
                if (u.Contains("mixdrop") || u.Contains("m1xdrop") || u.Contains("miixdrop") || u.Contains("mxdrop")) return 32;
                if (u.Contains("voe.sx") || u.Contains("vidply") || u.Contains("myvidplay") || u.Contains("d000d") || u.Contains("doodstream")) return 28;
                if (u.Contains("filemoon") || u.Contains("streamtape") || u.Contains("vidoza")) return 24;
                if (u.Contains("supervideo")) return 16;
                if (u.Contains("dood.yt") || u.Contains("dood.to") || u.Contains("playmogo")) return 10;
                if (u.Contains("veev.to") || u.Contains("poophq")) return 2;
                return 14;
            }

            int ScoreQuality(GeilVodSourceItem item)
            {
                string q = (item.Quality ?? "").ToLowerInvariant();
                if (q.Contains("2160") || q.Contains("4k")) return 40;
                if (q.Contains("1080") || q.Contains("fhd")) return 30;
                if (q.Contains("720") || q.Contains("hd")) return 20;
                return 10;
            }

            return filtered
                .OrderByDescending(ScoreLang)
                .ThenByDescending(ScoreHosterReliability)
                .ThenByDescending(ScoreQuality)
                .ToList();
        }

        public async Task<List<GeilSubtitleItem>> GetSubtitlesAsync(
            string mediaType,
            string tmdbId,
            int? season = null,
            int? episode = null,
            CancellationToken ct = default)
        {
            string cleanId = NormalizeTmdbId(tmdbId);
            if (string.IsNullOrEmpty(cleanId)) return new List<GeilSubtitleItem>();

            string normalizedType = string.Equals(mediaType, "series", StringComparison.OrdinalIgnoreCase) ? "series" : "video";
            string cacheKey = normalizedType == "series"
                ? $"sub:series:{cleanId}:s{season ?? 1}:e{episode ?? 1}"
                : $"sub:video:{cleanId}";

            if (_subtitleCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
                return cached.Items;

            string rel = normalizedType == "series"
                ? $"/subtitle/subtitle/series/tmdb:{Uri.EscapeDataString(cleanId)}.json?season={season ?? 1}&episode={episode ?? 1}"
                : $"/subtitle/subtitle/video/tmdb:{Uri.EscapeDataString(cleanId)}.json";

            var list = new List<GeilSubtitleItem>();
            try
            {
                var (json, mirror) = await GetJsonFromMirrorsAsync(rel, ct, 4).ConfigureAwait(false);
                var root = JObject.Parse(json);
                if (root["subtitles"] is JArray subs)
                {
                    foreach (var s in subs.OfType<JObject>())
                    {
                        string subUrl = s["url"]?.ToString()?.Trim() ?? "";
                        if (string.IsNullOrWhiteSpace(subUrl)) continue;
                        if (subUrl.StartsWith("/")) subUrl = mirror + subUrl;

                        list.Add(new GeilSubtitleItem
                        {
                            Url = subUrl,
                            Language = (s["language"]?.ToString()?.Trim() ?? "und").ToLowerInvariant(),
                            Format = (s["format"]?.ToString()?.Trim() ?? "srt").ToLowerInvariant(),
                            Name = s["name"]?.ToString()?.Trim() ?? ""
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[GeilToService] GetSubtitles failed ({cacheKey}): {ex.Message}");
            }

            var ordered = list
                .OrderByDescending(x => x.IsTurkish ? 3 : (x.Language == "en" ? 2 : (x.Language == "de" ? 1 : 0)))
                .ThenBy(x => x.Language)
                .ToList();

            if (ordered.Count > 0)
            {
                _subtitleCache[cacheKey] = (ordered, DateTime.UtcNow.AddMinutes(15));
            }
            return ordered;
        }

        public async Task<string?> DownloadSubtitleAsync(GeilSubtitleItem sub, CancellationToken ct = default)
        {
            if (sub == null || string.IsNullOrWhiteSpace(sub.Url)) return null;
            if (!string.IsNullOrWhiteSpace(sub.LocalFilePath) && File.Exists(sub.LocalFilePath))
                return sub.LocalFilePath;

            try
            {
                string cacheDir = Path.Combine(Path.GetTempPath(), "StreamMeshSubtitles");
                Directory.CreateDirectory(cacheDir);

                string ext = string.IsNullOrWhiteSpace(sub.Format) ? "srt" : sub.Format.Trim('.').ToLowerInvariant();
                if (ext != "srt" && ext != "vtt" && ext != "ass" && ext != "ssa") ext = "srt";

                string fileKey = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(sub.Url))).ToLowerInvariant();
                string filePath = Path.Combine(cacheDir, $"{fileKey}.{ext}");

                if (File.Exists(filePath) && new FileInfo(filePath).Length > 10)
                {
                    sub.LocalFilePath = filePath;
                    return filePath;
                }

                byte[]? bytes = null;
                var urlsToTry = BuildCandidateSubtitleUrls(sub.Url);
                foreach (var url in urlsToTry)
                {
                    try
                    {
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        cts.CancelAfter(TimeSpan.FromSeconds(12));
                        using var resp = await MediaHttpClient.Client.GetAsync(url, cts.Token).ConfigureAwait(false);
                        if (resp.IsSuccessStatusCode)
                        {
                            bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                            if (bytes.Length > 0) break;
                        }
                    }
                    catch { }
                }

                if (bytes == null || bytes.Length == 0) return null;
                await File.WriteAllBytesAsync(filePath, bytes, ct).ConfigureAwait(false);
                sub.LocalFilePath = filePath;
                return filePath;
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[GeilToService] Subtitle download error ({sub.Url}): {ex.Message}");
                return null;
            }
        }

        private List<string> BuildCandidateSubtitleUrls(string originalUrl)
        {
            var list = new List<string> { originalUrl };
            try
            {
                var uri = new Uri(originalUrl);
                if (uri.Host.EndsWith("geil.to", StringComparison.OrdinalIgnoreCase) ||
                    uri.Host.EndsWith("geil.app", StringComparison.OrdinalIgnoreCase) ||
                    uri.Host.EndsWith("geil.win", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var m in GetMirrors())
                    {
                        string alt = m.TrimEnd('/') + uri.PathAndQuery;
                        if (!list.Contains(alt, StringComparer.OrdinalIgnoreCase))
                            list.Add(alt);
                    }
                }
            }
            catch { }
            return list;
        }

        #endregion

        #region Stream Resolution (Live & Multi-Hop VOD clientFetch Handshake)

        public async Task<GeilResolvedStream> ResolveGeilUrlAsync(string geilUrl, CancellationToken ct = default)
        {
            if (!TryParseGeilUrl(geilUrl, out var info))
            {
                return new GeilResolvedStream { Success = false, ErrorMessage = "Geçersiz GEIL.TO adresi." };
            }

            switch (info.Kind)
            {
                case GeilUrlKind.Live:
                    return await ResolveLiveChannelAsync(info.LiveId, ct).ConfigureAwait(false);

                case GeilUrlKind.VodSource:
                    return await ResolveVodEmbedUrlAsync(info.EmbedUrl, ct).ConfigureAwait(false);

                case GeilUrlKind.Movie:
                {
                    var sources = await GetVodSourcesAsync("video", info.TmdbId, null, null, ct).ConfigureAwait(false);
                    foreach (var src in sources)
                    {
                        var res = await ResolveVodEmbedUrlAsync(src.EmbedUrl, ct).ConfigureAwait(false);
                        if (res.Success) return res;
                    }
                    return new GeilResolvedStream { Success = false, ErrorMessage = "Film için çalışan GEIL.TO kaynağı bulunamadı." };
                }

                case GeilUrlKind.SeriesEpisode:
                {
                    var sources = await GetVodSourcesAsync("series", info.TmdbId, info.Season, info.Episode, ct).ConfigureAwait(false);
                    foreach (var src in sources)
                    {
                        var res = await ResolveVodEmbedUrlAsync(src.EmbedUrl, ct).ConfigureAwait(false);
                        if (res.Success) return res;
                    }
                    return new GeilResolvedStream { Success = false, ErrorMessage = "Dizi bölümü için çalışan GEIL.TO kaynağı bulunamadı." };
                }

                default:
                    return new GeilResolvedStream { Success = false, ErrorMessage = "Desteklenmeyen GEIL.TO türü." };
            }
        }

        public async Task<GeilResolvedStream> ResolveLiveChannelAsync(string liveId, CancellationToken ct = default)
        {
            var mirrors = GetMirrors();
            Exception? lastEx = null;

            foreach (var mirror in mirrors)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string playUrl = $"{mirror}/live/play/{Uri.EscapeDataString(liveId)}";
                    string resolveEndpoint = $"{mirror}/live/resolve?url={Uri.EscapeDataString(playUrl)}";

                    using var req = new HttpRequestMessage(HttpMethod.Get, resolveEndpoint);
                    req.Headers.TryAddWithoutValidation("Accept", "application/json");
                    req.Headers.TryAddWithoutValidation("Referer", mirror + "/");

                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(15));

                    using var resp = await MediaHttpClient.Client.SendAsync(req, cts.Token).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        lastEx = new HttpRequestException($"HTTP {(int)resp.StatusCode} ({mirror})");
                        continue;
                    }

                    string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    var parsed = ParseResolvedJson(json);
                    if (parsed.Success)
                    {
                        parsed.IsLive = true;
                        return parsed;
                    }
                    lastEx = new InvalidOperationException(parsed.ErrorMessage);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    LogService.LogWarning($"[GeilToService] Live resolve failed on {mirror} for {liveId}: {ex.Message}");
                }
            }

            return new GeilResolvedStream
            {
                Success = false,
                ErrorMessage = lastEx?.Message ?? "Canlı yayın adresi çözümlenemedi."
            };
        }

        public async Task<GeilResolvedStream> ResolveVodEmbedUrlAsync(string embedUrl, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(embedUrl))
                return new GeilResolvedStream { Success = false, ErrorMessage = "Boş VOD kaynak adresi." };

            string cacheKey = embedUrl.Trim();
            if (_resolvedVodCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
                return cached.Stream;

            var mirrors = GetMirrors();
            string? lastError = null;

            foreach (var mirror in mirrors)
            {
                ct.ThrowIfCancellationRequested();
                bool isHosterOrClientRejection = false;

                try
                {
                    string initUrl = $"{mirror}/vod/resolve?url={Uri.EscapeDataString(cacheKey)}";
                    using var req = new HttpRequestMessage(HttpMethod.Get, initUrl);
                    req.Headers.TryAddWithoutValidation("Accept", "application/json");
                    req.Headers.TryAddWithoutValidation("Referer", mirror + "/");

                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(8));

                    using var resp = await MediaHttpClient.Client.SendAsync(req, cts.Token).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        int code = (int)resp.StatusCode;
                        lastError = $"HTTP {code}";
                        if (code is 400 or 403 or 404 or 410 or 422)
                        {
                            isHosterOrClientRejection = true;
                        }
                        if (isHosterOrClientRejection) break;
                        continue;
                    }

                    string payloadJson = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    var current = JObject.Parse(payloadJson);

                    string lastEffectiveUa = "";
                    string lastFinalHopUrl = "";

                    const int maxHops = 16;
                    for (int hop = 0; hop < maxHops; hop++)
                    {
                        ct.ThrowIfCancellationRequested();

                        if (current["clientFetch"] is not JObject cf)
                            break;

                        string cfId = cf["id"]?.ToString() ?? "";
                        string cfUrl = cf["url"]?.ToString() ?? "";
                        string cfMethod = cf["method"]?.ToString()?.ToUpperInvariant() ?? "GET";
                        string cfBody = cf["body"]?.ToString() ?? "";
                        string cfRedirect = cf["redirect"]?.ToString()?.ToLowerInvariant() ?? "follow";
                        var cfHeaders = cf["headers"] as JObject;

                        if (!Uri.TryCreate(cfUrl, UriKind.Absolute, out var validatedUri) ||
                            (validatedUri.Scheme != Uri.UriSchemeHttp && validatedUri.Scheme != Uri.UriSchemeHttps))
                        {
                            lastError = "Güvenli olmayan clientFetch adresi reddedildi.";
                            current = new JObject();
                            isHosterOrClientRejection = true;
                            break;
                        }

                        var (clientFetchResult, effectiveUa, hopFinalUrl) = await ExecuteClientFetchHopAsync(
                            validatedUri,
                            cfId,
                            cfMethod,
                            cfHeaders,
                            cfBody,
                            cfRedirect,
                            ct).ConfigureAwait(false);

                        if (!string.IsNullOrWhiteSpace(effectiveUa))
                            lastEffectiveUa = effectiveUa;
                        if (!string.IsNullOrWhiteSpace(hopFinalUrl))
                            lastFinalHopUrl = hopFinalUrl;

                        string callbackUrl = $"{mirror}/vod/client-fetch";
                        string callbackJson = JsonConvert.SerializeObject(clientFetchResult);
                        using var cbReq = new HttpRequestMessage(HttpMethod.Post, callbackUrl)
                        {
                            Content = new StringContent(callbackJson, Encoding.UTF8, "application/json")
                        };
                        cbReq.Headers.TryAddWithoutValidation("Accept", "application/json");
                        cbReq.Headers.TryAddWithoutValidation("Referer", mirror + "/");

                        using var cbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        cbCts.CancelAfter(TimeSpan.FromSeconds(8));

                        using var cbResp = await MediaHttpClient.Client.SendAsync(cbReq, cbCts.Token).ConfigureAwait(false);
                        string nextText = await cbResp.Content.ReadAsStringAsync(cbCts.Token).ConfigureAwait(false);
                        if (!cbResp.IsSuccessStatusCode)
                        {
                            int cbCode = (int)cbResp.StatusCode;
                            lastError = $"client-fetch HTTP {cbCode}";
                            current = new JObject();
                            if (cbCode is 400 or 403 or 404 or 410 or 422)
                                isHosterOrClientRejection = true;
                            break;
                        }

                        current = JObject.Parse(nextText);
                    }

                    var parsed = ParseResolvedJson(current);
                    if (parsed.Success)
                    {
                        if (!string.IsNullOrWhiteSpace(lastEffectiveUa) && !parsed.Headers.ContainsKey("User-Agent"))
                            parsed.Headers["User-Agent"] = lastEffectiveUa;
                        if (!string.IsNullOrWhiteSpace(lastFinalHopUrl) && !parsed.Headers.ContainsKey("Referer"))
                            parsed.Headers["Referer"] = lastFinalHopUrl;

                        _resolvedVodCache[cacheKey] = (parsed, DateTime.UtcNow.AddMinutes(3));
                        return parsed;
                    }

                    lastError = parsed.ErrorMessage;
                    if (isHosterOrClientRejection) break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    LogService.LogWarning($"[GeilToService] VOD resolve failed ({cacheKey}) on {mirror}: {ex.Message}");
                }
            }

            // Dual-layer fallback: Try local UniversalHosterResolver (Dood, Mixdrop, VOE, Filemoon, Supervideo, Streamtape, etc.)
            try
            {
                var localResolved = await UniversalHosterResolver.ResolveAndVerifyAsync(
                    cacheKey,
                    cacheKey,
                    null,
                    null,
                    requirePlayableProbe: false,
                    ct).ConfigureAwait(false);

                if (localResolved.Success && !string.IsNullOrWhiteSpace(localResolved.StreamUrl))
                {
                    var fallbackStream = new GeilResolvedStream
                    {
                        Success = true,
                        Url = localResolved.StreamUrl,
                        Format = localResolved.IsHls ? "m3u8" : "",
                        IsLive = localResolved.IsLive,
                        Headers = localResolved.Headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    };
                    _resolvedVodCache[cacheKey] = (fallbackStream, DateTime.UtcNow.AddMinutes(3));
                    LogService.LogInfo($"[GeilToService] Local hoster fallback succeeded for {cacheKey} ({localResolved.HosterName})");
                    return fallbackStream;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[GeilToService] Local hoster fallback skipped ({cacheKey}): {ex.Message}");
            }

            return new GeilResolvedStream
            {
                Success = false,
                ErrorMessage = lastError ?? "VOD akışı çözümlenemedi."
            };
        }

        private static async Task<(JObject Payload, string EffectiveUserAgent, string FinalUrl)> ExecuteClientFetchHopAsync(
            Uri targetUri,
            string id,
            string method,
            JObject? headersObj,
            string? body,
            string redirectMode,
            CancellationToken ct)
        {
            var httpMethod = method switch
            {
                "POST" => HttpMethod.Post,
                "PUT" => HttpMethod.Put,
                "DELETE" => HttpMethod.Delete,
                "HEAD" => HttpMethod.Head,
                "PATCH" => HttpMethod.Patch,
                _ => HttpMethod.Get
            };

            using var req = new HttpRequestMessage(httpMethod, targetUri);
            string? explicitContentType = null;
            string effectiveUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";
            bool hasUa = false;
            bool hasAccept = false;
            bool hasAcceptLang = false;

            if (headersObj != null)
            {
                foreach (var prop in headersObj.Properties())
                {
                    string k = prop.Name;
                    string v = prop.Value?.ToString() ?? "";
                    if (string.Equals(k, "Host", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(k, "Content-Length", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(k, "Connection", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (string.Equals(k, "Content-Type", StringComparison.OrdinalIgnoreCase))
                    {
                        explicitContentType = v;
                        continue;
                    }

                    if (string.Equals(k, "User-Agent", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v))
                    {
                        hasUa = true;
                        effectiveUa = v;
                    }
                    else if (string.Equals(k, "Accept", StringComparison.OrdinalIgnoreCase))
                        hasAccept = true;
                    else if (string.Equals(k, "Accept-Language", StringComparison.OrdinalIgnoreCase))
                        hasAcceptLang = true;

                    req.Headers.TryAddWithoutValidation(k, v);
                }
            }

            if (!hasUa)
            {
                req.Headers.TryAddWithoutValidation("User-Agent", effectiveUa);
            }
            if (!hasAccept)
            {
                req.Headers.TryAddWithoutValidation("Accept",
                    "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
            }
            if (!hasAcceptLang)
            {
                req.Headers.TryAddWithoutValidation("Accept-Language", "tr-TR,tr;q=0.9,de-DE,de;q=0.8,en-US;q=0.7,en;q=0.6");
            }

            if (!string.IsNullOrEmpty(body) && httpMethod != HttpMethod.Get && httpMethod != HttpMethod.Head)
            {
                string mediaType = "application/x-www-form-urlencoded";
                if (!string.IsNullOrWhiteSpace(explicitContentType))
                {
                    mediaType = explicitContentType.Split(';')[0].Trim();
                }
                req.Content = new StringContent(body, Encoding.UTF8, mediaType);
            }

            var client = redirectMode == "manual" ? _handshakeNoRedirectClient : _handshakeClient;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? targetUri.ToString();

            var respHeaders = new JObject();
            foreach (var h in resp.Headers)
                respHeaders[h.Key.ToLowerInvariant()] = string.Join(", ", h.Value);
            if (resp.Content != null)
            {
                foreach (var h in resp.Content.Headers)
                    respHeaders[h.Key.ToLowerInvariant()] = string.Join(", ", h.Value);
            }

            byte[] rawBytes = resp.Content != null
                ? await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false)
                : Array.Empty<byte>();

            // Safety cap 4 MB
            const int maxPayloadBytes = 4 * 1024 * 1024;
            if (rawBytes.Length > maxPayloadBytes)
            {
                Array.Resize(ref rawBytes, maxPayloadBytes);
            }

            string contentType = resp.Content?.Headers?.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            bool isText = string.IsNullOrEmpty(contentType) ||
                          contentType.StartsWith("text/") ||
                          contentType.Contains("json") ||
                          contentType.Contains("xml") ||
                          contentType.Contains("javascript") ||
                          contentType.Contains("x-www-form-urlencoded") ||
                          contentType.Contains("mpegurl");

            string bodyEncoded;
            string encoding;
            if (isText)
            {
                bodyEncoded = Encoding.UTF8.GetString(rawBytes);
                encoding = "utf-8";
            }
            else
            {
                bodyEncoded = Convert.ToBase64String(rawBytes);
                encoding = "base64";
            }

            var payload = new JObject
            {
                ["id"] = id,
                ["status"] = (int)resp.StatusCode,
                ["url"] = finalUrl,
                ["headers"] = respHeaders,
                ["body"] = bodyEncoded,
                ["encoding"] = encoding
            };
            return (payload, effectiveUa, finalUrl);
        }

        private static GeilResolvedStream ParseResolvedJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return new GeilResolvedStream { Success = false, ErrorMessage = "Boş yanıt." };
            return ParseResolvedJson(JObject.Parse(json));
        }

        private static GeilResolvedStream ParseResolvedJson(JObject obj)
        {
            string url = obj["url"]?.ToString()?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(url))
            {
                string err = obj["error"]?.ToString()?.Trim()
                             ?? obj["message"]?.ToString()?.Trim()
                             ?? "Akış bağlantısı alınamadı.";
                return new GeilResolvedStream { Success = false, ErrorMessage = err };
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (obj["headers"] is JObject hdrs)
            {
                foreach (var p in hdrs.Properties())
                {
                    string val = p.Value?.ToString() ?? "";
                    if (!string.IsNullOrWhiteSpace(val))
                        headers[p.Name] = val;
                }
            }

            return new GeilResolvedStream
            {
                Success = true,
                Url = url,
                Format = obj["format"]?.ToString()?.Trim() ?? "",
                IsLive = obj["live"]?.Value<bool?>() ?? false,
                Headers = headers
            };
        }

        #endregion

        #region Live Global Search (Canlı TV + TMDB Film + TMDB Dizi)

        public async Task<List<SearchResultItem>> SearchAsync(string query, int maxResults = 80, CancellationToken ct = default)
        {
            var results = new List<SearchResultItem>();
            if (string.IsNullOrWhiteSpace(query) || !IsGlobalSearchEnabled())
                return results;

            string q = query.Trim();

            int liveLimit = Math.Max(20, maxResults / 2);
            int vodLimit = Math.Max(15, maxResults / 4);

            var liveTask = SearchLiveDirectAsync(q, liveLimit, ct);
            var movieTask = SearchTmdbCatalogAsync(q, isSeries: false, vodLimit, ct);
            var seriesTask = SearchTmdbCatalogAsync(q, isSeries: true, vodLimit, ct);

            await Task.WhenAll(liveTask, movieTask, seriesTask).ConfigureAwait(false);

            results.AddRange(await liveTask.ConfigureAwait(false));
            results.AddRange(await movieTask.ConfigureAwait(false));
            results.AddRange(await seriesTask.ConfigureAwait(false));

            return results.Take(maxResults).ToList();
        }

        private async Task<List<SearchResultItem>> SearchLiveDirectAsync(string query, int limit, CancellationToken ct)
        {
            var list = new List<SearchResultItem>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                string? cursor = null;
                var seenCursors = new HashSet<string>(StringComparer.Ordinal);

                for (int page = 1; page <= 3 && list.Count < limit; page++)
                {
                    ct.ThrowIfCancellationRequested();
                    string rel = string.IsNullOrEmpty(cursor)
                        ? $"/live/catalog/live/channels.json?search={Uri.EscapeDataString(query)}"
                        : $"/live/catalog/live/channels.json?search={Uri.EscapeDataString(query)}&cursor={Uri.EscapeDataString(cursor)}";

                    var (json, _) = await GetJsonFromMirrorsAsync(rel, ct, 4).ConfigureAwait(false);
                    var root = JObject.Parse(json);
                    if (root["items"] is not JArray items || items.Count == 0)
                        break;

                    foreach (var token in items.OfType<JObject>())
                    {
                        string rawId = token["id"]?.ToString()?.Trim() ?? "";
                        string rawName = token["name"]?.ToString()?.Trim() ?? "";
                        if (string.IsNullOrEmpty(rawId) && string.IsNullOrEmpty(rawName)) continue;
                        if (string.IsNullOrEmpty(rawId)) rawId = rawName;
                        if (string.IsNullOrEmpty(rawName)) rawName = rawId;
                        if (!seenIds.Add(rawId)) continue;

                        var tags = (token["tags"] as JArray)?.Select(t => t.ToString().Trim()).Where(t => !string.IsNullOrEmpty(t)).ToList()
                                   ?? new List<string>();
                        string primaryTag = tags.FirstOrDefault() ?? "Genel";
                        string tvgId = token["ids"]?["tvg"]?.ToString()?.Trim() ?? "";
                        string poster = token["images"]?["poster"]?.ToString()?.Trim()
                                        ?? token["images"]?["logo"]?.ToString()?.Trim()
                                        ?? "";
                        string groupTitle = $"GEIL.TO · {primaryTag}";

                        list.Add(new SearchResultItem
                        {
                            Name = rawName,
                            Url = BuildLiveUrl(rawId, rawName),
                            Source = "GEIL.TO Canlı TV",
                            SourceType = "GEILTO",
                            Category = "TV",
                            GroupTitle = groupTitle,
                            LogoUrl = poster,
                            PeersOrDetails = $"{groupTitle} · Canlı Yayın",
                            EpgId = tvgId,
                            Language = InferLanguageFromTagAndName(primaryTag, rawName)
                        });

                        if (list.Count >= limit) break;
                    }

                    string? nextCursor = root["nextCursor"]?.ToString()?.Trim();
                    if (string.IsNullOrEmpty(nextCursor) || !seenCursors.Add(nextCursor))
                        break;
                    cursor = nextCursor;
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[GeilToService] Direct live search warning: {ex.Message}");
            }

            if (list.Count > 0) return list;

            // Fallback to local live cache if available
            try
            {
                List<Channel> cacheSnapshot;
                await _liveCacheLock.WaitAsync(ct).ConfigureAwait(false);
                try { cacheSnapshot = _cachedLiveChannels.ToList(); }
                finally { _liveCacheLock.Release(); }

                foreach (var ch in cacheSnapshot
                    .Where(c => (c.Name ?? "").Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                (c.GroupTitle ?? "").Contains(query, StringComparison.OrdinalIgnoreCase))
                    .Take(limit))
                {
                    list.Add(new SearchResultItem
                    {
                        Name = ch.Name,
                        Url = ch.Url,
                        Source = "GEIL.TO Canlı TV",
                        SourceType = "GEILTO",
                        Category = "TV",
                        GroupTitle = ch.GroupTitle,
                        LogoUrl = ch.LogoUrl,
                        PeersOrDetails = $"{ch.GroupTitle} · Canlı Yayın",
                        EpgId = ch.EpgId,
                        Language = ch.Language
                    });
                }
            }
            catch { }

            return list;
        }

        private async Task<List<SearchResultItem>> SearchTmdbCatalogAsync(string query, bool isSeries, int limit, CancellationToken ct)
        {
            var list = new List<SearchResultItem>();
            try
            {
                string endpoint = isSeries
                    ? $"{TmdbAddonBase}/catalog/series/series.json?search={Uri.EscapeDataString(query)}"
                    : $"{TmdbAddonBase}/catalog/video/movie.json?search={Uri.EscapeDataString(query)}";

                string json = await GetJsonAbsoluteAsync(endpoint, ct, 12).ConfigureAwait(false);
                var root = JObject.Parse(json);
                if (root["items"] is not JArray items) return list;

                foreach (var obj in items.OfType<JObject>().Take(limit))
                {
                    string tid = NormalizeTmdbId(obj["id"]?.ToString());
                    string title = obj["name"]?.ToString()?.Trim() ?? obj["title"]?.ToString()?.Trim() ?? "";
                    if (string.IsNullOrEmpty(tid) || string.IsNullOrEmpty(title)) continue;

                    string overview = obj["description"]?.ToString()?.Trim() ?? obj["overview"]?.ToString()?.Trim() ?? "";
                    string poster = ExtractPosterUrl(obj) ?? "";
                    string backdrop = ExtractBackdropUrl(obj) ?? "";
                    string year = ExtractYear(obj["releaseDate"]?.ToString());
                    string rating = ExtractRating(obj, null);
                    string imdbId = obj["ids"]?["imdb"]?.ToString()?.Trim() ?? "";
                    string genre = (obj["genres"] as JArray)?.FirstOrDefault()?.ToString()?.Trim()
                                   ?? (isSeries ? "Diziler" : "Filmler");

                    string url = isSeries
                        ? $"geil://series/tmdb:{Uri.EscapeDataString(tid)}/1/1"
                        : BuildMovieUrl(tid);

                    var descParts = new List<string>();
                    if (!string.IsNullOrEmpty(year)) descParts.Add(year);
                    if (!string.IsNullOrEmpty(rating)) descParts.Add($"★ {rating}");
                    descParts.Add(genre);

                    list.Add(new SearchResultItem
                    {
                        Name = title,
                        Url = url,
                        Source = isSeries ? "GEIL.TO Dizi" : "GEIL.TO Film",
                        SourceType = "GEILTO",
                        Category = isSeries ? "Dizi" : "Film",
                        GroupTitle = $"GEIL.TO · {genre}",
                        LogoUrl = poster,
                        PeersOrDetails = string.Join(" • ", descParts) + " • TR Altyazı Destekli",
                        TmdbId = tid,
                        Overview = overview,
                        BackdropUrl = backdrop,
                        ReleaseYear = year,
                        Rating = rating,
                        ImdbId = imdbId,
                        Language = "und"
                    });
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[GeilToService] TMDB search error ({(isSeries ? "series" : "movie")}): {ex.Message}");
            }
            return list;
        }

        #endregion

        #region Parsing & Extraction Helpers

        private static string? ExtractPosterUrl(JObject? obj)
        {
            if (obj == null) return null;
            return obj["images"]?["poster"]?.ToString()?.Trim()
                   ?? obj["poster"]?.ToString()?.Trim();
        }

        private static string? ExtractBackdropUrl(JObject? obj)
        {
            if (obj == null) return null;
            if (obj["images"]?["backdrops"] is JArray backdrops && backdrops.Count > 0)
                return backdrops[0]?.ToString()?.Trim();
            return obj["images"]?["backdrop"]?.ToString()?.Trim()
                   ?? obj["backdrop"]?.ToString()?.Trim();
        }

        private static string ExtractYear(string? releaseDate)
        {
            if (string.IsNullOrWhiteSpace(releaseDate)) return "";
            var m = Regex.Match(releaseDate, @"(19\d{2}|20\d{2})");
            return m.Success ? m.Value : "";
        }

        private static string ExtractRating(JObject? primary, JObject? fallback)
        {
            double? val = primary?["ratings"]?["tmdb"]?.Value<double?>()
                          ?? primary?["rating"]?.Value<double?>()
                          ?? fallback?["ratings"]?["tmdb"]?.Value<double?>()
                          ?? fallback?["rating"]?.Value<double?>();
            if (val.HasValue && val.Value > 0)
                return val.Value.ToString("F1", CultureInfo.InvariantCulture);
            return "";
        }

        public static string InferLanguageFromTag(string? tag)
        {
            string t = (tag ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(t)) return "und";
            if (t.Contains("germany") || t.Contains("deutsch") || t.Contains("austria") || t.Contains("switzerland")) return "de";
            if (t.Contains("turkey") || t.Contains("türkiye") || t.Contains("turkiye")) return "tr";
            if (t.Contains("united kingdom") || t.Contains("usa") || t.Contains("united states") || t.Contains("australia") || t.Contains("canada") || t.Contains("english")) return "en";
            if (t.Contains("france") || t.Contains("french")) return "fr";
            if (t.Contains("spain") || t.Contains("españa") || t.Contains("espana") || t.Contains("mexico") || t.Contains("argentina")) return "es";
            if (t.Contains("italy") || t.Contains("italia")) return "it";
            if (t.Contains("russia")) return "ru";
            if (t.Contains("netherlands") || t.Contains("holland")) return "nl";
            if (t.Contains("portugal") || t.Contains("brazil")) return "pt";
            if (t.Contains("poland")) return "pl";
            if (t.Contains("greece")) return "el";
            if (t.Contains("romania")) return "ro";
            if (t.Contains("bulgaria")) return "bg";
            if (t.Contains("croatia")) return "hr";
            if (t.Contains("albania")) return "sq";
            if (t.Contains("balkan")) return "bs";
            if (t.Contains("ukraine")) return "uk";
            if (t.Contains("arab") || t.Contains("egypt") || t.Contains("saudi") || t.Contains("uae")) return "ar";
            if (t.Contains("azerbaijan")) return "az";
            return "und";
        }

        private static string InferLanguageFromTagAndName(string tag, string name)
        {
            string fromTag = InferLanguageFromTag(tag);
            if (!string.IsNullOrWhiteSpace(fromTag) && fromTag != "und")
                return fromTag;

            string fromName = Channel.ExtractLanguageFromText(name);
            if (!string.IsNullOrWhiteSpace(fromName) && fromName != "und")
                return fromName;

            return "und";
        }

        #endregion
    }
}
