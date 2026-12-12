using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using StreamMesh.Models;

namespace StreamMesh.Core.Media
{
    /// <summary>
    /// Enriches series, season, and episode metadata from filenames and M3U playlist groups.
    /// </summary>
    public static class SeriesMetadataEnricher
    {
        public static void EnrichSeriesInfo(Channel channel, string sourceUrlOrPath, string categoryHint)
        {
            if (channel == null) return;

            string cat = (channel.Category ?? categoryHint ?? "").ToLowerInvariant();
            string origGroup = (channel.GroupTitle ?? "").Trim();
            string currentName = (channel.Name ?? "").Trim();

            if (cat == "kamera" || cat == "camera" || cat == "radyo" || cat == "radio") return;

            string urlLower = (channel.Url ?? "").ToLowerInvariant();
            bool isExplicitMovieContext = cat == "film" || cat == "filmler" || cat == "movie" || cat == "movies" || cat == "vod" ||
                                          urlLower.Contains("/movie/") || urlLower.Contains("/movies/") ||
                                          Core.Media.Ai.MediaIntelligenceEngine.IsMovieGroupTitle(origGroup);

            bool hasStrongEpisodeKeyword = Regex.IsMatch(currentName, @"^(?i)(?:sezon\s*\d+\s*|staffel\s*\d+\s*)(?:bölüm|bolum|folge|\bep\b|\be\b|\bpart\b)?\s*\d+\.?$") ||
                                           Regex.IsMatch(currentName, @"^(?i)(?:bölüm|bolum|folge|episode|\bep\b)\s*\d+\.?$") ||
                                           Regex.IsMatch(currentName, @"^(?i)s\d+\s*e\d+");

            bool isSeriesCategory = !isExplicitMovieContext && (
                                        cat.Contains("dizi") || cat.Contains("series") ||
                                        (!string.IsNullOrEmpty(origGroup) && (origGroup.IndexOf("dizi", StringComparison.OrdinalIgnoreCase) >= 0 || origGroup.IndexOf("series", StringComparison.OrdinalIgnoreCase) >= 0)));

            // Bare numbers (like "1945", "65", "88", "71", "300") are only episodes when inside an explicit series category and not a year/movie
            bool isBareEpisodeNumber = isSeriesCategory &&
                                       int.TryParse(currentName.TrimEnd('.'), out int bareNum) &&
                                       bareNum >= 1 && bareNum <= 999;

            bool isExplicitEpisode = hasStrongEpisodeKeyword || isBareEpisodeNumber;

            if (isExplicitMovieContext && !hasStrongEpisodeKeyword) return;

            bool hasVodExt = urlLower.EndsWith(".mkv") || urlLower.EndsWith(".mp4") || urlLower.EndsWith(".avi") ||
                             urlLower.Contains(".mkv?") || urlLower.Contains(".mp4?") || urlLower.Contains(".avi?") ||
                             urlLower.Contains("/series/") || urlLower.Contains("/movie/") || urlLower.Contains("/vod/");
            bool isRawXtreamLive = !urlLower.Contains("/movie/") && !urlLower.Contains("/series/") &&
                                   Regex.IsMatch(urlLower, @"^https?://[^/]+/[^/]+/[^/]+/\d+(?:\?.*)?$");
            bool isExplicitLive = !hasVodExt && (
                                      urlLower.Contains("/live/") || urlLower.EndsWith(".ts") || urlLower.Contains(".ts?") ||
                                      urlLower.EndsWith(".m3u8") || urlLower.Contains(".m3u8?") || urlLower.StartsWith("acestream://") ||
                                      isRawXtreamLive ||
                                      string.Equals(channel.SourceType, "ACESTREAM", StringComparison.OrdinalIgnoreCase) ||
                                      !string.IsNullOrWhiteSpace(channel.EpgId)
                                  );

            if (isExplicitLive && !hasStrongEpisodeKeyword) return;

            if (!isSeriesCategory && !hasStrongEpisodeKeyword) return;
            if (!hasStrongEpisodeKeyword && (cat == "tv" || cat == "film" || cat == "movie")) return;

            string[] genericGroups = { "dizi", "genel", "tv", "series", "1 bölüm / parça", "1 bolum / parca", "filmler", "movies" };
            string seriesName = "";

            if (!string.IsNullOrEmpty(origGroup) &&
                !genericGroups.Contains(origGroup.ToLowerInvariant()) &&
                !Core.Media.Ai.MediaIntelligenceEngine.IsGenericOrMovieGroupTitle(origGroup))
            {
                seriesName = origGroup;
            }
            else
            {
                string seriesNameFromSource = ExtractSeriesNameFromSource(sourceUrlOrPath);
                if (!string.IsNullOrEmpty(seriesNameFromSource))
                {
                    seriesName = seriesNameFromSource;
                }
            }

            if (!string.IsNullOrEmpty(seriesName))
            {
                channel.Category = "Dizi";
                if (isExplicitEpisode && !genericGroups.Contains(seriesName.ToLowerInvariant()))
                {
                    channel.Name = $"{seriesName} - {currentName}";
                }
                if (string.IsNullOrWhiteSpace(channel.GroupTitle) || genericGroups.Contains(channel.GroupTitle.ToLowerInvariant()))
                {
                    channel.GroupTitle = seriesName;
                }
            }
        }

        public static string ExtractSeriesNameFromSource(string sourceUrlOrPath)
        {
            if (string.IsNullOrWhiteSpace(sourceUrlOrPath)) return "";
            try
            {
                string path = sourceUrlOrPath.Split('?')[0].Trim();
                string fileName = Path.GetFileNameWithoutExtension(path);
                if (string.IsNullOrEmpty(fileName)) return "";

                // Standart karma veya tekil olmayan m3u dosya adlarını atla
                string lower = fileName.ToLowerInvariant();
                if (lower == "index" || lower == "playlist" || lower == "all" || lower == "tv" || lower == "channels" ||
                    lower == "tr" || lower == "de" || lower == "streams" || lower == "live")
                {
                    return "";
                }

                // Tire, alt çizgi ve nokta karakterlerini boşluğa dönüştür
                string clean = fileName.Replace("-", " ").Replace("_", " ").Replace(".", " ");
                clean = Regex.Replace(clean, @"\s+", " ").Trim();

                // İlk harfleri büyük yap (Title Case)
                var culture = CultureInfo.GetCultureInfo("tr-TR");
                var textInfo = culture.TextInfo;
                return textInfo.ToTitleCase(clean.ToLower(culture));
            }
            catch
            {
                return "";
            }
        }
    }
}
