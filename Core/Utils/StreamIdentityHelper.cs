using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StreamMesh.Core.Utils
{
    /// <summary>
    /// Helper for canonicalizing stream URLs and producing stable channel identities.
    /// </summary>
    public static class StreamIdentityHelper
    {
        // Geçici oturum, token, imza ve izleme parametreleri (kara liste).
        // Not: "sid" (Shoutcast stream ID) ve düz "token" (bazı HLS proxy'lerinde kanal seçici)
        // farklı kanalları tek kimlikte çakıştırabildiği için koşulsuz kara listeden çıkarılmıştır.
        private static readonly HashSet<string> EphemeralQueryParams = new(StringComparer.OrdinalIgnoreCase)
        {
            "play_token",
            "sig",
            "signature",
            "st",
            "ex",
            "md5",
            "expires",
            "expire",
            "exp",
            "listeningsessionid",
            "downloadsessionid",
            "listenerid",
            "auth",
            "wmsauthsign",
            "session",
            "sessionid",
            "sessid",
            "dfp_paln",
            "ppid",
            "awparams",
            "nonce",
            "hdnts",
            "hdnea",
            "hmac",
            "timestamp",
            "cachebuster"
        };

        // "sid" parametresinin yalnızca oturum kimliği (session id) olduğu bilinen CDN alan adları
        private static readonly string[] SessionSidHostSuffixes =
        {
            ".daioncdn.net",
            "daioncdn.net"
        };

        // Base64/JSON token içinde kanal kimliğini belirleyen alanlar
        private static readonly HashSet<string> JsonIdentityKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "channelid",
            "channel_id",
            "streamid",
            "stream_id",
            "stream",
            "channel",
            "cid",
            "id",
            "mediaid",
            "media_id",
            "contentid",
            "content_id",
            "liveid",
            "live_id",
            "vid"
        };

        // Doğrudan medya dosyası uzantıları (bu uzantılarda geçici query parametreleri güvenle silinebilir)
        private static readonly HashSet<string> DirectMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".m3u8", ".m3u", ".ts", ".mp4", ".mkv", ".flv", ".avi", ".mov",
            ".webm", ".mp3", ".aac", ".ogg", ".smil", ".mpd", ".m4s"
        };

        public static string CleanStreamUrlForIdentity(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "";
            try
            {
                string trimmed = url.Trim();

                // Pipe header ekini ayır (örn: url|User-Agent=...&Referer=...)
                int pipeIdx = trimmed.IndexOf('|');
                if (pipeIdx > 0)
                {
                    trimmed = trimmed.Substring(0, pipeIdx).Trim();
                }

                // AceStream hash
                if (trimmed.Length == 40 && Regex.IsMatch(trimmed, "^[a-fA-F0-9]{40}$"))
                    return trimmed.ToLowerInvariant();

                if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    var uri = new Uri(trimmed);
                    string rawHost = uri.Host.ToLowerInvariant();
                    // Varsayılan portları (:80 / :443) yoksay; standart dışı portları (radyo/panel vb.) mutlaka koru
                    string host = uri.IsDefaultPort ? rawHost : $"{rawHost}:{uri.Port}";
                    string path = uri.AbsolutePath.TrimEnd('/');
                    bool stripSidForHost = IsSessionSidHost(rawHost);

                    // Yalnızca geçici/oturum parametrelerini sil; kanalı ayırt eden query parametrelerini sıralı olarak koru
                    string rawQuery = uri.Query.TrimStart('?');
                    if (!string.IsNullOrEmpty(rawQuery))
                    {
                        var keptParams = new List<string>();
                        var fallbackParams = new List<string>();
                        var pairs = rawQuery.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries);

                        foreach (var pair in pairs)
                        {
                            int eqIdx = pair.IndexOf('=');
                            if (eqIdx > 0)
                            {
                                string key = SafeUnescape(pair.Substring(0, eqIdx)).Trim().ToLowerInvariant();
                                string rawVal = SafeUnescape(pair.Substring(eqIdx + 1)).Trim();
                                if (string.IsNullOrEmpty(key))
                                    continue;

                                fallbackParams.Add($"{key}={rawVal.ToLowerInvariant()}");

                                // Base64/JSON token/auth/sig/session içinde kanal kimliği (örn. channelId) varsa sadece onu koru
                                if ((key == "token" || EphemeralQueryParams.Contains(key)) &&
                                    TryExtractJsonIdentityFromBase64(rawVal, out string extractedIdentity))
                                {
                                    keptParams.Add($"{key}={extractedIdentity}");
                                    continue;
                                }

                                if (EphemeralQueryParams.Contains(key) || (key == "sid" && stripSidForHost))
                                {
                                    continue;
                                }

                                keptParams.Add($"{key}={rawVal.ToLowerInvariant()}");
                            }
                            else
                            {
                                string flag = SafeUnescape(pair).Trim().ToLowerInvariant();
                                if (!string.IsNullOrEmpty(flag))
                                {
                                    fallbackParams.Add(flag);
                                    if (!EphemeralQueryParams.Contains(flag))
                                    {
                                        keptParams.Add(flag);
                                    }
                                }
                            }
                        }

                        if (keptParams.Count > 0)
                        {
                            keptParams.Sort(StringComparer.OrdinalIgnoreCase);
                            return $"{host}{path}?{string.Join("&", keptParams)}";
                        }

                        // Tüm query parametreleri silindiyse ve path doğrudan bir medya dosyası değil de
                        // genel bir proxy/API endpoint'i ise (örn. /api/proxy/playlist, /play/live.php),
                        // tüm kanalların tek kimlikte çakışmaması için orijinal query parametrelerini koru.
                        if (fallbackParams.Count > 0 && IsGenericProxyOrApiPath(path))
                        {
                            fallbackParams.Sort(StringComparer.OrdinalIgnoreCase);
                            return $"{host}{path}?{string.Join("&", fallbackParams)}";
                        }
                    }

                    return $"{host}{path}";
                }

                return trimmed.ToLowerInvariant();
            }
            catch { }
            return url.Trim().ToLowerInvariant();
        }

        private static bool IsSessionSidHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            foreach (var suffix in SessionSidHostSuffixes)
            {
                if (host.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsGenericProxyOrApiPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path == "/") return true;

            foreach (var ext in DirectMediaExtensions)
            {
                if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            string lower = path.ToLowerInvariant();
            if (lower.Contains("/proxy") ||
                lower.Contains("/api/") ||
                lower.Contains("/playlist") ||
                lower.Contains("/resolve") ||
                lower.Contains("/play") ||
                lower.Contains("/live") ||
                lower.EndsWith(".php") ||
                lower.EndsWith(".aspx") ||
                lower.EndsWith(".jsp"))
            {
                return true;
            }

            return false;
        }

        private static bool TryExtractJsonIdentityFromBase64(string rawVal, out string extractedIdentity)
        {
            extractedIdentity = "";
            if (string.IsNullOrWhiteSpace(rawVal) || rawVal.Length < 12) return false;

            try
            {
                string candidate = rawVal.Replace('-', '+').Replace('_', '/');
                int mod = candidate.Length % 4;
                if (mod == 1) return false;
                if (mod > 0) candidate = candidate.PadRight(candidate.Length + (4 - mod), '=');

                byte[] bytes = Convert.FromBase64String(candidate);
                string decoded = Encoding.UTF8.GetString(bytes).Trim();
                if (!decoded.StartsWith("{") || !decoded.EndsWith("}")) return false;

                using var doc = JsonDocument.Parse(decoded);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;

                var identityParts = new List<string>();
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!JsonIdentityKeys.Contains(prop.Name)) continue;

                    string valStr = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString() ?? "",
                        JsonValueKind.Number => prop.Value.GetRawText(),
                        _ => ""
                    };

                    valStr = valStr.Trim().ToLowerInvariant();
                    if (!string.IsNullOrEmpty(valStr))
                    {
                        identityParts.Add($"{prop.Name.ToLowerInvariant()}:{valStr}");
                    }
                }

                if (identityParts.Count > 0)
                {
                    identityParts.Sort(StringComparer.OrdinalIgnoreCase);
                    extractedIdentity = string.Join(",", identityParts);
                    return true;
                }
            }
            catch
            {
                // Geçerli Base64 veya JSON değilse yoksay
            }

            return false;
        }

        private static string SafeUnescape(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            try
            {
                return Uri.UnescapeDataString(value);
            }
            catch
            {
                return value;
            }
        }
    }
}


