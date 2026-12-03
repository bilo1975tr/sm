using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using StreamMesh.Models;

namespace StreamMesh.Core.Media.Iptv
{
    /// <summary>
    /// Filters out non-IPTV hosts (CDNs, public repositories, web portals) and tracks failed accounts/hosts.
    /// </summary>
    public static class IptvHostFilter
    {
        // Known official CDNs, public broadcasters, and repositories that must never be treated as Xtream IPTV providers
        public static readonly string[] NonIptvHosts = new[]
        {
            "duhnet.tv", "kanaldvod", "puhutv", "dogusdigital", "akamaized.net", "akamaihd.net",
            "cloudfront.net", "fastly.net", "youtube.com", "youtu.be", "googlevideo.com",
            "dailymotion.com", "vimeo.com", "githubusercontent.com", "github.com",
            "gitlab.com", "bitbucket.org", "pastebin.com", "onureroz.com",
            "blogspot.com", "wordpress.com", "rawgit.com", "gitee.com",
            "turknet", "ercdn", "mediatriple", "artiyerelmedya", "streamlock",
            "socialsmart", "bozztv", "qaotic", "mdn.ors", "huberwebmedia",
            "mncdn", "twimg", "beltelecom", "balkanweb", "fulltvizle", "tvradiozap",
            "stream.taksimbilisim", "prepublish", "mediapackage", "sobreatsesuyp.com",
            "diziyou.one", "mediafire.com", "radioking.com", "streamingwebtv24.it",
            "dropbox.com", "dropboxusercontent.com", "archive.org", "googleapis.com",
            "googleusercontent.com", "azureedge.net", "cloudflarestream.com",
            "pluto.tv", "rakuten.tv", "samsung.wurl.com", "wurl.tv", "plex.tv",
            "twitch.tv", "trt.net.tr", "medya.trt.com.tr", "tgrthaber", "llnwd.net",
            "llnw.net", "edgecastcdn.net", "jsdelivr.net", "unpkg.com"
        };

        // Tokens that appear in generic HLS / CDN / repo URL paths and are NOT Xtream usernames/passwords
        public static readonly HashSet<string> NonIptvTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            "hls_vod", "vod", "videos", "video", "audio", "segments", "segment", "frag", "frags",
            "stream", "streams", "static", "media", "assets", "public", "cache", "edge", "cdn",
            "origin", "proxy", "relay", "ingest", "node", "hls", "dash", "mpd", "fmp4", "cmaf",
            "abr", "master", "main", "refs", "heads", "blob", "raw", "tree", "files",
            "playlist", "playlists", "channels", "channel", "m3u", "m3u8", "ts", "mp4", "mkv",
            "bant1", "tracks", "smil", "atv", "showtv", "haberturktv", "nowtv", "teve2", "tv8",
            "aspor", "a2tv", "v1", "v2", "v3", "v4", "livestream", "tools", "fox",
            "css", "js", "images", "img", "movie", "movies", "episode", "episodes", "film", "filmler",
            "series", "dizi", "diziler", "trailer", "watch", "player", "play", "share", "embed",
            "content", "download", "token", "auth", "key", "keys", "enc", "drm",
            "720p", "1080p", "480p", "360p", "240p", "4k", "uhd", "fhd", "hd", "sd", "hq", "lq",
            "low", "med", "medium", "high", "auto", "default", "live", "tv", "ch", "radio",
            "chunk", "chunks", "chunklist", "manifest", "index", "init", "api", "app", "web", "www"
        };

        // Known generic HLS manifest file basenames (never Xtream numeric stream IDs)
        public static readonly HashSet<string> HlsManifestBasenames = new(StringComparer.OrdinalIgnoreCase)
        {
            "playlist", "master", "index", "chunklist", "manifest", "prog_index",
            "mono", "stream", "video", "audio", "live", "default"
        };

        private static readonly ConcurrentDictionary<string, byte> _failedAccountsCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, byte> _ignoredHostsCache = new(StringComparer.OrdinalIgnoreCase);

        public static bool IsIgnoredHost(string? host)
        {
            if (string.IsNullOrWhiteSpace(host)) return true;
            string h = IptvUrlParser.ExtractHostAndPort(host).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(h) || h == "localhost" || h.StartsWith("127.") || h.StartsWith("192.168.") || h.StartsWith("10."))
                return true;

            if (_ignoredHostsCache.ContainsKey(h)) return true;

            foreach (var nh in NonIptvHosts)
            {
                if (h.Contains(nh, StringComparison.OrdinalIgnoreCase))
                {
                    _ignoredHostsCache.TryAdd(h, 1);
                    return true;
                }
            }
            return false;
        }

        public static bool IsFailedAccount(IptvAccountInfo? account)
        {
            if (account == null) return true;
            return _failedAccountsCache.ContainsKey(account.SignatureKey) || IsIgnoredHost(account.HostWithPort);
        }

        public static void MarkAccountFailed(IptvAccountInfo? account, bool markHostFailed = false)
        {
            if (account == null) return;
            _failedAccountsCache.TryAdd(account.SignatureKey, 1);
            if (markHostFailed && !string.IsNullOrWhiteSpace(account.HostWithPort))
            {
                _ignoredHostsCache.TryAdd(IptvUrlParser.ExtractHostAndPort(account.HostWithPort).ToLowerInvariant(), 1);
            }
        }

        public static void MarkHostConfirmedNonXtream(string? hostOrUrl)
        {
            if (string.IsNullOrWhiteSpace(hostOrUrl)) return;
            string h = IptvUrlParser.ExtractHostAndPort(hostOrUrl).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(h))
            {
                _ignoredHostsCache.TryAdd(h, 1);
            }
        }

        public static void ClearTransientFailureCaches()
        {
            _failedAccountsCache.Clear();
            _ignoredHostsCache.Clear();
        }
    }
}
