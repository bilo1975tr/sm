using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using StreamMesh.Core.Network;
using StreamMesh.Models;

namespace StreamMesh.Core.Media.Iptv
{
    public enum HostProbeOutcome
    {
        ConfirmedXtreamHost,
        ConfirmedNotXtream,
        UnreachableOrTimeout
    }

    public readonly struct AccountProbeResult
    {
        public HostProbeOutcome HostOutcome { get; init; }
        public bool IsValidAccount { get; init; }
    }

    /// <summary>
    /// Performs fast, two-stage verification of Xtream IPTV endpoints and account credentials
    /// without poisoning valid hosts when a single credential is expired.
    /// </summary>
    public static class IptvAccountVerifier
    {
        private static string BuildBaseUrl(IptvAccountInfo account)
        {
            string raw = (account.HostWithPort ?? "").Trim().TrimEnd('/');
            if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return raw;
            }
            string scheme = string.Equals(account.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
            return $"{scheme}://{raw}";
        }

        private const string FirefoxUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0";

        private static readonly string[] ProbeUserAgents = new[]
        {
            "IPTVSmartersPro/1.0.0 (Linux;Android 11)",
            "VLC/3.0.20 LibVLC/3.0.20",
            "TiviMate/4.7.0",
            FirefoxUserAgent,
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36",
            "Lavf/60.3.100"
        };

        private static string NormalizePreferredUa(string? rawUa)
        {
            if (string.IsNullOrWhiteSpace(rawUa)) return "";
            string trimmed = rawUa.Trim();
            if (trimmed.Equals("Firefox", StringComparison.OrdinalIgnoreCase)) return FirefoxUserAgent;
            if (trimmed.Equals("Chrome", StringComparison.OrdinalIgnoreCase)) return ProbeUserAgents[4];
            if (trimmed.Equals("VLC", StringComparison.OrdinalIgnoreCase)) return ProbeUserAgents[1];
            if (trimmed.Equals("TiviMate", StringComparison.OrdinalIgnoreCase)) return ProbeUserAgents[2];
            if (trimmed.Equals("IPTVSmartersPro", StringComparison.OrdinalIgnoreCase)) return ProbeUserAgents[0];
            return trimmed;
        }

        private static List<string> BuildProbeUserAgents(string? preferredUa)
        {
            var list = new List<string>(ProbeUserAgents.Length + 1);
            string norm = NormalizePreferredUa(preferredUa);
            if (!string.IsNullOrWhiteSpace(norm))
            {
                list.Add(norm);
            }
            foreach (var ua in ProbeUserAgents)
            {
                if (!list.Contains(ua, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(ua);
                }
            }
            return list;
        }

        private static async Task<HttpResponseMessage> SendWithSslFallbackAsync(string url, string userAgent, CancellationToken ct)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                return await MediaHttpClient.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (
                ex.HttpRequestError == HttpRequestError.SecureConnectionError &&
                url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                using var retryReq = new HttpRequestMessage(HttpMethod.Get, url);
                retryReq.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                return await MediaHttpClient.RelaxedSslClient.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
        }

        private static async Task<string> ReadBoundedResponseAsync(HttpResponseMessage resp, int maxBytes, CancellationToken ct)
        {
            using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            byte[] buffer = new byte[8192];
            int total = 0;
            while (total < maxBytes)
            {
                int toRead = Math.Min(buffer.Length, maxBytes - total);
                int read = await stream.ReadAsync(buffer, 0, toRead, ct).ConfigureAwait(false);
                if (read <= 0) break;
                ms.Write(buffer, 0, read);
                total += read;
            }
            return System.Text.Encoding.UTF8.GetString(ms.ToArray());
        }

        private static string? TryExtractTruncatedJsonPrefix(string trimmed)
        {
            // Huge panel_api.php responses put user_info/server_info first followed by MBs of available_channels.
            int uIdx = trimmed.IndexOf("\"user_info\"", StringComparison.OrdinalIgnoreCase);
            if (uIdx < 0) return null;
            int braceStart = trimmed.IndexOf('{', uIdx);
            if (braceStart < 0) return null;

            int depth = 0;
            bool inStr = false;
            bool escaped = false;
            for (int i = braceStart; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (escaped) { escaped = false; continue; }
                if (c == '\\' && inStr) { escaped = true; continue; }
                if (c == '"') { inStr = !inStr; continue; }
                if (inStr) continue;
                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        string userObj = trimmed.Substring(braceStart, i - braceStart + 1);
                        return $"{{\"user_info\":{userObj}}}";
                    }
                }
            }
            return null;
        }

        private static bool EvaluateXtreamJson(string body, out bool hasXtreamSignature, out bool hasExplicitUserInfo, out bool isValidAccount)
        {
            hasXtreamSignature = false;
            hasExplicitUserInfo = false;
            isValidAccount = false;

            if (string.IsNullOrWhiteSpace(body)) return false;
            string trimmed = body.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (!trimmed.StartsWith("{")) return false;

            JsonDocument? doc = null;
            try
            {
                try
                {
                    doc = JsonDocument.Parse(trimmed);
                }
                catch (JsonException)
                {
                    string? repaired = TryExtractTruncatedJsonPrefix(trimmed);
                    if (repaired == null) return false;
                    doc = JsonDocument.Parse(repaired);
                }

                var root = doc.RootElement;
                bool hasUserInfo = root.TryGetProperty("user_info", out var userInfo) && userInfo.ValueKind == JsonValueKind.Object;
                bool hasServerInfo = root.TryGetProperty("server_info", out _);

                if (!hasUserInfo && !hasServerInfo)
                {
                    if (root.TryGetProperty("auth", out _))
                    {
                        hasXtreamSignature = true;
                    }
                    return hasXtreamSignature;
                }

                hasXtreamSignature = true;
                if (!hasUserInfo) return true;
                hasExplicitUserInfo = true;

                // Auth check (1, "1", true, "yes" vs explicit 0/"0"/false)
                bool authOk = false;
                bool authExplicitZero = false;
                if (userInfo.TryGetProperty("auth", out var authProp))
                {
                    if (authProp.ValueKind == JsonValueKind.Number && authProp.TryGetInt32(out int aNum))
                    {
                        authOk = aNum == 1;
                        if (aNum == 0) authExplicitZero = true;
                    }
                    else if (authProp.ValueKind == JsonValueKind.String)
                    {
                        string av = (authProp.GetString() ?? "").Trim();
                        authOk = av == "1" ||
                                 string.Equals(av, "true", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(av, "yes", StringComparison.OrdinalIgnoreCase);
                        if (av == "0" || string.Equals(av, "false", StringComparison.OrdinalIgnoreCase))
                            authExplicitZero = true;
                    }
                    else if (authProp.ValueKind == JsonValueKind.True)
                        authOk = true;
                    else if (authProp.ValueKind == JsonValueKind.False)
                        authExplicitZero = true;
                }

                // Status check
                string status = "";
                if (userInfo.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String)
                {
                    status = (statusProp.GetString() ?? "").Trim();
                }

                bool statusBad = status.Equals("Expired", StringComparison.OrdinalIgnoreCase) ||
                                 status.Equals("Disabled", StringComparison.OrdinalIgnoreCase) ||
                                 status.Equals("Banned", StringComparison.OrdinalIgnoreCase);

                bool statusExplicitActive = status.Equals("Active", StringComparison.OrdinalIgnoreCase) ||
                                            status.Equals("Trial", StringComparison.OrdinalIgnoreCase) ||
                                            status.Equals("Enabled", StringComparison.OrdinalIgnoreCase) ||
                                            status.Equals("Valid", StringComparison.OrdinalIgnoreCase);

                // Expiration check (ignore null/0/empty meaning unlimited; guard millisecond timestamps)
                bool isExpiredByDate = false;
                if (userInfo.TryGetProperty("exp_date", out var expProp))
                {
                    long expUnix = 0;
                    if (expProp.ValueKind == JsonValueKind.Number && expProp.TryGetInt64(out long num))
                        expUnix = num;
                    else if (expProp.ValueKind == JsonValueKind.String && long.TryParse(expProp.GetString(), out long parsed))
                        expUnix = parsed;

                    if (expUnix > 9_999_999_999L)
                    {
                        expUnix /= 1000L;
                    }

                    if (expUnix > 0 && expUnix <= 253402300799L)
                    {
                        var expDt = DateTimeOffset.FromUnixTimeSeconds(expUnix);
                        if (expDt <= DateTimeOffset.UtcNow)
                            isExpiredByDate = true;
                    }
                }

                isValidAccount = (authOk || (statusExplicitActive && !authExplicitZero)) && !statusBad && !isExpiredByDate;
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                doc?.Dispose();
            }
        }

        private static bool LooksLikeHtmlPage(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return false;
            string t = body.TrimStart();
            return t.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
                   t.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
                   body.Contains("<body", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ShouldRetryWithFallbackUa(HttpStatusCode code, string body)
        {
            int c = (int)code;
            if (c == 400 || c == 401 || c == 403 || c == 405 || c == 406 || c == 412 || c == 429 || c == 503)
            {
                return true;
            }
            return string.IsNullOrWhiteSpace(body) || LooksLikeHtmlPage(body);
        }

        public static async Task<AccountProbeResult> ProbeHostAndVerifyAsync(IptvAccountInfo? account, int timeoutMs = 4500)
        {
            if (account == null || string.IsNullOrWhiteSpace(account.HostWithPort) ||
                string.IsNullOrWhiteSpace(account.Username) || string.IsNullOrWhiteSpace(account.Password))
            {
                return new AccountProbeResult { HostOutcome = HostProbeOutcome.ConfirmedNotXtream, IsValidAccount = false };
            }

            if (IptvHostFilter.IsIgnoredHost(account.HostWithPort))
            {
                return new AccountProbeResult { HostOutcome = HostProbeOutcome.ConfirmedNotXtream, IsValidAccount = false };
            }

            string baseUrl = BuildBaseUrl(account);
            string encodedUser = Uri.EscapeDataString(account.Username);
            string encodedPass = Uri.EscapeDataString(account.Password);

            bool gotNotFoundOnApi = false;
            bool gotHttp200HtmlOnApi = false;
            bool gotBlockedOrWaf = false;
            bool hadStage1Timeout = false;

            int apiTimeoutMs = Math.Max(timeoutMs, 4500);
            var uaList = BuildProbeUserAgents(account.PreferredUserAgent);

            // Stage 1: player_api.php & panel_api.php JSON probe (bounded read + fallback User-Agents)
            string[] apiEndpoints =
            {
                $"{baseUrl}/player_api.php?username={encodedUser}&password={encodedPass}",
                $"{baseUrl}/panel_api.php?username={encodedUser}&password={encodedPass}"
            };

            foreach (string apiUrl in apiEndpoints)
            {
                bool networkConnectFailed = false;
                bool triedTimeoutBrowserFallback = false;

                for (int uaIdx = 0; uaIdx < uaList.Count; uaIdx++)
                {
                    string ua = uaList[uaIdx];
                    try
                    {
                        using var cts = new CancellationTokenSource(apiTimeoutMs);
                        using var resp = await SendWithSslFallbackAsync(apiUrl, ua, cts.Token).ConfigureAwait(false);
                        string body = "";
                        try { body = await ReadBoundedResponseAsync(resp, 131072, cts.Token).ConfigureAwait(false); } catch { }

                        if (EvaluateXtreamJson(body, out bool isXtreamJson, out bool hasUserInfo, out bool isValid) && isXtreamJson)
                        {
                            if (hasUserInfo)
                            {
                                if (!isValid) IptvHostFilter.MarkAccountFailed(account, markHostFailed: false);
                                return new AccountProbeResult
                                {
                                    HostOutcome = HostProbeOutcome.ConfirmedXtreamHost,
                                    IsValidAccount = isValid
                                };
                            }
                            if (isValid)
                            {
                                return new AccountProbeResult
                                {
                                    HostOutcome = HostProbeOutcome.ConfirmedXtreamHost,
                                    IsValidAccount = true
                                };
                            }
                            // Only server_info present without user_info -> continue to panel_api / get.php
                            break;
                        }

                        if (resp.StatusCode == HttpStatusCode.NotFound)
                        {
                            gotNotFoundOnApi = true;
                            break; // Try next endpoint
                        }

                        if (resp.IsSuccessStatusCode && LooksLikeHtmlPage(body))
                        {
                            gotHttp200HtmlOnApi = true;
                        }

                        if (ShouldRetryWithFallbackUa(resp.StatusCode, body))
                        {
                            if (resp.StatusCode == HttpStatusCode.Forbidden ||
                                resp.StatusCode == HttpStatusCode.Unauthorized ||
                                (int)resp.StatusCode == 429 ||
                                (int)resp.StatusCode == 503)
                            {
                                gotBlockedOrWaf = true;
                            }
                            continue; // Try next UA
                        }

                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        // Timeout on player_api/panel_api must NOT skip get.php in Stage 2;
                        // if server tarpits non-browser UA, try Firefox once before leaving endpoint
                        hadStage1Timeout = true;
                        if (!triedTimeoutBrowserFallback)
                        {
                            int ffIdx = uaList.FindIndex(u => string.Equals(u, FirefoxUserAgent, StringComparison.OrdinalIgnoreCase));
                            if (ffIdx > uaIdx)
                            {
                                triedTimeoutBrowserFallback = true;
                                uaIdx = ffIdx - 1;
                                continue;
                            }
                        }
                        break;
                    }
                    catch (HttpRequestException ex)
                    {
                        if (ex.HttpRequestError == HttpRequestError.NameResolutionError ||
                            ex.HttpRequestError == HttpRequestError.ConnectionError)
                        {
                            // DNS or TCP connect failure on host -> no point continuing
                            networkConnectFailed = true;
                            break;
                        }

                        // Server closed connection without response (e.g. nginx 444 on blocked UA) -> try next UA
                        gotBlockedOrWaf = true;
                        continue;
                    }
                    catch
                    {
                        break;
                    }
                }

                if (networkConnectFailed)
                {
                    return new AccountProbeResult { HostOutcome = HostProbeOutcome.UnreachableOrTimeout, IsValidAccount = false };
                }
            }

            // Stage 2: Lightweight header/prefix fallback via get.php (type=m3u_plus, type=m3u, bare get.php)
            int m3uTimeoutMs = Math.Max(timeoutMs, 6000);
            string[] m3uEndpoints =
            {
                $"{baseUrl}/get.php?username={encodedUser}&password={encodedPass}&type=m3u_plus",
                $"{baseUrl}/get.php?username={encodedUser}&password={encodedPass}&type=m3u",
                $"{baseUrl}/get.php?username={encodedUser}&password={encodedPass}"
            };

            bool gotHtmlOnM3u = false;
            bool gotNotFoundOnM3u = false;
            bool hadStage2Timeout = false;

            foreach (string m3uUrl in m3uEndpoints)
            {
                bool triedTimeoutBrowserFallback = false;

                for (int uaIdx = 0; uaIdx < uaList.Count; uaIdx++)
                {
                    string ua = uaList[uaIdx];
                    try
                    {
                        using var cts = new CancellationTokenSource(m3uTimeoutMs);
                        using var resp = await SendWithSslFallbackAsync(m3uUrl, ua, cts.Token).ConfigureAwait(false);
                        if (resp.IsSuccessStatusCode)
                        {
                            string mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
                            string snippet = "";
                            try { snippet = await ReadBoundedResponseAsync(resp, 1024, cts.Token).ConfigureAwait(false); } catch { }

                            if (snippet.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase) ||
                                snippet.Contains("#EXTINF", StringComparison.OrdinalIgnoreCase) ||
                                (!string.IsNullOrWhiteSpace(snippet) && mediaType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) && !LooksLikeHtmlPage(snippet)))
                            {
                                return new AccountProbeResult
                                {
                                    HostOutcome = HostProbeOutcome.ConfirmedXtreamHost,
                                    IsValidAccount = true
                                };
                            }

                            if (LooksLikeHtmlPage(snippet))
                            {
                                gotHtmlOnM3u = true;
                                continue; // Could be Cloudflare/WAF UA challenge on 200 HTML; try next UA
                            }
                            if (string.IsNullOrWhiteSpace(snippet))
                            {
                                continue;
                            }
                            break;
                        }
                        else if (resp.StatusCode == HttpStatusCode.NotFound)
                        {
                            gotNotFoundOnM3u = true;
                            break;
                        }
                        else if (ShouldRetryWithFallbackUa(resp.StatusCode, ""))
                        {
                            if (resp.StatusCode == HttpStatusCode.Forbidden ||
                                resp.StatusCode == HttpStatusCode.Unauthorized ||
                                (int)resp.StatusCode == 429 ||
                                (int)resp.StatusCode == 503)
                                gotBlockedOrWaf = true;
                            continue;
                        }
                        else
                        {
                            break;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        hadStage2Timeout = true;
                        if (!triedTimeoutBrowserFallback)
                        {
                            int ffIdx = uaList.FindIndex(u => string.Equals(u, FirefoxUserAgent, StringComparison.OrdinalIgnoreCase));
                            if (ffIdx > uaIdx)
                            {
                                triedTimeoutBrowserFallback = true;
                                uaIdx = ffIdx - 1;
                                continue;
                            }
                        }
                        break;
                    }
                    catch (HttpRequestException ex)
                    {
                        if (ex.HttpRequestError == HttpRequestError.NameResolutionError ||
                            ex.HttpRequestError == HttpRequestError.ConnectionError)
                        {
                            return new AccountProbeResult { HostOutcome = HostProbeOutcome.UnreachableOrTimeout, IsValidAccount = false };
                        }
                        gotBlockedOrWaf = true;
                        continue;
                    }
                    catch
                    {
                        break;
                    }
                }
            }

            if ((gotHttp200HtmlOnApi && (gotHtmlOnM3u || gotNotFoundOnM3u)) || (gotNotFoundOnApi && gotNotFoundOnM3u && !gotBlockedOrWaf && !hadStage1Timeout && !hadStage2Timeout))
            {
                IptvHostFilter.MarkHostConfirmedNonXtream(account.HostWithPort);
                return new AccountProbeResult { HostOutcome = HostProbeOutcome.ConfirmedNotXtream, IsValidAccount = false };
            }

            IptvHostFilter.MarkAccountFailed(account, markHostFailed: false);
            return new AccountProbeResult
            {
                HostOutcome = (gotBlockedOrWaf || hadStage1Timeout || hadStage2Timeout)
                    ? HostProbeOutcome.UnreachableOrTimeout
                    : (gotNotFoundOnApi && gotNotFoundOnM3u ? HostProbeOutcome.ConfirmedNotXtream : HostProbeOutcome.UnreachableOrTimeout),
                IsValidAccount = false
            };
        }

        public static async Task<bool> FastCheckHostIsIptvAsync(IptvAccountInfo? account, int timeoutMs = 3000)
        {
            var probe = await ProbeHostAndVerifyAsync(account, timeoutMs).ConfigureAwait(false);
            return probe.HostOutcome == HostProbeOutcome.ConfirmedXtreamHost;
        }

        public static async Task<bool> FastVerifyAccountAsync(IptvAccountInfo? account, int timeoutMs = 3200)
        {
            if (account == null || IptvHostFilter.IsFailedAccount(account)) return false;
            var probe = await ProbeHostAndVerifyAsync(account, timeoutMs).ConfigureAwait(false);
            return probe.IsValidAccount;
        }
    }
}
