using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using StreamMesh.Core.Database;
using StreamMesh.Core.Network;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Media
{
    public class LogoSearchResult
    {
        public string Name { get; set; } = "";
        public string Url { get; set; } = "";
        public string Source { get; set; } = "";
    }

    public static class LogoSearchEngine
    {

        private static readonly Regex NonAlphaNumRegex = new(@"[^a-z0-9]", RegexOptions.Compiled);
        private static readonly Regex NonSlugRegex = new(@"[^a-z0-9-]", RegexOptions.Compiled);
        private static readonly ConcurrentDictionary<string, (bool Ok, DateTime ExpiresAt)> _urlProbeCache = new(StringComparer.OrdinalIgnoreCase);

        private static readonly object _lookupCacheLock = new();
        private static Dictionary<string, string>? _cachedLogoIndex;
        private static DateTime _cachedLogoIndexExpiresAt = DateTime.MinValue;
        private static List<(string EpgId, string Name, string LogoUrl)>? _cachedEpgLogos;
        private static DateTime _cachedEpgLogosExpiresAt = DateTime.MinValue;

        private static Dictionary<string, string> GetCachedLogoIndex()
        {
            lock (_lookupCacheLock)
            {
                if (_cachedLogoIndex != null && DateTime.UtcNow < _cachedLogoIndexExpiresAt)
                    return _cachedLogoIndex;
            }
            var loaded = DatabaseEngine.Instance.GetAllLogoIndex();
            lock (_lookupCacheLock)
            {
                _cachedLogoIndex = loaded;
                _cachedLogoIndexExpiresAt = DateTime.UtcNow.AddMinutes(5);
            }
            return loaded;
        }

        private static async Task<List<(string EpgId, string Name, string LogoUrl)>> GetCachedEpgLogosAsync()
        {
            lock (_lookupCacheLock)
            {
                if (_cachedEpgLogos != null && DateTime.UtcNow < _cachedEpgLogosExpiresAt)
                    return _cachedEpgLogos;
            }
            var loaded = await DatabaseEngine.Instance.GetEpgLogoLookupAsync().ConfigureAwait(false);
            lock (_lookupCacheLock)
            {
                _cachedEpgLogos = loaded;
                _cachedEpgLogosExpiresAt = DateTime.UtcNow.AddMinutes(5);
            }
            return loaded;
        }

        private static async Task<bool> IsUrlAccessibleAsync(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            // Local files or data URLs are assumed valid
            if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return true;

            if (_urlProbeCache.TryGetValue(url, out var cached) && DateTime.UtcNow < cached.ExpiresAt)
            {
                return cached.Ok;
            }

            bool ok = false;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, url);
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) StreamMesh/1.0");
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2000));
                using var resp = await MediaHttpClient.Client.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    ok = true;
                }
                else
                {
                    // Fallback GET (headers only) if HEAD is forbidden or unsupported
                    using var reqGet = new HttpRequestMessage(HttpMethod.Get, url);
                    reqGet.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) StreamMesh/1.0");
                    using var cts2 = new CancellationTokenSource(TimeSpan.FromMilliseconds(2500));
                    using var respGet = await MediaHttpClient.Client.SendAsync(reqGet, HttpCompletionOption.ResponseHeadersRead, cts2.Token).ConfigureAwait(false);
                    ok = respGet.IsSuccessStatusCode;
                }
            }
            catch
            {
                ok = false;
            }

            _urlProbeCache[url] = (ok, DateTime.UtcNow.AddMinutes(ok ? 120 : 20));
            return ok;
        }

        public static async Task<List<LogoSearchResult>> SearchLogosAsync(string query, string sourceFilter = "ALL")
        {
            var results = new List<LogoSearchResult>();
            if (string.IsNullOrWhiteSpace(query)) return results;

            string rawQuery = query.Trim();
            string clean = ChannelUtils.GetDisplayBaseName(rawQuery);
            string countryCode = ChannelUtils.DetectCountryCode(rawQuery);
            string normKey = NonAlphaNumRegex.Replace(clean.ToLowerInvariant(), "");

            // 0. Search local /logos directory and subdirectories directly
            try
            {
                var baseDirs = new[]
                {
                    System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logos"),
                    System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "logos")
                };

                var validExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    ".png", ".jpg", ".jpeg", ".ico", ".webp"
                };

                foreach (var dir in baseDirs.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!System.IO.Directory.Exists(dir)) continue;
                    var files = System.IO.Directory.GetFiles(dir, "*.*", System.IO.SearchOption.AllDirectories);
                    foreach (var file in files)
                    {
                        string ext = System.IO.Path.GetExtension(file);
                        if (!validExtensions.Contains(ext)) continue;

                        string fn = System.IO.Path.GetFileNameWithoutExtension(file);
                        if (fn.Contains(clean, StringComparison.OrdinalIgnoreCase) || 
                            fn.Contains(rawQuery, StringComparison.OrdinalIgnoreCase) ||
                            (!string.IsNullOrEmpty(normKey) && NonAlphaNumRegex.Replace(fn.ToLowerInvariant(), "").Contains(normKey, StringComparison.OrdinalIgnoreCase)))
                        {
                            string rel = "logos/" + System.IO.Path.GetRelativePath(dir, file).Replace("\\", "/");
                            if (!results.Any(r => r.Url.Equals(rel, StringComparison.OrdinalIgnoreCase)))
                            {
                                results.Add(new LogoSearchResult
                                {
                                    Name = $"{fn} (Yerel Dosya)",
                                    Url = rel,
                                    Source = "Yerel Logo Klasörü"
                                });
                            }
                        }
                    }
                }
            }
            catch { }

            // 1. Check local indexed database (iptv-org + tv-logos + local)
            string? indexedLogo = ChannelEnricher.GetLogoFromIndex(rawQuery);
            if (!string.IsNullOrEmpty(indexedLogo))
            {
                results.Add(new LogoSearchResult
                {
                    Name = $"{clean} (İndeks)",
                    Url = indexedLogo,
                    Source = "İndekslenmiş Logo Kütüphanesi"
                });
            }

            // Search all matching entries in cached LogoIndex table
            try
            {
                var logoDict = GetCachedLogoIndex();
                foreach (var kvp in logoDict)
                {
                    string k = kvp.Key.ToLowerInvariant();
                    if ((!string.IsNullOrEmpty(normKey) && k.Contains(normKey)) || (!string.IsNullOrEmpty(clean) && k.Contains(clean.ToLowerInvariant().Replace(" ", "-"))))
                    {
                        if (!results.Any(r => r.Url.Equals(kvp.Value, StringComparison.OrdinalIgnoreCase)))
                        {
                            results.Add(new LogoSearchResult
                            {
                                Name = $"{kvp.Key} (İndeks Veritabanı)",
                                Url = kvp.Value,
                                Source = "İndekslenmiş Logo"
                            });
                            if (results.Count >= 12) break;
                        }
                    }
                }
            }
            catch { }

            // 1b. Check cached EPG channel <icon> entries
            try
            {
                var epgLogos = await GetCachedEpgLogosAsync().ConfigureAwait(false);
                foreach (var (epgId, name, logoUrl) in epgLogos)
                {
                    if (logoUrl.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) continue;
                    string epgNorm = NonAlphaNumRegex.Replace(ChannelUtils.GetDisplayBaseName(name).ToLowerInvariant(), "");
                    if ((!string.IsNullOrEmpty(normKey) && epgNorm == normKey) ||
                        epgId.Contains(clean, StringComparison.OrdinalIgnoreCase) ||
                        name.Contains(clean, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!results.Any(r => r.Url.Equals(logoUrl, StringComparison.OrdinalIgnoreCase)))
                        {
                            results.Add(new LogoSearchResult
                            {
                                Name = $"{name} (EPG)",
                                Url = logoUrl,
                                Source = "EPG Rehberi İkonu"
                            });
                            if (results.Count >= 18) break;
                        }
                    }
                }
            }
            catch { }

            // Candidate remote URLs to check
            var candidateResults = new List<LogoSearchResult>();

            // 3. TV-Logo & Personal GitHub Candidates
            if (sourceFilter == "ALL" || sourceFilter == "TV_LOGOS")
            {
                string[] repos = { "bilo1975tr/tv-logos/main", "bilo1975tr/tv-logos/master", "tv-logo/tv-logos/main" };
                var countryList = new List<string>();
                if (countryCode == "de") countryList.Add("germany");
                else if (countryCode == "tr") countryList.Add("turkey");
                else if (countryCode == "fr") countryList.Add("france");
                else if (countryCode == "es") countryList.Add("spain");
                else if (countryCode == "it") countryList.Add("italy");
                else if (countryCode == "gb") countryList.Add("united-kingdom");
                else if (countryCode == "us") countryList.Add("united-states");
                else countryList.AddRange(new[] { "turkey", "germany", "united-kingdom", "united-states", "france", "spain" });

                foreach (var repoPath in repos)
                {
                    foreach (var country in countryList)
                    {
                        string suffix = country == "germany" ? "de" : country == "turkey" ? "tr" : country == "france" ? "fr" : country == "spain" ? "es" : country == "italy" ? "it" : country == "united-kingdom" ? "uk" : "";
                        
                        var slugs = new List<string>();
                        string dashName = clean.ToLowerInvariant().Replace(" ", "-").Replace("&", "and").Replace("+", "plus").Replace(".", "-");
                        dashName = NonSlugRegex.Replace(dashName, "").Trim('-');
                        if (!string.IsNullOrEmpty(dashName)) slugs.Add(dashName);

                        string noDashName = NonAlphaNumRegex.Replace(clean.ToLowerInvariant(), "");
                        if (!string.IsNullOrEmpty(noDashName) && !slugs.Contains(noDashName)) slugs.Add(noDashName);

                        if (clean.Equals("NOW TV", StringComparison.OrdinalIgnoreCase) || clean.Equals("NOW", StringComparison.OrdinalIgnoreCase))
                        {
                            slugs.AddRange(new[] { "now", "now-tv", "now-tr", "now-tv-tr", "fox-tr", "fox-tv-tr" });
                        }

                        foreach (var baseSlug in slugs)
                        {
                            if (string.IsNullOrWhiteSpace(baseSlug)) continue;
                            string s = baseSlug;
                            if (!string.IsNullOrEmpty(suffix) && !s.EndsWith("-" + suffix))
                                s += "-" + suffix;

                            string logoUrl = $"https://raw.githubusercontent.com/{repoPath}/countries/{country}/{s}.png";
                            if (!results.Any(r => r.Url.Equals(logoUrl, StringComparison.OrdinalIgnoreCase)) &&
                                !candidateResults.Any(r => r.Url.Equals(logoUrl, StringComparison.OrdinalIgnoreCase)))
                            {
                                candidateResults.Add(new LogoSearchResult
                                {
                                    Name = $"{clean} ({country.ToUpper()})",
                                    Url = logoUrl,
                                    Source = repoPath.StartsWith("bilo1975tr") ? $"Kendi GitHub Depon ({country})" : $"GitHub tv-logos ({country})"
                                });
                            }
                        }
                    }
                }
            }

            // 4. IPTV.org Logo CDN Candidates
            if (sourceFilter == "ALL" || sourceFilter == "IPTV_ORG")
            {
                string iptvSlug = clean.ToLowerInvariant().Replace(" ", "").Replace("&", "and").Replace("+", "plus");
                iptvSlug = NonAlphaNumRegex.Replace(iptvSlug, "");
                if (!string.IsNullOrEmpty(iptvSlug))
                {
                    string iptvUrl = $"https://iptv-org.github.io/iptv/logos/{iptvSlug}.png";
                    if (!results.Any(r => r.Url.Equals(iptvUrl, StringComparison.OrdinalIgnoreCase)) &&
                        !candidateResults.Any(r => r.Url.Equals(iptvUrl, StringComparison.OrdinalIgnoreCase)))
                    {
                        candidateResults.Add(new LogoSearchResult
                        {
                            Name = $"{clean} (IPTV.org)",
                            Url = iptvUrl,
                            Source = "IPTV.org CDN"
                        });
                    }
                }
            }

            // Validate candidates in parallel to eliminate broken 404 links
            if (candidateResults.Count > 0)
            {
                var validCandidates = new ConcurrentBag<LogoSearchResult>();
                var tasks = candidateResults.Select(async candidate =>
                {
                    if (await IsUrlAccessibleAsync(candidate.Url).ConfigureAwait(false))
                    {
                        validCandidates.Add(candidate);
                    }
                });

                await Task.WhenAll(tasks).ConfigureAwait(false);
                results.AddRange(validCandidates);
            }

            return results;
        }
    }
}

