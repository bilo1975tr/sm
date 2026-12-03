using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using StreamMesh.Models;

namespace StreamMesh.Core.Media.Iptv
{
    /// <summary>
    /// Parses Xtream Codes and IPTV URLs with strict zero-request classification to skip non-Xtream CDN/HLS links.
    /// </summary>
    public static class IptvUrlParser
    {
        // 1. Query-based Xtream endpoints (get.php, player_api.php, xmltv.php, panel_api.php)
        public static readonly Regex XtreamQueryRegex = new(
            @"^(?<scheme>https?)://(?<host>[^/\s]+)/[^\s]*?[?&](?:username|u)=(?<user>[^&#\s]+)&(?:password|p)=(?<pass>[^&#\s]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Legacy-compatible path regex (used by XtreamCatchupHelper)
        public static readonly Regex XtreamPathRegex = new(
            @"^(?<scheme>https?)://(?<host>[^/\s]+)/(?:(?<type>live|movie|series|timeshift)/)?(?<user>[a-zA-Z0-9_\-\.@%+=~!*()$]+)/(?<pass>[a-zA-Z0-9_\-\.@%+=~!*()$]+)/(?<id>[^/\s\?#]+)(?:\?[^\s#]*)?(?:#.*)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // 2. Explicit prefixed Xtream stream URLs: http(s)://host/(live|movie|series|timeshift)/user/pass/id(.ext)?
        public static readonly Regex XtreamPrefixedPathRegex = new(
            @"^(?<scheme>https?)://(?<host>[^/\s]+)/(?<type>live|movie|series|timeshift)/(?<user>[a-zA-Z0-9_\-\.@%+=~!*()$]+)/(?<pass>[a-zA-Z0-9_\-\.@%+=~!*()$]+)/(?<id>[^/\s\?#]+)(?:\?[^\s#]*)?(?:#.*)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // 3. Prefix-less Xtream stream URLs: http(s)://host/user/pass/12345(.ts|.m3u8|.mp4|.mkv)?
        public static readonly Regex XtreamNumericPathRegex = new(
            @"^(?<scheme>https?)://(?<host>[^/\s]+)/(?<user>[a-zA-Z0-9_\-\.@%+=~!*()$]+)/(?<pass>[a-zA-Z0-9_\-\.@%+=~!*()$]+)/(?<id>\d+(?:\.(?:ts|m3u8|m3u|mp4|mkv|avi|flv|mpegts|mp3|aac))?)/?(?:\?[^\s#]*)?(?:#.*)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly HashSet<int> CommonIptvPorts = new()
        {
            8080, 25461, 2052, 2082, 2086, 2095, 8000, 8880, 25462, 25463, 826, 2053, 2083, 2087, 2096, 8443
        };

        public static string ExtractHostAndPort(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "";
            string s = url.Trim();
            int pipeIdx = s.IndexOf('|');
            if (pipeIdx > 0) s = s.Substring(0, pipeIdx).Trim();

            if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                s = "http://" + s;
            }
            if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
            {
                if (uri.IsDefaultPort)
                {
                    return uri.Host;
                }
                return uri.Authority;
            }
            string rawHost = s.Replace("http://", "").Replace("https://", "").TrimEnd('/');
            if (rawHost.EndsWith(":80")) rawHost = rawHost.Substring(0, rawHost.Length - 3);
            else if (rawHost.EndsWith(":443")) rawHost = rawHost.Substring(0, rawHost.Length - 4);
            return rawHost;
        }

        private static bool LooksLikeDateSegment(string user, string pass)
        {
            // Prevent false matches on archive/news URLs like /2024/05/12 or /2025/11/12345
            if (user.Length == 4 && int.TryParse(user, out int yr) && yr >= 1990 && yr <= 2040 &&
                pass.Length <= 2 && int.TryParse(pass, out int mo) && mo >= 1 && mo <= 12)
            {
                return true;
            }
            return false;
        }

        private static bool IsGenericTokenOrResolution(string token)
        {
            if (string.IsNullOrWhiteSpace(token) || token.Length < 2) return true;
            if (IptvHostFilter.NonIptvTokens.Contains(token)) return true;

            // Resolution/bitrate markers like 720p, 1080p, 4000k, 1920x1080, ch1, v1
            if (Regex.IsMatch(token, @"^(?:\d{3,4}[pk]|\d{3,4}x\d{3,4}|ch\d{1,3}|v\d{1,2})$", RegexOptions.IgnoreCase))
                return true;

            return false;
        }

        private static bool IsHlsManifestFilename(string idSegment)
        {
            string baseName = idSegment;
            int dotIdx = baseName.IndexOf('.');
            if (dotIdx > 0) baseName = baseName.Substring(0, dotIdx);

            if (IptvHostFilter.HlsManifestBasenames.Contains(baseName)) return true;
            if (baseName.StartsWith("chunklist", StringComparison.OrdinalIgnoreCase) ||
                baseName.StartsWith("manifest", StringComparison.OrdinalIgnoreCase) ||
                baseName.StartsWith("playlist", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        private static int ComputePortBonus(string hostWithPort)
        {
            int colon = hostWithPort.LastIndexOf(':');
            if (colon > 0 && int.TryParse(hostWithPort.Substring(colon + 1), out int port))
            {
                if (CommonIptvPorts.Contains(port)) return 15;
                if (port != 80 && port != 443) return 10;
            }
            return 0;
        }

        public static IptvAccountInfo? ParseAccountFromUrl(string? rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return null;

            string url = rawUrl.Trim();
            string pipeUserAgent = "";
            int pipeIdx = url.IndexOf('|');
            if (pipeIdx > 0)
            {
                string pipePart = url.Substring(pipeIdx + 1).Trim();
                var uaPipeMatch = Regex.Match(pipePart, @"(?:^|[&|])(?:http-user-agent|user-agent)=([^&|]+)", RegexOptions.IgnoreCase);
                if (uaPipeMatch.Success)
                {
                    pipeUserAgent = uaPipeMatch.Groups[1].Value.Trim('"', '\'', ' ');
                }
                url = url.Substring(0, pipeIdx).Trim();
            }

            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // 1. Highest confidence: Xtream query endpoints (get.php / player_api.php / panel_api.php / xmltv.php)
            var qMatch = XtreamQueryRegex.Match(url);
            if (qMatch.Success)
            {
                string scheme = qMatch.Groups["scheme"].Value.ToLowerInvariant();
                string rawHost = qMatch.Groups["host"].Value;
                string host = ExtractHostAndPort($"{scheme}://{rawHost}");
                string user = Uri.UnescapeDataString(qMatch.Groups["user"].Value);
                string pass = Uri.UnescapeDataString(qMatch.Groups["pass"].Value);

                if (!IptvHostFilter.IsIgnoredHost(host) &&
                    !string.IsNullOrWhiteSpace(user) &&
                    !string.IsNullOrWhiteSpace(pass) &&
                    !user.Equals("null", StringComparison.OrdinalIgnoreCase) &&
                    !pass.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    return new IptvAccountInfo
                    {
                        Scheme = scheme,
                        HostWithPort = host,
                        Username = user,
                        Password = pass,
                        ConfidenceScore = 100 + ComputePortBonus(host),
                        PreferredUserAgent = pipeUserAgent
                    };
                }
            }

            // 2. Explicit Xtream path prefix (/live/, /movie/, /series/, /timeshift/)
            var pMatch = XtreamPrefixedPathRegex.Match(url);
            if (pMatch.Success)
            {
                string scheme = pMatch.Groups["scheme"].Value.ToLowerInvariant();
                string rawHost = pMatch.Groups["host"].Value;
                string host = ExtractHostAndPort($"{scheme}://{rawHost}");
                string user = pMatch.Groups["user"].Value;
                string pass = pMatch.Groups["pass"].Value;
                string id = pMatch.Groups["id"].Value;

                if (!IptvHostFilter.IsIgnoredHost(host) &&
                    !IsGenericTokenOrResolution(user) &&
                    !IsGenericTokenOrResolution(pass) &&
                    !LooksLikeDateSegment(user, pass) &&
                    !IsHlsManifestFilename(id))
                {
                    bool isNumericId = Regex.IsMatch(id, @"^\d+(?:\.(?:ts|m3u8|m3u|mp4|mkv|avi|flv|mpegts|mp3|aac))?$", RegexOptions.IgnoreCase);
                    int portBonus = ComputePortBonus(host);

                    // Non-numeric IDs under /live/ without a known stream extension or custom port are mostly generic web HLS routes
                    if (!isNumericId && portBonus == 0 && !Regex.IsMatch(id, @"\.(?:ts|mp4|mkv|avi|mpegts)$", RegexOptions.IgnoreCase))
                    {
                        return null;
                    }

                    return new IptvAccountInfo
                    {
                        Scheme = scheme,
                        HostWithPort = host,
                        Username = user,
                        Password = pass,
                        ConfidenceScore = (isNumericId ? 95 : 70) + portBonus,
                        PreferredUserAgent = pipeUserAgent
                    };
                }
                return null;
            }

            // 3. Prefix-less Xtream URL: strictly requires a numeric stream ID (e.g. http://host:8080/user/pass/12345.ts)
            var nMatch = XtreamNumericPathRegex.Match(url);
            if (nMatch.Success)
            {
                string scheme = nMatch.Groups["scheme"].Value.ToLowerInvariant();
                string rawHost = nMatch.Groups["host"].Value;
                string host = ExtractHostAndPort($"{scheme}://{rawHost}");
                string user = nMatch.Groups["user"].Value;
                string pass = nMatch.Groups["pass"].Value;

                if (!IptvHostFilter.IsIgnoredHost(host) &&
                    !IsGenericTokenOrResolution(user) &&
                    !IsGenericTokenOrResolution(pass) &&
                    !LooksLikeDateSegment(user, pass))
                {
                    int portBonus = ComputePortBonus(host);
                    return new IptvAccountInfo
                    {
                        Scheme = scheme,
                        HostWithPort = host,
                        Username = user,
                        Password = pass,
                        ConfidenceScore = 80 + portBonus,
                        PreferredUserAgent = pipeUserAgent
                    };
                }
            }

            return null;
        }
    }
}
