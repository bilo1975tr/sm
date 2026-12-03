using System.Collections.Generic;
using System.Linq;

namespace StreamMesh.Models
{
    public class SeriesGroup : Channel
    {
        public List<Channel> Episodes { get; set; } = new List<Channel>();

        public int SeasonCount => Episodes.Where(e => e.SeasonNumber > 0).Select(e => e.SeasonNumber).Distinct().Count();
        public int EpisodeCount => Episodes.Count;

        public SeriesGroup(string name, List<Channel> episodes)
        {
            this.Name = name;

            // Merge duplicate episodes (alternative streams for the same episode)
            var mergedMap = new Dictionary<string, Channel>();
            foreach (var ep in episodes)
            {
                int s = ep.SeasonNumber > 0 ? ep.SeasonNumber : 1;
                int e = ep.EpisodeNumber > 0 ? ep.EpisodeNumber : 0;
                string key = e > 0 ? $"S{s:D2}E{e:D2}" : (ep.CleanName?.ToLowerInvariant() ?? ep.Name.ToLowerInvariant());

                if (mergedMap.TryGetValue(key, out var existing))
                {
                    existing.MergeWith(ep);
                }
                else
                {
                    mergedMap[key] = ep;
                }
            }

            this.Episodes = mergedMap.Values.OrderBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber).ThenBy(e => e.Name).ToList();
            this.Category = "Dizi";

            var first = episodes.FirstOrDefault();
            if (first != null)
            {
                this.LogoUrl = first.LogoUrl;
                if (this.SeasonCount > 0)
                {
                    this.GroupTitle = $"{this.SeasonCount} Sezon, {this.EpisodeCount} Bölüm";
                }
                else
                {
                    this.GroupTitle = $"{this.EpisodeCount} Bölüm / Parça";
                }
                this.BackdropUrl = first.BackdropUrl;
                this.Overview = first.Overview;
                this.Cast = first.Cast;
                this.ImdbId = first.ImdbId;
                this.ImdbRatingValue = episodes.Select(e => e.ImdbRatingValue).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";
                this.ReleaseYear = episodes.Select(e => e.ReleaseYear).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";
                this.IsFavorite = episodes.Any(e => e.IsFavorite);
                this.IsWatched = episodes.Count > 0 && episodes.All(e => e.IsWatched);
                this.LastPositionMs = episodes.Max(e => e.LastPositionMs);
                this.PlaylistUrl = first.PlaylistUrl;
                this.M3uLineNumber = first.M3uLineNumber;
                this.RawM3uBlock = first.RawM3uBlock;
                this.Language = first.Language;
                var epUrls = episodes.Select(e => e.PrimaryUrl).Where(u => !string.IsNullOrEmpty(u)).Distinct().ToList();
                this.Url = epUrls.Count > 0 ? string.Join("||", epUrls) : (first.Url ?? "");
            }
        }

        public Channel? GetNextEpisode(string currentEpisodeId)
        {
            int idx = Episodes.FindIndex(e => e.Id == currentEpisodeId);
            if (idx >= 0 && idx < Episodes.Count - 1)
            {
                return Episodes[idx + 1];
            }
            return null;
        }
    }
}
