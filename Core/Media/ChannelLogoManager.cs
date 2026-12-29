using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using StreamMesh.Converters;
using StreamMesh.Core.Database;
using StreamMesh.Core.Utils;
using StreamMesh.Models;

namespace StreamMesh.Core.Media
{
    public class ChannelLogoManager
    {
        private static readonly DatabaseEngine Db = DatabaseEngine.Instance;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _failedSearchCooldown = new(StringComparer.OrdinalIgnoreCase);

        public static readonly SolidColorBrush[] MonogramPalette = new SolidColorBrush[]
        {
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 64, 175)), // Blue
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(5, 150, 105)),  // Emerald
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(124, 58, 237)), // Purple
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(190, 24, 93)),  // Rose
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(217, 119, 6)),  // Amber
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(13, 148, 136)), // Teal
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(79, 70, 229))   // Indigo
        };

        public static async Task<(ImageSource? Source, string Monogram, System.Windows.Media.Brush Background)> ResolveLogoAsync(Channel channel)
        {
            if (channel == null) return (null, "TV", MonogramPalette[0]);

            string displayBase = ChannelUtils.GetDisplayBaseName(channel.PrimaryName ?? channel.Name ?? "TV");
            string monogram = GenerateMonogram(displayBase);
            System.Windows.Media.Brush bg = MonogramPalette[Math.Abs(displayBase.GetHashCode()) % MonogramPalette.Length];

            try
            {
                ImageSource? converted = null;
                if (!string.IsNullOrWhiteSpace(channel.LogoUrl))
                {
                    var distinctCandidates = new System.Collections.Generic.List<string>();
                    if (!string.IsNullOrWhiteSpace(channel.PrimaryLogoUrl))
                        distinctCandidates.Add(channel.PrimaryLogoUrl.Trim());
                    foreach (var part in channel.LogoUrl.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        string trimmed = part.Trim();
                        if (!string.IsNullOrEmpty(trimmed) && !distinctCandidates.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                            distinctCandidates.Add(trimmed);
                    }
                    if (distinctCandidates.Count > 0)
                    {
                        converted = await LogoCacheConverter.LoadFrozenBitmapAsync(string.Join(",", distinctCandidates)).ConfigureAwait(false);
                    }
                }

                if (converted == null && MetadataEngine.IsLikelyLiveTv(channel))
                {
                    string rawSearch = channel.PrimaryName ?? channel.Name ?? "TV";
                    string cooldownKey = !string.IsNullOrWhiteSpace(channel.Id) ? channel.Id : rawSearch;
                    if (_failedSearchCooldown.TryGetValue(cooldownKey, out var retryAt) && DateTime.UtcNow < retryAt)
                    {
                        return (null, monogram, bg);
                    }

                    var searchResults = await LogoSearchEngine.SearchLogosAsync(rawSearch).ConfigureAwait(false);
                    if (searchResults != null && searchResults.Count > 0)
                    {
                        foreach (var match in searchResults.Where(r => !string.IsNullOrEmpty(r.Url)))
                        {
                            var bmp = await LogoCacheConverter.LoadFrozenBitmapAsync(match.Url).ConfigureAwait(false);
                            if (bmp != null)
                            {
                                converted = bmp;
                                var updatedList = new System.Collections.Generic.List<string> { match.Url.Trim() };
                                if (!string.IsNullOrWhiteSpace(channel.LogoUrl))
                                {
                                    foreach (var existing in channel.LogoUrl.Split(',', StringSplitOptions.RemoveEmptyEntries))
                                    {
                                        string trimmed = existing.Trim();
                                        if (!string.IsNullOrEmpty(trimmed) && !updatedList.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                                        {
                                            updatedList.Add(trimmed);
                                            if (updatedList.Count >= 5) break;
                                        }
                                    }
                                }
                                channel.LogoUrl = string.Join(",", updatedList);
                                try { await Db.SaveChannelLogoAndPosAsync(channel, notifyUpdated: false).ConfigureAwait(false); } catch { }
                                break;
                            }
                        }
                    }

                    if (converted == null)
                    {
                        _failedSearchCooldown[cooldownKey] = DateTime.UtcNow.AddMinutes(15);
                    }
                }

                return (converted, monogram, bg);
            }
            catch
            {
                return (null, monogram, bg);
            }
        }

        public static string GenerateMonogram(string name)
        {
            string baseName = ChannelUtils.GetDisplayBaseName(name);
            if (string.IsNullOrWhiteSpace(baseName)) return "TV";

            var parts = baseName.Split(new[] { ' ', '-', '_', '.', '|', ':' }, StringSplitOptions.RemoveEmptyEntries)
                                .Select(p => new string(p.Where(char.IsLetterOrDigit).ToArray()))
                                .Where(p => !string.IsNullOrEmpty(p))
                                .ToList();

            if (parts.Count == 0) return "TV";
            if (parts.Count == 1)
            {
                return parts[0].Length <= 3 ? parts[0].ToUpperInvariant() : parts[0].Substring(0, 2).ToUpperInvariant();
            }
            if (parts.Count == 2)
            {
                return $"{parts[0][0]}{parts[1][0]}".ToUpperInvariant();
            }
            return $"{parts[0][0]}{parts[1][0]}{parts[2][0]}".ToUpperInvariant();
        }
    }
}
