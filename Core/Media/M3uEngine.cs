using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using StreamMesh.Models;
using StreamMesh.Core.Media.Ai;
using StreamMesh.Core.Network;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Media
{
    public class M3uPreScanSummary
    {
        public string SourceUrlOrPath { get; set; } = "";
        public int TotalEntries { get; set; }
        public List<string> SampleGroups { get; set; } = new();
        public List<string> SampleNames { get; set; } = new();
        public Dictionary<string, int> DetectedLanguageCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> InferredCategoryCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string SuggestedContentType { get; set; } = "MIXED";
        public bool IsSingleLanguageSuggested { get; set; }
        public string SuggestedLanguageCode { get; set; } = "tr";
    }

    public class M3uEngine
    {
        public Task<List<Channel>> ParseM3uContentAsync(string m3uContent, string sourceUrlOrPath = "", string categoryHint = "TV", bool forceCategory = false, Action<string, double>? progressCallback = null)
        {
            var opts = new M3uImportOptions
            {
                ContentTypeHint = forceCategory ? MediaIntelligenceEngine.NormalizeCategoryLabel(categoryHint) : "MIXED"
            };
            return ParseM3uContentAsync(m3uContent, sourceUrlOrPath, opts, progressCallback);
        }

        public async Task<List<Channel>> ParseM3uContentAsync(string m3uContent, string sourceUrlOrPath, M3uImportOptions options, Action<string, double>? progressCallback = null)
        {
            if (string.IsNullOrWhiteSpace(m3uContent)) return new List<Channel>();
            return await ParseLinesInternalAsync(m3uContent, sourceUrlOrPath ?? "", options ?? new M3uImportOptions(), progressCallback).ConfigureAwait(false);
        }

        public Task<List<Channel>> ParseM3uAsync(string urlOrPath, string categoryHint = "TV", bool forceCategory = false, Action<string, double>? progressCallback = null)
        {
            var opts = new M3uImportOptions
            {
                ContentTypeHint = forceCategory ? MediaIntelligenceEngine.NormalizeCategoryLabel(categoryHint) : "MIXED"
            };
            return ParseM3uAsync(urlOrPath, opts, progressCallback);
        }

        public async Task<List<Channel>> ParseM3uAsync(string urlOrPath, M3uImportOptions options, Action<string, double>? progressCallback = null)
        {
            try
            {
                string content = await ReadM3uContentAsync(urlOrPath, progressCallback).ConfigureAwait(false);
                if (string.IsNullOrEmpty(content)) return new List<Channel>();
                return await ParseLinesInternalAsync(content, urlOrPath, options ?? new M3uImportOptions(), progressCallback).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                progressCallback?.Invoke($"Ayrıştırma hatası: {ex.Message}", 0);
                return new List<Channel>();
            }
        }

        public async Task<(string Content, M3uPreScanSummary Summary)> PreScanM3uAsync(string urlOrPath, Action<string, double>? progressCallback = null)
        {
            string content = await ReadM3uContentAsync(urlOrPath, progressCallback).ConfigureAwait(false);
            var summary = await Task.Run(() => BuildPreScanSummary(content, urlOrPath)).ConfigureAwait(false);
            return (content, summary);
        }

        private static M3uPreScanSummary BuildPreScanSummary(string content, string sourceUrlOrPath)
        {
            var summary = new M3uPreScanSummary { SourceUrlOrPath = sourceUrlOrPath };
            if (string.IsNullOrWhiteSpace(content)) return summary;

            var groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var names = new List<string>();
            var lines = content.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);

            string pendingName = "";
            string pendingGroup = "";
            string pendingLang = "";
            string pendingEpg = "";

            foreach (var raw in lines)
            {
                string line = raw.Trim();
                if (string.IsNullOrEmpty(line)) continue;

                if (line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
                {
                    var gm = Regex.Match(line, @"group-title=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                    pendingGroup = gm.Success ? gm.Groups[1].Value.Trim() : "";

                    var lm = Regex.Match(line, @"(?:tvg-language|tvg-lang|language)=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                    pendingLang = lm.Success ? lm.Groups[1].Value.Trim() : "";

                    var em = Regex.Match(line, @"tvg-id=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                    pendingEpg = em.Success ? em.Groups[1].Value.Trim() : "";

                    int comma = line.LastIndexOf(',');
                    pendingName = comma >= 0 ? line.Substring(comma + 1).Trim() : "";
                }
                else if (!line.StartsWith("#") && StreamUrlValidator.IsValidStreamUrl(line))
                {
                    summary.TotalEntries++;
                    if (!string.IsNullOrWhiteSpace(pendingGroup))
                    {
                        groups[pendingGroup] = groups.TryGetValue(pendingGroup, out int gc) ? gc + 1 : 1;
                    }
                    if (names.Count < 8 && !string.IsNullOrWhiteSpace(pendingName))
                    {
                        names.Add(pendingName);
                    }

                    // Sample up to first 350 entries for fast pre-scan
                    if (summary.TotalEntries <= 350)
                    {
                        var langRes = OfflineLanguageDetector.Detect(pendingName, pendingGroup, line, sourceUrlOrPath, pendingEpg, pendingLang);
                        summary.DetectedLanguageCounts[langRes.IsoCode] = summary.DetectedLanguageCounts.TryGetValue(langRes.IsoCode, out int lc) ? lc + 1 : 1;

                        var tempCh = new Channel
                        {
                            Name = string.IsNullOrWhiteSpace(pendingName) ? Path.GetFileNameWithoutExtension(line) : pendingName,
                            GroupTitle = string.IsNullOrWhiteSpace(pendingGroup) ? "Genel" : pendingGroup,
                            Url = line,
                            EpgId = pendingEpg,
                            Language = langRes.IsoCode
                        };
                        MediaIntelligenceEngine.Instance.ClassifySingle(tempCh, new M3uImportOptions { EnrichWithIptvOrg = false, ExcludeUnknownLanguage = false });
                        summary.InferredCategoryCounts[tempCh.Category] = summary.InferredCategoryCounts.TryGetValue(tempCh.Category, out int cc) ? cc + 1 : 1;
                    }

                    pendingName = "";
                    pendingGroup = "";
                    pendingLang = "";
                    pendingEpg = "";
                }
            }

            summary.SampleGroups = groups.OrderByDescending(x => x.Value).Take(6).Select(x => x.Key).ToList();
            summary.SampleNames = names;

            if (summary.InferredCategoryCounts.Count == 1)
            {
                summary.SuggestedContentType = summary.InferredCategoryCounts.Keys.First();
            }
            else if (summary.InferredCategoryCounts.Count > 1)
            {
                int totalSampled = summary.InferredCategoryCounts.Values.Sum();
                var topCat = summary.InferredCategoryCounts.OrderByDescending(x => x.Value).First();
                summary.SuggestedContentType = (totalSampled > 0 && (double)topCat.Value / totalSampled >= 0.90) ? topCat.Key : "MIXED";
            }

            var knownLangs = summary.DetectedLanguageCounts.Where(x => x.Key != "und").OrderByDescending(x => x.Value).ToList();
            int knownTotal = knownLangs.Sum(x => x.Value);
            if (knownLangs.Count > 0 && knownTotal > 0)
            {
                var topLang = knownLangs[0];
                if ((double)topLang.Value / knownTotal >= 0.85)
                {
                    summary.IsSingleLanguageSuggested = true;
                    summary.SuggestedLanguageCode = topLang.Key;
                }
            }

            return summary;
        }

        private async Task<string> ReadM3uContentAsync(string urlOrPath, Action<string, double>? progressCallback)
        {
            if (string.IsNullOrWhiteSpace(urlOrPath)) return "";

            if (urlOrPath.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                string pathOnly = urlOrPath.Split('?', '#')[0];
                if (pathOnly.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                    pathOnly.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ||
                    pathOnly.EndsWith(".avi", StringComparison.OrdinalIgnoreCase) ||
                    pathOnly.EndsWith(".mov", StringComparison.OrdinalIgnoreCase) ||
                    pathOnly.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                    pathOnly.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                    pathOnly.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                    pathOnly.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                    pathOnly.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
                    pathOnly.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    progressCallback?.Invoke($"İkili dosya atlandı: {MediaHttpClient.GetShortUrl(urlOrPath)}", 0);
                    return "";
                }

                progressCallback?.Invoke($"Bağlanılıyor: {MediaHttpClient.GetShortUrl(urlOrPath)}", 0);

                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(90));
                using var response = await MediaHttpClient.GetAsync(urlOrPath, HttpCompletionOption.ResponseHeadersRead, 90, cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    progressCallback?.Invoke($"Hata ({response.StatusCode}): {MediaHttpClient.GetShortUrl(urlOrPath)}", 0);
                    return "";
                }

                string mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
                bool isM3uAudioMime = mediaType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(mediaType) && !isM3uAudioMime &&
                    (mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                     mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
                     mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
                     mediaType.Equals("application/zip", StringComparison.OrdinalIgnoreCase) ||
                     mediaType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase) ||
                     mediaType.Equals("application/x-rar-compressed", StringComparison.OrdinalIgnoreCase)))
                {
                    progressCallback?.Invoke($"Medya/ikili içerik atlandı ({mediaType})", 0);
                    return "";
                }

                long totalBytes = response.Content.Headers.ContentLength ?? -1;
                if (totalBytes > 100L * 1024 * 1024)
                {
                    progressCallback?.Invoke($"Dosya boyutu çok büyük ({totalBytes / (1024 * 1024)} MB), atlandı.", 0);
                    return "";
                }

                using var netStream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                using var ms = new MemoryStream();
                byte[] buffer = new byte[81920];
                long totalRead = 0;
                var startTime = DateTime.Now;
                bool checkedHeader = false;

                while (true)
                {
                    using var readCts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
                    using var linkedCts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cts.Token, readCts.Token);
                    int bytesRead = await netStream.ReadAsync(buffer, 0, buffer.Length, linkedCts.Token).ConfigureAwait(false);
                    if (bytesRead <= 0) break;

                    if (!checkedHeader)
                    {
                        checkedHeader = true;
                        if (IsBinaryPayloadHeader(buffer, bytesRead))
                        {
                            progressCallback?.Invoke("İkili medya başlığı algılandı, M3U değil -> atlandı.", 0);
                            return "";
                        }
                    }

                    await ms.WriteAsync(buffer, 0, bytesRead, cts.Token).ConfigureAwait(false);
                    totalRead += bytesRead;
                    if (totalRead > 100L * 1024 * 1024)
                    {
                        progressCallback?.Invoke("Liste 100 MB sınırını aştı, atlandı.", 0);
                        return "";
                    }

                    double elapsed = (DateTime.Now - startTime).TotalSeconds;
                    double speedMBs = elapsed > 0 ? (totalRead / 1024.0 / 1024.0) / elapsed : 0;
                    double currentMB = totalRead / 1024.0 / 1024.0;
                    if (totalBytes > 0)
                    {
                        double percent = Math.Min(100.0, (double)totalRead / totalBytes * 100.0);
                        progressCallback?.Invoke($"İndiriliyor: {currentMB:F2} MB / {totalBytes / 1024.0 / 1024.0:F2} MB (%{percent:F0}) - {speedMBs:F2} MB/s", percent);
                    }
                    else
                    {
                        progressCallback?.Invoke($"İndiriliyor: {currentMB:F2} MB - {speedMBs:F2} MB/s", 50);
                    }
                }

                return DecodeM3uContent(ms.ToArray());
            }
            else if (File.Exists(urlOrPath))
            {
                progressCallback?.Invoke("Yerel dosya okunuyor...", 50);
                byte[] rawBytes = await File.ReadAllBytesAsync(urlOrPath).ConfigureAwait(false);
                if (IsBinaryPayloadHeader(rawBytes, rawBytes.Length))
                {
                    progressCallback?.Invoke("Yerel dosya geçersiz (ikili dosya).", 0);
                    return "";
                }
                return DecodeM3uContent(rawBytes);
            }

            return "";
        }

        private static bool IsBinaryPayloadHeader(byte[] bytes, int length)
        {
            if (bytes == null || length < 4) return false;

            // Allow UTF-16 / UTF-32 BOM text encodings
            bool hasUtf16Bom = (bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF);
            if (hasUtf16Bom) return false;

            // MP4 / MOV ('ftyp' at offset 4)
            if (length >= 8 && bytes[4] == (byte)'f' && bytes[5] == (byte)'t' && bytes[6] == (byte)'y' && bytes[7] == (byte)'p') return true;
            // MKV / WebM (EBML)
            if (bytes[0] == 0x1A && bytes[1] == 0x45 && bytes[2] == 0xDF && bytes[3] == 0xA3) return true;
            // PNG
            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return true;
            // JPEG
            if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return true;
            // ZIP / Office
            if (bytes[0] == 0x50 && bytes[1] == 0x4B && bytes[2] == 0x03 && bytes[3] == 0x04) return true;
            // PDF
            if (bytes[0] == 0x25 && bytes[1] == 0x50 && bytes[2] == 0x44 && bytes[3] == 0x46) return true;
            // GZIP
            if (bytes[0] == 0x1F && bytes[1] == 0x8B) return true;

            // Null bytes inside first 512 bytes of non-UTF16 payload indicate binary
            int checkLen = Math.Min(length, 512);
            for (int i = 0; i < checkLen; i++)
            {
                if (bytes[i] == 0) return true;
            }

            return false;
        }

        private static bool IsGarbageOrBannerChannel(string? name, string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return true;
            string trimmedName = (name ?? "").Trim();
            if (string.IsNullOrEmpty(trimmedName)) return true;

            string pathOnly = url.Trim().Split('?', '#')[0];
            if (pathOnly.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                pathOnly.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                pathOnly.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                pathOnly.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ||
                pathOnly.EndsWith("Bilgilendirme.mp4", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Box drawing (\u2500-\u257F) or Block elements (\u2580-\u259F: ▁▂▃▄▅▆▇█▀▄░▒▓) are IPTV playlist divider banners
            foreach (char ch in trimmedName)
            {
                if (ch >= '\u2500' && ch <= '\u259F') return true;
            }

            // Repeated divider sequences or reseller banner decorators
            if (System.Text.RegularExpressions.Regex.IsMatch(trimmedName, @"(?:-{3,}|={3,}|\*{3,}|#{3,}|•{3,}|●{3,}|◆{2,}|◇{2,}|◈{2,}|✪{2,}|★{3,}|>{3,}|<{3,})"))
                return true;

            string upper = trimmedName.ToUpperInvariant();
            if (upper.Contains("CHECK INPU") || upper.Contains("BİLGİLENDİRME") || upper.Contains("BILGILENDIRME") ||
                upper.Contains("SERVER EXPIRED") || upper.Contains("LINE EXPIRED") || upper.Contains("ABONELIK BILGI"))
            {
                return true;
            }

            // Must contain at least 2 real alphanumeric characters
            int alphaNumCount = 0;
            foreach (char ch in trimmedName)
            {
                if (char.IsLetterOrDigit(ch)) alphaNumCount++;
                if (alphaNumCount >= 2) break;
            }
            return alphaNumCount < 2;
        }

        private async Task<List<Channel>> ParseLinesInternalAsync(string content, string urlOrPath, M3uImportOptions options, Action<string, double>? progressCallback)
        {
            string categoryHint = options.HasForcedCategory ? MediaIntelligenceEngine.NormalizeCategoryLabel(options.ContentTypeHint) : "TV";
            bool forceCategory = options.HasForcedCategory;
            var rawChannels = new List<Channel>();
            try
            {
                // 1. Check if the content is HTML, JS or script response instead of M3U
                string trimmedStart = content.TrimStart();
                if (trimmedStart.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) ||
                    trimmedStart.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
                    trimmedStart.StartsWith("<script", StringComparison.OrdinalIgnoreCase) ||
                    trimmedStart.StartsWith("(function", StringComparison.OrdinalIgnoreCase) ||
                    trimmedStart.StartsWith("var ", StringComparison.OrdinalIgnoreCase) ||
                    trimmedStart.StartsWith("function", StringComparison.OrdinalIgnoreCase))
                {
                    progressCallback?.Invoke("Hata: Geçersiz M3U içeriği (Web sayfası veya script algılandı)", 0);
                    return rawChannels;
                }

                progressCallback?.Invoke("Ayrıştırılıyor...", 70);

                var lines = content.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
                Channel? current = null;
                var discoveredAccounts = new Dictionary<string, IptvAccountInfo>(StringComparer.OrdinalIgnoreCase);
                int currentLineNumber = 0;
                int extinfLineNumber = 0;
                string rawExtinf = "";
                var extraDirectives = new List<string>();
                var db = StreamMesh.Core.Database.DatabaseEngine.Instance;

                foreach (var rawLine in lines)
                {
                    currentLineNumber++;
                    string line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line)) continue;

                    if (line.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                    {
                        var matches = System.Text.RegularExpressions.Regex.Matches(line, @"(?:url-tvg|x-tvg-url|tvg-url)=(?:[""']([^""']+)[""']|([^\s,""']+))", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        foreach (System.Text.RegularExpressions.Match match in matches)
                        {
                            string epgUrlsRaw = !string.IsNullOrEmpty(match.Groups[1].Value) ? match.Groups[1].Value : match.Groups[2].Value;
                            var epgUrls = epgUrlsRaw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                            foreach (var epgUrl in epgUrls)
                            {
                                string trimmedEpg = epgUrl.Trim();
                                if (!string.IsNullOrEmpty(trimmedEpg) && trimmedEpg.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                                {
                                    db.AddEpgSource(trimmedEpg);
                                }
                            }
                        }
                        continue;
                    }

                    if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase) || line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
                    {
                        extinfLineNumber = currentLineNumber;
                        rawExtinf = rawLine;
                        extraDirectives.Clear();

                        current = new Channel { Category = categoryHint, PlaylistUrl = urlOrPath, M3uLineNumber = extinfLineNumber };
                        if (forceCategory) current.Notes = "FORCE_CAT";

                        // Auto-balance unclosed quotes on the EXTINF line
                        string sanitizedLine = line;
                        int quoteCount = sanitizedLine.Count(c => c == '"');
                        if (quoteCount % 2 != 0)
                        {
                            sanitizedLine += "\"";
                        }

                        // Logo
                        var logoMatch = System.Text.RegularExpressions.Regex.Match(sanitizedLine, @"tvg-logo=[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (logoMatch.Success) current.LogoUrl = logoMatch.Groups[1].Value;

                        // EPG ID
                        var epgMatch = System.Text.RegularExpressions.Regex.Match(sanitizedLine, @"tvg-id=[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (epgMatch.Success) current.EpgId = epgMatch.Groups[1].Value;

                        // tvg-name
                        string explicitTvgName = "";
                        var tvgNameMatch = System.Text.RegularExpressions.Regex.Match(sanitizedLine, @"tvg-name=[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (tvgNameMatch.Success)
                        {
                            string tvgName = tvgNameMatch.Groups[1].Value.Trim();
                            if (!string.IsNullOrEmpty(tvgName))
                            {
                                explicitTvgName = tvgName;
                                current.AddAlternativeName(tvgName);
                            }
                        }

                        // tvg-language / tvg-country
                        var langMatch = System.Text.RegularExpressions.Regex.Match(sanitizedLine, @"(?:tvg-language|tvg-lang|language)=[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (langMatch.Success) current.Language = langMatch.Groups[1].Value.Trim();
                        if (string.IsNullOrWhiteSpace(current.Language) || string.Equals(current.Language, "und", StringComparison.OrdinalIgnoreCase))
                        {
                            var countryMatch = System.Text.RegularExpressions.Regex.Match(sanitizedLine, @"tvg-country=[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                            if (countryMatch.Success)
                            {
                                string cc = countryMatch.Groups[1].Value.Split(',', ';')[0].Trim().ToLowerInvariant();
                                if (cc.Length == 2)
                                {
                                    current.Language = cc switch
                                    {
                                        "gb" or "uk" or "us" or "au" or "ca" or "nz" or "ie" => "en",
                                        "at" or "ch" => "de",
                                        _ => cc
                                    };
                                }
                            }
                        }

                        // Group Title
                        var groupMatch = System.Text.RegularExpressions.Regex.Match(sanitizedLine, @"group-title=[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (groupMatch.Success)
                        {
                            string trimmedGroup = groupMatch.Groups[1].Value.Trim();
                            current.GroupTitle = trimmedGroup;
                            if (!forceCategory) current.Category = trimmedGroup;
                        }

                        // HTTP Headers in EXTINF attributes
                        var uaMatch = System.Text.RegularExpressions.Regex.Match(sanitizedLine, @"(?:http-user-agent|user-agent|tvg-agent)=[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (uaMatch.Success) current.HttpUserAgent = uaMatch.Groups[1].Value.Trim();

                        var refMatch = System.Text.RegularExpressions.Regex.Match(sanitizedLine, @"(?:http-referrer|http-referer|referer|referrer)=[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (refMatch.Success) current.HttpReferer = refMatch.Groups[1].Value.Trim();

                        var cookieMatch = System.Text.RegularExpressions.Regex.Match(sanitizedLine, @"(?:http-cookie|cookie)=[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (cookieMatch.Success) current.HttpCookie = cookieMatch.Groups[1].Value.Trim();

                        var originMatch = System.Text.RegularExpressions.Regex.Match(sanitizedLine, @"(?:http-origin|origin)=[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (originMatch.Success) current.HttpOrigin = originMatch.Groups[1].Value.Trim();

                        int nameIdx = sanitizedLine.LastIndexOf(',');
                        if (nameIdx != -1)
                        {
                            string rawExtinfName = sanitizedLine.Substring(nameIdx + 1).Trim();
                            if (rawExtinfName.Contains("tvg-") || rawExtinfName.Contains("group-title="))
                            {
                                rawExtinfName = System.Text.RegularExpressions.Regex.Replace(rawExtinfName, @"[a-zA-Z0-9_\-]+=[""'][^""']*[""']", "").Trim();
                            }
                            rawExtinfName = rawExtinfName.Trim(' ', '"', '\'', ',');
                            current.Name = rawExtinfName;
                        }

                        // If comma was forgotten (e.g. group-title="Neo Haber" with no comma/name after)
                        if (string.IsNullOrWhiteSpace(current.Name) || current.Name == "İsimsiz Kanal")
                        {
                            if (!string.IsNullOrEmpty(explicitTvgName))
                            {
                                current.Name = explicitTvgName;
                            }
                            else if (!string.IsNullOrWhiteSpace(current.GroupTitle) && current.GroupTitle != "Genel")
                            {
                                current.Name = current.GroupTitle;
                            }
                            else
                            {
                                current.Name = "İsimsiz Kanal";
                            }
                        }

                        // Eğer satır sonundaki isim grup adı ile aynıysa (örn: TR-SINEMA) veya generic ise,
                        // ancak tvg-name özgül bir kanal adı içeriyorsa (örn: TR: beIN Movies Action), tvg-name'i birincil isim yap
                        if (!string.IsNullOrEmpty(explicitTvgName))
                        {
                            if (string.IsNullOrWhiteSpace(current.Name) ||
                                current.Name.Equals(current.GroupTitle, StringComparison.OrdinalIgnoreCase) ||
                                current.Name.Equals("İsimsiz Kanal", StringComparison.OrdinalIgnoreCase) ||
                                (explicitTvgName.Length > current.Name.Length && explicitTvgName.Contains(current.Name, StringComparison.OrdinalIgnoreCase)))
                            {
                                if (!string.IsNullOrWhiteSpace(current.Name)) current.AddAlternativeName(current.Name);
                                current.Name = explicitTvgName;
                            }
                        }
                    }
                    else if (line.StartsWith("#EXTVLCOPT:", StringComparison.OrdinalIgnoreCase))
                    {
                        extraDirectives.Add(rawLine);
                        if (current == null) current = new Channel { Category = categoryHint, PlaylistUrl = urlOrPath, M3uLineNumber = currentLineNumber };
                        string opt = line.Substring(11).Trim();
                        int eq = opt.IndexOf('=');
                        if (eq > 0)
                        {
                            string optKey = opt.Substring(0, eq).Trim().ToLowerInvariant();
                            string optVal = opt.Substring(eq + 1).Trim('"', '\'', ' ');

                            if (optKey == "http-user-agent" || optKey == "user-agent")
                                current.HttpUserAgent = optVal;
                            else if (optKey == "http-referrer" || optKey == "http-referer" || optKey == "referer" || optKey == "referrer")
                                current.HttpReferer = optVal;
                            else if (optKey == "http-cookie" || optKey == "cookie")
                                current.HttpCookie = optVal;
                            else if (optKey == "http-origin" || optKey == "origin")
                                current.HttpOrigin = optVal;
                            else
                                current.CustomHeaders[optKey] = optVal;
                        }
                    }
                    else if (line.StartsWith("#EXTHTTP:", StringComparison.OrdinalIgnoreCase))
                    {
                        extraDirectives.Add(rawLine);
                        if (current == null) current = new Channel { Category = categoryHint, PlaylistUrl = urlOrPath, M3uLineNumber = currentLineNumber };
                        string jsonPart = line.Substring(9).Trim();
                        try
                        {
                            var headers = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(jsonPart);
                            if (headers != null)
                            {
                                foreach (var kv in headers)
                                {
                                    if (kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) || kv.Key.Equals("http-user-agent", StringComparison.OrdinalIgnoreCase))
                                        current.HttpUserAgent = kv.Value;
                                    else if (kv.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase) || kv.Key.Equals("http-referrer", StringComparison.OrdinalIgnoreCase) || kv.Key.Equals("http-referer", StringComparison.OrdinalIgnoreCase))
                                        current.HttpReferer = kv.Value;
                                    else if (kv.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) || kv.Key.Equals("http-cookie", StringComparison.OrdinalIgnoreCase))
                                        current.HttpCookie = kv.Value;
                                    else if (kv.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase) || kv.Key.Equals("http-origin", StringComparison.OrdinalIgnoreCase))
                                        current.HttpOrigin = kv.Value;
                                    else
                                        current.CustomHeaders[kv.Key] = kv.Value;
                                }
                            }
                        }
                        catch { }
                    }
                    else if (!line.StartsWith("#"))
                    {
                        string rawUrl = line;
                        if (!IsValidStreamUrl(rawUrl))
                        {
                            current = null;
                            rawExtinf = "";
                            extraDirectives.Clear();
                            continue;
                        }

                        if (current == null)
                        {
                            // Single line format without #EXTINF
                            string baseName = Path.GetFileNameWithoutExtension(rawUrl);
                            if (string.IsNullOrWhiteSpace(baseName)) baseName = "Yayın";
                            current = new Channel { Category = categoryHint, PlaylistUrl = urlOrPath, Name = baseName, M3uLineNumber = currentLineNumber };
                        }

                        // Assemble RawM3uBlock
                        var rawSb = new System.Text.StringBuilder();
                        if (!string.IsNullOrEmpty(rawExtinf)) rawSb.AppendLine(rawExtinf);
                        foreach (var ed in extraDirectives) rawSb.AppendLine(ed);
                        rawSb.Append(rawLine);
                        current.RawM3uBlock = rawSb.ToString();
                        if (current.M3uLineNumber <= 0)
                        {
                            current.M3uLineNumber = extinfLineNumber > 0 ? extinfLineNumber : currentLineNumber;
                        }

                        // Check for pipe syntax in URL (e.g. url|User-Agent=...&Referer=...)
                        if (rawUrl.Contains('|'))
                        {
                            int pipeIdx = rawUrl.IndexOf('|');
                            string headerPart = rawUrl.Substring(pipeIdx + 1).Trim();
                            var parts = headerPart.Split(new[] { '&', '|' }, StringSplitOptions.RemoveEmptyEntries);
                            foreach (var part in parts)
                            {
                                int eqIdx = part.IndexOf('=');
                                if (eqIdx > 0)
                                {
                                    string key = part.Substring(0, eqIdx).Trim();
                                    string val = part.Substring(eqIdx + 1).Trim('"', '\'', ' ');

                                    if (key.Equals("http-user-agent", StringComparison.OrdinalIgnoreCase) || key.Equals("user-agent", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (string.IsNullOrWhiteSpace(current.HttpUserAgent)) current.HttpUserAgent = val;
                                    }
                                    else if (key.Equals("http-referrer", StringComparison.OrdinalIgnoreCase) || key.Equals("http-referer", StringComparison.OrdinalIgnoreCase) || key.Equals("referer", StringComparison.OrdinalIgnoreCase) || key.Equals("referrer", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (string.IsNullOrWhiteSpace(current.HttpReferer)) current.HttpReferer = val;
                                    }
                                    else if (key.Equals("http-cookie", StringComparison.OrdinalIgnoreCase) || key.Equals("cookie", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (string.IsNullOrWhiteSpace(current.HttpCookie)) current.HttpCookie = val;
                                    }
                                    else if (key.Equals("http-origin", StringComparison.OrdinalIgnoreCase) || key.Equals("origin", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (string.IsNullOrWhiteSpace(current.HttpOrigin)) current.HttpOrigin = val;
                                    }
                                    else
                                    {
                                        if (!current.CustomHeaders.ContainsKey(key)) current.CustomHeaders[key] = val;
                                    }
                                }
                            }
                        }

                        if (!string.IsNullOrEmpty(rawUrl) && !IsGarbageOrBannerChannel(current.Name, rawUrl))
                        {
                            current.Url = rawUrl;

                            // URL Temizliği ve Kimliklendirme
                            string cleanUrlForHash = CleanStreamUrlForIdentity(rawUrl);
                            byte[] hash = System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(cleanUrlForHash));
                            current.Id = Convert.ToHexString(hash).ToLowerInvariant();

                            // Bölüm başlığı sadece sayıysa dosya adından dizi adını ön-zenginleştir
                            EnrichSeriesInfo(current, urlOrPath, categoryHint);
                            rawChannels.Add(current);

                            // Otomatik IPTV / Xtream hesap keşfi
                            if (!string.IsNullOrWhiteSpace(rawUrl))
                            {
                                var acc = IptvAccountHelper.ParseAccountFromUrl(rawUrl);
                                if (acc != null && !string.IsNullOrWhiteSpace(acc.Username))
                                {
                                    if (string.IsNullOrWhiteSpace(acc.PreferredUserAgent) && !string.IsNullOrWhiteSpace(current.HttpUserAgent))
                                    {
                                        acc.PreferredUserAgent = current.HttpUserAgent;
                                    }
                                    if (!discoveredAccounts.ContainsKey(acc.SignatureKey))
                                    {
                                        discoveredAccounts[acc.SignatureKey] = acc;
                                    }
                                }
                            }
                        }
                        current = null;
                        rawExtinf = "";
                        extraDirectives.Clear();
                    }
                }

                // Birleşik Akıllı Medya Zekâsı (Tür, Dizi Kümeleme, Dil Tespiti, iptv-org ve und/Dil Filtresi)
                progressCallback?.Invoke($"Yapay Zekâ analizi yapılıyor ({rawChannels.Count:N0} girdi)...", 85);
                var (keptChannels, skippedUnd, skippedLang) = await MediaIntelligenceEngine.Instance
                    .ProcessIncomingBatchAsync(rawChannels, options)
                    .ConfigureAwait(false);

                string filterNote = (skippedUnd > 0 || skippedLang > 0)
                    ? $" ({skippedUnd:N0} und, {skippedLang:N0} dil dışı atlandı)"
                    : "";
                progressCallback?.Invoke($"Ayrıştırma tamamlandı: {keptChannels.Count:N0} yayın seçildi{filterNote}.", 100);

                // Keşfedilen IPTV hesaplarının orijinal tam M3U ve VOD film/dizi indekslerini arka planda çek
                if (discoveredAccounts.Count > 0 && !urlOrPath.Contains("get.php?") && !GitHubSyncEngine.IsRunning)
                {
                    var hostGroups = discoveredAccounts.Values
                        .GroupBy(a => IptvAccountHelper.ExtractHostAndPort(a.HostWithPort).ToLowerInvariant())
                        .Select(g => g.OrderByDescending(x => x.ConfidenceScore).Take(5).ToList())
                        .ToList();

                    LogService.LogInfo($"[M3uEngine] {hostGroups.Count} benzersiz sağlayıcı host adresi keşfedildi. Sağlayıcılar doğrulanıp tam paketleri sorgulanıyor...");
                    _ = Task.Run(async () =>
                    {
                        foreach (var groupAccs in hostGroups)
                        {
                            foreach (var acc in groupAccs)
                            {
                                try
                                {
                                    var probe = await IptvAccountHelper.ProbeHostAndVerifyAsync(acc, 3200).ConfigureAwait(false);
                                    if (probe.HostOutcome != StreamMesh.Core.Media.Iptv.HostProbeOutcome.ConfirmedXtreamHost)
                                    {
                                        break;
                                    }
                                    if (probe.IsValidAccount)
                                    {
                                        await IptvAccountHelper.FetchAndImportFullAccountAsync(acc).ConfigureAwait(false);
                                        break;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    LogService.LogWarning($"[AutoIptv] Otomatik paket çekme atlandı ({acc.DisplaySummary}): {ex.Message}");
                                }
                            }
                        }
                    });
                }

                return ChannelAggregator.Instance.AggregateChannels(keptChannels);
            }
            catch (Exception ex)
            {
                progressCallback?.Invoke($"Ayrıştırma hatası: {ex.Message}", 0);
                return ChannelAggregator.Instance.AggregateChannels(rawChannels);
            }
        }

        private string DecodeM3uContent(byte[]? bytes) => M3uContentDecoder.DecodeM3uContent(bytes);

        private bool IsValidStreamUrl(string? url) => StreamUrlValidator.IsValidStreamUrl(url);

        public static string CleanStreamUrlForIdentity(string? url) => StreamIdentityHelper.CleanStreamUrlForIdentity(url);

        private string GetShortUrl(string url) => MediaHttpClient.GetShortUrl(url);

        private void EnrichSeriesInfo(Channel channel, string sourceUrlOrPath, string categoryHint) =>
            SeriesMetadataEnricher.EnrichSeriesInfo(channel, sourceUrlOrPath, categoryHint);

        private string ExtractSeriesNameFromSource(string sourceUrlOrPath) =>
            SeriesMetadataEnricher.ExtractSeriesNameFromSource(sourceUrlOrPath);
    }
}
