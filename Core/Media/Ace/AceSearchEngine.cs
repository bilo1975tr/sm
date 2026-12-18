using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using StreamMesh.Core.Utils;
using StreamMesh.Models;

namespace StreamMesh.Core.Media.Ace
{
    /// <summary>
    /// Searches local AceEngine P2P network and public AceStream directories.
    /// </summary>
    public static class AceSearchEngine
    {
        private static readonly HttpClient HttpClient = CreateHttpClient();
        private static readonly SemaphoreSlim _catalogLock = new(1, 1);
        private static List<AceCatalogEntry>? _cachedCatalog;
        private static DateTime _catalogCacheUtc = DateTime.MinValue;
        private static readonly TimeSpan CatalogCacheTtl = TimeSpan.FromMinutes(10);

        private sealed class AceCatalogEntry
        {
            public string Name { get; set; } = "";
            public string Infohash { get; set; } = "";
            public string Category { get; set; } = "Canlı TV";
            public string Language { get; set; } = "und";
            public string CountryTag { get; set; } = "";
            public string Icon { get; set; } = "";
            public string EpgTitle { get; set; } = "";
            public double Availability { get; set; }
            public int Bitrate { get; set; }
        }

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate | System.Net.DecompressionMethods.Brotli,
                AllowAutoRedirect = true
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36 StreamMesh/2.2");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, */*;q=0.8");
            return client;
        }

        public static async Task<List<SearchResultItem>> SearchAceStreamP2pAsync(string query)
        {
            var results = new List<SearchResultItem>();
            string clean = (query ?? "").Trim();
            if (string.IsNullOrWhiteSpace(clean)) return results;

            if (AceIdExtractor.IsAceStreamUrl(clean))
            {
                string id = AceIdExtractor.ExtractAceId(clean);
                if (id.Length == 40 && Regex.IsMatch(id, "^[a-fA-F0-9]{40}$"))
                {
                    int peers = await AceStreamTokenResolver.GetStreamPeersAsync(clean).ConfigureAwait(false);
                    results.Add(new SearchResultItem
                    {
                        Name = $"AceStream P2P Yayını ({id.Substring(0, Math.Min(8, id.Length))}...)",
                        Url = $"acestream://{id}",
                        Source = "AceStream P2P",
                        SourceType = "ACESTREAM",
                        Category = "Canlı TV",
                        GroupTitle = "AceStream P2P",
                        PeersOrDetails = peers > 0 ? $"{peers} Peer / Eş" : "Yerel AceEngine P2P"
                    });
                    return results;
                }
            }

            string cleanTag = clean.Trim('[', ']', '(', ')', '{', '}').Trim();
            var searchTerms = new List<string> { clean };
            if (!string.IsNullOrEmpty(cleanTag) && !cleanTag.Equals(clean, StringComparison.OrdinalIgnoreCase))
            {
                searchTerms.Add(cleanTag);
            }

            // 1. Local AceEngine (127.0.0.1:6878) when running
            try
            {
                if (await AceProcessManager.IsEngineHttpAliveAsync().ConfigureAwait(false))
                {
                    string? token = await AceStreamTokenResolver.GetApiAccessTokenAsync().ConfigureAwait(false);

                    foreach (var sTerm in searchTerms)
                    {
                        string encoded = Uri.EscapeDataString(sTerm);

                        for (int page = 0; page < 3; page++)
                        {
                            using var cts = new CancellationTokenSource(3000);
                            int beforeCount = results.Count;

                            var engineUrls = new List<string>();
                            if (!string.IsNullOrWhiteSpace(token))
                            {
                                engineUrls.Add($"{AceProcessManager.AceStreamBaseUrl}/server/api?method=search&token={token}&query={encoded}&group_by_channels=0&api_version=4&page_size=200&page={page}");
                                engineUrls.Add($"{AceProcessManager.AceStreamBaseUrl}/server/api?method=search&token={token}&query={encoded}&api_version=4&page_size=200&page={page}");
                            }
                            engineUrls.Add($"{AceProcessManager.AceStreamBaseUrl}/server/api?method=search&query={encoded}&group_by_channels=0&api_version=4&page_size=200&page={page}");
                            engineUrls.Add($"{AceProcessManager.AceStreamBaseUrl}/search?query={encoded}&group_by_channels=0&page_size=200&page={page}");

                            foreach (var url in engineUrls)
                            {
                                try
                                {
                                    var json = await HttpClient.GetStringAsync(url, cts.Token).ConfigureAwait(false);
                                    if (!string.IsNullOrWhiteSpace(json) && json.TrimStart().StartsWith("{"))
                                    {
                                        var data = Newtonsoft.Json.JsonConvert.DeserializeObject<JObject>(json);
                                        var resultsToken = data?["result"]?["results"] ?? data?["results"] ?? data?["result"];

                                        if (resultsToken != null)
                                        {
                                            if (resultsToken.Type == JTokenType.Array)
                                            {
                                                foreach (var chItem in resultsToken)
                                                {
                                                    ParseLocalChannelItem(chItem, results);
                                                }
                                            }
                                            else if (resultsToken.Type == JTokenType.Object)
                                            {
                                                ParseLocalChannelItem(resultsToken, results);
                                            }
                                        }
                                    }
                                    if (results.Count > beforeCount) break;
                                }
                                catch { }
                            }

                            if (results.Count == beforeCount || results.Count >= 400)
                            {
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogError($"[AceSearchEngine] P2P Search Error: {ex.Message}");
            }

            // 2. Public AceStream Web Index & Catalog complement
            try
            {
                var webItems = await SearchAceStreamWebAsync(clean, "p2p").ConfigureAwait(false);
                foreach (var itm in webItems)
                {
                    results.Add(itm);
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[AceSearchEngine] AceStream P2P Web Complement error: {ex.Message}");
            }

            return results
                .GroupBy(r => r.Url, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
        }

        private static void ParseLocalChannelItem(JToken? chItem, List<SearchResultItem> resList)
        {
            if (chItem == null) return;
            string chName = (string?)chItem["name"] ?? (string?)chItem["title"] ?? "AceStream P2P Yayın";
            string chIcon = (string?)chItem["icon"] ?? (string?)chItem["logo"] ?? "";
            string chCategory = NormalizeCategory((string?)chItem["category"] ?? "Canlı TV");
            string epgTitle = (string?)chItem["epg"]?["name"] ?? "";
            string lang = ExtractLanguageFromItem(chItem, chName);
            string channelId = (string?)chItem["channel_id"] ?? "";

            var itemsToken = chItem["items"] ?? chItem["streams"];
            if (itemsToken != null && itemsToken.Type == JTokenType.Array && itemsToken.Any())
            {
                foreach (var stream in itemsToken)
                {
                    string infohash = AceIdExtractor.Find40CharContentId(stream);
                    if (string.IsNullOrEmpty(infohash))
                    {
                        infohash = AceIdExtractor.Find40CharContentId(chItem);
                    }

                    if (!string.IsNullOrWhiteSpace(infohash) && infohash.Length == 40 && Regex.IsMatch(infohash, "^[a-fA-F0-9]{40}$"))
                    {
                        int peers = (int?)stream["availability"] ?? (int?)stream["peers"] ?? (int?)chItem["peers"] ?? 0;
                        string details = peers > 0 ? $"{peers} Peer / Eş" : (!string.IsNullOrWhiteSpace(epgTitle) ? $"Yayın: {epgTitle}" : "127.0.0.1 AceEngine");
                        resList.Add(new SearchResultItem
                        {
                            Name = chName,
                            Url = $"acestream://{infohash}",
                            Source = "AceStream P2P",
                            SourceType = "ACESTREAM",
                            Category = chCategory,
                            GroupTitle = "AceStream P2P (Yerel)",
                            LogoUrl = chIcon,
                            Language = lang,
                            PeersOrDetails = details
                        });
                    }
                }
            }
            else
            {
                string infohash = AceIdExtractor.Find40CharContentId(chItem);
                string playUrl = "";
                if (!string.IsNullOrWhiteSpace(infohash) && infohash.Length == 40 && Regex.IsMatch(infohash, "^[a-fA-F0-9]{40}$"))
                {
                    playUrl = $"acestream://{infohash}";
                }
                else if (!string.IsNullOrWhiteSpace(channelId) && long.TryParse(channelId, out _))
                {
                    playUrl = $"acestream://?channel_id={channelId}";
                }

                if (!string.IsNullOrWhiteSpace(playUrl))
                {
                    int peers = (int?)chItem["availability"] ?? (int?)chItem["peers"] ?? 0;
                    string details = peers > 0 ? $"{peers} Peer / Eş" : (!string.IsNullOrWhiteSpace(epgTitle) ? $"Yayın: {epgTitle}" : "127.0.0.1 AceEngine");
                    resList.Add(new SearchResultItem
                    {
                        Name = chName,
                        Url = playUrl,
                        Source = "AceStream P2P",
                        SourceType = "ACESTREAM",
                        Category = chCategory,
                        GroupTitle = "AceStream P2P (Yerel)",
                        LogoUrl = chIcon,
                        Language = lang,
                        PeersOrDetails = details
                    });
                }
            }
        }

        public static async Task<List<SearchResultItem>> SearchAceStreamWebAsync(string query, string domain = "all")
        {
            var results = new List<SearchResultItem>();
            string clean = (query ?? "").Trim();
            if (string.IsNullOrWhiteSpace(clean)) return results;

            string srcName = GetSourceDisplayName(domain);
            string cleanTag = clean.Trim('[', ']', '(', ')', '{', '}').Trim();

            // 1. Search the cached full AceStream /all directory first (fast, complete, includes country/language/infohash)
            try
            {
                var catalog = await GetCachedAceCatalogAsync().ConfigureAwait(false);
                if (catalog.Count > 0)
                {
                    foreach (var entry in catalog)
                    {
                        string groupHint = string.IsNullOrEmpty(entry.CountryTag) ? srcName : $"{srcName} [{entry.CountryTag.ToUpperInvariant()}]";
                        if (ChannelUtils.MatchesQueryFilter(entry.Name, entry.Category, groupHint, $"acestream://{entry.Infohash}", clean, entry.Language, "ACESTREAM"))
                        {
                            results.Add(BuildSearchResultFromCatalogEntry(entry, srcName));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[AceSearchEngine] AceStream /all katalog hatası: {ex.Message}");
            }

            // 2. Also query live api.acestream.me /search (with query=, api_key=test_api_key, group_by_channels=0, 0-based page=0..)
            var queryVariants = new List<string> { clean };
            if (!string.IsNullOrEmpty(cleanTag) && !cleanTag.Equals(clean, StringComparison.OrdinalIgnoreCase))
            {
                queryVariants.Add(cleanTag);
            }

            var endpoints = new List<string>
            {
                "https://api.acestream.me/search",
                "https://search.acestream.net/search"
            };

            if (domain.Contains("org", StringComparison.OrdinalIgnoreCase))
            {
                endpoints = new List<string>
                {
                    "https://api.acestream.me/search",
                    "https://search.acestream.net/search",
                    "https://api.acestream.org/search"
                };
            }
            else if (domain.Contains("net", StringComparison.OrdinalIgnoreCase))
            {
                endpoints = new List<string>
                {
                    "https://search.acestream.net/search",
                    "https://api.acestream.me/search"
                };
            }

            foreach (var qVariant in queryVariants)
            {
                string encoded = Uri.EscapeDataString(qVariant);
                bool fetchedFromAnyEndpoint = false;

                foreach (var endpoint in endpoints)
                {
                    int endpointAdded = 0;
                    for (int page = 0; page < 3; page++)
                    {
                        int beforeCount = results.Count;
                        string pageUrl = $"{endpoint}?query={encoded}&api_key=test_api_key&group_by_channels=0&page={page}&page_size=100";

                        try
                        {
                            using var cts = new CancellationTokenSource(4500);
                            var resp = await HttpClient.GetAsync(pageUrl, cts.Token).ConfigureAwait(false);
                            if (!resp.IsSuccessStatusCode)
                            {
                                break;
                            }

                            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                            if (string.IsNullOrWhiteSpace(body) || (!body.TrimStart().StartsWith("{") && !body.TrimStart().StartsWith("[")))
                            {
                                break;
                            }

                            var parsed = ParseWebSearchJson(body, srcName);
                            foreach (var item in parsed)
                            {
                                if (ChannelUtils.MatchesQueryFilter(item.Name, item.Category, item.GroupTitle, item.Url, clean, item.Language, "ACESTREAM"))
                                {
                                    results.Add(item);
                                    endpointAdded++;
                                }
                            }

                            fetchedFromAnyEndpoint = true;
                            if (parsed.Count < 100 || results.Count == beforeCount || results.Count >= 500)
                            {
                                break;
                            }
                        }
                        catch (Exception ex)
                        {
                            LogService.LogWarning($"[AceSearchEngine] AceStream Web endpoint {endpoint} (sayfa {page}) hatası: {ex.Message}");
                            break;
                        }
                    }

                    if (fetchedFromAnyEndpoint || endpointAdded > 0)
                    {
                        break;
                    }
                }
            }

            return results
                .GroupBy(r => r.Url, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
        }

        private static async Task<List<AceCatalogEntry>> GetCachedAceCatalogAsync()
        {
            if (_cachedCatalog != null && (DateTime.UtcNow - _catalogCacheUtc) < CatalogCacheTtl)
            {
                return _cachedCatalog;
            }

            await _catalogLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_cachedCatalog != null && (DateTime.UtcNow - _catalogCacheUtc) < CatalogCacheTtl)
                {
                    return _cachedCatalog;
                }

                string[] catalogUrls =
                {
                    "https://api.acestream.me/all?api_version=1&api_key=test_api_key",
                    "https://search.acestream.net/all?api_version=1&api_key=test_api_key"
                };

                foreach (var url in catalogUrls)
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(7000);
                        using var resp = await HttpClient.GetAsync(url, cts.Token).ConfigureAwait(false);
                        if (!resp.IsSuccessStatusCode) continue;

                        string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith("[")) continue;

                        var arr = JArray.Parse(json);
                        var list = new List<AceCatalogEntry>(arr.Count);
                        foreach (var token in arr.OfType<JObject>())
                        {
                            string name = token["name"]?.ToString()?.Trim() ?? "";
                            string cid = AceIdExtractor.Find40CharContentId(token);
                            if (string.IsNullOrWhiteSpace(name) || cid.Length != 40) continue;

                            string rawCat = (token["categories"] as JArray)?.FirstOrDefault()?.ToString() ?? "Canlı TV";
                            string countryTag = (token["country"] as JArray)?.FirstOrDefault()?.ToString()?.Trim() ?? "";
                            double avail = token["availability"]?.Value<double?>() ?? 0;
                            int bitrate = token["bitrate"]?.Value<int?>() ?? 0;

                            list.Add(new AceCatalogEntry
                            {
                                Name = name,
                                Infohash = cid,
                                Category = NormalizeCategory(rawCat),
                                Language = ExtractLanguageFromItem(token, name),
                                CountryTag = countryTag,
                                Icon = token["icon"]?.ToString()?.Trim() ?? "",
                                EpgTitle = token["epg"]?["name"]?.ToString()?.Trim() ?? "",
                                Availability = avail,
                                Bitrate = bitrate
                            });
                        }

                        if (list.Count > 0)
                        {
                            _cachedCatalog = list;
                            _catalogCacheUtc = DateTime.UtcNow;
                            return _cachedCatalog;
                        }
                    }
                    catch (Exception ex)
                    {
                        LogService.LogWarning($"[AceSearchEngine] AceStream /all çekilemedi ({url}): {ex.Message}");
                    }
                }

                return _cachedCatalog ?? new List<AceCatalogEntry>();
            }
            finally
            {
                _catalogLock.Release();
            }
        }

        private static List<SearchResultItem> ParseWebSearchJson(string body, string srcName)
        {
            var list = new List<SearchResultItem>();
            try
            {
                var rootToken = JToken.Parse(body);
                var itemsToken = rootToken.Type == JTokenType.Object
                    ? (rootToken["results"] ?? rootToken["result"]?["results"] ?? rootToken["result"])
                    : rootToken;

                if (itemsToken is not JArray arr) return list;

                foreach (var item in arr)
                {
                    string name = item["name"]?.ToString()?.Trim() ?? item["title"]?.ToString()?.Trim() ?? "";
                    string icon = item["icon"]?.ToString()?.Trim() ?? "";
                    string rawCat = item["category"]?.ToString()
                                    ?? (item["categories"] as JArray)?.FirstOrDefault()?.ToString()
                                    ?? "Canlı TV";
                    string category = NormalizeCategory(rawCat);
                    string epgTitle = item["epg"]?["name"]?.ToString()?.Trim() ?? "";
                    string lang = ExtractLanguageFromItem(item, name);
                    string countryTag = (item["country"] as JArray)?.FirstOrDefault()?.ToString()?.Trim() ?? "";
                    double avail = item["availability"]?.Value<double?>() ?? 0;
                    int bitrate = item["bitrate"]?.Value<int?>() ?? 0;

                    var subItems = item["items"] as JArray;
                    if (subItems != null && subItems.Count > 0)
                    {
                        foreach (var sub in subItems)
                        {
                            string subCid = AceIdExtractor.Find40CharContentId(sub);
                            if (subCid.Length == 40)
                            {
                                string subName = sub["name"]?.ToString()?.Trim() ?? "";
                                if (string.IsNullOrWhiteSpace(subName)) subName = name;
                                double subAvail = sub["availability"]?.Value<double?>() ?? avail;
                                list.Add(BuildSearchResultItem(subName, subCid, srcName, category, countryTag, icon, epgTitle, lang, subAvail, bitrate));
                            }
                        }
                        continue;
                    }

                    string cid = AceIdExtractor.Find40CharContentId(item);
                    if (!string.IsNullOrWhiteSpace(name) && cid.Length == 40)
                    {
                        list.Add(BuildSearchResultItem(name, cid, srcName, category, countryTag, icon, epgTitle, lang, avail, bitrate));
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[AceSearchEngine] JSON parse hatası: {ex.Message}");
            }
            return list;
        }

        private static SearchResultItem BuildSearchResultFromCatalogEntry(AceCatalogEntry entry, string srcName)
        {
            return BuildSearchResultItem(
                entry.Name,
                entry.Infohash,
                srcName,
                entry.Category,
                entry.CountryTag,
                entry.Icon,
                entry.EpgTitle,
                entry.Language,
                entry.Availability,
                entry.Bitrate);
        }

        private static SearchResultItem BuildSearchResultItem(
            string name,
            string infohash,
            string srcName,
            string category,
            string countryTag,
            string icon,
            string epgTitle,
            string lang,
            double availability,
            int bitrate)
        {
            var detailParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(epgTitle))
            {
                detailParts.Add($"Yayın: {epgTitle}");
            }
            if (availability > 0)
            {
                int pct = (int)Math.Round(Math.Clamp(availability, 0, 1) * 100);
                detailParts.Add($"Erişilebilirlik: %{pct}");
            }
            if (bitrate > 0)
            {
                detailParts.Add($"{bitrate / 1000} kbps");
            }
            if (detailParts.Count == 0)
            {
                detailParts.Add($"{srcName} İndeksi");
            }

            string group = string.IsNullOrWhiteSpace(countryTag)
                ? srcName
                : $"{srcName} [{countryTag.ToUpperInvariant()}]";

            return new SearchResultItem
            {
                Name = name,
                Url = $"acestream://{infohash}",
                Source = srcName,
                SourceType = "ACESTREAM",
                Category = category,
                GroupTitle = group,
                LogoUrl = icon,
                Language = string.IsNullOrWhiteSpace(lang) ? "und" : lang,
                PeersOrDetails = string.Join(" • ", detailParts)
            };
        }

        private static string GetSourceDisplayName(string domain)
        {
            string d = (domain ?? "").ToLowerInvariant();
            if (d.Contains("p2p")) return "AceStream P2P";
            if (d.Contains("org")) return "AceStream (org)";
            if (d.Contains("net")) return "AceStream (net)";
            if (d.Contains("me")) return "AceStream (me)";
            return "AceStream (me)";
        }

        private static string NormalizeCategory(string? raw)
        {
            string c = (raw ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(c) || c == "regional" || c == "tv" || c == "general" || c == "all") return "Canlı TV";
            if (c.Contains("sport")) return "Spor";
            if (c.Contains("news")) return "Haber";
            if (c.Contains("movie") || c.Contains("cinema") || c.Contains("film")) return "Film";
            if (c.Contains("music")) return "Müzik";
            if (c.Contains("kid") || c.Contains("child")) return "Çocuk";
            if (c.Contains("doc")) return "Belgesel";
            return raw!.Trim();
        }

        private static string ExtractLanguageFromItem(JToken? item, string name)
        {
            if (item != null)
            {
                var langs = item["language"] as JArray;
                if (langs != null)
                {
                    foreach (var l in langs)
                    {
                        string norm = NormalizeIsoLang(l?.ToString());
                        if (norm != "und") return norm;
                    }
                }
                else if (item["language"] != null && item["language"]!.Type == JTokenType.String)
                {
                    string norm = NormalizeIsoLang(item["language"]!.ToString());
                    if (norm != "und") return norm;
                }

                var countries = item["country"] as JArray;
                if (countries != null)
                {
                    foreach (var c in countries)
                    {
                        string norm = NormalizeIsoLang(c?.ToString());
                        if (norm != "und") return norm;
                    }
                }
            }

            return Channel.ExtractLanguageFromText(name);
        }

        private static string NormalizeIsoLang(string? raw)
        {
            string s = (raw ?? "").Trim().ToLowerInvariant();
            return s switch
            {
                "de" or "deu" or "ger" or "at" or "ch" => "de",
                "tr" or "tur" => "tr",
                "en" or "eng" or "gb" or "uk" or "us" or "au" or "ca" or "ie" => "en",
                "es" or "spa" or "ar" or "mx" or "co" or "cl" => "es",
                "fr" or "fra" or "fre" or "be" => "fr",
                "it" or "ita" => "it",
                "ru" or "rus" or "by" or "kz" => "ru",
                "nl" or "nld" or "dut" => "nl",
                "pl" or "pol" => "pl",
                "pt" or "por" or "br" => "pt",
                "ara" or "eg" or "sa" or "ae" => "ar",
                "az" or "aze" => "az",
                "ro" or "ron" or "rum" => "ro",
                "el" or "gre" or "ell" or "gr" => "el",
                "uk" or "ukr" or "ua" => "uk",
                _ => s.Length == 2 ? s : "und"
            };
        }

        public static async Task<List<SearchResultItem>> SearchAceStreamsAsync(string query)
        {
            var p2pTask = SearchAceStreamP2pAsync(query);
            var webTask = SearchAceStreamWebAsync(query);

            await Task.WhenAll(p2pTask, webTask).ConfigureAwait(false);

            var results = new List<SearchResultItem>();
            results.AddRange(await p2pTask.ConfigureAwait(false));
            results.AddRange(await webTask.ConfigureAwait(false));

            return results
                .GroupBy(r => r.Url, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
        }
    }
}
