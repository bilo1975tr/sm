using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using StreamMesh.Models;

namespace StreamMesh.Core.Media
{
    public class ChannelAggregator
    {
        private static readonly Regex AceHashRegex = new("^[a-fA-F0-9]{40}$", RegexOptions.Compiled);
        private static readonly Regex TrailingQualityOrRegionRegex = new(@"(?:[-_\s]+(?:tr|de|en|uk|us|fr|es|it|nl|ru|ar|hd|fhd|uhd|4k|sd|tv|live|backup|yedek))+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly ChannelAggregator _instance = new ChannelAggregator();
        public static ChannelAggregator Instance => _instance;

        private ChannelAggregator() { }

        public List<Channel> AggregateChannels(IEnumerable<Channel> incomingChannels)
        {
            if (incomingChannels == null) return new List<Channel>();

            var aggregated = new List<Channel>();
            var exactUrlMap = new Dictionary<string, Channel>(StringComparer.OrdinalIgnoreCase);
            var cleanIdMap = new Dictionary<string, List<Channel>>(StringComparer.OrdinalIgnoreCase);
            var aceMap = new Dictionary<string, Channel>(StringComparer.OrdinalIgnoreCase);

            var aceEngine = AceEngine.Instance;

            foreach (var ch in incomingChannels)
            {
                if (ch == null) continue;

                Channel? matched = null;
                var urls = ch.GetUrlList();

                // 1. Try matching by AceStream Hash (Strongest match for P2P)
                foreach (var u in urls)
                {
                    string hash = aceEngine.ExtractHash(u);
                    if (!string.IsNullOrEmpty(hash) && hash.Length == 40 && AceHashRegex.IsMatch(hash))
                    {
                        if (aceMap.TryGetValue(hash, out var aceCandidate) && !IsSeriesMismatch(ch, aceCandidate))
                        {
                            matched = aceCandidate;
                            break;
                        }
                    }
                }

                // 2. Try matching by strictly identical stream URL
                if (matched == null)
                {
                    foreach (var u in urls)
                    {
                        if (exactUrlMap.TryGetValue(u, out var exactCandidate) && !IsSeriesMismatch(ch, exactCandidate))
                        {
                            matched = exactCandidate;
                            break;
                        }
                    }
                }

                // 3. Try matching by cleaned identity ONLY when channel names are compatible
                //    (prevents unrelated channels behind a shared proxy/token endpoint from collapsing into one card)
                if (matched == null)
                {
                    foreach (var u in urls)
                    {
                        string cleanId = M3uEngine.CleanStreamUrlForIdentity(u);
                        if (!string.IsNullOrEmpty(cleanId) && cleanIdMap.TryGetValue(cleanId, out var candidates))
                        {
                            foreach (var cand in candidates)
                            {
                                if (!IsSeriesMismatch(ch, cand) && AreNamesCompatibleForCleanMerge(cand, ch))
                                {
                                    matched = cand;
                                    break;
                                }
                            }
                            if (matched != null) break;
                        }
                    }
                }

                // NOTE: Automatic name-based channel aggregation has been strictly disabled.
                // Channels with identical or similar names in different countries/languages (e.g. ATV TR vs ATV DE)
                // must NEVER be auto-merged unless explicitly merged by the user via Manual Channel Merge.

                if (matched != null)
                {
                    matched.MergeWith(ch);
                }
                else
                {
                    matched = ch;
                    aggregated.Add(matched);
                }

                // Re-index stream identifiers
                foreach (var u in matched.GetUrlList())
                {
                    exactUrlMap[u] = matched;

                    string cleanId = M3uEngine.CleanStreamUrlForIdentity(u);
                    if (!string.IsNullOrEmpty(cleanId))
                    {
                        if (!cleanIdMap.TryGetValue(cleanId, out var list))
                        {
                            list = new List<Channel>();
                            cleanIdMap[cleanId] = list;
                        }
                        if (!list.Contains(matched))
                        {
                            list.Add(matched);
                        }
                    }

                    string h = aceEngine.ExtractHash(u);
                    if (!string.IsNullOrEmpty(h) && h.Length == 40 && AceHashRegex.IsMatch(h))
                    {
                        aceMap[h] = matched;
                    }
                }
            }

            return aggregated;
        }

        private static bool IsSeriesMismatch(Channel ch, Channel candidate)
        {
            return (ch.SeasonNumber > 0 && candidate.SeasonNumber > 0 && (ch.SeasonNumber != candidate.SeasonNumber || ch.EpisodeNumber != candidate.EpisodeNumber)) ||
                   (ch.EpisodeNumber > 0 && candidate.EpisodeNumber > 0 && ch.EpisodeNumber != candidate.EpisodeNumber);
        }

        internal static bool AreNamesCompatibleForCleanMerge(Channel existing, Channel incoming)
        {
            var existingKeys = BuildNormalizedNameKeys(existing);
            var incomingKeys = BuildNormalizedNameKeys(incoming);

            // İsimlerden biri boş veya genel yer tutucu ise birleştirmeyi engelleme
            if (existingKeys.Count == 0 || incomingKeys.Count == 0)
                return true;

            foreach (var key in incomingKeys)
            {
                if (existingKeys.Contains(key))
                    return true;
            }

            return false;
        }

        private static HashSet<string> BuildNormalizedNameKeys(Channel ch)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawName in ch.GetNamesList())
            {
                string trimmed = (rawName ?? "").Trim();
                if (string.IsNullOrEmpty(trimmed) ||
                    trimmed.Equals("İsimsiz Kanal", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("Yayın", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string clean = ChannelUtils.GetCleanName(trimmed);
                string norm = ChannelUtils.NormalizeForMatch(clean);
                if (!string.IsNullOrEmpty(norm))
                {
                    keys.Add(norm);
                }

                string stripped = TrailingQualityOrRegionRegex.Replace(clean, "").Trim();
                string strippedNorm = ChannelUtils.NormalizeForMatch(stripped);
                if (!string.IsNullOrEmpty(strippedNorm))
                {
                    keys.Add(strippedNorm);
                }
            }
            return keys;
        }
    }
}

