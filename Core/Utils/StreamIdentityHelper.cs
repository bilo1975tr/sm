using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace StreamMesh.Core.Utils
{
    /// <summary>
    /// Helper for canonicalizing stream URLs and producing stable channel identities.
    /// </summary>
    public static class StreamIdentityHelper
    {
        // Geçici oturum, token, imza ve izleme parametreleri (kara liste).
        // Bunların dışındaki query parametreleri (stream, url, id, account, file, mac, extension vb.) kimlikte korunur.
        private static readonly HashSet<string> EphemeralQueryParams = new(StringComparer.OrdinalIgnoreCase)
        {
            "play_token",
            "token",
            "sig",
            "signature",
            "st",
            "ex",
            "md5",
            "expires",
            "expire",
            "exp",
            "sid",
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
                    string host = uri.Host.ToLowerInvariant();
                    string path = uri.AbsolutePath.TrimEnd('/');

                    // Yalnızca geçici/oturum parametrelerini sil; kanalı ayırt eden query parametrelerini sıralı olarak koru
                    string rawQuery = uri.Query.TrimStart('?');
                    if (!string.IsNullOrEmpty(rawQuery))
                    {
                        var keptParams = new List<string>();
                        var pairs = rawQuery.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (var pair in pairs)
                        {
                            int eqIdx = pair.IndexOf('=');
                            if (eqIdx > 0)
                            {
                                string key = SafeUnescape(pair.Substring(0, eqIdx)).Trim().ToLowerInvariant();
                                if (string.IsNullOrEmpty(key) || EphemeralQueryParams.Contains(key))
                                    continue;

                                string val = SafeUnescape(pair.Substring(eqIdx + 1)).Trim().ToLowerInvariant();
                                keptParams.Add($"{key}={val}");
                            }
                            else
                            {
                                string flag = SafeUnescape(pair).Trim().ToLowerInvariant();
                                if (!string.IsNullOrEmpty(flag) && !EphemeralQueryParams.Contains(flag))
                                {
                                    keptParams.Add(flag);
                                }
                            }
                        }

                        if (keptParams.Count > 0)
                        {
                            keptParams.Sort(StringComparer.OrdinalIgnoreCase);
                            return $"{host}{path}?{string.Join("&", keptParams)}";
                        }
                    }

                    return $"{host}{path}";
                }

                return trimmed.ToLowerInvariant();
            }
            catch { }
            return url.Trim().ToLowerInvariant();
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

