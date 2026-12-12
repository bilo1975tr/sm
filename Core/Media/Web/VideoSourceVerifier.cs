using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using StreamMesh.Core.Media.Ai;
using StreamMesh.Core.Network;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Media.Web
{
    public sealed class MediaProbeResult
    {
        public bool IsPlayable { get; set; }
        public string FinalUrl { get; set; } = "";
        public string ContentType { get; set; } = "";
        public bool IsHls { get; set; }
        public bool IsLiveHls { get; set; }
        public string Reason { get; set; } = "";
    }

    /// <summary>
    /// Centralized live video verification gate & strict Turkish/German language filter.
    /// Fail-closed: rejects dead embeds, HTML/Cloudflare block pages, empty playlists, and off-language sources.
    /// </summary>
    public static class VideoSourceVerifier
    {
        private static readonly ConcurrentDictionary<string, (MediaProbeResult Result, DateTime ExpiresAt)> _probeCache =
            new(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, DateTime> _deadEmbedQuarantine =
            new(StringComparer.OrdinalIgnoreCase);

        private static readonly HttpClient _probeClient;

        private static readonly string[] DeadBodyMarkers =
        {
            "<html", "<!doctype", "<head", "<body", "<script",
            "cf-browser-verification", "attention required", "just a moment",
            "file was deleted", "video has been removed", "file not found",
            "404 not found", "access denied", "video not found", "no longer available",
            "dosya bulunamadı", "video silinmiş", "datei nicht gefunden", "wurde gelöscht"
        };

        private static readonly Regex TrSignalRegex = new(
            @"(?i)\b(tr|tur|turkish|türkçe|turkce|dublaj|altyaz[ıi]l?[ıi]?|yerli|tr-dub|tr-alt|trdub|tralt)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex DeSignalRegex = new(
            @"(?i)\b(de|ger|deu|german|deutsch|gerdub|gersub|dl|deutschland|österreich|schweiz|staffel|folge|synchro)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ForeignOnlySignalRegex = new(
            @"(?i)\b(eng|english|englisch|ingilizce|engsub|sub[\s_-]*eng|vostfr|esp|spanish|espanol|español|french|francais|français|russian|русский|arabic|italian|italiano|portuguese|polish|dutch|japanese|korean|hindi)\b|(?:^|[\s\[\(\|•\-])(?:en|es|fr|ru|ar|it|pl|nl)(?:$|[\s\]\)\|•\-])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex StripUrlRegex = new(
            @"https?://\S+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static VideoSourceVerifier()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 6,
                UseCookies = true,
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            _probeClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(12)
            };
        }

        public static bool IsEmbedQuarantined(string? embedUrl)
        {
            if (string.IsNullOrWhiteSpace(embedUrl)) return true;
            if (_deadEmbedQuarantine.TryGetValue(embedUrl.Trim(), out var until))
            {
                if (until > DateTime.UtcNow) return true;
                _deadEmbedQuarantine.TryRemove(embedUrl.Trim(), out _);
            }
            return false;
        }

        public static void MarkEmbedDead(string? embedUrl, int quarantineMinutes = 30)
        {
            if (string.IsNullOrWhiteSpace(embedUrl)) return;
            _deadEmbedQuarantine[embedUrl.Trim()] = DateTime.UtcNow.AddMinutes(quarantineMinutes);
        }

        public static void ClearQuarantine()
        {
            _deadEmbedQuarantine.Clear();
            _probeCache.Clear();
            CloudflareBrowserSolver.ClearCache();
        }

        public static int DeadQuarantineCount => _deadEmbedQuarantine.Count(kv => kv.Value > DateTime.UtcNow);

        /// <summary>
        /// Evaluates whether source language signals match strict Turkish / German requirement.
        /// Accepts explicit TR or DE tokens; rejects explicit foreign-only (EN/FR/ES/RU/etc.) tokens.
        /// </summary>
        public static bool IsAllowedTurkishOrGerman(
            IEnumerable<string>? explicitLanguages,
            string? labelOrTitle,
            string? siteDefaultLang = null,
            bool allowUnknownIfSiteIsTrDe = true)
        {
            bool hasTr = false;
            bool hasDe = false;
            bool hasExplicitForeign = false;

            if (explicitLanguages != null)
            {
                foreach (var raw in explicitLanguages)
                {
                    string l = (raw ?? "").Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(l) || l == "und") continue;

                    if (l is "tr" or "tur" or "tr-tr" or "turkish" or "türkçe" or "turkce")
                    {
                        hasTr = true;
                    }
                    else if (l is "de" or "ger" or "deu" or "de-de" or "de-at" or "de-ch" or "german" or "deutsch" or "gerdub" or "gersub" or "dl")
                    {
                        hasDe = true;
                    }
                    else
                    {
                        hasExplicitForeign = true;
                    }
                }
            }

            if (hasTr || hasDe) return true;

            string text = StripUrlRegex.Replace(labelOrTitle ?? "", " ").Trim();
            if (!string.IsNullOrEmpty(text))
            {
                if (TrSignalRegex.IsMatch(text)) hasTr = true;
                if (DeSignalRegex.IsMatch(text)) hasDe = true;
                if (hasTr || hasDe) return true;

                // Check OfflineLanguageDetector on title/label
                string detected = OfflineLanguageDetector.Detect(text, null, null, null, null, null).IsoCode;
                if (detected == "tr" || detected == "de") return true;

                if (ForeignOnlySignalRegex.IsMatch(text)) hasExplicitForeign = true;
            }

            if (hasExplicitForeign) return false;

            if (allowUnknownIfSiteIsTrDe &&
                (string.Equals(siteDefaultLang, "tr", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(siteDefaultLang, "de", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return false;
        }

        public static string NormalizeToTrOrDe(IEnumerable<string>? explicitLanguages, string? labelOrTitle, string fallbackLang = "und")
        {
            if (explicitLanguages != null)
            {
                foreach (var raw in explicitLanguages)
                {
                    string l = (raw ?? "").Trim().ToLowerInvariant();
                    if (l is "tr" or "tur" or "tr-tr" or "turkish" or "türkçe" or "turkce") return "tr";
                    if (l is "de" or "ger" or "deu" or "de-de" or "german" or "deutsch" or "gerdub" or "gersub" or "dl") return "de";
                }
            }

            string text = StripUrlRegex.Replace(labelOrTitle ?? "", " ").Trim();
            if (!string.IsNullOrEmpty(text))
            {
                if (TrSignalRegex.IsMatch(text)) return "tr";
                if (DeSignalRegex.IsMatch(text)) return "de";
                string detected = OfflineLanguageDetector.Detect(text, null, null, null, null, null).IsoCode;
                if (detected == "tr" || detected == "de") return detected;
            }

            return string.Equals(fallbackLang, "tr", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(fallbackLang, "de", StringComparison.OrdinalIgnoreCase)
                ? fallbackLang.ToLowerInvariant()
                : "und";
        }

        /// <summary>
        /// Performs a strict live HTTP probe against a resolved direct video/HLS URL.
        /// Rejects Cloudflare HTML pages, empty responses, 4xx/5xx errors, and invalid manifests.
        /// </summary>
        public static async Task<MediaProbeResult> VerifyPlayableMediaAsync(
            string mediaUrl,
            IReadOnlyDictionary<string, string>? headers = null,
            int timeoutMs = 8000,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(mediaUrl))
                return new MediaProbeResult { IsPlayable = false, Reason = "Boş akış adresi." };

            string cleanUrl = mediaUrl.Trim();
            if (!Uri.TryCreate(cleanUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return new MediaProbeResult { IsPlayable = false, Reason = "Geçersiz HTTP/HTTPS protokolü." };
            }

            string cacheKey = cleanUrl + "|" + (headers != null && headers.TryGetValue("Referer", out var refVal) ? refVal : "");
            if (_probeCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
                return cached.Result;

            var result = await ProbeCoreAsync(uri, headers, timeoutMs, followHlsVariant: true, ct).ConfigureAwait(false);
            int ttlMinutes = result.IsPlayable ? 10 : 5;
            _probeCache[cacheKey] = (result, DateTime.UtcNow.AddMinutes(ttlMinutes));
            return result;
        }

        private static async Task<MediaProbeResult> ProbeCoreAsync(
            Uri uri,
            IReadOnlyDictionary<string, string>? headers,
            int timeoutMs,
            bool followHlsVariant,
            CancellationToken ct)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(Math.Clamp(timeoutMs, 3000, 15000));

                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                string ua = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

                if (headers != null)
                {
                    foreach (var kv in headers)
                    {
                        if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value)) continue;
                        if (string.Equals(kv.Key, "Host", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (string.Equals(kv.Key, "User-Agent", StringComparison.OrdinalIgnoreCase))
                        {
                            ua = kv.Value;
                            continue;
                        }
                        req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }
                req.Headers.TryAddWithoutValidation("User-Agent", ua);
                req.Headers.TryAddWithoutValidation("Accept", "*/*");

                string urlLower = uri.AbsoluteUri.ToLowerInvariant();
                bool likelyBinary = urlLower.Contains(".mp4") || urlLower.Contains(".mkv") || urlLower.Contains(".webm");
                if (likelyBinary)
                {
                    req.Headers.TryAddWithoutValidation("Range", "bytes=0-65535");
                }

                using var resp = await _probeClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.Forbidden && headers != null && headers.ContainsKey("Origin"))
                {
                    var noOrigin = headers
                        .Where(kv => !string.Equals(kv.Key, "Origin", StringComparison.OrdinalIgnoreCase))
                        .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                    return await ProbeCoreAsync(uri, noOrigin, timeoutMs, followHlsVariant, ct).ConfigureAwait(false);
                }

                if (!resp.IsSuccessStatusCode)
                {
                    return new MediaProbeResult
                    {
                        IsPlayable = false,
                        FinalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? uri.ToString(),
                        Reason = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}"
                    };
                }

                string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? uri.ToString();
                string mediaType = resp.Content?.Headers?.ContentType?.MediaType?.ToLowerInvariant() ?? "";

                using var stream = await resp.Content!.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                byte[] buffer = new byte[4096];
                int totalRead = 0;
                while (totalRead < buffer.Length)
                {
                    int read = await stream.ReadAsync(buffer, totalRead, buffer.Length - totalRead, cts.Token).ConfigureAwait(false);
                    if (read <= 0) break;
                    totalRead += read;
                    if (totalRead >= 512 && !mediaType.Contains("mpegurl")) break;
                }

                if (totalRead == 0)
                {
                    return new MediaProbeResult { IsPlayable = false, FinalUrl = finalUrl, Reason = "Boş akış yanıtı (0 bayt)." };
                }

                string headUtf8 = Encoding.UTF8.GetString(buffer, 0, totalRead);
                string headLower = headUtf8.ToLowerInvariant();

                // Reject HTML/Cloudflare/dead host error pages
                if (mediaType.Contains("text/html") || mediaType.Contains("application/xhtml"))
                {
                    return new MediaProbeResult { IsPlayable = false, FinalUrl = finalUrl, ContentType = mediaType, Reason = "HTML sayfası döndü (gerçek video değil)." };
                }
                foreach (var marker in DeadBodyMarkers)
                {
                    if (headLower.Contains(marker))
                    {
                        return new MediaProbeResult { IsPlayable = false, FinalUrl = finalUrl, ContentType = mediaType, Reason = $"Hata/bot sayfası tespit edildi ({marker})." };
                    }
                }

                bool looksLikeHls = headUtf8.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase) ||
                                    mediaType.Contains("mpegurl") ||
                                    finalUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);

                if (looksLikeHls)
                {
                    if (!headUtf8.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                    {
                        return new MediaProbeResult { IsPlayable = false, FinalUrl = finalUrl, ContentType = mediaType, Reason = "Geçersiz HLS manifesti (#EXTM3U yok)." };
                    }

                    bool hasPlaylistTag =
                        headUtf8.Contains("#EXTINF", StringComparison.OrdinalIgnoreCase) ||
                        headUtf8.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase) ||
                        headUtf8.Contains("#EXT-X-TARGETDURATION", StringComparison.OrdinalIgnoreCase) ||
                        headUtf8.Contains("#EXT-X-MEDIA", StringComparison.OrdinalIgnoreCase);

                    if (!hasPlaylistTag)
                    {
                        return new MediaProbeResult { IsPlayable = false, FinalUrl = finalUrl, ContentType = mediaType, Reason = "Boş HLS manifesti." };
                    }

                    bool isMaster = headUtf8.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase);
                    bool isLiveHls = !headUtf8.Contains("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase) &&
                                     !headUtf8.Contains("#EXT-X-PLAYLIST-TYPE:VOD", StringComparison.OrdinalIgnoreCase);

                    if (isMaster && followHlsVariant)
                    {
                        string? variantLine = ExtractFirstHlsChildLine(headUtf8);
                        if (!string.IsNullOrEmpty(variantLine) && Uri.TryCreate(new Uri(finalUrl), variantLine, out var childUri))
                        {
                            var childProbe = await ProbeCoreAsync(childUri, headers, Math.Min(timeoutMs, 6000), followHlsVariant: false, ct).ConfigureAwait(false);
                            if (!childProbe.IsPlayable)
                            {
                                return new MediaProbeResult
                                {
                                    IsPlayable = false,
                                    FinalUrl = finalUrl,
                                    ContentType = mediaType,
                                    IsHls = true,
                                    Reason = $"HLS alt akışı açılamadı: {childProbe.Reason}"
                                };
                            }
                            isLiveHls = childProbe.IsLiveHls;
                        }
                    }

                    return new MediaProbeResult
                    {
                        IsPlayable = true,
                        FinalUrl = finalUrl,
                        ContentType = mediaType,
                        IsHls = true,
                        IsLiveHls = isLiveHls,
                        Reason = "Doğrulandı (HLS)"
                    };
                }

                // Binary video/audio verification
                bool hasVideoMagic = HasVideoBinaryMagic(buffer, totalRead);
                bool hasMediaMime = mediaType.StartsWith("video/") ||
                                    mediaType.StartsWith("audio/") ||
                                    mediaType == "application/octet-stream" ||
                                    mediaType == "binary/octet-stream" ||
                                    mediaType == "application/mp4";

                if (hasVideoMagic || (hasMediaMime && totalRead >= 64))
                {
                    return new MediaProbeResult
                    {
                        IsPlayable = true,
                        FinalUrl = finalUrl,
                        ContentType = mediaType,
                        IsHls = false,
                        Reason = "Doğrulandı (Medya Akışı)"
                    };
                }

                return new MediaProbeResult
                {
                    IsPlayable = false,
                    FinalUrl = finalUrl,
                    ContentType = mediaType,
                    Reason = $"Geçersiz medya biçimi ({(string.IsNullOrEmpty(mediaType) ? "bilinmeyen" : mediaType)})."
                };
            }
            catch (OperationCanceledException)
            {
                return new MediaProbeResult
                {
                    IsPlayable = false,
                    Reason = ct.IsCancellationRequested ? "İptal edildi." : "Bağlantı zaman aşımı."
                };
            }
            catch (Exception ex)
            {
                return new MediaProbeResult
                {
                    IsPlayable = false,
                    Reason = ex.Message
                };
            }
        }

        private static string? ExtractFirstHlsChildLine(string m3u8Text)
        {
            foreach (var rawLine in m3u8Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("#")) continue;
                return line;
            }
            return null;
        }

        private static bool HasVideoBinaryMagic(byte[] buf, int len)
        {
            if (len < 12) return false;
            // MP4 / ISO BMFF: ....ftyp
            if (buf[4] == 'f' && buf[5] == 't' && buf[6] == 'y' && buf[7] == 'p') return true;
            // MPEG-TS sync byte 0x47
            if (buf[0] == 0x47 && (len < 189 || buf[188] == 0x47)) return true;
            // Matroska / WebM EBML: 1A 45 DF A3
            if (buf[0] == 0x1A && buf[1] == 0x45 && buf[2] == 0xDF && buf[3] == 0xA3) return true;
            // FLV: 'FLV'
            if (buf[0] == 'F' && buf[1] == 'L' && buf[2] == 'V') return true;
            // AVI/WAV RIFF
            if (buf[0] == 'R' && buf[1] == 'I' && buf[2] == 'F' && buf[3] == 'F') return true;
            // Ogg: OggS
            if (buf[0] == 'O' && buf[1] == 'g' && buf[2] == 'g' && buf[3] == 'S') return true;
            // MP3 ID3 or MPEG frame
            if ((buf[0] == 'I' && buf[1] == 'D' && buf[2] == '3') || (buf[0] == 0xFF && (buf[1] & 0xE0) == 0xE0)) return true;
            return false;
        }
    }
}
