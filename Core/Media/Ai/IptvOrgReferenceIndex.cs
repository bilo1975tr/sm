using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using StreamMesh.Core.Database;
using StreamMesh.Core.Database.Repositories;
using StreamMesh.Models;

namespace StreamMesh.Core.Media.Ai
{
    public sealed class IptvOrgReferenceIndex
    {
        private static readonly object _sync = new();
        private static Dictionary<string, IptvOrgChannelRecord>? _byChannelId;
        private static Dictionary<string, List<IptvOrgChannelRecord>>? _byKey;

        private static readonly Dictionary<string, string> Iso3ToIso1Map = new(StringComparer.OrdinalIgnoreCase)
        {
            ["tur"] = "tr", ["trk"] = "tr",
            ["deu"] = "de", ["ger"] = "de",
            ["eng"] = "en",
            ["fra"] = "fr", ["fre"] = "fr",
            ["spa"] = "es",
            ["ita"] = "it",
            ["rus"] = "ru",
            ["ara"] = "ar", ["arb"] = "ar",
            ["aze"] = "az", ["azj"] = "az",
            ["kur"] = "ku", ["kmr"] = "ku", ["ckb"] = "ku",
            ["nld"] = "nl", ["dut"] = "nl",
            ["por"] = "pt",
            ["pol"] = "pl",
            ["ron"] = "ro", ["rum"] = "ro",
            ["bul"] = "bg",
            ["sqi"] = "sq", ["alb"] = "sq",
            ["ell"] = "el", ["gre"] = "el",
            ["swe"] = "sv",
            ["hun"] = "hu",
            ["ces"] = "cs", ["cze"] = "cs",
            ["srp"] = "sr",
            ["hrv"] = "hr",
            ["bos"] = "bs",
            ["ukr"] = "uk",
            ["tuk"] = "tk",
            ["fas"] = "fa", ["per"] = "fa",
            ["zho"] = "zh", ["chi"] = "zh", ["cmn"] = "zh",
            ["jpn"] = "ja",
            ["kor"] = "ko",
            ["hin"] = "hi",
            ["urd"] = "ur",
            ["dan"] = "da",
            ["nor"] = "no", ["nob"] = "no",
            ["fin"] = "fi",
            ["heb"] = "he",
            ["kaz"] = "kk",
            ["uzb"] = "uz",
            ["kat"] = "ka", ["geo"] = "ka",
            ["hye"] = "hy", ["arm"] = "hy",
            ["mkd"] = "mk", ["mac"] = "mk",
            ["slk"] = "sk", ["slo"] = "sk",
            ["slv"] = "sl",
            ["lit"] = "lt",
            ["lav"] = "lv",
            ["est"] = "et",
            ["tha"] = "th",
            ["vie"] = "vi",
            ["ind"] = "id",
            ["msa"] = "ms", ["may"] = "ms"
        };

        private static readonly Dictionary<string, string> CountryToPrimaryLangMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["TR"] = "tr",
            ["DE"] = "de", ["AT"] = "de", ["LI"] = "de",
            ["US"] = "en", ["GB"] = "en", ["UK"] = "en", ["CA"] = "en", ["AU"] = "en", ["NZ"] = "en", ["IE"] = "en", ["JM"] = "en", ["ZA"] = "en",
            ["FR"] = "fr", ["MC"] = "fr",
            ["ES"] = "es", ["MX"] = "es", ["AR"] = "es", ["CO"] = "es", ["CL"] = "es", ["PE"] = "es", ["VE"] = "es", ["EC"] = "es", ["UY"] = "es", ["DO"] = "es", ["CU"] = "es", ["GT"] = "es", ["CR"] = "es", ["PA"] = "es", ["BO"] = "es", ["PY"] = "es", ["HN"] = "es", ["NI"] = "es", ["SV"] = "es", ["PR"] = "es",
            ["IT"] = "it", ["SM"] = "it",
            ["RU"] = "ru", ["BY"] = "ru",
            ["SA"] = "ar", ["AE"] = "ar", ["EG"] = "ar", ["QA"] = "ar", ["KW"] = "ar", ["LB"] = "ar", ["JO"] = "ar", ["MA"] = "ar", ["DZ"] = "ar", ["TN"] = "ar", ["IQ"] = "ar", ["SY"] = "ar", ["OM"] = "ar", ["BH"] = "ar", ["YE"] = "ar", ["PS"] = "ar", ["LY"] = "ar", ["SD"] = "ar",
            ["AZ"] = "az",
            ["TM"] = "tk",
            ["NL"] = "nl", ["SR"] = "nl",
            ["PT"] = "pt", ["BR"] = "pt", ["AO"] = "pt", ["MZ"] = "pt",
            ["PL"] = "pl",
            ["RO"] = "ro", ["MD"] = "ro",
            ["BG"] = "bg",
            ["AL"] = "sq", ["XK"] = "sq",
            ["GR"] = "el", ["CY"] = "el",
            ["SE"] = "sv",
            ["HU"] = "hu",
            ["CZ"] = "cs",
            ["RS"] = "sr",
            ["HR"] = "hr",
            ["BA"] = "bs",
            ["UA"] = "uk",
            ["IR"] = "fa", ["AF"] = "fa",
            ["CN"] = "zh", ["TW"] = "zh", ["HK"] = "zh",
            ["JP"] = "ja",
            ["KR"] = "ko",
            ["IN"] = "hi",
            ["PK"] = "ur",
            ["DK"] = "da",
            ["NO"] = "no",
            ["FI"] = "fi",
            ["IL"] = "he",
            ["KZ"] = "kk",
            ["UZ"] = "uz",
            ["GE"] = "ka",
            ["AM"] = "hy",
            ["MK"] = "mk",
            ["SK"] = "sk",
            ["SI"] = "sl",
            ["LT"] = "lt",
            ["LV"] = "lv",
            ["EE"] = "et",
            ["TH"] = "th",
            ["VN"] = "vi",
            ["ID"] = "id",
            ["MY"] = "ms",
            ["CH"] = "de",
            ["BE"] = "nl"
        };

        public static void InvalidateCache()
        {
            lock (_sync)
            {
                _byChannelId = null;
                _byKey = null;
            }
        }

        public static string? Iso3ToIso1(string? code)
        {
            if (string.IsNullOrWhiteSpace(code)) return null;
            string c = code.Trim().ToLowerInvariant();
            if (c.Length == 2) return c;
            return Iso3ToIso1Map.TryGetValue(c, out var iso1) ? iso1 : null;
        }

        public static string? CountryToLanguage(string? countryCode)
        {
            if (string.IsNullOrWhiteSpace(countryCode)) return null;
            string c = countryCode.Trim().ToUpperInvariant();
            return CountryToPrimaryLangMap.TryGetValue(c, out var lang) ? lang : null;
        }

        public static string BuildCompactKey(string? rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return "";
            string baseName = ChannelUtils.GetDisplayBaseName(rawName);
            string normalized = baseName
                .Replace("İ", "i").Replace("I", "i")
                .ToLowerInvariant()
                .Replace("ı", "i")
                .Replace("ş", "s").Replace("ğ", "g").Replace("ü", "u").Replace("ö", "o").Replace("ç", "c")
                .Replace("ä", "ae").Replace("ß", "ss")
                .Replace("&", "and").Replace("+", "plus");
            return Regex.Replace(normalized, @"[^a-z0-9]", "");
        }

        private static void EnsureLoaded()
        {
            if (_byChannelId != null && _byKey != null) return;

            lock (_sync)
            {
                if (_byChannelId != null && _byKey != null) return;

                var rows = DatabaseEngine.Instance.GetAllIptvOrgChannels();
                var byId = new Dictionary<string, IptvOrgChannelRecord>(rows.Count, StringComparer.OrdinalIgnoreCase);
                var byKey = new Dictionary<string, List<IptvOrgChannelRecord>>(rows.Count * 2, StringComparer.OrdinalIgnoreCase);

                foreach (var r in rows)
                {
                    if (!string.IsNullOrWhiteSpace(r.ChannelId))
                    {
                        byId[r.ChannelId] = r;
                    }

                    if (!string.IsNullOrWhiteSpace(r.NormalizedKeys))
                    {
                        foreach (var key in r.NormalizedKeys.Split('|', StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (!byKey.TryGetValue(key, out var list))
                            {
                                list = new List<IptvOrgChannelRecord>(2);
                                byKey[key] = list;
                            }
                            if (list.Count < 8) list.Add(r);
                        }
                    }
                }

                _byChannelId = byId;
                _byKey = byKey;
            }
        }

        public static int CachedRecordCount
        {
            get
            {
                EnsureLoaded();
                return _byChannelId?.Count ?? 0;
            }
        }

        public static IptvOrgChannelRecord? MatchChannel(Channel channel, string? countryOrLangHint = null)
        {
            if (channel == null) return null;
            EnsureLoaded();
            if (_byChannelId == null || _byKey == null || _byChannelId.Count == 0) return null;

            // 1. Direct EpgId match (most authoritative: e.g. "TRTHaber.tr", "ZDF.de")
            foreach (var epgId in channel.GetEpgIdList())
            {
                if (_byChannelId.TryGetValue(epgId, out var direct))
                {
                    return direct;
                }
                int dotIdx = epgId.IndexOf('@');
                if (dotIdx > 0 && _byChannelId.TryGetValue(epgId.Substring(0, dotIdx), out var stripped))
                {
                    return stripped;
                }
            }

            // 2. Determine candidate compact keys
            string rawName = channel.PrimaryName ?? channel.Name ?? "";
            string key = BuildCompactKey(rawName);
            if (string.IsNullOrWhiteSpace(key) || key.Length < 2) return null;

            string countryHint = !string.IsNullOrWhiteSpace(countryOrLangHint)
                ? countryOrLangHint.Trim().ToLowerInvariant()
                : ChannelUtils.DetectCountryCode(rawName);

            if (string.IsNullOrWhiteSpace(countryHint) && !string.IsNullOrWhiteSpace(channel.Language) &&
                !string.Equals(channel.Language, "und", StringComparison.OrdinalIgnoreCase))
            {
                countryHint = channel.Language.Split(',')[0].Trim().ToLowerInvariant();
            }

            // Check composite key + country first (exact channel name + country code)
            if (!string.IsNullOrWhiteSpace(countryHint))
            {
                string cc = countryHint == "en" ? "us" : countryHint;
                if (_byKey.TryGetValue($"{key}-{countryHint}", out var ccMatches) && ccMatches.Count > 0)
                    return SelectBestCandidate(ccMatches, countryHint);
                if (countryHint == "en" && _byKey.TryGetValue($"{key}-uk", out var ukMatches) && ukMatches.Count > 0)
                    return SelectBestCandidate(ukMatches, "gb");
                if (countryHint == "en" && _byKey.TryGetValue($"{key}-gb", out var gbMatches) && gbMatches.Count > 0)
                    return SelectBestCandidate(gbMatches, "gb");
                if (cc != countryHint && _byKey.TryGetValue($"{key}-{cc}", out var cc2Matches) && cc2Matches.Count > 0)
                    return SelectBestCandidate(cc2Matches, cc);
            }

            // 3. Name-only lookup (accept if single unambiguous country/record or matches country hint)
            if (_byKey.TryGetValue(key, out var matches) && matches.Count > 0)
            {
                if (matches.Count == 1) return matches[0];

                if (!string.IsNullOrWhiteSpace(countryHint))
                {
                    var matchingCountry = matches.FirstOrDefault(m =>
                        string.Equals(m.CountryCode, countryHint, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(CountryToLanguage(m.CountryCode), countryHint, StringComparison.OrdinalIgnoreCase));
                    if (matchingCountry != null) return matchingCountry;
                }

                // If all candidates share the same primary language, safe to return the one with a logo
                var distinctLangs = matches
                    .Select(m => !string.IsNullOrWhiteSpace(m.Languages) ? m.Languages.Split(',')[0] : (CountryToLanguage(m.CountryCode) ?? ""))
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (distinctLangs.Count <= 1)
                {
                    return matches.OrderByDescending(m => !string.IsNullOrWhiteSpace(m.LogoUrl)).First();
                }
            }

            return null;
        }

        private static IptvOrgChannelRecord SelectBestCandidate(List<IptvOrgChannelRecord> candidates, string countryHint)
        {
            return candidates
                .OrderByDescending(c => string.Equals(c.CountryCode, countryHint, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(c => !string.IsNullOrWhiteSpace(c.LogoUrl))
                .First();
        }
    }
}
