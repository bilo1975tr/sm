using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using StreamMesh.Models;
using StreamMesh.Core.Database;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Media
{
    public class EpgService
    {
        private readonly DatabaseEngine _db = DatabaseEngine.Instance;

        private sealed class ActiveEpgSnapshot
        {
            public DateTime FetchedUtc { get; init; }
            public Dictionary<string, List<EpgProgram>> ByChannel { get; init; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, List<EpgProgram>> ByNormKey { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class EpgChannelIndexSnapshot
        {
            public DateTime FetchedUtc { get; init; }
            public Dictionary<string, List<(string EpgId, string Name)>> ByExactId { get; init; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, List<(string EpgId, string Name)>> ByCleanName { get; init; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, List<(string EpgId, string Name)>> ByNormKey { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private static readonly System.Threading.SemaphoreSlim _snapshotLock = new(1, 1);
        private static readonly System.Threading.SemaphoreSlim _channelIndexLock = new(1, 1);
        private static ActiveEpgSnapshot? _activeEpgSnapshot;
        private static EpgChannelIndexSnapshot? _channelIndexSnapshot;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _unmatchedChannelCache = new(StringComparer.OrdinalIgnoreCase);

        public static void InvalidateCache()
        {
            _activeEpgSnapshot = null;
            _channelIndexSnapshot = null;
            _unmatchedChannelCache.Clear();
        }

        public static string[] SplitEpgNames(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
            if (raw.IndexOf(EpgEngine.EpgNameDelimiter) >= 0)
                return raw.Split(EpgEngine.EpgNameDelimiter, StringSplitOptions.RemoveEmptyEntries);
            return raw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
        }

        public static (Dictionary<string, List<EpgProgram>> ByChannel, Dictionary<string, List<EpgProgram>> ByNormKey) BuildProgramIndex(IEnumerable<EpgProgram> programs)
        {
            var byChannel = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);
            var byNormKey = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);

            foreach (var p in programs)
            {
                if (string.IsNullOrWhiteSpace(p.ChannelName)) continue;
                var ids = SplitEpgNames(p.ChannelName);
                foreach (var rawId in ids)
                {
                    string epgId = rawId.Trim();
                    if (string.IsNullOrEmpty(epgId)) continue;
                    if (!byChannel.TryGetValue(epgId, out var listByCh))
                    {
                        listByCh = new List<EpgProgram>();
                        byChannel[epgId] = listByCh;
                    }
                    listByCh.Add(p);

                    string norm = ChannelUtils.ToNormalizedKey(epgId);
                    if (!string.IsNullOrEmpty(norm))
                    {
                        if (!byNormKey.TryGetValue(norm, out var listByNorm))
                        {
                            listByNorm = new List<EpgProgram>();
                            byNormKey[norm] = listByNorm;
                        }
                        listByNorm.Add(p);
                    }
                }
            }

            return (byChannel, byNormKey);
        }

        public static List<EpgProgram> MatchChannelPrograms(
            Channel ch,
            Dictionary<string, List<EpgProgram>> byChannel,
            Dictionary<string, List<EpgProgram>> byNormKey)
        {
            if (ch == null) return new List<EpgProgram>();

            string expectedCountry = GetExpectedCountryCode(ch);
            var preferredUrls = (ch.EpgUrl ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(u => u.Trim())
                .Where(u => !string.IsNullOrEmpty(u))
                .ToList();

            List<EpgProgram> TrySelect(List<EpgProgram> candidates)
            {
                var filtered = FilterProgramsByRegion(candidates, expectedCountry);
                if (filtered.Count == 0) return filtered;

                if (preferredUrls.Count > 0)
                {
                    var urlMatched = filtered.Where(p =>
                    {
                        string src = p.SourceUrl ?? "";
                        for (int u = 0; u < preferredUrls.Count; u++)
                        {
                            if (src.Contains(preferredUrls[u], StringComparison.OrdinalIgnoreCase))
                                return true;
                        }
                        return false;
                    }).ToList();
                    if (urlMatched.Count > 0) return urlMatched;
                }
                return filtered;
            }

            // 1. Explicit EPG IDs
            foreach (var epgId in ch.GetEpgIdList())
            {
                if (byChannel.TryGetValue(epgId, out var candidates))
                {
                    var hit = TrySelect(candidates);
                    if (hit.Count > 0) return hit;
                }
            }

            // 2. Exact channel Name / PrimaryName
            if (!string.IsNullOrWhiteSpace(ch.Name) && byChannel.TryGetValue(ch.Name, out var exactName))
            {
                var hit = TrySelect(exactName);
                if (hit.Count > 0) return hit;
            }
            if (!string.IsNullOrWhiteSpace(ch.PrimaryName) && !string.Equals(ch.PrimaryName, ch.Name, StringComparison.OrdinalIgnoreCase) &&
                byChannel.TryGetValue(ch.PrimaryName, out var exactPrimary))
            {
                var hit = TrySelect(exactPrimary);
                if (hit.Count > 0) return hit;
            }

            // 3. Comprehensive candidate names (region-specific BEFORE stripped)
            var searchCandidates = ChannelUtils.GetEpgSearchCandidateNames(ch.Name, ch.EpgId);
            if (!string.IsNullOrWhiteSpace(ch.PrimaryName) && !string.Equals(ch.PrimaryName, ch.Name, StringComparison.OrdinalIgnoreCase))
            {
                searchCandidates.AddRange(ChannelUtils.GetEpgSearchCandidateNames(ch.PrimaryName));
            }
            foreach (var cand in searchCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (byChannel.TryGetValue(cand, out var candList))
                {
                    var hit = TrySelect(candList);
                    if (hit.Count > 0) return hit;
                }
                string norm = ChannelUtils.ToNormalizedKey(cand);
                if (!string.IsNullOrEmpty(norm) && byNormKey.TryGetValue(norm, out var normList))
                {
                    var hit = TrySelect(normList);
                    if (hit.Count > 0) return hit;
                }
            }

            // 4. Clean name fallback
            string cleanName = ChannelUtils.GetCleanName(ch.Name);
            if (!string.IsNullOrEmpty(cleanName) && byChannel.TryGetValue(cleanName, out var cleanList))
            {
                var hit = TrySelect(cleanList);
                if (hit.Count > 0) return hit;
            }

            return new List<EpgProgram>();
        }

        private async Task<ActiveEpgSnapshot> GetActiveEpgSnapshotAsync()
        {
            var cached = _activeEpgSnapshot;
            if (cached != null && (DateTime.UtcNow - cached.FetchedUtc).TotalMinutes < 2.0)
                return cached;

            await _snapshotLock.WaitAsync().ConfigureAwait(false);
            try
            {
                cached = _activeEpgSnapshot;
                if (cached != null && (DateTime.UtcNow - cached.FetchedUtc).TotalMinutes < 2.0)
                    return cached;

                var programs = await _db.GetCurrentEpgProgramsAsync().ConfigureAwait(false);
                var byChannel = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);
                var byNormKey = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);

                foreach (var p in programs)
                {
                    if (string.IsNullOrWhiteSpace(p.ChannelName)) continue;
                    var ids = SplitEpgNames(p.ChannelName);
                    foreach (var rawId in ids)
                    {
                        string epgId = rawId.Trim();
                        if (string.IsNullOrEmpty(epgId)) continue;
                        if (!byChannel.TryGetValue(epgId, out var listByCh))
                        {
                            listByCh = new List<EpgProgram>();
                            byChannel[epgId] = listByCh;
                        }
                        listByCh.Add(p);

                        string norm = ChannelUtils.ToNormalizedKey(epgId);
                        if (!string.IsNullOrEmpty(norm))
                        {
                            if (!byNormKey.TryGetValue(norm, out var listByNorm))
                            {
                                listByNorm = new List<EpgProgram>();
                                byNormKey[norm] = listByNorm;
                            }
                            listByNorm.Add(p);
                        }
                    }
                }

                var fresh = new ActiveEpgSnapshot
                {
                    FetchedUtc = DateTime.UtcNow,
                    ByChannel = byChannel,
                    ByNormKey = byNormKey
                };
                _activeEpgSnapshot = fresh;
                return fresh;
            }
            finally
            {
                _snapshotLock.Release();
            }
        }

        private async Task<EpgChannelIndexSnapshot> GetChannelIndexSnapshotAsync()
        {
            var cached = _channelIndexSnapshot;
            if (cached != null && (DateTime.UtcNow - cached.FetchedUtc).TotalMinutes < 5.0)
                return cached;

            await _channelIndexLock.WaitAsync().ConfigureAwait(false);
            try
            {
                cached = _channelIndexSnapshot;
                if (cached != null && (DateTime.UtcNow - cached.FetchedUtc).TotalMinutes < 5.0)
                    return cached;

                var rows = await _db.GetAllEpgChannelIndexAsync().ConfigureAwait(false);
                var byId = new Dictionary<string, List<(string EpgId, string Name)>>(StringComparer.OrdinalIgnoreCase);
                var byClean = new Dictionary<string, List<(string EpgId, string Name)>>(StringComparer.OrdinalIgnoreCase);
                var byNorm = new Dictionary<string, List<(string EpgId, string Name)>>(StringComparer.OrdinalIgnoreCase);

                void AddEntry(Dictionary<string, List<(string EpgId, string Name)>> dict, string key, (string EpgId, string Name) entry)
                {
                    if (string.IsNullOrWhiteSpace(key)) return;
                    if (!dict.TryGetValue(key, out var list))
                    {
                        list = new List<(string EpgId, string Name)>(2);
                        dict[key] = list;
                    }
                    if (!list.Any(x => string.Equals(x.EpgId, entry.EpgId, StringComparison.OrdinalIgnoreCase)))
                        list.Add(entry);
                }

                foreach (var (epgId, name) in rows)
                {
                    if (string.IsNullOrWhiteSpace(epgId)) continue;
                    var entry = (epgId.Trim(), string.IsNullOrWhiteSpace(name) ? epgId.Trim() : name.Trim());
                    AddEntry(byId, entry.Item1, entry);
                    AddEntry(byNorm, ChannelUtils.ToNormalizedKey(entry.Item1), entry);

                    foreach (var part in SplitEpgNames(entry.Item2))
                    {
                        string trimmed = part.Trim();
                        if (string.IsNullOrEmpty(trimmed)) continue;
                        AddEntry(byId, trimmed, entry);
                        string clean = ChannelUtils.GetCleanName(trimmed);
                        if (!string.IsNullOrEmpty(clean)) AddEntry(byClean, clean, entry);
                        string norm = ChannelUtils.ToNormalizedKey(trimmed);
                        if (!string.IsNullOrEmpty(norm)) AddEntry(byNorm, norm, entry);
                    }
                }

                var fresh = new EpgChannelIndexSnapshot
                {
                    FetchedUtc = DateTime.UtcNow,
                    ByExactId = byId,
                    ByCleanName = byClean,
                    ByNormKey = byNorm
                };
                _channelIndexSnapshot = fresh;
                return fresh;
            }
            finally
            {
                _channelIndexLock.Release();
            }
        }

        public async Task<Dictionary<string, EpgProgram>> GetCurrentEpgsAsync(List<Channel> channels)
        {
            var dict = new Dictionary<string, EpgProgram>();
            if (channels == null || channels.Count == 0) return dict;

            try
            {
                var snapshot = await GetActiveEpgSnapshotAsync().ConfigureAwait(false);
                var lookupByChannel = snapshot.ByChannel;
                var lookupByNormKey = snapshot.ByNormKey;
                var now = DateTime.Now;

                foreach (var ch in channels)
                {
                    EpgProgram? bestMatch = null;
                    var chEpgIds = ch.GetEpgIdList();
                    var chEpgUrls = (ch.EpgUrl ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(u => u.Trim()).ToList();
                    string expectedCountry = GetExpectedCountryCode(ch);

                    // 1. Try Matching by explicit EpgId (Multiple IDs supported)
                    foreach (var epgId in chEpgIds)
                    {
                        if (lookupByChannel.TryGetValue(epgId, out var candidates))
                        {
                            bestMatch = FindBestProgram(candidates, chEpgUrls, now, expectedCountry);
                            if (bestMatch != null) break;
                        }
                    }

                    // 2. Try Exact Name Match
                    if (bestMatch == null && lookupByChannel.TryGetValue(ch.Name, out var exactCandidates))
                    {
                        bestMatch = FindBestProgram(exactCandidates, chEpgUrls, now, expectedCountry);
                    }

                    // 3. Try Comprehensive Candidate Names Match (region-specific BEFORE stripped!)
                    if (bestMatch == null)
                    {
                        var searchCandidates = ChannelUtils.GetEpgSearchCandidateNames(ch.Name, ch.EpgId);
                        foreach (var cand in searchCandidates)
                        {
                            if (lookupByChannel.TryGetValue(cand, out var candidates))
                            {
                                bestMatch = FindBestProgram(candidates, chEpgUrls, now, expectedCountry);
                                if (bestMatch != null) break;
                            }
                            string norm = ChannelUtils.ToNormalizedKey(cand);
                            if (!string.IsNullOrEmpty(norm) && lookupByNormKey.TryGetValue(norm, out var normCandidates))
                            {
                                bestMatch = FindBestProgram(normCandidates, chEpgUrls, now, expectedCountry);
                                if (bestMatch != null) break;
                            }
                        }
                    }

                    // 4. Try Normalized Key Match (strictly respecting expectedCountry)
                    if (bestMatch == null)
                    {
                        string chNormKey = ChannelUtils.ToNormalizedKey(ch.Name);
                        if (!string.IsNullOrEmpty(chNormKey) && lookupByNormKey.TryGetValue(chNormKey, out var candidates))
                        {
                            bestMatch = FindBestProgram(candidates, chEpgUrls, now, expectedCountry);
                        }
                    }

                    // 5. Try Clean Name Match (strictly respecting expectedCountry)
                    if (bestMatch == null)
                    {
                        string cleanName = ChannelUtils.GetCleanName(ch.Name);
                        if (!string.IsNullOrEmpty(cleanName) && lookupByChannel.TryGetValue(cleanName, out var candidates))
                        {
                            bestMatch = FindBestProgram(candidates, chEpgUrls, now, expectedCountry);
                        }
                    }

                    if (bestMatch != null) dict[ch.Id] = bestMatch;
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("EpgService.GetCurrentEpgsAsync failed", ex);
            }
            return dict;
        }

        public async Task EnrichBatchEpgAsync(List<Channel> channels)
        {
            if (channels == null || channels.Count == 0) return;

            try
            {
                var channelsToAutoMatch = new List<Channel>();
                foreach (var ch in channels)
                {
                    if (string.IsNullOrEmpty(ch.EpgId) && !ch.IsEpgLocked &&
                        !string.IsNullOrEmpty(ch.Id) && !_unmatchedChannelCache.ContainsKey(ch.Id))
                    {
                        channelsToAutoMatch.Add(ch);
                    }
                }

                // Perform fast in-memory Smart Auto-Matching for eligible channels
                if (channelsToAutoMatch.Count > 0)
                {
                    await PerformSmartEpgMatchAsync(channelsToAutoMatch).ConfigureAwait(false);
                }

                var snapshot = await GetActiveEpgSnapshotAsync().ConfigureAwait(false);
                var lookup = snapshot.ByChannel;
                var normLookup = snapshot.ByNormKey;
                var now = DateTime.Now;

                foreach (var ch in channels)
                {
                    EpgProgram? bestMatch = null;
                    string expectedCountry = GetExpectedCountryCode(ch);
                    var chKeys = ChannelUtils.GetEpgSearchCandidateNames(ch.Name, ch.EpgId);
                    if (!string.IsNullOrWhiteSpace(ch.PrimaryName) && !string.Equals(ch.PrimaryName, ch.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        chKeys.AddRange(ChannelUtils.GetEpgSearchCandidateNames(ch.PrimaryName));
                    }

                    var chEpgUrls = (ch.EpgUrl ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(u => u.Trim()).Where(u => !string.IsNullOrEmpty(u)).ToList();

                    foreach (var key in chKeys.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        if (lookup.TryGetValue(key, out var candidates))
                        {
                            bestMatch = FindBestProgram(candidates, chEpgUrls, now, expectedCountry);
                            if (bestMatch != null) break;
                        }

                        string norm = ChannelUtils.ToNormalizedKey(key);
                        if (!string.IsNullOrEmpty(norm) && normLookup.TryGetValue(norm, out var normCandidates))
                        {
                            bestMatch = FindBestProgram(normCandidates, chEpgUrls, now, expectedCountry);
                            if (bestMatch != null) break;
                        }
                    }

                    if (bestMatch != null)
                    {
                        string newTitle = bestMatch.Title ?? "";
                        string newTime = $"{bestMatch.StartTime:HH:mm} - {bestMatch.EndTime:HH:mm}";
                        if (ch.CurrentEpgTitle != newTitle) ch.CurrentEpgTitle = newTitle;
                        if (ch.CurrentEpgTime != newTime) ch.CurrentEpgTime = newTime;
                    }
                    else
                    {
                        if (ch.CurrentEpgTitle != "Yayın akışı bilgisi yok") ch.CurrentEpgTitle = "Yayın akışı bilgisi yok";
                        if (ch.CurrentEpgTime != "--:--") ch.CurrentEpgTime = "--:--";
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("EpgService.EnrichBatchEpgAsync failed", ex);
            }
        }

        private static readonly HashSet<string> EnglishRegions = new(StringComparer.OrdinalIgnoreCase) { "en", "gb", "uk", "us", "ie", "ca", "au" };

        private static string GetExpectedCountryCode(Channel ch)
        {
            if (ch == null) return "";
            if (!string.IsNullOrWhiteSpace(ch.Language) && !string.Equals(ch.Language, "und", StringComparison.OrdinalIgnoreCase))
            {
                var langParts = ch.Language.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var rawPart in langParts)
                {
                    string lang = rawPart.Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(lang) || lang == "und") continue;
                    if (lang == "uk" || lang == "gb") return "gb";
                    if (lang.Length == 2) return lang;
                    string fromLang = ChannelUtils.DetectCountryCode(lang);
                    if (!string.IsNullOrEmpty(fromLang)) return fromLang;
                }
            }
            string fromName = ChannelUtils.DetectCountryCode(ch.Name);
            if (!string.IsNullOrEmpty(fromName)) return fromName;
            string fromPrimary = ChannelUtils.DetectCountryCode(ch.PrimaryName);
            if (!string.IsNullOrEmpty(fromPrimary)) return fromPrimary;
            return ChannelUtils.DetectCountryCode(ch.GroupTitle);
        }

        private static bool CountriesMatch(string progCountry, string expectedCountry)
        {
            if (string.Equals(expectedCountry, "en", StringComparison.OrdinalIgnoreCase))
                return EnglishRegions.Contains(progCountry);
            return string.Equals(progCountry, expectedCountry, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsProgramRegionCompatible(string? programChannelName, string expectedCountry)
        {
            if (string.IsNullOrEmpty(expectedCountry)) return true;
            string progCountry = ChannelUtils.DetectCountryCode(programChannelName);
            if (string.IsNullOrEmpty(progCountry)) return true;
            return CountriesMatch(progCountry, expectedCountry);
        }

        private static bool IsProgramRegionExactMatch(string? programChannelName, string expectedCountry)
        {
            if (string.IsNullOrEmpty(expectedCountry)) return false;
            string progCountry = ChannelUtils.DetectCountryCode(programChannelName);
            return !string.IsNullOrEmpty(progCountry) && CountriesMatch(progCountry, expectedCountry);
        }

        private EpgProgram? FindBestProgram(List<EpgProgram> candidates, IReadOnlyList<string> preferredUrls, DateTime now, string expectedCountry = "")
        {
            EpgProgram? firstCompatible = null;
            EpgProgram? firstExactRegion = null;
            EpgProgram? firstUrlMatched = null;

            for (int i = 0; i < candidates.Count; i++)
            {
                var p = candidates[i];
                if (now < p.StartTime || now > p.EndTime) continue;
                if (!IsProgramRegionCompatible(p.ChannelName, expectedCountry)) continue;

                bool regionMatch = IsProgramRegionExactMatch(p.ChannelName, expectedCountry);
                bool urlMatch = false;
                if (preferredUrls.Count > 0)
                {
                    string src = p.SourceUrl ?? "";
                    for (int u = 0; u < preferredUrls.Count; u++)
                    {
                        if (src.Contains(preferredUrls[u], StringComparison.OrdinalIgnoreCase))
                        {
                            urlMatch = true;
                            break;
                        }
                    }
                }

                if (urlMatch && regionMatch) return p;
                if (regionMatch && firstExactRegion == null) firstExactRegion = p;
                if (urlMatch && firstUrlMatched == null) firstUrlMatched = p;
                firstCompatible ??= p;
            }

            if (firstExactRegion != null) return firstExactRegion;
            if (firstUrlMatched != null) return firstUrlMatched;
            return firstCompatible;
        }

        private static List<EpgProgram> FilterProgramsByRegion(List<EpgProgram> programs, string expectedCountry)
        {
            if (programs.Count == 0 || string.IsNullOrEmpty(expectedCountry)) return programs;

            var exactRegion = programs.Where(p => IsProgramRegionExactMatch(p.ChannelName, expectedCountry)).ToList();
            if (exactRegion.Count > 0) return exactRegion;

            var compatible = programs.Where(p => IsProgramRegionCompatible(p.ChannelName, expectedCountry)).ToList();
            return compatible;
        }

        public async Task<List<EpgProgram>> GetChannelEpgHistoryAsync(Channel channel)
        {
            var list = new List<EpgProgram>();
            if (channel == null) return list;

            try
            {
                string expectedCountry = GetExpectedCountryCode(channel);

                // 1. Explicit EpgId first (do NOT mix with stripped names!)
                var explicitIds = channel.GetEpgIdList();
                if (explicitIds.Count > 0)
                {
                    var explicitProgs = await _db.GetEpgForChannelsAsync(explicitIds);
                    var filteredExplicit = FilterProgramsByRegion(explicitProgs ?? new List<EpgProgram>(), expectedCountry);
                    if (filteredExplicit.Count > 0)
                    {
                        return filteredExplicit.OrderBy(p => p.StartTime).ToList();
                    }
                }

                // 2. Build region-ordered candidate names
                var namesToTry = ChannelUtils.GetEpgSearchCandidateNames(channel.Name, channel.EpgId);
                if (!string.IsNullOrWhiteSpace(channel.PrimaryName))
                {
                    namesToTry.AddRange(ChannelUtils.GetEpgSearchCandidateNames(channel.PrimaryName));
                }
                namesToTry = namesToTry.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                // Check region-specific candidates BEFORE generic stripped names
                if (!string.IsNullOrEmpty(expectedCountry))
                {
                    var regionalCandidates = namesToTry
                        .Where(n => string.Equals(ChannelUtils.DetectCountryCode(n), expectedCountry, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (regionalCandidates.Count > 0)
                    {
                        var regionalProgs = await _db.GetEpgForChannelsAsync(regionalCandidates);
                        if (regionalProgs != null && regionalProgs.Count > 0)
                        {
                            return regionalProgs.OrderBy(p => p.StartTime).ToList();
                        }
                    }
                }

                var programs = await _db.GetEpgForChannelsAsync(namesToTry);
                var filteredProgs = FilterProgramsByRegion(programs ?? new List<EpgProgram>(), expectedCountry);
                if (filteredProgs.Count > 0)
                {
                    return filteredProgs.OrderBy(p => p.StartTime).ToList();
                }

                // Fast in-memory Smart EPG Fallback honoring expectedCountry
                var index = await GetChannelIndexSnapshotAsync().ConfigureAwait(false);
                var matchedId = FindBestChannelIndexMatch(index, channel, namesToTry);
                if (!string.IsNullOrEmpty(matchedId))
                {
                    if (!channel.IsEpgLocked)
                    {
                        channel.EpgId = matchedId;
                        try { await _db.SaveChannelAsync(channel, notifyUpdated: false).ConfigureAwait(false); } catch { }
                        LogService.LogInfo($"[SmartEPG] Dynamic auto-matched '{channel.Name}' to EPG ID '{matchedId}'");
                    }

                    var matchedPrograms = await _db.GetEpgForChannelsAsync(new List<string> { matchedId });
                    if (matchedPrograms != null && matchedPrograms.Count > 0)
                    {
                        return matchedPrograms.OrderBy(p => p.StartTime).ToList();
                    }
                }

                foreach (var searchKey in namesToTry)
                {
                    var searchResults = await _db.SearchEpgChannelsAsync(searchKey, false, includeCurrentProgram: false);
                    if (searchResults != null && searchResults.Count > 0)
                    {
                        var best = searchResults.FirstOrDefault(r =>
                        {
                            bool nameMatch = string.Equals(ChannelUtils.GetCleanName(r.ChannelName), searchKey, StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(r.EpgId, searchKey, StringComparison.OrdinalIgnoreCase) ||
                                             namesToTry.Any(k => string.Equals(r.EpgId, k, StringComparison.OrdinalIgnoreCase) || string.Equals(ChannelUtils.GetCleanName(r.ChannelName), k, StringComparison.OrdinalIgnoreCase)) ||
                                             ChannelUtils.ToNormalizedKey(r.ChannelName) == ChannelUtils.ToNormalizedKey(searchKey);

                            if (!nameMatch) return false;
                            if (!string.IsNullOrEmpty(expectedCountry))
                                return ChannelUtils.MatchesLanguageFilter(r.EpgId, expectedCountry) ||
                                       ChannelUtils.MatchesLanguageFilter(r.ChannelName, expectedCountry);
                            return true;
                        });

                        // Only allow blind fallback if channel has NO detected country tag
                        if (best == null && string.IsNullOrEmpty(expectedCountry))
                            best = searchResults.FirstOrDefault();

                        if (best != null && !string.IsNullOrEmpty(best.EpgId))
                        {
                            if (!channel.IsEpgLocked)
                            {
                                channel.EpgId = best.EpgId;
                                try { await _db.SaveChannelAsync(channel, notifyUpdated: false).ConfigureAwait(false); } catch { }
                                LogService.LogInfo($"[SmartEPG] Dynamic auto-matched '{channel.Name}' to EPG ID '{best.EpgId}'");
                            }

                            var matchedPrograms = await _db.GetEpgForChannelsAsync(new List<string> { best.EpgId });
                            if (matchedPrograms != null && matchedPrograms.Count > 0)
                                return matchedPrograms.OrderBy(p => p.StartTime).ToList();
                        }
                    }
                }

                return list;
            }
            catch (Exception ex)
            {
                LogService.LogError("EpgService.GetChannelEpgHistoryAsync failed", ex);
                return list;
            }
        }

        private static string? FindBestChannelIndexMatch(EpgChannelIndexSnapshot index, Channel ch, List<string> candidateKeys)
        {
            string expectedCountry = GetExpectedCountryCode(ch);
            bool hasLangFilter = !string.IsNullOrEmpty(expectedCountry);

            string? PickMatching(List<(string EpgId, string Name)> candidates)
            {
                foreach (var entry in candidates)
                {
                    if (!hasLangFilter ||
                        ChannelUtils.MatchesLanguageFilter(entry.EpgId, expectedCountry) ||
                        ChannelUtils.MatchesLanguageFilter(entry.Name, expectedCountry) ||
                        (string.Equals(expectedCountry, "en", StringComparison.OrdinalIgnoreCase) &&
                         (CountriesMatch(ChannelUtils.DetectCountryCode(entry.EpgId), expectedCountry) ||
                          CountriesMatch(ChannelUtils.DetectCountryCode(entry.Name), expectedCountry))))
                        return entry.EpgId;
                }
                return null;
            }

            foreach (var key in candidateKeys)
            {
                if (index.ByExactId.TryGetValue(key, out var exactList))
                {
                    var picked = PickMatching(exactList);
                    if (picked != null) return picked;
                }
                if (index.ByCleanName.TryGetValue(key, out var cleanList))
                {
                    var picked = PickMatching(cleanList);
                    if (picked != null) return picked;
                }
            }

            foreach (var key in candidateKeys)
            {
                string norm = ChannelUtils.ToNormalizedKey(key);
                if (!string.IsNullOrEmpty(norm) && index.ByNormKey.TryGetValue(norm, out var normList))
                {
                    var picked = PickMatching(normList);
                    if (picked != null) return picked;
                }
            }

            return null;
        }

        private async Task PerformSmartEpgMatchAsync(List<Channel> channels)
        {
            if (channels == null || channels.Count == 0) return;

            var index = await GetChannelIndexSnapshotAsync().ConfigureAwait(false);
            if (index.ByExactId.Count == 0 && index.ByCleanName.Count == 0 && index.ByNormKey.Count == 0)
                return;

            var updatedChannels = new List<Channel>();
            foreach (var ch in channels)
            {
                if (!string.IsNullOrEmpty(ch.EpgId) || ch.IsEpgLocked) continue;

                var candidateKeys = ChannelUtils.GetEpgSearchCandidateNames(ch.Name, ch.EpgId);
                if (!string.IsNullOrWhiteSpace(ch.PrimaryName) && !string.Equals(ch.PrimaryName, ch.Name, StringComparison.OrdinalIgnoreCase))
                    candidateKeys.AddRange(ChannelUtils.GetEpgSearchCandidateNames(ch.PrimaryName));

                var matchedId = FindBestChannelIndexMatch(index, ch, candidateKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
                if (!string.IsNullOrEmpty(matchedId))
                {
                    ch.EpgId = matchedId;
                    updatedChannels.Add(ch);
                    LogService.LogInfo($"[SmartEPG] Auto-linked '{ch.Name}' to EPG ID '{matchedId}'");
                }
                else if (!string.IsNullOrEmpty(ch.Id))
                {
                    _unmatchedChannelCache.TryAdd(ch.Id, 0);
                }
            }

            if (updatedChannels.Count > 0)
            {
                // Silently save back to DB to "cement" the auto-link without triggering UI refresh loop
                await _db.SaveChannelsBatchAsync(updatedChannels, clearFirst: false, notifyUpdated: false).ConfigureAwait(false);
            }
        }
    }
}
