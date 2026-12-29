using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using StreamMesh.Models;
using StreamMesh.Core.Database;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Media
{
    public static class ChannelUtils
    {
        private static readonly Regex SignificantTagRegex = new(@"\d{4}|\[(de|tr|en|fr|es|it|ru|uk|us)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex NonLangBracketRegex = new(@"\[(?!(de|tr|en|fr|es|it|ru|uk|us)\]).*?\]|\((?!(de|tr|en|fr|es|it|ru|uk|us)\)).*?\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex AnyBracketRegex = new(@"\[.*?\]|\(.*?\)", RegexOptions.Compiled);
        private static readonly Regex ResolutionTagRegex = new(@"\b(fhd|hd|sd|4k|raw|1080p|720p|hevc|h265|h264)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ResolutionUhdRegex = new(@"\b(fhd|hd|sd|4k|raw|1080p|720p|hevc|h265|h264|uhd)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled);
        private static readonly Regex GermanYearTagRegex = new(@"\d{4}\s*\[de\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex NonAlphaNumRegex = new(@"[^a-z0-9]", RegexOptions.Compiled);
        private static readonly Regex LangTagRegex = new(@"\[(de|tr|en|fr|es|it|ru|uk|us|nl|pl|ar|az)\]|\((de|tr|en|fr|es|it|ru|uk|us|nl|pl|ar|az)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex OtherLangTagRegex = new(@"\[(de|en|fr|es|it|ru|uk|us)\]|\((de|en|fr|es|it|ru|uk|us)\)", RegexOptions.Compiled);

        public static string GetDisplayBaseName(string? rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return "";
            string cleaned = AnyBracketRegex.Replace(rawName, " ").Trim();
            cleaned = ResolutionUhdRegex.Replace(cleaned, " ").Trim();
            cleaned = Regex.Replace(cleaned, @"(?i)\b(uhd|fhd|hd|sd|raw|hevc|h\.?264|h\.?265)\b", " ");
            cleaned = MultiSpaceRegex.Replace(cleaned, " ").Trim(' ', '-', '_', ':', '|', '.', '\'', '"', '`', '’', '‘', '“', '”');
            return string.IsNullOrWhiteSpace(cleaned) ? rawName.Trim() : cleaned;
        }

        public static string DetectCountryCode(string? rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return "";
            if (rawName.IndexOf('\u001f') >= 0)
            {
                foreach (var part in rawName.Split('\u001f', StringSplitOptions.RemoveEmptyEntries))
                {
                    string detected = DetectCountryCode(part);
                    if (!string.IsNullOrEmpty(detected)) return detected;
                }
                return "";
            }
            string s = rawName.ToLowerInvariant().Trim();

            static bool HasCode(string text, params string[] codes)
            {
                foreach (var c in codes)
                {
                    if (text.Contains($"[{c}]") || text.Contains($"({c})") ||
                        text.StartsWith($"{c}•") || text.StartsWith($"{c}:") ||
                        text.StartsWith($"{c} -") || text.StartsWith($"{c} |") ||
                        text.EndsWith($" {c}") || text.EndsWith($".{c}") ||
                        text.EndsWith($"_{c}") || text.EndsWith($"-{c}") ||
                        text.Contains($".{c}.") || text.Contains($".{c}@") ||
                        text.Contains($"_{c}.") || text.Contains($" {c} "))
                    {
                        return true;
                    }
                }
                return false;
            }

            if (HasCode(s, "de", "at", "ch") || s.Contains("germany") || s.Contains("deutsch") || s.Contains("german") || s.Contains("almanya") || s.Contains("almanca")) return "de";
            if (HasCode(s, "tr") || s.Contains("turkey") || s.Contains("türkiye") || s.Contains("turkiye") || s.Contains("türkçe") || s.Contains("turkce")) return "tr";
            if (HasCode(s, "uk", "gb") || s.Contains("united kingdom") || s.Contains("ingiltere")) return "gb";
            if (HasCode(s, "us", "usa") || s.Contains("united states") || s.Contains("america")) return "us";
            if (HasCode(s, "fr") || s.Contains("france") || s.Contains("french")) return "fr";
            if (HasCode(s, "es") || s.Contains("spain") || s.Contains("spanish")) return "es";
            if (HasCode(s, "it") || s.Contains("italy") || s.Contains("italian")) return "it";
            if (HasCode(s, "nl") || s.Contains("netherlands") || s.Contains("dutch")) return "nl";
            if (HasCode(s, "ru") || s.Contains("russia") || s.Contains("russian")) return "ru";
            if (HasCode(s, "az") || s.Contains("azerbaijan")) return "az";
            if (HasCode(s, "ar") || s.Contains("arabic")) return "ar";
            if (HasCode(s, "pt", "br") || s.Contains("portugal") || s.Contains("brazil")) return "pt";
            if (HasCode(s, "pl") || s.Contains("poland") || s.Contains("polish")) return "pl";
            return "";
        }

        public static string GetCleanName(string rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return "";

            string cleaned = SignificantTagRegex.IsMatch(rawName)
                ? NonLangBracketRegex.Replace(rawName, "").Trim()
                : AnyBracketRegex.Replace(rawName, "").Trim();

            cleaned = ResolutionTagRegex.Replace(cleaned, "").Trim();
            cleaned = MultiSpaceRegex.Replace(cleaned, " ").Trim(' ', '-', '_', ':', '|', '.', '\'', '"', '`', '’', '‘', '“', '”');
            return string.IsNullOrWhiteSpace(cleaned) ? rawName : cleaned;
        }

        public static string ToNormalizedKey(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            if (GermanYearTagRegex.IsMatch(name))
            {
                return name.ToLowerInvariant().Replace(" ", "");
            }
            string clean = GetCleanName(name);
            return NonAlphaNumRegex.Replace(clean.ToLowerInvariant(), "");
        }

        public static string NormalizeForMatch(string? name)
        {
            return ToNormalizedKey(name ?? "");
        }

        public static List<string> GetEpgSearchCandidateNames(string channelName, string? epgId = null)
        {
            var list = new List<string>();
            if (!string.IsNullOrWhiteSpace(epgId))
            {
                list.AddRange(epgId.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
            }
            if (string.IsNullOrWhiteSpace(channelName)) return list;

            // 1. Exact raw name first
            list.Add(channelName.Trim());

            string strippedLang = LangTagRegex.Replace(channelName, "").Trim();
            string clean = GetCleanName(channelName);
            string fullyStripped = ResolutionUhdRegex.Replace(strippedLang, "").Trim();
            fullyStripped = MultiSpaceRegex.Replace(fullyStripped, " ").Trim(' ', '-', '_', ':', '|', '.', '\'', '"');

            // 2. Region-specific variants BEFORE any stripped generic names (prevents Syfy [DE] matching US Syfy!)
            var langMatch = LangTagRegex.Match(channelName);
            string detectedLang = langMatch.Success
                ? (langMatch.Groups[1].Success ? langMatch.Groups[1].Value : langMatch.Groups[2].Value).ToLowerInvariant()
                : DetectCountryCode(channelName);

            if (!string.IsNullOrWhiteSpace(detectedLang) && !string.IsNullOrWhiteSpace(fullyStripped))
            {
                list.Add($"{fullyStripped}.{detectedLang}");
                list.Add($"{fullyStripped} {detectedLang.ToUpperInvariant()}");
                list.Add($"{fullyStripped} [{detectedLang.ToUpperInvariant()}]");
                list.Add($"{fullyStripped}_{detectedLang}");
                list.Add($"{detectedLang.ToUpperInvariant()}: {fullyStripped}");
                if (!string.IsNullOrWhiteSpace(strippedLang) && !strippedLang.Equals(fullyStripped, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add($"{strippedLang}.{detectedLang}");
                    list.Add($"{strippedLang} {detectedLang.ToUpperInvariant()}");
                }
            }

            // 3. Clean name (keeps significant [DE]/[TR] tags when present)
            if (!string.IsNullOrWhiteSpace(clean) && !list.Contains(clean, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(clean);
            }

            // 4. Generic stripped fallbacks strictly last
            if (!string.IsNullOrWhiteSpace(strippedLang) && !list.Contains(strippedLang, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(strippedLang);
            }
            if (!string.IsNullOrWhiteSpace(fullyStripped) && !list.Contains(fullyStripped, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(fullyStripped);
            }

            return list.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static bool MatchesLanguageFilter(string channelName, string languageFilter)
        {
            if (string.IsNullOrWhiteSpace(languageFilter) || languageFilter.Contains("Tüm")) return true;
            if (string.IsNullOrWhiteSpace(channelName)) return false;

            string nameLower = channelName.ToLowerInvariant();
            string detected = DetectCountryCode(channelName);

            if (languageFilter.Contains("Almanca") || languageFilter.Contains("DE") || languageFilter.Equals("de", StringComparison.OrdinalIgnoreCase))
            {
                return detected == "de" || GermanYearTagRegex.IsMatch(nameLower) ||
                       nameLower.Contains("[de]") || nameLower.Contains("(de)") ||
                       nameLower.Contains(".de") || nameLower.Contains("deutsch") || nameLower.Contains("german");
            }
            if (languageFilter.Contains("Türkçe") || languageFilter.Contains("TR") || languageFilter.Equals("tr", StringComparison.OrdinalIgnoreCase))
            {
                bool isTurkish = detected == "tr" || nameLower.Contains("[tr]") || nameLower.Contains("(tr)") ||
                                 nameLower.Contains(".tr") || nameLower.Contains("türk") || nameLower.Contains("turk");
                bool hasConflictingCountry = !string.IsNullOrEmpty(detected) && detected != "tr";
                return isTurkish || (!hasConflictingCountry && !OtherLangTagRegex.IsMatch(nameLower));
            }
            if (languageFilter.Contains("İngilizce") || languageFilter.Contains("EN") || languageFilter.Equals("en", StringComparison.OrdinalIgnoreCase))
            {
                return detected == "gb" || detected == "us" || nameLower.Contains("[en]") || nameLower.Contains("(en)") ||
                       nameLower.Contains(".uk") || nameLower.Contains(".us") || nameLower.Contains("english") ||
                       nameLower.Contains("ingiltere") || nameLower.Contains("usa") || nameLower.Contains("uk");
            }
            if (!string.IsNullOrEmpty(detected))
            {
                string filterNorm = languageFilter.Trim().ToLowerInvariant();
                if (filterNorm == "gb" || filterNorm == "uk") return detected == "gb";
                return string.Equals(detected, filterNorm, StringComparison.OrdinalIgnoreCase);
            }
            return true;
        }

        public static int CalculateSearchScore(Channel ch, string query)
        {
            if (ch == null || string.IsNullOrWhiteSpace(query)) return 0;
            string q = query.Trim().ToLowerInvariant();
            string rawName = (ch.Name ?? "").ToLowerInvariant();
            string cleanName = (ch.CleanName ?? "").ToLowerInvariant();
            string primaryName = (ch.PrimaryName ?? "").ToLowerInvariant();

            int score = 0;

            // 1. Direct exact or prefix match
            if (rawName == q || cleanName == q || primaryName == q) score += 1000;
            else if (rawName.StartsWith(q) || cleanName.StartsWith(q) || primaryName.StartsWith(q)) score += 500;
            else if (rawName.Contains(q) || cleanName.Contains(q) || primaryName.Contains(q)) score += 300;

            // 2. Tokenized search
            var terms = q.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (terms.Length > 1)
            {
                bool allTermsMatch = true;
                foreach (var t in terms)
                {
                    if (rawName.Contains(t) || cleanName.Contains(t) || primaryName.Contains(t))
                    {
                        score += 50;
                    }
                    else
                    {
                        allTermsMatch = false;
                    }
                }
                if (allTermsMatch) score += 200;
            }

            return score;
        }

        public static bool MatchesQueryFilter(Channel ch, string query)
        {
            if (ch == null) return false;
            if (string.IsNullOrWhiteSpace(query)) return true;
            return MatchesQueryFilter(ch.Name, ch.Category, ch.GroupTitle, ch.Url, query, ch.Language, ch.SourceType);
        }

        public static bool MatchesQueryFilter(string? channelName, string? category, string? groupTitle, string? url, string? query, string language = "", string sourceType = "")
        {
            if (string.IsNullOrWhiteSpace(query)) return true;

            string q = query.Trim().ToLowerInvariant();
            string name = (channelName ?? "").ToLowerInvariant();
            string cat = (category ?? "").ToLowerInvariant();
            string group = (groupTitle ?? "").ToLowerInvariant();
            string link = (url ?? "").ToLowerInvariant();
            string lang = (language ?? "").ToLowerInvariant();

            // Split into whitespace tokens
            var terms = q.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (terms.Length == 0) return true;

            foreach (var term in terms)
            {
                if (!MatchesSingleTerm(name, cat, group, link, lang, term))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool MatchesCountryOrLangTag(string name, string cat, string group, string lang, string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return false;

            if (name.Contains($"[{tag}]") || name.Contains($"[ {tag} ]") ||
                name.Contains($"({tag})") || name.Contains($"( {tag} )") ||
                name.Contains($"|{tag}|") || name.Contains($"| {tag} |") ||
                name.StartsWith($"{tag}:") || name.StartsWith($"{tag} -") ||
                name.StartsWith($"{tag}•") || name.StartsWith($"{tag} |") ||
                name.EndsWith($" {tag}") ||
                group.Contains($"[{tag}]") || group.Contains($"({tag})") ||
                cat.Contains($"[{tag}]") || cat.Contains($"({tag})"))
            {
                return true;
            }

            switch (tag)
            {
                case "de":
                    return lang is "de" or "deu" or "ger" ||
                           group.Contains("deutsch") || group.Contains("germany") || group.Contains("almanya") ||
                           cat.Contains("deutsch") || cat.Contains("germany") || cat.Contains("almanya");
                case "tr":
                    return lang is "tr" or "tur" ||
                           group.Contains("turk") || group.Contains("türk") ||
                           cat.Contains("turk") || cat.Contains("türk");
                case "en":
                case "uk":
                case "gb":
                case "us":
                    if (tag == "en" && (lang is "en" or "eng" || group.Contains("english") || cat.Contains("english")))
                        return true;
                    if (tag is "uk" or "gb" && (lang is "gb" or "uk" || group.Contains("united kingdom") || group.Contains("uk ") || group == "uk" || cat.Contains("united kingdom")))
                        return true;
                    if (tag == "us" && (lang == "us" || group.Contains("united states") || group.Contains("usa") || cat.Contains("usa")))
                        return true;
                    return false;
                case "fr":
                    return lang is "fr" or "fra" or "fre" || group.Contains("france") || group.Contains("french") || cat.Contains("france");
                case "es":
                    return lang is "es" or "spa" || group.Contains("spain") || group.Contains("españa") || group.Contains("espana") || cat.Contains("spain");
                case "it":
                    return lang is "it" or "ita" || group.Contains("italy") || group.Contains("italia") || cat.Contains("italy");
                case "ru":
                    return lang is "ru" or "rus" || group.Contains("russia") || cat.Contains("russia");
                case "nl":
                    return lang is "nl" or "nld" or "dut" || group.Contains("netherlands") || group.Contains("holland") || cat.Contains("netherlands");
                case "pl":
                    return lang is "pl" or "pol" || group.Contains("poland") || cat.Contains("poland");
                case "pt":
                    return lang is "pt" or "por" || group.Contains("portugal") || group.Contains("brazil") || cat.Contains("portugal");
                case "ar":
                    return lang is "ar" or "ara" || group.Contains("arab") || cat.Contains("arab");
                case "az":
                    return lang is "az" or "aze" || group.Contains("azerbaijan") || group.Contains("azerbaycan");
                case "ro":
                    return lang is "ro" or "ron" or "rum" || group.Contains("romania");
                case "gr":
                case "el":
                    return lang is "el" or "gre" or "ell" || group.Contains("greece");
                default:
                    return !string.IsNullOrEmpty(lang) && lang == tag;
            }
        }

        private static bool MatchesSingleTerm(string name, string cat, string group, string link, string lang, string term)
        {
            if (string.IsNullOrWhiteSpace(term)) return true;

            // 1. Köşeli veya parantezli etiket aramaları: [de], (de), [tr], [4k], vb.
            if ((term.StartsWith("[") && term.EndsWith("]")) || (term.StartsWith("(") && term.EndsWith(")")))
            {
                string innerTag = term.Trim('[', ']', '(', ')').Trim();
                if (string.IsNullOrWhiteSpace(innerTag)) return false;

                if (name.Contains(term) || group.Contains(term) || cat.Contains(term))
                    return true;

                if (MatchesCountryOrLangTag(name, cat, group, lang, innerTag))
                    return true;

                // Teknik etiketler ([4k], [fhd], [uhd], [hd]) için kelime eşleşmesi
                if (innerTag.Length >= 2 &&
                    innerTag is not ("de" or "tr" or "fr" or "es" or "it" or "en" or "ru" or "nl" or "pl" or "pt" or "ar" or "az" or "uk" or "us" or "gb") &&
                    (Regex.IsMatch(name, $@"\b{Regex.Escape(innerTag)}\b", RegexOptions.IgnoreCase) ||
                     Regex.IsMatch(group, $@"\b{Regex.Escape(innerTag)}\b", RegexOptions.IgnoreCase)))
                {
                    return true;
                }

                return false;
            }

            // Çift tırnaklı tam ifade araması: "de"
            if (term.StartsWith("\"") && term.EndsWith("\"") && term.Length > 2)
            {
                string exact = term.Substring(1, term.Length - 2).Trim();
                return name.Contains(exact) || group.Contains(exact) || cat.Contains(exact);
            }

            // 2. Kısa kodlar (<= 3 karakter, örn. "de", "tr", "fr", "trt", "rtl", "sky", "4k", "hd")
            if (term.Length <= 3)
            {
                bool isShortPrepositionOrLangCode = term is "de" or "tr" or "fr" or "es" or "it" or "en" or "da" or "la" or "el" or "al" or "le" or "uk" or "us" or "nl" or "ru" or "pl" or "pt" or "ar" or "az";

                if (term == "de" &&
                    (name.Contains("liga") || name.Contains("campeones") || name.Contains("deportes") ||
                     name.Contains("copa") || name.Contains("tour") || name.Contains("france") ||
                     name.Contains("espana") || name.Contains("movistar")) &&
                    !name.Contains("[de]") && !name.Contains("(de)") && lang is not ("de" or "deu" or "ger"))
                {
                    return false;
                }

                if (MatchesCountryOrLangTag(name, cat, group, lang, term))
                {
                    return true;
                }

                if (!isShortPrepositionOrLangCode)
                {
                    // 3 harfli kanal adları ("trt", "rtl", "sky", "ard", "zdf", "atv", "ntv") -> "TRT1", "TRTSpor", "RTL2" gibi önekleri de yakala
                    if (Regex.IsMatch(name, $@"\b{Regex.Escape(term)}", RegexOptions.IgnoreCase) ||
                        Regex.IsMatch(group, $@"\b{Regex.Escape(term)}", RegexOptions.IgnoreCase) ||
                        Regex.IsMatch(cat, $@"\b{Regex.Escape(term)}", RegexOptions.IgnoreCase))
                    {
                        return true;
                    }
                }

                return false;
            }

            // 3. Normal arama terimleri (> 3 karakter): alt dize eşleşmesi
            if (name.Contains(term) || cat.Contains(term) || group.Contains(term) || link.Contains(term))
            {
                return true;
            }

            return false;
        }
    }

    public class ChannelEnricher
    {
        private static Dictionary<string, string>? _globalLogoIndex;
        private static readonly object _lock = new object();
        private readonly DatabaseEngine _db = DatabaseEngine.Instance;

        public static void InvalidateLogoCache()
        {
            lock (_lock)
            {
                _globalLogoIndex = null;
            }
        }

        private static readonly Regex NonAlphaNumRegex = new(@"[^a-z0-9]", RegexOptions.Compiled);
        private static readonly Regex NonSlugRegex = new(@"[^a-z0-9-]", RegexOptions.Compiled);
        private static readonly Regex MultiDashRegex = new(@"-{2,}", RegexOptions.Compiled);
        private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled);

        private static string ToSlug(string text)
        {
            string s = text.ToLowerInvariant().Replace("&", "and").Replace("+", "plus").Replace(".", "-");
            s = MultiSpaceRegex.Replace(s, "-");
            s = NonSlugRegex.Replace(s, "");
            s = MultiDashRegex.Replace(s, "-");
            return s.Trim('-');
        }

        public static string? GetLogoFromIndex(string rawName, string? languageHint = null)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return null;

            var index = _globalLogoIndex;
            if (index == null || index.Count == 0)
            {
                lock (_lock)
                {
                    index = _globalLogoIndex;
                    if (index == null || index.Count == 0)
                    {
                        index = DatabaseEngine.Instance.GetAllLogoIndex();
                        _globalLogoIndex = index;
                    }
                }
            }

            if (index == null || index.Count == 0) return null;

            string baseName = ChannelUtils.GetDisplayBaseName(rawName);
            string countrySuffix = ChannelUtils.DetectCountryCode(rawName);
            if (string.IsNullOrEmpty(countrySuffix) && !string.IsNullOrWhiteSpace(languageHint))
            {
                string lh = languageHint.Split(',')[0].Trim().ToLowerInvariant();
                if (lh is "de" or "tr" or "fr" or "es" or "it" or "nl" or "ru" or "az" or "ar" or "tk" or "sq" or "bg" or "ro" or "pl" or "pt" or "gr")
                    countrySuffix = lh;
            }

            string dashSlug = ToSlug(baseName);
            string compactSlug = NonAlphaNumRegex.Replace(baseName.ToLowerInvariant().Replace("&", "and").Replace("+", "plus"), "");
            string compactNoPlus = NonAlphaNumRegex.Replace(baseName.ToLowerInvariant().Replace("+", ""), "");

            var keysToTry = new List<string>();
            if (!string.IsNullOrEmpty(countrySuffix))
            {
                if (!string.IsNullOrEmpty(dashSlug)) keysToTry.Add($"{dashSlug}-{countrySuffix}");
                if (!string.IsNullOrEmpty(compactSlug)) keysToTry.Add($"{compactSlug}-{countrySuffix}");
                if (!string.IsNullOrEmpty(compactNoPlus)) keysToTry.Add($"{compactNoPlus}-{countrySuffix}");
                if (countrySuffix == "gb")
                {
                    if (!string.IsNullOrEmpty(dashSlug)) keysToTry.Add($"{dashSlug}-uk");
                    if (!string.IsNullOrEmpty(compactSlug)) keysToTry.Add($"{compactSlug}-uk");
                }
            }

            if (!string.IsNullOrEmpty(dashSlug)) keysToTry.Add(dashSlug);
            if (!string.IsNullOrEmpty(compactSlug)) keysToTry.Add(compactSlug);
            if (!string.IsNullOrEmpty(compactNoPlus)) keysToTry.Add(compactNoPlus);

            // Exact normalized key fallback without country tag pollution
            string cleanKey = NonAlphaNumRegex.Replace(baseName.ToLowerInvariant(), "");
            if (!string.IsNullOrEmpty(cleanKey)) keysToTry.Add(cleanKey);

            foreach (var k in keysToTry.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(k)) continue;
                if (index.TryGetValue(k, out string? logo) && !string.IsNullOrWhiteSpace(logo))
                {
                    return logo;
                }
            }
            return null;
        }

        public async Task EnrichChannelsAsync(List<Channel> channels)
        {
            if (channels == null || channels.Count == 0) return;
            var updatedChannels = new List<Channel>();

            // Build fast in-memory EPG icon lookup (prefer PNG/JPG/WebP over SVG for WPF compatibility)
            var epgIconById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var epgIconByNormName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var epgLogos = await _db.GetEpgLogoLookupAsync().ConfigureAwait(false);
                foreach (var (epgId, name, logoUrl) in epgLogos)
                {
                    if (logoUrl.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.IsNullOrWhiteSpace(epgId) && !epgIconById.ContainsKey(epgId))
                        epgIconById[epgId] = logoUrl;

                    foreach (var n in EpgService.SplitEpgNames(name))
                    {
                        string norm = NonAlphaNumRegex.Replace(ChannelUtils.GetDisplayBaseName(n).ToLowerInvariant(), "");
                        if (!string.IsNullOrEmpty(norm) && !epgIconByNormName.ContainsKey(norm))
                            epgIconByNormName[norm] = logoUrl;
                    }
                }
            }
            catch { }

            foreach (var ch in channels)
            {
                if (!string.IsNullOrWhiteSpace(ch.LogoUrl)) continue;
                if (string.Equals(ch.Category, "Kamera", StringComparison.OrdinalIgnoreCase)) continue;
                if (!MetadataEngine.IsLikelyLiveTv(ch)) continue;

                string? foundLogo = null;

                // 0. Rich iptv-org SQLite metadata match (channels + feeds + logos)
                var iptvMatch = Ai.IptvOrgReferenceIndex.MatchChannel(ch, ch.Language);
                if (iptvMatch != null && !string.IsNullOrWhiteSpace(iptvMatch.LogoUrl))
                {
                    foundLogo = iptvMatch.LogoUrl;
                }

                // 1. EPG Channel <icon> by EpgId
                if (string.IsNullOrEmpty(foundLogo))
                {
                    foreach (var epgId in ch.GetEpgIdList())
                    {
                        if (epgIconById.TryGetValue(epgId, out var epgLogo))
                        {
                            foundLogo = epgLogo;
                            break;
                        }
                    }
                }

                // 2. EPG Channel <icon> by normalized channel name
                if (string.IsNullOrEmpty(foundLogo))
                {
                    string chNorm = NonAlphaNumRegex.Replace(ChannelUtils.GetDisplayBaseName(ch.PrimaryName ?? ch.Name).ToLowerInvariant(), "");
                    if (!string.IsNullOrEmpty(chNorm) && epgIconByNormName.TryGetValue(chNorm, out var epgNameLogo))
                    {
                        foundLogo = epgNameLogo;
                    }
                }

                // 3. iptv-org + tv-logos + local LogoIndex
                if (string.IsNullOrEmpty(foundLogo))
                {
                    foundLogo = GetLogoFromIndex(ch.PrimaryName ?? ch.Name, ch.Language);
                }

                if (!string.IsNullOrEmpty(foundLogo))
                {
                    ch.LogoUrl = foundLogo;
                    updatedChannels.Add(ch);
                }
            }

            if (updatedChannels.Count > 0)
            {
                await _db.SaveChannelsBatchAsync(updatedChannels, clearFirst: false, notifyUpdated: false).ConfigureAwait(false);
            }
        }
    }
}
