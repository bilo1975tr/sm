using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using StreamMesh.Core.Media;
using StreamMesh.Core.Media.Mpv;
using StreamMesh.Core.Media.Web;
using StreamMesh.Models;
using System.Linq;
using System.IO;
using StreamMesh.Core.Network;

namespace StreamMesh.Core.Utils
{
    public enum ValidationLevel
    {
        Fast,
        Detailed,
        Full
    }

    public class ValidationResult
    {
        public bool IsOnline { get; set; }
        public string Status { get; set; } = "Unknown";
        public string Resolution { get; set; } = "";
        public string VideoCodec { get; set; } = "";
        public string AudioCodec { get; set; } = "";
        public string Error { get; set; } = "";
    }

    public class StreamValidator : IDisposable
    {
        public StreamValidator()
        {
        }

        public async Task<ValidationResult> ValidateAsync(Channel channel, ValidationLevel level, IProgress<string>? logger = null, CancellationToken ct = default)
        {
            var result = new ValidationResult();
            // Test the preferred/default URL first
            string url = (channel.GetOrderedUrlList().FirstOrDefault() ?? channel.GetUrlList().FirstOrDefault() ?? "").Trim();

            if (string.IsNullOrEmpty(url))
            {
                result.IsOnline = false;
                result.Status = "URL Yok";
                return result;
            }

            // 0. Non-HTTP & Special Stream Protocols (asla HTTP GET ile silinmemeli!)
            if (url.StartsWith("acestream://", StringComparison.OrdinalIgnoreCase) ||
                System.Text.RegularExpressions.Regex.IsMatch(url, "^[a-fA-F0-9]{40}$"))
            {
                result.IsOnline = true;
                result.Status = "P2P (AceStream)";
                return result;
            }

            if (url.StartsWith("stalker://", StringComparison.OrdinalIgnoreCase))
            {
                result.IsOnline = true;
                result.Status = "Stalker Portal";
                return result;
            }

            if (url.StartsWith("webstream://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    logger?.Report($"[{channel.PrimaryName}] WebStream video canlı test ediliyor...");
                    var resolved = await WebStreamingService.Instance
                        .ResolveWebStreamUrlAsync(url, requirePlayableProbe: true, ct)
                        .ConfigureAwait(false);
                    result.IsOnline = resolved.Success;
                    result.Status = resolved.Success
                        ? $"Aktif (Web: {resolved.HosterName})"
                        : (string.IsNullOrWhiteSpace(resolved.ErrorMessage) ? "Video Açılamadı" : resolved.ErrorMessage);
                }
                catch (Exception ex)
                {
                    result.IsOnline = false;
                    result.Status = "WebStream Hatası";
                    result.Error = ex.Message;
                }
                return result;
            }

            if (url.StartsWith("geil://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    logger?.Report($"[{channel.PrimaryName}] GEIL.TO kaynağı canlı test ediliyor...");
                    if (GeilToService.TryParseGeilUrl(url, out var geilInfo) &&
                        (geilInfo.Kind == GeilUrlKind.Movie || geilInfo.Kind == GeilUrlKind.SeriesEpisode))
                    {
                        var verified = await GeilToService.Instance.GetVerifiedVodSourcesAsync(
                            geilInfo.MediaType,
                            geilInfo.TmdbId,
                            geilInfo.Kind == GeilUrlKind.SeriesEpisode ? geilInfo.Season : null,
                            geilInfo.Kind == GeilUrlKind.SeriesEpisode ? geilInfo.Episode : null,
                            maxToVerify: 6,
                            ct).ConfigureAwait(false);

                        result.IsOnline = verified.Count > 0;
                        result.Status = verified.Count > 0
                            ? $"Aktif (GEIL VOD: {verified[0].DisplayLabel})"
                            : "Çalışan Türkçe/Almanca VOD Kaynağı Yok";
                        return result;
                    }

                    var resolved = await GeilToService.Instance.ResolveGeilUrlAsync(url, ct).ConfigureAwait(false);
                    if (!resolved.Success || string.IsNullOrWhiteSpace(resolved.Url))
                    {
                        result.IsOnline = false;
                        result.Status = string.IsNullOrWhiteSpace(resolved.ErrorMessage) ? "GEIL.TO Çözümlenemedi" : resolved.ErrorMessage;
                        return result;
                    }

                    var probe = await VideoSourceVerifier.VerifyPlayableMediaAsync(resolved.Url, resolved.Headers, 7500, ct).ConfigureAwait(false);
                    result.IsOnline = probe.IsPlayable;
                    result.Status = probe.IsPlayable
                        ? $"Aktif (GEIL.TO · {(probe.IsHls ? "HLS" : "Medya")})"
                        : probe.Reason;
                }
                catch (Exception ex)
                {
                    result.IsOnline = false;
                    result.Status = "GEIL.TO Test Hatası";
                    result.Error = ex.Message;
                }
                return result;
            }

            bool isYouTube = url.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                             url.Contains("youtu.be", StringComparison.OrdinalIgnoreCase);

            bool isNativeProtocol = url.StartsWith("rtmp://", StringComparison.OrdinalIgnoreCase) ||
                                    url.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase) ||
                                    url.StartsWith("udp://", StringComparison.OrdinalIgnoreCase) ||
                                    url.StartsWith("mms://", StringComparison.OrdinalIgnoreCase);

            if (isNativeProtocol)
            {
                if (level == ValidationLevel.Fast || !MpvPlayerEngine.IsLibraryAvailable())
                {
                    result.IsOnline = true;
                    result.Status = "Protokol Akışı (Destekli)";
                    return result;
                }
                result.IsOnline = true;
                result.Status = "Protokol Doğrulanıyor";
            }
            else if (isYouTube)
            {
                try
                {
                    using var ctsYt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    ctsYt.CancelAfter(4500);
                    string oembedUrl = $"https://www.youtube.com/oembed?url={Uri.EscapeDataString(url)}&format=json";
                    using var ytReq = new HttpRequestMessage(HttpMethod.Get, oembedUrl);
                    ytReq.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                    using var ytResp = await MediaHttpClient.Client.SendAsync(ytReq, HttpCompletionOption.ResponseHeadersRead, ctsYt.Token).ConfigureAwait(false);
                    result.IsOnline = ytResp.IsSuccessStatusCode;
                    result.Status = ytResp.IsSuccessStatusCode ? "Aktif (YouTube)" : $"YouTube Hatası: {(int)ytResp.StatusCode}";
                }
                catch
                {
                    result.IsOnline = false;
                    result.Status = "YouTube Erişilemedi";
                }
                return result;
            }
            else
            {
                try
                {
                    logger?.Report($"[{channel.PrimaryName}] Doğrulama yapılıyor: {url}");
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    int timeoutMs = (level == ValidationLevel.Fast) ? 4000 : 6000;
                    cts.CancelAfter(timeoutMs);

                    // Asla sadece HEAD isteğine güvenme! Cloudflare/Worker'lar sahte 200 döner.
                    // Gerçek GET ile manifest veya medya akışının başını doğrula.
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);

                    string ua = !string.IsNullOrWhiteSpace(channel.HttpUserAgent) ? channel.HttpUserAgent : "VLC/3.0.20 LibVLC/3.0.20";
                    request.Headers.TryAddWithoutValidation("User-Agent", ua);
                    request.Headers.TryAddWithoutValidation("Accept", "*/*");
                    if (!string.IsNullOrWhiteSpace(channel.HttpReferer)) request.Headers.TryAddWithoutValidation("Referer", channel.HttpReferer);
                    if (!string.IsNullOrWhiteSpace(channel.HttpCookie)) request.Headers.TryAddWithoutValidation("Cookie", channel.HttpCookie);
                    if (!string.IsNullOrWhiteSpace(channel.HttpOrigin)) request.Headers.TryAddWithoutValidation("Origin", channel.HttpOrigin);
                    if (channel.CustomHeaders != null)
                    {
                        foreach (var kv in channel.CustomHeaders)
                        {
                            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                            {
                                request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                            }
                        }
                    }

                    using var getResponse = await MediaHttpClient.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

                    if (!getResponse.IsSuccessStatusCode)
                    {
                        result.IsOnline = false;
                        result.Status = $"Sunucu Hatası: {(int)getResponse.StatusCode} {getResponse.StatusCode}";
                        return result;
                    }

                    // İlk 2048 baytı parça parça güvenli şekilde oku
                    using var stream = await getResponse.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                    byte[] buffer = new byte[2048];
                    int bytesRead = 0;
                    while (bytesRead < buffer.Length)
                    {
                        int chunk = await stream.ReadAsync(buffer, bytesRead, buffer.Length - bytesRead, cts.Token).ConfigureAwait(false);
                        if (chunk <= 0) break;
                        bytesRead += chunk;
                        if (bytesRead >= 512) break;
                    }

                    if (bytesRead == 0)
                    {
                        result.IsOnline = false;
                        result.Status = "Boş Yanıt (0 Bayt)";
                        return result;
                    }

                    string headerText = System.Text.Encoding.UTF8.GetString(buffer, 0, bytesRead);

                    // 1. HTML HATA SAYFASI / BOT ENGELİ KONTROLÜ
                    if (headerText.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
                        headerText.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
                        headerText.Contains("<head", StringComparison.OrdinalIgnoreCase) ||
                        headerText.Contains("<body", StringComparison.OrdinalIgnoreCase) ||
                        headerText.Contains("Google Analytics", StringComparison.OrdinalIgnoreCase) ||
                        headerText.Contains("cf-browser-verification", StringComparison.OrdinalIgnoreCase) ||
                        (headerText.Contains("Cloudflare", StringComparison.OrdinalIgnoreCase) && headerText.Contains("Error", StringComparison.OrdinalIgnoreCase)))
                    {
                        result.IsOnline = false;
                        result.Status = "Geçersiz Akış (HTML Web Sayfası)";
                        return result;
                    }

                    // 2. HLS / M3U8 AKIŞLARI İÇİN SIKI MANIFEST KONTROLÜ
                    bool isHls = url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                                 (getResponse.Content.Headers.ContentType?.MediaType?.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ?? false);

                    if (isHls)
                    {
                        if (headerText.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                        {
                            if (headerText.Contains("#EXTINF", StringComparison.OrdinalIgnoreCase) ||
                                headerText.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase) ||
                                headerText.Contains("#EXT-X-TARGETDURATION", StringComparison.OrdinalIgnoreCase) ||
                                headerText.Contains("#EXT-X-MEDIA", StringComparison.OrdinalIgnoreCase))
                            {
                                result.IsOnline = true;
                                result.Status = "Aktif (HLS Canlı)";
                            }
                            else
                            {
                                result.IsOnline = false;
                                result.Status = "Boş HLS Çalma Listesi";
                                return result;
                            }
                        }
                        else
                        {
                            result.IsOnline = false;
                            result.Status = "Geçersiz HLS Manifesti";
                            return result;
                        }
                    }
                    else
                    {
                        // 3. DOĞRUDAN BİNARY VİDEO / TS / MP4 / RADYO AKIŞLARI
                        var contentType = getResponse.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
                        if (contentType.StartsWith("video/") || contentType.StartsWith("audio/") || contentType == "application/octet-stream")
                        {
                            result.IsOnline = true;
                            result.Status = "Aktif (Medya Akışı)";
                        }
                        else if (buffer[0] == 0x47 || (bytesRead > 188 && buffer[188] == 0x47))
                        {
                            result.IsOnline = true;
                            result.Status = "Aktif (MPEG-TS Yayını)";
                        }
                        else if (bytesRead > 64 && !headerText.Contains("<") && !headerText.Contains("error", StringComparison.OrdinalIgnoreCase))
                        {
                            result.IsOnline = true;
                            result.Status = "Aktif";
                        }
                        else
                        {
                            result.IsOnline = false;
                            result.Status = "Bilinmeyen / Geçersiz Medya Biçimi";
                            return result;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    result.IsOnline = false;
                    result.Status = ct.IsCancellationRequested ? "İptal Edildi" : "Zaman Aşımı (Timeout)";
                    result.Error = "İstek zaman aşımına uğradı.";
                }
                catch (Exception ex)
                {
                    result.IsOnline = false;
                    result.Status = "Erişilemedi";
                    result.Error = ex.Message;
                }
            }

            if (level == ValidationLevel.Fast || !result.IsOnline || ct.IsCancellationRequested)
            {
                return result;
            }

            try
            {
                if (!MpvPlayerEngine.IsLibraryAvailable())
                {
                    result.Status = "Aktif (HTTP Doğrulandı)";
                    return result;
                }

                logger?.Report($"[{channel.PrimaryName}] libmpv ile analiz yapılıyor...");

                string mpvUa = !string.IsNullOrWhiteSpace(channel.HttpUserAgent) ? channel.HttpUserAgent : "Mozilla/5.0";
                using var player = new MpvPlayerEngine();
                player.Initialize(IntPtr.Zero, hwAccel: false, cacheMs: 2500, userAgent: mpvUa, headless: true);
                player.Open(url);

                bool started = false;
                for (int t = 0; t < 50; t++)
                {
                    if (ct.IsCancellationRequested) break;
                    await Task.Delay(100, ct).ConfigureAwait(false);

                    if (player.Status == MpvPlaybackStatus.Playing)
                    {
                        started = true;
                        if (level == ValidationLevel.Full && player.VideoWidth > 0)
                            break;
                        if (level == ValidationLevel.Detailed)
                            break;
                    }
                    else if (player.Status == MpvPlaybackStatus.Failed || player.Status == MpvPlaybackStatus.Ended)
                    {
                        break;
                    }
                }

                if (started)
                {
                    result.Status = "Oynatılabilir";
                    if (level == ValidationLevel.Full)
                    {
                        result.Resolution = $"{player.VideoWidth}x{player.VideoHeight}";
                        result.VideoCodec = player.VideoCodec;
                        result.AudioCodec = player.AudioCodec;
                        result.Status = (string.IsNullOrWhiteSpace(result.Resolution) || result.Resolution == "0x0")
                            ? "Oynatılabilir"
                            : $"Analiz Tamam: {result.Resolution}";
                    }
                }
                else
                {
                    result.IsOnline = false;
                    result.Status = "Yayın Başlatılamadı (Timeout)";
                }
                player.Stop();
            }
            catch (Exception ex) { result.Error = $"libmpv Hatası: {ex.Message}"; }

            return result;
        }

        public void Dispose() { }
    }
}
