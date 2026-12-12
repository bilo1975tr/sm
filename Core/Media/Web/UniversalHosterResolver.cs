using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Media.Web
{
    public sealed class ResolvedWebStream
    {
        public bool Success { get; set; }
        public string StreamUrl { get; set; } = "";
        public string SourceEmbedUrl { get; set; } = "";
        public string HosterName { get; set; } = "";
        public string Quality { get; set; } = "";
        public string Language { get; set; } = "und";
        public bool IsHls { get; set; }
        public bool IsLive { get; set; }
        public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string ErrorMessage { get; set; } = "";
    }

    public sealed class ExtractedEmbedCandidate
    {
        public string EmbedUrl { get; set; } = "";
        public string Label { get; set; } = "";
        public string Language { get; set; } = "und";
        public string Quality { get; set; } = "";
        public string PageReferer { get; set; } = "";
    }

    /// <summary>
    /// Extracts video hoster iframes/direct streams from Turkish & German streaming pages and unpacks
    /// popular hosters (Vidmoly, CloseLoad, Rapidrame, VOE, Streamtape, Vidoza, Filemoon, Dood, Mixdrop, Ok.ru, Direct HLS/MP4),
    /// then enforces live VideoSourceVerifier probing so only actually playable videos succeed.
    /// </summary>
    public static class UniversalHosterResolver
    {
        private static readonly HttpClient _http;
        private static readonly HttpClient _noRedirectHttp;
        private static readonly CookieContainer _cookieContainer = new();

        private const string BrowserUa =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

        private static readonly Regex DirectMediaUrlRegex = new(
            @"(https?:\\?/\\?/[^""'\s<>\\,]+\.(?:m3u8|mp4|mkv|webm|txt)(?:\?[^""'\s<>\\,]*)?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex EscapedMediaUrlRegex = new(
            @"(https?:\\u002F\\u002F[^""'\s<>]+\.(?:m3u8|mp4|txt)(?:\?[^""'\s<>]*)?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex IframeTagRegex = new(
            @"<iframe\b([^>]*)>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex IframeAttrUrlRegex = new(
            @"\b(?:data-src|data-lazy-src|data-litespeed-src|src)\s*=\s*[""']([^""']+)[""']",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex VideoSourceTagRegex = new(
            @"<source[^>]*src=[""']([^""']+)[""'][^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex PackedJsRegex = new(
            @"eval\(function\(p,a,c,k,e,[dr]\)\{.*?\}\(\s*(['""])((?:\\.|(?!\1)[^\\])*)\1\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*(['""])((?:\\.|(?!\5)[^\\])*)\5\.split\(\s*['""]\|['""]\s*\)",
            RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex Base64LiteralRegex = new(
            @"atob\(\s*[""']([A-Za-z0-9+/=]{24,})[""']\s*\)",
            RegexOptions.Compiled);

        private static readonly Regex QualityRegex = new(
            @"(?i)\b(2160p|4K|UHD|1080p|FHD|720p|HD|480p|360p)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static UniversalHosterResolver()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 8,
                UseCookies = true,
                CookieContainer = _cookieContainer,
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(14) };

            var noRedir = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                AllowAutoRedirect = false,
                UseCookies = true,
                CookieContainer = _cookieContainer,
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            _noRedirectHttp = new HttpClient(noRedir) { Timeout = TimeSpan.FromSeconds(12) };
        }

        public static async Task<(bool Ok, string Html, string FinalUrl)> FetchHtmlAsync(
            string url,
            string? referer = null,
            int timeoutMs = 12000,
            CancellationToken ct = default,
            bool allowBrowserSolver = true)
        {
            try
            {
                if (Uri.TryCreate(url, UriKind.Absolute, out var targetUri))
                {
                    CloudflareBrowserSolver.ApplyClearanceToCookieContainer(_cookieContainer, targetUri);
                }

                string effectiveUa = CloudflareBrowserSolver.GetCachedUserAgent(url) ?? BrowserUa;

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(Math.Clamp(timeoutMs, 3000, 20000));

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", effectiveUa);
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                req.Headers.TryAddWithoutValidation("Accept-Language", "tr-TR,tr;q=0.9,de-DE,de;q=0.8,en;q=0.6");
                if (!string.IsNullOrWhiteSpace(referer))
                {
                    req.Headers.TryAddWithoutValidation("Referer", referer);
                }

                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? url;

                if (!resp.IsSuccessStatusCode)
                {
                    if (allowBrowserSolver && CloudflareBrowserSolver.IsBotChallengeStatus(resp.StatusCode))
                    {
                        string errHtml = "";
                        try { errHtml = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false); } catch { }

                        if (CloudflareBrowserSolver.IsCloudflareOrBotChallenge(errHtml, resp.StatusCode))
                        {
                            CloudflareBrowserSolver.InvalidateHost(url);
                            var solved = await CloudflareBrowserSolver.SolveUrlAsync(url, referer, _cookieContainer, ct).ConfigureAwait(false);
                            if (solved.Success && !string.IsNullOrWhiteSpace(solved.Html))
                            {
                                return (true, solved.Html, string.IsNullOrWhiteSpace(solved.FinalUrl) ? finalUrl : solved.FinalUrl);
                            }
                        }
                    }

                    return (false, "", finalUrl);
                }

                string html = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

                // Auto-unlock trivial JS cookie gates (e.g. MegaKino fetch("/index.php?yg=token",{credentials:"include"}))
                if (html.Length < 1200 && html.Contains("yg=token", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(finalUrl, UriKind.Absolute, out var gateBase))
                {
                    try
                    {
                        var tokenUri = new Uri(gateBase, "/index.php?yg=token");
                        using var tokReq = new HttpRequestMessage(HttpMethod.Get, tokenUri);
                        tokReq.Headers.TryAddWithoutValidation("User-Agent", effectiveUa);
                        tokReq.Headers.TryAddWithoutValidation("Referer", finalUrl);
                        using var _ = await _http.SendAsync(tokReq, cts.Token).ConfigureAwait(false);

                        using var retryReq = new HttpRequestMessage(HttpMethod.Get, finalUrl);
                        retryReq.Headers.TryAddWithoutValidation("User-Agent", effectiveUa);
                        retryReq.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                        retryReq.Headers.TryAddWithoutValidation("Accept-Language", "tr-TR,tr;q=0.9,de-DE,de;q=0.8,en;q=0.6");
                        retryReq.Headers.TryAddWithoutValidation("Referer", finalUrl);
                        using var retryResp = await _http.SendAsync(retryReq, cts.Token).ConfigureAwait(false);
                        if (retryResp.IsSuccessStatusCode)
                        {
                            html = await retryResp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                            finalUrl = retryResp.RequestMessage?.RequestUri?.ToString() ?? finalUrl;
                        }
                    }
                    catch { }
                }

                if (allowBrowserSolver && CloudflareBrowserSolver.IsCloudflareOrBotChallenge(html))
                {
                    CloudflareBrowserSolver.InvalidateHost(url);
                    var solved = await CloudflareBrowserSolver.SolveUrlAsync(url, referer, _cookieContainer, ct).ConfigureAwait(false);
                    if (solved.Success && !string.IsNullOrWhiteSpace(solved.Html))
                    {
                        return (true, solved.Html, string.IsNullOrWhiteSpace(solved.FinalUrl) ? finalUrl : solved.FinalUrl);
                    }
                    return (false, "", finalUrl);
                }

                return (!string.IsNullOrWhiteSpace(html), html, finalUrl);
            }
            catch
            {
                return (false, "", url);
            }
        }

        public static async Task<(bool Ok, string Body)> PostFormAsync(
            string url,
            IReadOnlyDictionary<string, string> formFields,
            string? referer = null,
            int timeoutMs = 9000,
            CancellationToken ct = default)
        {
            try
            {
                if (Uri.TryCreate(url, UriKind.Absolute, out var postUri))
                    CloudflareBrowserSolver.ApplyClearanceToCookieContainer(_cookieContainer, postUri);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(Math.Clamp(timeoutMs, 3000, 15000));

                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new FormUrlEncodedContent(formFields)
                };
                req.Headers.TryAddWithoutValidation("User-Agent", CloudflareBrowserSolver.GetCachedUserAgent(url) ?? BrowserUa);
                req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                req.Headers.TryAddWithoutValidation("Accept", "application/json, text/html, */*");
                if (!string.IsNullOrWhiteSpace(referer))
                {
                    req.Headers.TryAddWithoutValidation("Referer", referer);
                    if (Uri.TryCreate(referer, UriKind.Absolute, out var ru))
                        req.Headers.TryAddWithoutValidation("Origin", $"{ru.Scheme}://{ru.Host}");
                }

                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return (false, "");
                string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                return (!string.IsNullOrWhiteSpace(body), body);
            }
            catch
            {
                return (false, "");
            }
        }

        public static async Task<(bool Ok, string Body)> PostJsonAsync(
            string url,
            string jsonBody,
            IReadOnlyDictionary<string, string>? extraHeaders = null,
            string? referer = null,
            int timeoutMs = 9000,
            CancellationToken ct = default)
        {
            try
            {
                if (Uri.TryCreate(url, UriKind.Absolute, out var postUri))
                    CloudflareBrowserSolver.ApplyClearanceToCookieContainer(_cookieContainer, postUri);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(Math.Clamp(timeoutMs, 3000, 15000));

                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(jsonBody ?? "{}", Encoding.UTF8, "application/json")
                };
                req.Headers.TryAddWithoutValidation("User-Agent", CloudflareBrowserSolver.GetCachedUserAgent(url) ?? BrowserUa);
                req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                if (!string.IsNullOrWhiteSpace(referer))
                {
                    req.Headers.TryAddWithoutValidation("Referer", referer);
                    if (Uri.TryCreate(referer, UriKind.Absolute, out var ru))
                        req.Headers.TryAddWithoutValidation("Origin", $"{ru.Scheme}://{ru.Host}");
                }
                if (extraHeaders != null)
                {
                    foreach (var kv in extraHeaders)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                            req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }

                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return (false, "");
                string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                return (!string.IsNullOrWhiteSpace(body), body);
            }
            catch
            {
                return (false, "");
            }
        }

        /// <summary>
        /// Extracts embed iframes and direct video links from an arbitrary watch/movie/episode HTML page.
        /// </summary>
        public static List<ExtractedEmbedCandidate> ExtractEmbedsFromWatchHtml(
            string html,
            string pageUrl,
            string defaultLang = "und")
        {
            var results = new List<ExtractedEmbedCandidate>();
            if (string.IsNullOrWhiteSpace(html)) return results;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Uri.TryCreate(pageUrl, UriKind.Absolute, out var baseUri);

            void AddCandidate(string rawUrl, string rawLabel)
            {
                if (string.IsNullOrWhiteSpace(rawUrl) || rawUrl.Contains("${", StringComparison.Ordinal)) return;
                string abs = NormalizeAbsoluteUrl(rawUrl, baseUri);
                if (string.IsNullOrWhiteSpace(abs)) return;
                if (IsIgnoredEmbedUrl(abs)) return;
                if (!seen.Add(abs)) return;

                string label = WebUtility.HtmlDecode(Regex.Replace(rawLabel ?? "", "<.*?>", " ").Trim());
                string lang = VideoSourceVerifier.NormalizeToTrOrDe(null, $"{label} {abs}", defaultLang);
                var qMatch = QualityRegex.Match(label + " " + abs);
                string quality = qMatch.Success ? qMatch.Groups[1].Value.ToUpperInvariant() : "";

                results.Add(new ExtractedEmbedCandidate
                {
                    EmbedUrl = abs,
                    Label = string.IsNullOrWhiteSpace(label) ? GuessHosterLabel(abs) : label,
                    Language = lang,
                    Quality = quality,
                    PageReferer = pageUrl
                });
            }

            // 1. Direct <video> / <source> tags
            foreach (Match m in VideoSourceTagRegex.Matches(html))
                AddCandidate(m.Groups[1].Value, "Direct Video");

            // 2. Direct .m3u8 / .mp4 literals in scripts/HTML
            // Special guard for SPA hydration sites (e.g. artidijitalmedya.com) where 40-100 channel .m3u8 URLs sit in one global JSON blob:
            // isolate ONLY the single stream matching the current page's active autoPlay block or exact slug boundary.
            var directMedia = ExtractMediaUrlsFromText(html);
            if (directMedia.Count >= 3 && baseUri != null)
            {
                string slug = baseUri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
                slug = Regex.Replace(slug, @"\.html?$", "", RegexOptions.IgnoreCase).ToLowerInvariant();
                if (slug.Length >= 2)
                {
                    string escapedSlug = Regex.Escape(slug);
                    var activeAutoPlayMatched = new List<string>();
                    var strictSlugMatched = new List<string>();

                    foreach (var u in directMedia)
                    {
                        int idx = html.IndexOf(u, StringComparison.OrdinalIgnoreCase);
                        bool hasSlugInContext = false;
                        bool isAutoPlayActive = false;

                        if (idx >= 0)
                        {
                            int start = Math.Max(0, idx - 500);
                            int len = Math.Min(html.Length - start, u.Length + 750);
                            string slice = html.Substring(start, len);
                            hasSlugInContext = Regex.IsMatch(slice, $@"(?i)(?:/{escapedSlug}(?:[""'/?#]|$)|""slug""\s*:\s*""{escapedSlug}"")");
                            isAutoPlayActive = slice.Contains("\"autoPlay\":true", StringComparison.OrdinalIgnoreCase) ||
                                               slice.Contains("\"autoplay\":true", StringComparison.OrdinalIgnoreCase);
                        }

                        if (hasSlugInContext && isAutoPlayActive)
                        {
                            activeAutoPlayMatched.Add(u);
                            break;
                        }

                        if (hasSlugInContext || Regex.IsMatch(u, $@"(?i)(?<![a-z0-9]){escapedSlug}(?![a-z0-9])"))
                        {
                            strictSlugMatched.Add(u);
                        }
                    }

                    if (activeAutoPlayMatched.Count > 0)
                    {
                        directMedia = activeAutoPlayMatched;
                    }
                    else if (strictSlugMatched.Count > 0)
                    {
                        directMedia = strictSlugMatched.Take(1).ToList();
                    }
                    else if (directMedia.Count >= 4)
                    {
                        // Global SPA catalog blob did not match this page's slug: never pollute channel with another channel's stream
                        directMedia.Clear();
                    }
                }
            }
            foreach (var direct in directMedia)
                AddCandidate(direct, "Direct Stream");

            // 3. Data-attributes often used by Turkish/German player tabs (including data-player-url on FilmPalast, data-play-url on SerienStream, data-frame/data-video on HDFilmCehennemi)
            foreach (Match m in Regex.Matches(
                html,
                @"(?:data-iframe|data-player-url|data-play-url|data-player|data-embed-url|data-embed|data-video|data-frame|data-src|data-link|data-href|data-url)=[""']([^""']+)[""']([^>]{0,200})>",
                RegexOptions.IgnoreCase))
            {
                string candidate = m.Groups[1].Value.Trim();
                if (candidate.StartsWith("aHR0c", StringComparison.Ordinal))
                {
                    string? dec = TryDecodeBase64Utf8(candidate);
                    if (!string.IsNullOrEmpty(dec) && dec.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        candidate = dec;
                }
                if (candidate.Contains("http", StringComparison.OrdinalIgnoreCase) ||
                    candidate.StartsWith("//") ||
                    candidate.Contains("/redirect/") ||
                    candidate.StartsWith("/r?t=", StringComparison.OrdinalIgnoreCase))
                {
                    AddCandidate(candidate, m.Groups[2].Value);
                }
            }

            // 4. Standard <iframe> elements (extract data-src/data-lazy-src first so src="about:blank" never shadows real player URL)
            foreach (Match im in IframeTagRegex.Matches(html))
            {
                string? bestUrl = null;
                foreach (Match am in IframeAttrUrlRegex.Matches(im.Groups[1].Value))
                {
                    string val = am.Groups[1].Value.Trim();
                    if (string.IsNullOrEmpty(val) || val.Equals("about:blank", StringComparison.OrdinalIgnoreCase) || val.Contains("${"))
                        continue;
                    if (am.Value.StartsWith("data-", StringComparison.OrdinalIgnoreCase) || bestUrl == null)
                        bestUrl = val;
                }
                if (!string.IsNullOrWhiteSpace(bestUrl))
                    AddCandidate(bestUrl, GuessHosterLabel(bestUrl));
            }

            // 5. SerienStream / BurningSeries redirect anchors (/redirect/12345 or /r?t=...)
            foreach (Match m in Regex.Matches(
                html,
                @"href=[""']((?:/redirect/\d+|/r\?t=)[^""']*)[""'][^>]*>([\s\S]{0,300}?)</a>",
                RegexOptions.IgnoreCase))
            {
                AddCandidate(m.Groups[1].Value, m.Groups[2].Value);
            }

            // 6. Common Turkish/German site player embed URLs inside anchors, JSON configs, or KinoGer show(...) JS arrays
            string unescaped = html.Replace("\\/", "/");
            foreach (Match m in Regex.Matches(
                unescaped,
                @"[""']\s*(https?://(?:[^""'\s<>]*?(?:vidmoly|closeload|rapidrame|vidrame|voe|streamtape|vidoza|videzz|filemoon|dood|ds2play|mixdrop|supervideo|ok\.ru|mail\.ru|sibnet|streamwish|filelions|dropload|dr0pstream|gxplayer|firestream|frstream|kinoger|fsst\.online|streamruby|lulustream|vidhide|storage\.diziyou)[^""'\s<>]*))",
                RegexOptions.IgnoreCase))
            {
                AddCandidate(m.Groups[1].Value, GuessHosterLabel(m.Groups[1].Value));
            }

            return results;
        }

        /// <summary>
        /// Resolves an embed/hoster/direct URL to an actual playable stream and verifies live media bytes.
        /// Rejects any source that fails to resolve OR fails the live HTTP/HLS media check.
        /// </summary>
        public static async Task<ResolvedWebStream> ResolveAndVerifyAsync(
            string embedOrMediaUrl,
            string? referer = null,
            string? fallbackLang = null,
            string? labelHint = null,
            bool requirePlayableProbe = true,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(embedOrMediaUrl))
                return new ResolvedWebStream { Success = false, ErrorMessage = "Boş kaynak adresi." };

            string target = embedOrMediaUrl.Trim();
            if (target.StartsWith("geil://", StringComparison.OrdinalIgnoreCase))
            {
                var geilRes = await GeilToService.Instance.ResolveGeilUrlAsync(target, ct).ConfigureAwait(false);
                if (!geilRes.Success || string.IsNullOrWhiteSpace(geilRes.Url))
                    return new ResolvedWebStream { Success = false, SourceEmbedUrl = target, ErrorMessage = geilRes.ErrorMessage };

                var gProbe = requirePlayableProbe
                    ? await VideoSourceVerifier.VerifyPlayableMediaAsync(geilRes.Url, geilRes.Headers, 8000, ct).ConfigureAwait(false)
                    : new MediaProbeResult { IsPlayable = true, FinalUrl = geilRes.Url };

                if (!gProbe.IsPlayable)
                {
                    VideoSourceVerifier.MarkEmbedDead(target);
                    return new ResolvedWebStream { Success = false, SourceEmbedUrl = target, ErrorMessage = gProbe.Reason };
                }

                return new ResolvedWebStream
                {
                    Success = true,
                    StreamUrl = string.IsNullOrEmpty(gProbe.FinalUrl) ? geilRes.Url : gProbe.FinalUrl,
                    SourceEmbedUrl = target,
                    HosterName = "GEIL.TO",
                    Language = fallbackLang ?? "und",
                    IsHls = gProbe.IsHls,
                    IsLive = geilRes.IsLive || gProbe.IsLiveHls,
                    Headers = geilRes.Headers
                };
            }

            if (VideoSourceVerifier.IsEmbedQuarantined(target))
            {
                return new ResolvedWebStream { Success = false, SourceEmbedUrl = target, ErrorMessage = "Ölü kaynak önbellekte karantinada." };
            }

            try
            {
                var candidates = await ExtractCandidatesFromEmbedAsync(target, referer, ct).ConfigureAwait(false);
                foreach (var cand in candidates)
                {
                    ct.ThrowIfCancellationRequested();
                    if (requirePlayableProbe)
                    {
                        var probe = await VideoSourceVerifier.VerifyPlayableMediaAsync(cand.Url, cand.Headers, 8500, ct).ConfigureAwait(false);
                        if (!probe.IsPlayable) continue;

                        return new ResolvedWebStream
                        {
                            Success = true,
                            StreamUrl = string.IsNullOrWhiteSpace(probe.FinalUrl) ? cand.Url : probe.FinalUrl,
                            SourceEmbedUrl = target,
                            HosterName = string.IsNullOrWhiteSpace(cand.Hoster) ? GuessHosterLabel(target) : cand.Hoster,
                            Quality = cand.Quality,
                            Language = VideoSourceVerifier.NormalizeToTrOrDe(null, $"{labelHint} {target}", fallbackLang ?? "und"),
                            IsHls = probe.IsHls,
                            IsLive = probe.IsLiveHls,
                            Headers = cand.Headers
                        };
                    }
                    else
                    {
                        return new ResolvedWebStream
                        {
                            Success = true,
                            StreamUrl = cand.Url,
                            SourceEmbedUrl = target,
                            HosterName = string.IsNullOrWhiteSpace(cand.Hoster) ? GuessHosterLabel(target) : cand.Hoster,
                            Quality = cand.Quality,
                            Language = VideoSourceVerifier.NormalizeToTrOrDe(null, $"{labelHint} {target}", fallbackLang ?? "und"),
                            IsHls = cand.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase),
                            Headers = cand.Headers
                        };
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[HosterResolver] Failed resolving {target}: {ex.Message}");
            }

            VideoSourceVerifier.MarkEmbedDead(target);
            return new ResolvedWebStream
            {
                Success = false,
                SourceEmbedUrl = target,
                HosterName = GuessHosterLabel(target),
                ErrorMessage = "Video bağlantısı çözümlenemedi veya canlı test başarısız."
            };
        }

        private sealed class StreamCandidate
        {
            public string Url { get; set; } = "";
            public string Hoster { get; set; } = "";
            public string Quality { get; set; } = "";
            public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private static async Task<List<StreamCandidate>> ExtractCandidatesFromEmbedAsync(string embedUrl, string? referer, CancellationToken ct, int depth = 0)
        {
            var list = new List<StreamCandidate>();
            if (depth > 2) return list;
            if (!Uri.TryCreate(embedUrl, UriKind.Absolute, out var uri))
                return list;

            string pathLower = uri.AbsolutePath.ToLowerInvariant();
            string hostLower = uri.Host.ToLowerInvariant();

            // Direct media URL already?
            if (pathLower.EndsWith(".m3u8") || pathLower.EndsWith(".mp4") || pathLower.EndsWith(".mkv") || pathLower.EndsWith(".webm") || pathLower.EndsWith(".ts"))
            {
                var h = BuildOriginRefererHeaders(embedUrl, referer ?? embedUrl);
                list.Add(new StreamCandidate { Url = embedUrl, Hoster = "Direct", Headers = h });
                return list;
            }

            // Handle site redirect endpoints (e.g. serienstream.to/redirect/12345 or /r?t=...)
            string activeEmbedUrl = embedUrl;
            string effectiveReferer = referer ?? $"{uri.Scheme}://{uri.Host}/";
            if (pathLower.Contains("/redirect/") || pathLower.Contains("/out/") || pathLower.Contains("/go/") || pathLower == "/r")
            {
                activeEmbedUrl = await FollowRedirectStepAsync(embedUrl, effectiveReferer, ct).ConfigureAwait(false);
                if (Uri.TryCreate(activeEmbedUrl, UriKind.Absolute, out var redirUri))
                {
                    uri = redirUri;
                    hostLower = uri.Host.ToLowerInvariant();
                    effectiveReferer = $"{uri.Scheme}://{uri.Host}/";
                }
            }

            var (ok, html, finalUrl) = await FetchHtmlAsync(activeEmbedUrl, effectiveReferer, 12000, ct).ConfigureAwait(false);
            if (!ok || string.IsNullOrWhiteSpace(html)) return list;

            Uri.TryCreate(finalUrl, UriKind.Absolute, out var finalUri);
            string finalHost = finalUri?.Host?.ToLowerInvariant() ?? hostLower;
            string originUrl = finalUri != null ? $"{finalUri.Scheme}://{finalUri.Host}" : $"{uri.Scheme}://{uri.Host}";
            var stdHeaders = BuildOriginRefererHeaders(originUrl, finalUrl);

            // Check if page immediately JS-redirects to another URL/hoster (VOE, Vidmoly.to token jump, etc.)
            var jsRedirMatch = Regex.Match(
                html,
                @"window\.location(?:\.href\s*=|\s*=|\.replace\s*\()\s*['""](https?://[^'""]+)['""]",
                RegexOptions.IgnoreCase);
            if (jsRedirMatch.Success)
            {
                string nextUrl = jsRedirMatch.Groups[1].Value.Trim();
                if (!string.Equals(nextUrl, finalUrl, StringComparison.OrdinalIgnoreCase))
                {
                    var (ok2, html2, finalUrl2) = await FetchHtmlAsync(nextUrl, finalUrl, 10000, ct).ConfigureAwait(false);
                    if (ok2 && !string.IsNullOrWhiteSpace(html2))
                    {
                        html = html2;
                        finalUrl = finalUrl2;
                        if (Uri.TryCreate(finalUrl2, UriKind.Absolute, out var u2))
                        {
                            finalUri = u2;
                            finalHost = u2.Host.ToLowerInvariant();
                            originUrl = $"{u2.Scheme}://{u2.Host}";
                            stdHeaders = BuildOriginRefererHeaders(originUrl, finalUrl2);
                        }
                    }
                }
            }

            // Unpack Dean Edwards packed JS blocks inside the page
            string unpacked = UnpackAllPackedJs(html);
            string combined = html + "\n" + unpacked;

            // 1. Doodstream special /pass_md5/ handshake
            if (finalHost.Contains("dood") || finalHost.Contains("ds2play") || finalHost.Contains("d000d") || combined.Contains("/pass_md5/"))
            {
                var passMatch = Regex.Match(combined, @"['""](/pass_md5/[^'""]+)['""]");
                if (passMatch.Success && finalUri != null)
                {
                    string passUrl = $"{finalUri.Scheme}://{finalUri.Host}{passMatch.Groups[1].Value}";
                    var (passOk, passPrefix, _) = await FetchHtmlAsync(passUrl, finalUrl, 8000, ct).ConfigureAwait(false);
                    if (passOk && passPrefix.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    {
                        string token = "";
                        var tokMatch = Regex.Match(combined, @"token=([A-Za-z0-9]+)");
                        if (tokMatch.Success) token = tokMatch.Groups[1].Value;
                        string expiry = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
                        string directDood = $"{passPrefix.Trim()}stream?token={token}&expiry={expiry}";
                        list.Add(new StreamCandidate { Url = directDood, Hoster = "DoodStream", Headers = stdHeaders });
                    }
                }
            }

            // 2. GXPlayer (MegaKino/StreamCloud) JSON var video = {...} -> /alternative_stream/... & /m3u8/.../master.txt
            if (finalHost.Contains("gxplayer") || (combined.Contains("alternativeStreamLink") && combined.Contains("var video")))
            {
                var gxMatch = Regex.Match(combined, @"var\s+video\s*=\s*(\{[^;]+\});", RegexOptions.Singleline);
                if (gxMatch.Success && finalUri != null)
                {
                    try
                    {
                        var vj = JObject.Parse(gxMatch.Groups[1].Value);
                        string uid = vj["uid"]?.ToString() ?? "";
                        string md5 = vj["md5"]?.ToString() ?? "";
                        string vid = vj["id"]?.ToString() ?? "";
                        string status = vj["status"]?.ToString() ?? "1";
                        if (!string.IsNullOrEmpty(uid) && !string.IsNullOrEmpty(md5))
                        {
                            string altHls = $"{originUrl}/alternative_stream/{uid}/{md5}/master.m3u8";
                            list.Add(new StreamCandidate { Url = altHls, Hoster = "GXPlayer", Headers = stdHeaders });
                            if (!string.IsNullOrEmpty(vid))
                            {
                                string txtHls = $"{originUrl}/m3u8/{uid}/{md5}/master.txt?s=1&id={vid}&cache={status}";
                                list.Add(new StreamCandidate { Url = txtHls, Hoster = "GXPlayer", Headers = stdHeaders });
                            }
                        }
                    }
                    catch { }
                }
            }

            // 3. Streamtape obfuscated token URL reconstruction
            if (finalHost.Contains("streamtape") || finalHost.Contains("strtape") || finalHost.Contains("tapebadger"))
            {
                foreach (var stUrl in ExtractStreamtapeUrls(combined))
                {
                    string resolvedMp4 = await FollowRedirectStepAsync(stUrl, finalUrl, ct).ConfigureAwait(false);
                    list.Add(new StreamCandidate { Url = resolvedMp4, Hoster = "Streamtape", Headers = stdHeaders });
                }
            }

            // 4. VOE encoded Base64/JSON or prompt/sources extraction
            if (finalHost.Contains("voe") || combined.Contains("voe-player") || combined.Contains("prompt("))
            {
                foreach (var voeUrl in ExtractVoeUrls(combined))
                {
                    list.Add(new StreamCandidate { Url = voeUrl, Hoster = "VOE", Headers = stdHeaders });
                }
            }

            // 5. Mixdrop MDCore.wurl
            if (finalHost.Contains("mixdrop") || combined.Contains("MDCore.wurl"))
            {
                var wurlMatch = Regex.Match(combined, @"MDCore\.wurl\s*=\s*[""']([^""']+)[""']");
                if (wurlMatch.Success)
                {
                    string wurl = wurlMatch.Groups[1].Value.Trim();
                    if (wurl.StartsWith("//")) wurl = "https:" + wurl;
                    list.Add(new StreamCandidate { Url = wurl, Hoster = "Mixdrop", Headers = stdHeaders });
                }
            }

            // 6. Ok.ru flashvars / metadata JSON (parse JSON cleanly so \\u0026 unescapes accurately)
            if (finalHost.Contains("ok.ru") || finalHost.Contains("odnoklassniki"))
            {
                var metaMatch = Regex.Match(combined, @"data-options=[""']([^""']+)[""']");
                if (metaMatch.Success)
                {
                    string decoded = WebUtility.HtmlDecode(metaMatch.Groups[1].Value);
                    try
                    {
                        var optObj = JObject.Parse(decoded);
                        string? metaStr = optObj["flashvars"]?["metadata"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(metaStr))
                        {
                            var metaObj = JObject.Parse(metaStr);
                            string? hlsUrl = metaObj["hlsManifestUrl"]?.ToString() ?? metaObj["ondemandHls"]?.ToString();
                            if (!string.IsNullOrWhiteSpace(hlsUrl))
                                list.Add(new StreamCandidate { Url = hlsUrl, Hoster = "OK.ru", Headers = stdHeaders });
                            if (metaObj["videos"] is JArray vids)
                            {
                                foreach (var v in vids.Reverse())
                                {
                                    string? vu = v["url"]?.ToString();
                                    if (!string.IsNullOrWhiteSpace(vu))
                                        list.Add(new StreamCandidate { Url = vu, Hoster = "OK.ru", Quality = v["name"]?.ToString() ?? "", Headers = stdHeaders });
                                }
                            }
                        }
                    }
                    catch { }

                    foreach (var u in ExtractMediaUrlsFromText(decoded))
                        list.Add(new StreamCandidate { Url = u, Hoster = "OK.ru", Headers = stdHeaders });
                }
            }

            // 7. Decode any atob('...') Base64 direct URLs
            foreach (Match bm in Base64LiteralRegex.Matches(combined))
            {
                string? dec = TryDecodeBase64Utf8(bm.Groups[1].Value);
                if (!string.IsNullOrWhiteSpace(dec))
                {
                    foreach (var u in ExtractMediaUrlsFromText(dec))
                        list.Add(new StreamCandidate { Url = u, Hoster = GuessHosterLabel(finalUrl), Headers = stdHeaders });
                }
            }

            // 8. Standard JWPlayer / Playerjs / HLS / MP4 regex sweep across HTML + unpacked JS
            foreach (var u in ExtractMediaUrlsFromText(combined))
            {
                list.Add(new StreamCandidate { Url = u, Hoster = GuessHosterLabel(finalUrl), Headers = stdHeaders });
            }

            // 9. Nested 1-hop iframe unwrap (common on Diziyou / Live TV channel wrapper pages)
            if (list.Count == 0 && depth == 0)
            {
                foreach (Match im in IframeTagRegex.Matches(html))
                {
                    string? rawNested = null;
                    foreach (Match am in IframeAttrUrlRegex.Matches(im.Groups[1].Value))
                    {
                        string val = am.Groups[1].Value.Trim();
                        if (string.IsNullOrEmpty(val) || val.Equals("about:blank", StringComparison.OrdinalIgnoreCase) || val.Contains("${"))
                            continue;
                        if (am.Value.StartsWith("data-", StringComparison.OrdinalIgnoreCase) || rawNested == null)
                            rawNested = val;
                    }
                    if (string.IsNullOrWhiteSpace(rawNested)) continue;
                    string nested = NormalizeAbsoluteUrl(rawNested, finalUri);
                    if (string.IsNullOrWhiteSpace(nested) || IsIgnoredEmbedUrl(nested)) continue;
                    if (string.Equals(nested, finalUrl, StringComparison.OrdinalIgnoreCase)) continue;
                    var nestedCands = await ExtractCandidatesFromEmbedAsync(nested, finalUrl, ct, depth + 1).ConfigureAwait(false);
                    list.AddRange(nestedCands);
                    if (list.Count >= 4) break;
                }
            }

            // Deduplicate preferring .m3u8 over .mp4 and higher resolution variants over 360p
            return list
                .Where(c => Uri.TryCreate(c.Url, UriKind.Absolute, out var cu) &&
                            (cu.Scheme == Uri.UriSchemeHttp || cu.Scheme == Uri.UriSchemeHttps))
                .GroupBy(c => c.Url, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderByDescending(c => c.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ? 2 : 1)
                .ThenByDescending(c => c.Url.Contains("1080p", StringComparison.OrdinalIgnoreCase) ? 3 : (c.Url.Contains("720p", StringComparison.OrdinalIgnoreCase) ? 2 : (c.Url.Contains("360p", StringComparison.OrdinalIgnoreCase) ? 0 : 1)))
                .ToList();
        }

        private static async Task<string> FollowRedirectStepAsync(string url, string referer, CancellationToken ct)
        {
            try
            {
                if (Uri.TryCreate(url, UriKind.Absolute, out var redirTargetUri))
                    CloudflareBrowserSolver.ApplyClearanceToCookieContainer(_cookieContainer, redirTargetUri);

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", CloudflareBrowserSolver.GetCachedUserAgent(url) ?? BrowserUa);
                if (!string.IsNullOrWhiteSpace(referer))
                    req.Headers.TryAddWithoutValidation("Referer", referer);

                using var resp = await _noRedirectHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if ((int)resp.StatusCode >= 300 && (int)resp.StatusCode < 400 && resp.Headers.Location != null)
                {
                    var loc = resp.Headers.Location;
                    return loc.IsAbsoluteUri ? loc.ToString() : new Uri(new Uri(url), loc).ToString();
                }
            }
            catch { }
            return url;
        }

        private static List<string> ExtractStreamtapeUrls(string html)
        {
            var urls = new List<string>();
            // Pattern: document.getElementById('robotlink').innerHTML = '//streamtape.com/get_video?'+ ('xcd...').substring(2).substring(1)
            foreach (Match m in Regex.Matches(
                html,
                @"(?:robotlink|norobotlink|ideoolink)['""]\)\.innerHTML\s*=\s*['""]([^'""]+)['""]\s*\+\s*\(?['""]([^'""]+)['""]\)?(?:\.substring\((\d+)\))?(?:\.substring\((\d+)\))?",
                RegexOptions.IgnoreCase))
            {
                string left = m.Groups[1].Value;
                string right = m.Groups[2].Value;
                int s1 = int.TryParse(m.Groups[3].Value, out int v1) ? v1 : 0;
                int s2 = int.TryParse(m.Groups[4].Value, out int v2) ? v2 : 0;
                if (s1 > 0 && s1 < right.Length) right = right.Substring(s1);
                if (s2 > 0 && s2 < right.Length) right = right.Substring(s2);
                string combined = (left + right).Trim();
                if (combined.StartsWith("//")) combined = "https:" + combined;
                if (combined.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    if (!combined.Contains("&stream=1")) combined += "&stream=1";
                    urls.Add(combined);
                }
            }
            return urls;
        }

        private static List<string> ExtractVoeUrls(string html)
        {
            var list = new List<string>();

            // Standard VOE hls/mp4 properties
            foreach (Match m in Regex.Matches(html, @"[""'](?:hls|mp4|file)[""']\s*:\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase))
            {
                string val = m.Groups[1].Value.Trim();
                if (!val.StartsWith("http", StringComparison.OrdinalIgnoreCase) && val.Length > 20)
                {
                    val = TryDecodeBase64Utf8(val) ?? val;
                }
                if (val.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    list.Add(val);
            }

            // JSON payload embedded in <script type="application/json">["..."]</script>
            foreach (Match m in Regex.Matches(html, @"<script[^>]*type=[""']application/json[""'][^>]*>\s*\[""([^""]+)""\]", RegexOptions.IgnoreCase))
            {
                string encoded = m.Groups[1].Value;
                string? decoded = TryDecodeVoePayload(encoded);
                if (!string.IsNullOrEmpty(decoded))
                {
                    list.AddRange(ExtractMediaUrlsFromText(decoded));
                }
            }

            return list;
        }

        private static string? TryDecodeVoePayload(string raw)
        {
            try
            {
                // Step 1: ROT13 ASCII letters
                var sb = new StringBuilder(raw.Length);
                foreach (char c in raw)
                {
                    if (c >= 'a' && c <= 'z') sb.Append((char)('a' + (c - 'a' + 13) % 26));
                    else if (c >= 'A' && c <= 'Z') sb.Append((char)('A' + (c - 'A' + 13) % 26));
                    else sb.Append(c);
                }
                string step1 = Regex.Replace(sb.ToString(), @"(@\^|\^\^|~@|%\?|\*~|!!|#&)", "");
                string? step2 = TryDecodeBase64Utf8(step1);
                if (string.IsNullOrEmpty(step2)) return null;

                // Reverse and shift -3
                char[] rev = step2.ToCharArray();
                Array.Reverse(rev);
                for (int i = 0; i < rev.Length; i++) rev[i] = (char)(rev[i] - 3);
                string step3 = new string(rev);
                return TryDecodeBase64Utf8(step3) ?? step3;
            }
            catch
            {
                return null;
            }
        }

        public static string UnpackAllPackedJs(string input)
        {
            if (string.IsNullOrWhiteSpace(input) || !input.Contains("eval(function(p,a,c,k,e,", StringComparison.Ordinal))
                return "";

            var sb = new StringBuilder();
            foreach (Match m in PackedJsRegex.Matches(input))
            {
                try
                {
                    string quote1 = m.Groups[1].Value;
                    string p = m.Groups[2].Value
                        .Replace($"\\{quote1}", quote1)
                        .Replace("\\\\", "\\");
                    int a = int.Parse(m.Groups[3].Value);
                    int c = int.Parse(m.Groups[4].Value);
                    string[] k = m.Groups[6].Value.Split('|');

                    string unpacked = UnpackDeanEdwards(p, a, c, k);
                    if (!string.IsNullOrWhiteSpace(unpacked))
                        sb.AppendLine(unpacked);
                }
                catch { }
            }
            return sb.ToString();
        }

        private static string UnpackDeanEdwards(string p, int a, int c, string[] k)
        {
            const string alphabet = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";

            string EncodeBase(int num, int radix)
            {
                if (radix <= 1) return num.ToString();
                if (num == 0) return "0";
                var res = new Stack<char>();
                int n = num;
                while (n > 0)
                {
                    res.Push(radix <= alphabet.Length ? alphabet[n % radix] : '?');
                    n /= radix;
                }
                return new string(res.ToArray());
            }

            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = c - 1; i >= 0; i--)
            {
                string key = EncodeBase(i, a);
                string val = (i < k.Length && !string.IsNullOrEmpty(k[i])) ? k[i] : key;
                dict[key] = val;
            }

            return Regex.Replace(p, @"\b[0-9a-zA-Z]+\b", match =>
                dict.TryGetValue(match.Value, out var replacement) ? replacement : match.Value);
        }

        private static List<string> ExtractMediaUrlsFromText(string text)
        {
            var urls = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return urls;

            string unescaped = text
                .Replace("\\\\u0026", "&")
                .Replace("\\u0026", "&")
                .Replace("\\u002F", "/")
                .Replace("\\u002f", "/")
                .Replace("\\/", "/");

            foreach (Match m in DirectMediaUrlRegex.Matches(unescaped))
            {
                string u = m.Groups[1].Value.Replace("\\/", "/").Trim();
                if (IsValidVideoAssetUrl(u) && !urls.Contains(u, StringComparer.OrdinalIgnoreCase))
                    urls.Add(u);
            }

            foreach (Match m in EscapedMediaUrlRegex.Matches(text))
            {
                string u = m.Groups[1].Value.Replace("\\u002F", "/").Replace("\\u002f", "/").Trim();
                if (IsValidVideoAssetUrl(u) && !urls.Contains(u, StringComparer.OrdinalIgnoreCase))
                    urls.Add(u);
            }

            return urls;
        }

        private static bool IsValidVideoAssetUrl(string u)
        {
            string lower = u.ToLowerInvariant();
            if (lower.Contains("thumbnail") || lower.Contains("sprite") || lower.Contains("preview.") || lower.Contains("/ads/") || lower.Contains("robots.txt"))
                return false;
            if (lower.Contains(".txt") && !lower.Contains("master.txt") && !lower.Contains("m3u8"))
                return false;
            return lower.Contains(".m3u8") || lower.Contains(".mp4") || lower.Contains(".mkv") || lower.Contains(".webm") || lower.Contains("master.txt");
        }

        private static bool IsIgnoredEmbedUrl(string absUrl)
        {
            string lower = absUrl.ToLowerInvariant();
            return lower.Contains("facebook.com/plugins") ||
                   lower.Contains("twitter.com") ||
                   lower.Contains("youtube.com/embed") ||
                   lower.Contains("youtube-nocookie.com/embed") ||
                   lower.Contains("googletagmanager") ||
                   lower.Contains("doubleclick") ||
                   lower.Contains("admediaroom") ||
                   lower.Contains("disqus") ||
                   lower.Contains("recaptcha") ||
                   lower.Contains("google.com/recaptcha") ||
                   lower.EndsWith(".jpg") ||
                   lower.EndsWith(".png") ||
                   lower.EndsWith(".webp") ||
                   lower.EndsWith(".svg") ||
                   lower.EndsWith(".css") ||
                   lower.EndsWith(".js");
        }

        private static string NormalizeAbsoluteUrl(string raw, Uri? baseUri)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = WebUtility.HtmlDecode(raw.Trim());
            if (s.StartsWith("//"))
                return (baseUri?.Scheme ?? "https") + ":" + s;
            if (Uri.TryCreate(s, UriKind.Absolute, out var abs))
                return abs.ToString();
            if (baseUri != null && Uri.TryCreate(baseUri, s, out var rel))
                return rel.ToString();
            return "";
        }

        private static Dictionary<string, string> BuildOriginRefererHeaders(string origin, string referer)
        {
            string ua = CloudflareBrowserSolver.GetCachedUserAgent(referer)
                ?? CloudflareBrowserSolver.GetCachedUserAgent(origin)
                ?? BrowserUa;

            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["User-Agent"] = ua,
                ["Referer"] = referer
            };
            if (Uri.TryCreate(origin, UriKind.Absolute, out var ou))
            {
                dict["Origin"] = $"{ou.Scheme}://{ou.Host}";
            }
            string? cookie = CloudflareBrowserSolver.GetCachedCookieHeader(referer)
                ?? CloudflareBrowserSolver.GetCachedCookieHeader(origin);
            if (!string.IsNullOrWhiteSpace(cookie))
            {
                dict["Cookie"] = cookie;
            }
            return dict;
        }

        private static string? TryDecodeBase64Utf8(string b64)
        {
            try
            {
                string clean = b64.Trim().Replace('-', '+').Replace('_', '/');
                int mod = clean.Length % 4;
                if (mod > 0) clean = clean.PadRight(clean.Length + (4 - mod), '=');
                byte[] bytes = Convert.FromBase64String(clean);
                string s = Encoding.UTF8.GetString(bytes);
                return s.Any(ch => char.IsControl(ch) && ch != '\n' && ch != '\r' && ch != '\t') ? null : s;
            }
            catch
            {
                return null;
            }
        }

        public static string GuessHosterLabel(string url)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var u))
            {
                string host = u.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase);
                if (host.Contains("vidmoly")) return "Vidmoly";
                if (host.Contains("closeload")) return "CloseLoad";
                if (host.Contains("rapidrame") || host.Contains("vidrame")) return "Rapidrame";
                if (host.Contains("voe")) return "VOE";
                if (host.Contains("streamtape") || host.Contains("strtape")) return "Streamtape";
                if (host.Contains("vidoza") || host.Contains("videzz")) return "Vidoza";
                if (host.Contains("filemoon")) return "Filemoon";
                if (host.Contains("dood") || host.Contains("ds2play")) return "DoodStream";
                if (host.Contains("mixdrop")) return "Mixdrop";
                if (host.Contains("supervideo")) return "SuperVideo";
                if (host.Contains("dropload") || host.Contains("dr0pstream")) return "Dropload";
                if (host.Contains("gxplayer")) return "GXPlayer";
                if (host.Contains("firestream") || host.Contains("frstream")) return "Firestream";
                if (host.Contains("diziyou")) return "Diziyou";
                if (host.Contains("vidhide") || host.Contains("streamwish") || host.Contains("lulustream")) return host.Split('.')[0];
                if (host.Contains("ok.ru")) return "OK.ru";
                return host;
            }
            return "Web";
        }
    }
}
