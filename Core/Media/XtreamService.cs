using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using System.Linq;
using Newtonsoft.Json.Linq;
using StreamMesh.Models;
using StreamMesh.Core.Database;
using StreamMesh.Core.Network;

using System.IO;

namespace StreamMesh.Core.Media
{
    public class XtreamService
    {
        private readonly DatabaseEngine _db = DatabaseEngine.Instance;

        private static readonly string[] SyncUserAgents = new[]
        {
            "IPTVSmartersPro/1.0.0 (Linux;Android 11)",
            "VLC/3.0.20 LibVLC/3.0.20",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36"
        };

        private static async Task<HttpResponseMessage> SendWithSslFallbackAsync(string url, string ua, System.Threading.CancellationToken ct)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", ua);
                return await MediaHttpClient.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (
                ex.HttpRequestError == HttpRequestError.SecureConnectionError &&
                url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                using var retryReq = new HttpRequestMessage(HttpMethod.Get, url);
                retryReq.Headers.TryAddWithoutValidation("User-Agent", ua);
                return await MediaHttpClient.RelaxedSslClient.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
        }

        private static async Task<string> ReadBoundedAsync(HttpResponseMessage resp, int maxBytes, System.Threading.CancellationToken ct)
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

        private static JObject? TryParseXtreamJson(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            string trimmed = body.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (!trimmed.StartsWith("{")) return null;
            try { return JObject.Parse(trimmed); }
            catch
            {
                int uIdx = trimmed.IndexOf("\"user_info\"", StringComparison.OrdinalIgnoreCase);
                if (uIdx < 0) return null;
                int braceStart = trimmed.IndexOf('{', uIdx);
                if (braceStart < 0) return null;
                int depth = 0;
                bool inStr = false, escaped = false;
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
                            try { return JObject.Parse($"{{\"user_info\":{userObj}}}"); } catch { return null; }
                        }
                    }
                }
                return null;
            }
        }

        private static long TryParseUnixSeconds(JToken? token)
        {
            if (token == null || token.Type == JTokenType.Null) return 0;
            long val = 0;
            if (token.Type == JTokenType.Integer)
            {
                val = token.Value<long>();
            }
            else
            {
                string raw = token.ToString().Trim();
                if (string.IsNullOrEmpty(raw) || raw.Equals("null", StringComparison.OrdinalIgnoreCase)) return 0;
                if (!long.TryParse(raw, out val)) return 0;
            }

            if (val > 9_999_999_999L)
            {
                val /= 1000L;
            }

            return (val > 0 && val <= 253402300799L) ? val : 0;
        }

        public async Task<bool> SyncAccountAsync(IptvAccount acc, bool removeIfInvalid = false)
        {
            try
            {
                string baseUrl = (acc.ServerUrl ?? "").Trim().TrimEnd('/');
                if (!baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    baseUrl = "http://" + baseUrl;
                }
                acc.ServerUrl = baseUrl;

                string encodedUser = Uri.EscapeDataString(acc.Username ?? "");
                string encodedPass = Uri.EscapeDataString(acc.Password ?? "");

                // 1. Önce player_api.php / panel_api.php ile dene (UA fallback ile)
                bool isAuth = false;
                long exp = 0;

                string[] apiEndpoints =
                {
                    $"{baseUrl}/player_api.php?username={encodedUser}&password={encodedPass}",
                    $"{baseUrl}/panel_api.php?username={encodedUser}&password={encodedPass}"
                };

                foreach (string loginUrl in apiEndpoints)
                {
                    if (isAuth) break;

                    for (int uaIdx = 0; uaIdx < SyncUserAgents.Length; uaIdx++)
                    {
                        try
                        {
                            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8));
                            using var resp = await SendWithSslFallbackAsync(loginUrl, SyncUserAgents[uaIdx], cts.Token).ConfigureAwait(false);

                            if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden ||
                                resp.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                                resp.StatusCode == System.Net.HttpStatusCode.NotAcceptable ||
                                (int)resp.StatusCode == 429 ||
                                (int)resp.StatusCode == 503)
                            {
                                continue;
                            }

                            if (!resp.IsSuccessStatusCode) break;

                            var response = await ReadBoundedAsync(resp, 131072, cts.Token).ConfigureAwait(false);
                            var info = TryParseXtreamJson(response);
                            if (info != null)
                            {
                                var uInfo = info["user_info"];
                                var authVal = uInfo?["auth"];
                                string statusStr = (uInfo?["status"]?.ToString() ?? "").Trim();

                                bool authFlag = authVal != null && (authVal.ToString() == "1" || authVal.ToString().Equals("true", StringComparison.OrdinalIgnoreCase));
                                bool activeStatus = statusStr.Equals("Active", StringComparison.OrdinalIgnoreCase) ||
                                                    statusStr.Equals("Trial", StringComparison.OrdinalIgnoreCase) ||
                                                    statusStr.Equals("Enabled", StringComparison.OrdinalIgnoreCase) ||
                                                    statusStr.Equals("Valid", StringComparison.OrdinalIgnoreCase);
                                bool badStatus = statusStr.Equals("Expired", StringComparison.OrdinalIgnoreCase) ||
                                                 statusStr.Equals("Disabled", StringComparison.OrdinalIgnoreCase) ||
                                                 statusStr.Equals("Banned", StringComparison.OrdinalIgnoreCase);

                                if ((authFlag || activeStatus) && !badStatus && uInfo != null)
                                {
                                    exp = TryParseUnixSeconds(uInfo["exp_date"]);
                                    if (exp > 0 && DateTimeOffset.FromUnixTimeSeconds(exp) <= DateTimeOffset.UtcNow)
                                    {
                                        break;
                                    }

                                    isAuth = true;

                                    string? maxConnStr = uInfo["max_connections"]?.ToString()
                                                      ?? uInfo["max_cons"]?.ToString()
                                                      ?? uInfo["connections_limit"]?.ToString();

                                    if (!string.IsNullOrEmpty(maxConnStr) && int.TryParse(maxConnStr, out int maxConn))
                                    {
                                        acc.MaxConnections = maxConn;
                                    }
                                    else
                                    {
                                        acc.MaxConnections = null; // Sınırsız / Belirtilmemiş
                                    }

                                    string? actConnStr = uInfo["active_cons"]?.ToString()
                                                      ?? uInfo["active_connections"]?.ToString();
                                    if (!string.IsNullOrEmpty(actConnStr) && int.TryParse(actConnStr, out int actConn))
                                    {
                                        acc.ActiveConnections = actConn;
                                    }

                                    acc.IsTrial = uInfo["is_trial"]?.ToString() == "1" || uInfo["is_trial"]?.ToString().Equals("true", StringComparison.OrdinalIgnoreCase) == true;
                                    var formats = uInfo["allowed_output_formats"];
                                    if (formats is JArray arr) acc.AllowedFormats = string.Join(", ", arr.Select(x => x.ToString()));
                                    else if (formats != null) acc.AllowedFormats = formats.ToString();

                                    var sInfo = info["server_info"];
                                    if (sInfo != null)
                                    {
                                        acc.ServerVersion = sInfo["version"]?.ToString() ?? "";
                                        acc.ServerTimezone = sInfo["timezone"]?.ToString() ?? "";
                                    }
                                }
                                break;
                            }
                            if (response.TrimStart().StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
                                response.TrimStart().StartsWith("<html", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            break;
                        }
                        catch (HttpRequestException ex) when (
                            ex.HttpRequestError == HttpRequestError.ResponseEnded ||
                            ex.HttpRequestError == HttpRequestError.InvalidResponse ||
                            ex.HttpRequestError == HttpRequestError.HttpProtocolError)
                        {
                            continue;
                        }
                        catch { break; }
                    }
                }

                // 2. player_api başarısız olduysa veya desteklenmiyorsa get.php (m3u_plus / m3u) ile dene
                if (!isAuth)
                {
                    string[] m3uTestUrls =
                    {
                        $"{baseUrl}/get.php?username={encodedUser}&password={encodedPass}&type=m3u_plus",
                        $"{baseUrl}/get.php?username={encodedUser}&password={encodedPass}&type=m3u"
                    };

                    foreach (string m3uTestUrl in m3uTestUrls)
                    {
                        if (isAuth) break;
                        for (int uaIdx = 0; uaIdx < SyncUserAgents.Length; uaIdx++)
                        {
                            try
                            {
                                using var cts2 = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8));
                                using var resp = await SendWithSslFallbackAsync(m3uTestUrl, SyncUserAgents[uaIdx], cts2.Token).ConfigureAwait(false);
                                if (resp.IsSuccessStatusCode)
                                {
                                    string mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
                                    string headerText = await ReadBoundedAsync(resp, 1024, cts2.Token).ConfigureAwait(false);
                                    if (headerText.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase) ||
                                        headerText.Contains("#EXTINF", StringComparison.OrdinalIgnoreCase) ||
                                        (!string.IsNullOrWhiteSpace(headerText) && mediaType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase)))
                                    {
                                        isAuth = true;
                                        break;
                                    }
                                    if (string.IsNullOrWhiteSpace(headerText) || headerText.TrimStart().StartsWith("<"))
                                    {
                                        continue;
                                    }
                                    break;
                                }
                                else if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden ||
                                         resp.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                                         (int)resp.StatusCode == 429 ||
                                         (int)resp.StatusCode == 503)
                                {
                                    continue;
                                }
                                break;
                            }
                            catch (HttpRequestException ex) when (
                                ex.HttpRequestError == HttpRequestError.ResponseEnded ||
                                ex.HttpRequestError == HttpRequestError.InvalidResponse ||
                                ex.HttpRequestError == HttpRequestError.HttpProtocolError)
                            {
                                continue;
                            }
                            catch { break; }
                        }
                    }
                }

                // Veritabanındaki mevcut eşleşen kanal sayısını her durumda hesapla
                try
                {
                    var accInfo = IptvAccountInfo.FromAccount(acc);
                    var (totalLocalCh, _, _) = await IptvAccountHelper.CountAccountOccurrencesAsync(accInfo).ConfigureAwait(false);
                    acc.LocalChannelsCount = totalLocalCh;
                }
                catch { }

                if (isAuth)
                {
                    acc.Status = "Aktif";
                    acc.ExpiryDate = exp > 0 ? DateTimeOffset.FromUnixTimeSeconds(exp).DateTime : DateTime.Now.AddYears(1);
                    acc.LastChecked = DateTime.Now;

                    // Otomatik XMLTV EPG Kaynağını Ekle
                    if (!string.IsNullOrWhiteSpace(acc.Username) && !string.IsNullOrWhiteSpace(acc.Password))
                    {
                        try
                        {
                            string epgUrl = $"{baseUrl}/xmltv.php?username={encodedUser}&password={encodedPass}";
                            _db.AddEpgSource(epgUrl);
                        }
                        catch { }
                    }

                    // Canlı, VOD ve Dizi istatistiklerini player_api üzerinden sorgula
                    bool hasApiStreams = false;
                    try
                    {
                        string authP = $"username={encodedUser}&password={encodedPass}";

                        // Canlı yayın sayısı
                        try
                        {
                            var liveResp = await MediaHttpClient.GetStringAsync($"{baseUrl}/player_api.php?{authP}&action=get_live_streams", 8).ConfigureAwait(false);
                            if (liveResp.TrimStart().StartsWith("["))
                            {
                                var liveArr = JArray.Parse(liveResp);
                                acc.TotalLiveStreams = liveArr.Count;
                                if (acc.TotalLiveStreams > 0) hasApiStreams = true;
                            }
                        }
                        catch { }

                        // VOD Film sayısı
                        try
                        {
                            var vodResp = await MediaHttpClient.GetStringAsync($"{baseUrl}/player_api.php?{authP}&action=get_vod_streams", 8).ConfigureAwait(false);
                            if (vodResp.TrimStart().StartsWith("["))
                            {
                                var vodArr = JArray.Parse(vodResp);
                                acc.TotalVodStreams = vodArr.Count;
                                if (acc.TotalVodStreams > 0) hasApiStreams = true;
                            }
                        }
                        catch { }

                        // Dizi sayısı
                        try
                        {
                            var seriesResp = await MediaHttpClient.GetStringAsync($"{baseUrl}/player_api.php?{authP}&action=get_series", 8).ConfigureAwait(false);
                            if (seriesResp.TrimStart().StartsWith("["))
                            {
                                var serArr = JArray.Parse(seriesResp);
                                acc.TotalSeriesStreams = serArr.Count;
                                if (acc.TotalSeriesStreams > 0) hasApiStreams = true;
                            }
                        }
                        catch { }
                    }
                    catch { }

                    acc.HasServerIndex = hasApiStreams || acc.TotalLiveStreams > 0;

                    if (acc.TotalLiveStreams == 0)
                    {
                        acc.TotalLiveStreams = acc.LocalChannelsCount;
                    }

                    _db.SaveIptvAccount(acc);
                    return true;
                }
                else
                {
                    if (removeIfInvalid)
                    {
                        try { _db.RemoveIptvAccount(acc.Id); } catch { }
                    }
                    else
                    {
                        acc.LastChecked = DateTime.Now;
                        if (acc.TotalLiveStreams == 0 && acc.LocalChannelsCount > 0)
                        {
                            acc.TotalLiveStreams = acc.LocalChannelsCount;
                        }
                        try { _db.SaveIptvAccount(acc); } catch { }
                    }
                    return false;
                }
            }
            catch (Exception)
            {
                if (removeIfInvalid)
                {
                    try { _db.RemoveIptvAccount(acc.Id); } catch { }
                }
                return false;
            }
        }
    }
}
