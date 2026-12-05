using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace StreamMesh.Core.Media.Ai
{
    public sealed class SourceRuleProfile
    {
        public string? DefaultCategory { get; set; }
        public bool IsStrictCategory { get; set; }
        public bool DisableSeriesClustering { get; set; }
        public string? DefaultLanguage { get; set; }
        public string ProfileName { get; set; } = "";
    }

    /// <summary>
    /// Maps known cloud/auto_update M3U sources and repository URL paths to deterministic category,
    /// series-clustering, and language fallback profiles so Movie feeds (e.g. KemalSunal, Bollywood, Yerli Film)
    /// are never misclassified as Series and regional Live TV feeds never fall back to 'und'.
    /// </summary>
    public static class SourceProfileResolver
    {
        private static readonly Regex IptvOrgStreamRegex = new(
            @"iptv-org/iptv/.+?/streams/([a-z]{2})(?:_[a-z0-9\-]+)?\.m3u",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex BarneyCountryRegex = new(
            @"barney(?:%20|\s)+stinson(?:%20|\s)+livetv/([a-z]{2,3})\.m3u",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Dictionary<string, string> CountryCodeToLang = new(StringComparer.OrdinalIgnoreCase)
        {
            ["tr"] = "tr", ["de"] = "de", ["at"] = "de", ["ch"] = "de",
            ["en"] = "en", ["us"] = "en", ["uk"] = "en", ["gb"] = "en", ["au"] = "en", ["ag"] = "en", ["ca"] = "en", ["ie"] = "en", ["nz"] = "en",
            ["fr"] = "fr", ["es"] = "es", ["ar"] = "es",
            ["it"] = "it", ["ru"] = "ru", ["ae"] = "ar",
            ["ad"] = "ca", ["af"] = "fa", ["al"] = "sq", ["am"] = "hy", ["ao"] = "pt",
            ["az"] = "az", ["tk"] = "tk", ["kk"] = "kk",
            ["ger"] = "de", ["gr"] = "el", ["in"] = "hi", ["pl"] = "pl",
            ["nl"] = "nl", ["pt"] = "pt", ["ro"] = "ro", ["bg"] = "bg", ["se"] = "sv"
        };

        public static SourceRuleProfile? Resolve(string? playlistUrl)
        {
            if (string.IsNullOrWhiteSpace(playlistUrl)) return null;

            // A channel merged across multiple sources may have comma-separated PlaylistUrls; inspect each
            var candidates = playlistUrl.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            SourceRuleProfile? best = null;

            foreach (var raw in candidates)
            {
                var p = ResolveSingle(raw.Trim());
                if (p == null) continue;
                if (best == null)
                {
                    best = p;
                    if (p.IsStrictCategory && !string.IsNullOrEmpty(p.DefaultLanguage)) return p;
                }
                else
                {
                    if (best.DefaultLanguage == null && p.DefaultLanguage != null) best.DefaultLanguage = p.DefaultLanguage;
                    if (!best.DisableSeriesClustering && p.DisableSeriesClustering) best.DisableSeriesClustering = true;
                    if (best.DefaultCategory == null && p.DefaultCategory != null)
                    {
                        best.DefaultCategory = p.DefaultCategory;
                        best.IsStrictCategory = p.IsStrictCategory;
                    }
                }
            }

            return best;
        }

        private static SourceRuleProfile? ResolveSingle(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            string decoded;
            try { decoded = Uri.UnescapeDataString(url).ToLowerInvariant(); }
            catch { decoded = url.ToLowerInvariant(); }

            // 1. Explicit Movie Feeds (never turn into Series)
            if (decoded.Contains("tinyurl.com/power-cinema") ||
                decoded.Contains("kemalsunal.m3u") ||
                decoded.Contains("bollywoodfilmizle.m3u") ||
                decoded.Contains("cocukfilmizle.m3u") ||
                decoded.Contains("/www-nowtv-com-tr/filmler.m3u") ||
                decoded.Contains("/www-kanald-com-tr/evde-sinema.m3u") ||
                decoded.Contains("/puhutv-com/filmler.m3u") ||
                decoded.Contains("/cizgi-film-gurmeleri.m3u"))
            {
                return new SourceRuleProfile
                {
                    DefaultCategory = "Film",
                    IsStrictCategory = true,
                    DisableSeriesClustering = true,
                    DefaultLanguage = "tr",
                    ProfileName = "Türkçe Film Kaynağı"
                };
            }

            if (decoded.Contains("greekmovies.m3u") || decoded.Contains("alikivougioklakitenies.m3u"))
            {
                return new SourceRuleProfile
                {
                    DefaultCategory = "Film",
                    IsStrictCategory = true,
                    DisableSeriesClustering = true,
                    DefaultLanguage = "el",
                    ProfileName = "Yunan Film Kaynağı"
                };
            }

            if (decoded.Contains("filmando.m3u") ||
                decoded.Contains("jesusmovies.m3u") ||
                decoded.Contains("kidsmovies.m3u"))
            {
                return new SourceRuleProfile
                {
                    DefaultCategory = "Film",
                    IsStrictCategory = true,
                    DisableSeriesClustering = true,
                    ProfileName = "Film Kaynağı"
                };
            }

            // 2. Explicit Radio Feeds
            if (decoded.Contains("hayatiptv/iptv") && (decoded.Contains("/radyo") || decoded.Contains("radyo-01")))
            {
                return new SourceRuleProfile
                {
                    DefaultCategory = "Radyo",
                    IsStrictCategory = true,
                    DisableSeriesClustering = true,
                    DefaultLanguage = "tr",
                    ProfileName = "Türkçe Radyo Kaynağı"
                };
            }

            if (decoded.Contains("global_radyo") || decoded.Contains("global_radio"))
            {
                return new SourceRuleProfile
                {
                    DefaultCategory = "Radyo",
                    IsStrictCategory = true,
                    DisableSeriesClustering = true,
                    ProfileName = "Küresel Radyo Kaynağı"
                };
            }

            // 3. Explicit Series / Documentary / Show Archive Feeds
            if (decoded.Contains("uzunmuhalefet/legal-iptv") ||
                decoded.Contains("konusanlar") ||
                decoded.Contains("ssiptvphiplis.m3u"))
            {
                return new SourceRuleProfile
                {
                    DefaultCategory = "Dizi",
                    IsStrictCategory = true,
                    DefaultLanguage = decoded.Contains("ssiptvphiplis") ? null : "tr",
                    ProfileName = "Arşiv Dizi / Program"
                };
            }

            if (decoded.Contains("don24crk") && (
                decoded.Contains("supermammi.m3u") ||
                decoded.Contains("lampsi.m3u8") ||
                decoded.Contains("markos seferlis") ||
                decoded.Contains("χρόνια δελφινάριο")))
            {
                return new SourceRuleProfile
                {
                    DefaultCategory = "Dizi",
                    IsStrictCategory = true,
                    DefaultLanguage = "el",
                    ProfileName = "Yunan Dizi/Tiyatro Arşivi"
                };
            }

            // 4. Explicit Mixed VOD Feeds (Karma: Film + Dizi)
            if (decoded.Contains("filmdizi.m3u") || decoded.Contains("karma-index.m3u"))
            {
                return new SourceRuleProfile
                {
                    DefaultCategory = null,
                    IsStrictCategory = false,
                    DefaultLanguage = "tr",
                    ProfileName = "Karma Türkçe Film/Dizi"
                };
            }

            // 5. iptv-org streams/{country}.m3u
            var orgMatch = IptvOrgStreamRegex.Match(decoded);
            if (orgMatch.Success)
            {
                string cc = orgMatch.Groups[1].Value;
                CountryCodeToLang.TryGetValue(cc, out var lang);
                return new SourceRuleProfile
                {
                    DefaultCategory = "TV",
                    IsStrictCategory = true,
                    DefaultLanguage = lang,
                    ProfileName = $"iptv-org ({cc.ToUpperInvariant()})"
                };
            }

            // 6. don24crk barney stinson LiveTV/{cc}.m3u
            var barneyMatch = BarneyCountryRegex.Match(decoded);
            if (barneyMatch.Success)
            {
                string cc = barneyMatch.Groups[1].Value;
                CountryCodeToLang.TryGetValue(cc, out var lang);
                return new SourceRuleProfile
                {
                    DefaultCategory = "TV",
                    IsStrictCategory = true,
                    DefaultLanguage = lang,
                    ProfileName = $"LiveTV ({cc.ToUpperInvariant()})"
                };
            }

            // 7. don24crk German / Greek / Turkish named channels
            if (decoded.Contains("don24crk"))
            {
                if (decoded.Contains("germantv") || decoded.Contains("german tv"))
                {
                    return new SourceRuleProfile
                    {
                        DefaultCategory = "TV",
                        IsStrictCategory = true,
                        DefaultLanguage = "de",
                        ProfileName = "Almanca Canlı TV"
                    };
                }
                if (decoded.Contains("/atvavrupa.m3u8") || decoded.Contains("/cnntürk.m3u8") ||
                    decoded.Contains("/eurostar.m3u8") || decoded.Contains("/showtürk.m3u8") ||
                    decoded.Contains("/turktv.m3u") || decoded.Contains("/seflix.m3u"))
                {
                    return new SourceRuleProfile
                    {
                        DefaultCategory = "TV",
                        IsStrictCategory = true,
                        DefaultLanguage = "tr",
                        ProfileName = "Türkçe Canlı TV"
                    };
                }
                if (decoded.Contains("/ant1.m3u8") || decoded.Contains("/star.m3u8") ||
                    decoded.Contains("/skai") || decoded.Contains("/tvopen.m3u8") ||
                    decoded.Contains("/omegacy.m3u8") || decoded.Contains("/thesstv.m3u") ||
                    decoded.Contains("/madtv"))
                {
                    return new SourceRuleProfile
                    {
                        DefaultCategory = "TV",
                        IsStrictCategory = true,
                        DefaultLanguage = "el",
                        ProfileName = "Yunanca Canlı TV"
                    };
                }
            }

            // 8. hayatiptv regional feeds
            if (decoded.Contains("hayatiptv/iptv"))
            {
                if (decoded.Contains("turkmenistan.m3u")) return new SourceRuleProfile { DefaultCategory = "TV", IsStrictCategory = true, DefaultLanguage = "tk", ProfileName = "Türkmenistan TV" };
                if (decoded.Contains("azerbaycan.m3u")) return new SourceRuleProfile { DefaultCategory = "TV", IsStrictCategory = true, DefaultLanguage = "az", ProfileName = "Azerbaycan TV" };
                if (decoded.Contains("kazakistan.m3u")) return new SourceRuleProfile { DefaultCategory = "TV", IsStrictCategory = true, DefaultLanguage = "kk", ProfileName = "Kazakistan TV" };
                if (decoded.Contains("arnavutluk.m3u")) return new SourceRuleProfile { DefaultCategory = "TV", IsStrictCategory = true, DefaultLanguage = "sq", ProfileName = "Arnavutluk TV" };
                if (decoded.Contains("filistin.m3u")) return new SourceRuleProfile { DefaultCategory = "TV", IsStrictCategory = true, DefaultLanguage = "ar", ProfileName = "Arapça TV" };
                if (decoded.Contains("fransa.m3u")) return new SourceRuleProfile { DefaultCategory = "TV", IsStrictCategory = true, DefaultLanguage = "fr", ProfileName = "Fransızca TV" };
                if (decoded.Contains("romanya.m3u")) return new SourceRuleProfile { DefaultCategory = "TV", IsStrictCategory = true, DefaultLanguage = "ro", ProfileName = "Romence TV" };
                if (decoded.Contains("rusyafederasyon.m3u")) return new SourceRuleProfile { DefaultCategory = "TV", IsStrictCategory = true, DefaultLanguage = "ru", ProfileName = "Rusça TV" };
                if (decoded.Contains("iskandinavya.m3u")) return new SourceRuleProfile { DefaultCategory = "TV", IsStrictCategory = true, DefaultLanguage = "sv", ProfileName = "İskandinav TV" };
                if (decoded.Contains("bdnltr.m3u") || decoded.Contains("trdecesitlikanallar.m3u"))
                {
                    // Multi-language TR/DE/NL live TV list
                    return new SourceRuleProfile { DefaultCategory = "TV", IsStrictCategory = false, ProfileName = "Çok Dilli TV" };
                }
                return new SourceRuleProfile { DefaultCategory = "TV", IsStrictCategory = false, DefaultLanguage = "tr", ProfileName = "Türkçe TV/Arşiv" };
            }

            // 9. Turkish aggregator playlists (TV by default, but allow embedded #CNseninle / TRT Çocuk series / radios)
            if (decoded.Contains("onureroz.com/indirmeler/turk/") ||
                decoded.Contains("yasarfalkan/m3u-dosyam") ||
                decoded.Contains("kadirsener1/avva") ||
                decoded.Contains("efeisot/iptv") ||
                decoded.Contains("hydrokin/m3u/"))
            {
                return new SourceRuleProfile
                {
                    DefaultCategory = "TV",
                    IsStrictCategory = false,
                    DefaultLanguage = "tr",
                    ProfileName = "Türkçe Ana Liste"
                };
            }

            return null;
        }
    }
}
