using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using StreamMesh.Core.Database;
using StreamMesh.Core.Network;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Media
{
    public class LogoSyncService
    {
        private readonly DatabaseEngine _db = DatabaseEngine.Instance;

        public async Task SyncIfNecessaryAsync()
        {
            // 1. Always scan local logos folder first (instant)
            ScanLocalLogosFolder();

            // 2. Check if remote sync with v4 rich iptv-org + tv-logos was performed within the last 30 days
            string syncVer = _db.GetSetting("LogoSyncVersion", "");
            string last = _db.GetSetting("LogoSyncDate", "");
            int richCount = _db.GetIptvOrgChannelCount();
            if (syncVer == "v4-iptvorg-rich" && richCount > 5000 && DateTime.TryParse(last, out DateTime dt) && (DateTime.Now - dt).TotalDays < 30)
            {
                LogService.LogInfo($"[LogoSync] Son iptv-org ve logo senkronizasyon tarihi: {dt:yyyy-MM-dd} ({richCount:N0} kanal). Periyodik tarama atlandı.");
                return;
            }

            await SyncNowAsync();
        }

        public void ScanLocalLogosFolder()
        {
            try
            {
                var localLogos = new List<(string key, string file)>();
                var baseDirs = new List<string>
                {
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logos"),
                    Path.Combine(Directory.GetCurrentDirectory(), "logos")
                };

                var validExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    ".png", ".jpg", ".jpeg", ".ico", ".webp"
                };

                foreach (var dir in baseDirs.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!Directory.Exists(dir)) continue;

                    var files = Directory.GetFiles(dir, "*.*", SearchOption.AllDirectories);
                    foreach (var file in files)
                    {
                        string ext = Path.GetExtension(file);
                        if (!validExtensions.Contains(ext)) continue;

                        string fileNameNoExt = Path.GetFileNameWithoutExtension(file);
                        string normalizedKey = fileNameNoExt.ToLowerInvariant().Replace(" ", "-").Trim('-');
                        string relativePath = "logos/" + Path.GetRelativePath(dir, file).Replace("\\", "/");
                        
                        localLogos.Add((normalizedKey, relativePath));

                        string rawClean = ChannelUtils.ToNormalizedKey(fileNameNoExt);
                        if (!string.IsNullOrEmpty(rawClean) && rawClean != normalizedKey)
                        {
                            localLogos.Add((rawClean, relativePath));
                        }

                        string slug = Regex.Replace(fileNameNoExt.ToLowerInvariant().Replace("&", "and").Replace("+", "plus").Replace(" ", "-"), @"[^a-z0-9-]", "").Trim('-');
                        if (!string.IsNullOrEmpty(slug) && slug != normalizedKey && slug != rawClean)
                        {
                            localLogos.Add((slug, relativePath));
                        }
                    }
                }

                if (localLogos.Count > 0)
                {
                    var existingIndex = _db.GetAllLogoIndex();
                    var newOrModified = localLogos.Where(l => !existingIndex.TryGetValue(l.key, out var f) || f != l.file).ToList();
                    if (newOrModified.Count > 0)
                    {
                        _db.UpdateLogoIndex(newOrModified);
                        ChannelEnricher.InvalidateLogoCache();
                        LogService.LogInfo($"[LogoSync] {newOrModified.Count} adet yeni yerel logo anahtarı indekse kaydedildi.");
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[LogoSync] Yerel logolar taranırken hata: {ex.Message}");
            }
        }

        private static string ToLogoSlug(string name)
        {
            string s = (name ?? "").ToLowerInvariant().Replace("&", "and").Replace("+", "plus").Replace(".", "-");
            s = Regex.Replace(s, @"\s+", "-");
            s = Regex.Replace(s, @"[^a-z0-9-]", "");
            s = Regex.Replace(s, @"-{2,}", "-");
            return s.Trim('-');
        }

        public async Task SyncNowAsync()
        {
            try
            {
                ScanLocalLogosFolder();
                var allLogos = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var iptvOrgRecords = new List<Core.Database.Repositories.IptvOrgChannelRecord>();

                // 1. iptv-org public static JSON databases (channels + logos + feeds + countries)
                try
                {
                    LogService.LogInfo("[LogoSync] iptv-org tam kanal, dil, kategori ve logo bilgi tabanı indiriliyor...");
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));

                    var channelsTask = MediaHttpClient.GetStringAsync("https://iptv-org.github.io/api/channels.json", 30, cts.Token);
                    var logosTask = MediaHttpClient.GetStringAsync("https://iptv-org.github.io/api/logos.json", 30, cts.Token);
                    var feedsTask = MediaHttpClient.GetStringAsync("https://iptv-org.github.io/api/feeds.json", 30, cts.Token);
                    var countriesTask = MediaHttpClient.GetStringAsync("https://iptv-org.github.io/api/countries.json", 20, cts.Token);

                    await Task.WhenAll(channelsTask, logosTask, feedsTask, countriesTask).ConfigureAwait(false);

                    string channelsJson = await channelsTask.ConfigureAwait(false);
                    string logosJson = await logosTask.ConfigureAwait(false);
                    string feedsJson = await feedsTask.ConfigureAwait(false);
                    string countriesJson = await countriesTask.ConfigureAwait(false);

                    // Country -> ISO1 languages fallback map
                    var countryLangMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    if (!string.IsNullOrWhiteSpace(countriesJson))
                    {
                        try
                        {
                            var countriesArr = JArray.Parse(countriesJson);
                            foreach (var c in countriesArr)
                            {
                                string code = (c["code"]?.ToString() ?? "").Trim().ToUpperInvariant();
                                if (string.IsNullOrEmpty(code)) continue;
                                var langs = new List<string>();
                                if (c["languages"] is JArray lArr)
                                {
                                    foreach (var lv in lArr)
                                    {
                                        string? iso1 = Ai.IptvOrgReferenceIndex.Iso3ToIso1(lv?.ToString());
                                        if (!string.IsNullOrWhiteSpace(iso1) && !langs.Contains(iso1))
                                            langs.Add(iso1);
                                    }
                                }
                                if (langs.Count > 0) countryLangMap[code] = langs;
                            }
                        }
                        catch { }
                    }

                    // ChannelId -> ISO1 languages map from feeds.json
                    var feedLangMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    if (!string.IsNullOrWhiteSpace(feedsJson))
                    {
                        try
                        {
                            var feedsArr = JArray.Parse(feedsJson);
                            foreach (var f in feedsArr)
                            {
                                string chId = (f["channel"]?.ToString() ?? "").Trim();
                                if (string.IsNullOrEmpty(chId)) continue;
                                bool isMain = f["is_main"]?.Value<bool?>() ?? false;

                                if (f["languages"] is JArray lArr && lArr.Count > 0)
                                {
                                    if (!feedLangMap.TryGetValue(chId, out var list))
                                    {
                                        list = new List<string>();
                                        feedLangMap[chId] = list;
                                    }
                                    foreach (var lv in lArr)
                                    {
                                        string? iso1 = Ai.IptvOrgReferenceIndex.Iso3ToIso1(lv?.ToString());
                                        if (!string.IsNullOrWhiteSpace(iso1))
                                        {
                                            if (isMain)
                                            {
                                                list.Remove(iso1);
                                                list.Insert(0, iso1);
                                            }
                                            else if (!list.Contains(iso1))
                                            {
                                                list.Add(iso1);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        catch { }
                    }

                    // Logos map (non-SVG preferred for WPF)
                    var bestLogoByChannelId = new Dictionary<string, (string Url, int Score)>(StringComparer.OrdinalIgnoreCase);
                    if (!string.IsNullOrWhiteSpace(logosJson))
                    {
                        var logosArr = JArray.Parse(logosJson);
                        foreach (var l in logosArr)
                        {
                            string chId = l["channel"]?.ToString() ?? "";
                            string url = l["url"]?.ToString() ?? "";
                            string fmt = l["format"]?.ToString() ?? "";
                            if (string.IsNullOrWhiteSpace(chId) || string.IsNullOrWhiteSpace(url)) continue;

                            bool isSvg = fmt.Equals("SVG", StringComparison.OrdinalIgnoreCase) || url.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
                            if (isSvg) continue;

                            int score = fmt.Equals("PNG", StringComparison.OrdinalIgnoreCase) ? 100 : 80;
                            if (l["in_use"]?.Value<bool?>() == true) score += 10;
                            if (!bestLogoByChannelId.TryGetValue(chId, out var existing) || score > existing.Score)
                            {
                                bestLogoByChannelId[chId] = (url, score);
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(channelsJson))
                    {
                        var channelsArr = JArray.Parse(channelsJson);
                        foreach (var ch in channelsArr)
                        {
                            string chId = (ch["id"]?.ToString() ?? "").Trim();
                            string name = (ch["name"]?.ToString() ?? "").Trim();
                            if (string.IsNullOrWhiteSpace(chId) || string.IsNullOrWhiteSpace(name)) continue;

                            string country = (ch["country"]?.ToString() ?? "").Trim().ToUpperInvariant();
                            string countryLower = country.ToLowerInvariant();
                            string network = (ch["network"]?.ToString() ?? "").Trim();
                            bool isNsfw = ch["is_nsfw"]?.Value<bool?>() ?? false;

                            bestLogoByChannelId.TryGetValue(chId, out var logoEntry);
                            string logoUrl = logoEntry.Url ?? "";

                            var altNamesList = new List<string>();
                            if (ch["alt_names"] is JArray alts)
                            {
                                foreach (var a in alts)
                                {
                                    string alt = (a?.ToString() ?? "").Trim();
                                    if (!string.IsNullOrWhiteSpace(alt)) altNamesList.Add(alt);
                                }
                            }

                            var catList = new List<string>();
                            if (ch["categories"] is JArray cats)
                            {
                                foreach (var cToken in cats)
                                {
                                    string ct = (cToken?.ToString() ?? "").Trim().ToLowerInvariant();
                                    if (!string.IsNullOrWhiteSpace(ct)) catList.Add(ct);
                                }
                            }
                            string joinedCategories = string.Join(",", catList);

                            // Determine languages (feed > country map > built-in map)
                            var resolvedLangs = new List<string>();
                            if (feedLangMap.TryGetValue(chId, out var fLangs))
                            {
                                resolvedLangs.AddRange(fLangs);
                            }
                            if (resolvedLangs.Count == 0 && !string.IsNullOrEmpty(country))
                            {
                                if (countryLangMap.TryGetValue(country, out var cLangs))
                                    resolvedLangs.AddRange(cLangs);
                                else
                                {
                                    string? fallbackLang = Ai.IptvOrgReferenceIndex.CountryToLanguage(country);
                                    if (!string.IsNullOrEmpty(fallbackLang)) resolvedLangs.Add(fallbackLang);
                                }
                            }

                            string nameLower = name.ToLowerInvariant();
                            bool isRadio = catList.Contains("radio") ||
                                           (catList.Contains("music") && (nameLower.Contains("radio") || nameLower.Contains("radyo") || nameLower.Contains(" fm"))) ||
                                           nameLower.Contains("radio ") || nameLower.Contains(" radio") ||
                                           nameLower.Contains("radyo ") || nameLower.Contains(" radyo");

                            var keySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            var allNames = new List<string> { name };
                            allNames.AddRange(altNamesList);

                            foreach (var n in allNames)
                            {
                                string slug = ToLogoSlug(n);
                                string compact = Ai.IptvOrgReferenceIndex.BuildCompactKey(n);

                                if (!string.IsNullOrEmpty(compact))
                                {
                                    keySet.Add(compact);
                                    if (!string.IsNullOrEmpty(countryLower)) keySet.Add($"{compact}-{countryLower}");
                                }

                                if (!string.IsNullOrEmpty(logoUrl))
                                {
                                    if (!string.IsNullOrEmpty(countryLower))
                                    {
                                        if (!string.IsNullOrEmpty(slug)) allLogos.TryAdd($"{slug}-{countryLower}", logoUrl);
                                        if (!string.IsNullOrEmpty(compact)) allLogos.TryAdd($"{compact}-{countryLower}", logoUrl);
                                    }
                                    if (!string.IsNullOrEmpty(slug)) allLogos.TryAdd(slug, logoUrl);
                                    if (!string.IsNullOrEmpty(compact)) allLogos.TryAdd(compact, logoUrl);
                                }
                            }

                            iptvOrgRecords.Add(new Core.Database.Repositories.IptvOrgChannelRecord
                            {
                                ChannelId = chId,
                                Name = name,
                                AltNames = string.Join(" | ", altNamesList),
                                CountryCode = country,
                                Languages = string.Join(",", resolvedLangs.Distinct(StringComparer.OrdinalIgnoreCase)),
                                Category = joinedCategories,
                                Network = network,
                                LogoUrl = logoUrl,
                                IsRadio = isRadio,
                                IsNsfw = isNsfw,
                                NormalizedKeys = string.Join("|", keySet)
                            });
                        }

                        if (iptvOrgRecords.Count > 0)
                        {
                            _db.ReplaceIptvOrgChannels(iptvOrgRecords);
                            Ai.IptvOrgReferenceIndex.InvalidateCache();
                            LogService.LogInfo($"[LogoSync] iptv-org tam veritabanı kaydedildi: {iptvOrgRecords.Count:N0} kanal (dil/ülke/kategori/logo).");
                        }
                    }
                }
                catch (Exception iptvEx)
                {
                    LogService.LogWarning($"[LogoSync] iptv-org veritabanı alınamadı: {iptvEx.Message}");
                }

                // 2. tv-logo/tv-logos full repository tree in a single GitHub API request (crisp transparent PNGs)
                try
                {
                    LogService.LogInfo("[LogoSync] tv-logos indeksi güncelleniyor...");
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/tv-logo/tv-logos/git/trees/main?recursive=1");
                    req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) StreamMesh/1.0");
                    using var resp = await MediaHttpClient.Client.SendAsync(req, cts.Token).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode)
                    {
                        var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                        var treeObj = JObject.Parse(body);
                        if (treeObj["tree"] is JArray treeArr)
                        {
                            foreach (var node in treeArr)
                            {
                                string path = node["path"]?.ToString() ?? "";
                                if (!path.StartsWith("countries/", StringComparison.OrdinalIgnoreCase) ||
                                    !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                                    continue;

                                string fileName = Path.GetFileNameWithoutExtension(path);
                                string downloadUrl = $"https://raw.githubusercontent.com/tv-logo/tv-logos/main/{path}";
                                string rawKey = fileName.ToLowerInvariant();
                                string slug = ToLogoSlug(fileName);
                                string compact = Regex.Replace(rawKey, @"[^a-z0-9]", "");

                                if (!string.IsNullOrEmpty(rawKey)) allLogos[rawKey] = downloadUrl;
                                if (!string.IsNullOrEmpty(slug)) allLogos[slug] = downloadUrl;
                                if (!string.IsNullOrEmpty(compact)) allLogos.TryAdd(compact, downloadUrl);
                            }
                        }
                    }
                }
                catch (Exception tvLogoEx)
                {
                    LogService.LogWarning($"[LogoSync] tv-logos ağacı alınamadı: {tvLogoEx.Message}");
                }

                if (allLogos.Count > 0 || iptvOrgRecords.Count > 0)
                {
                    if (allLogos.Count > 0)
                    {
                        var batch = allLogos.Select(kvp => (kvp.Key, kvp.Value)).ToList();
                        _db.UpdateLogoIndex(batch);
                        ChannelEnricher.InvalidateLogoCache();
                    }
                    _db.SetSetting("LogoSyncDate", DateTime.Now.ToString("o"));
                    _db.SetSetting("LogoSyncVersion", "v4-iptvorg-rich");
                    LogService.LogInfo($"[LogoSync] {allLogos.Count:N0} logo ve {iptvOrgRecords.Count:N0} iptv-org metadata kaydı tamamlandı.");

                    // Auto-enrich live TV/Radio channels missing LogoUrl
                    try
                    {
                        var channels = await _db.GetLightweightChannelsAsync().ConfigureAwait(false);
                        var missingLogos = channels.Where(c => string.IsNullOrWhiteSpace(c.LogoUrl) && MetadataEngine.IsLikelyLiveTv(c)).ToList();
                        if (missingLogos.Count > 0)
                        {
                            var enricher = new ChannelEnricher();
                            await enricher.EnrichChannelsAsync(missingLogos).ConfigureAwait(false);
                            int enrichedCount = missingLogos.Count(c => !string.IsNullOrWhiteSpace(c.LogoUrl));
                            if (enrichedCount > 0)
                            {
                                LogService.LogInfo($"[LogoSync] {enrichedCount} canlı TV/Radyo kanalının logosu tamamlandı.");
                                DatabaseEngine.NotifyDatabaseUpdated();
                            }
                        }
                    }
                    catch (Exception enrichEx)
                    {
                        LogService.LogWarning($"[LogoSync] Mevcut kanalları zenginleştirme sırasında uyarı: {enrichEx.Message}");
                    }
                }
                else
                {
                    LogService.LogWarning("[LogoSync] Yeni veri alınamadı. Mevcut veritabanı korundu.");
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("LogoSync Error", ex);
            }
        }
    }
}
