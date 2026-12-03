using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using StreamMesh.Core.Database;
using StreamMesh.Core.Media;
using StreamMesh.Core.Media.Iptv;
using StreamMesh.Core.Utils;
using StreamMesh.Models;
using StreamMesh.UI.Windows;
using Button = System.Windows.Controls.Button;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace StreamMesh.UI.Views
{
    public class EpgTimeSlot
    {
        public string Label { get; set; } = "";
        public double Left { get; set; }
        public double Width { get; set; }
    }

    public class EpgGuideProgramTile
    {
        public Channel Channel { get; set; } = null!;
        public EpgProgram? Program { get; set; }
        public bool IsFallbackLive { get; set; }
        public bool IsLive { get; set; }
        public bool IsPast { get; set; }
        public bool CanCatchup { get; set; }
        public double Left { get; set; }
        public double BlockWidth { get; set; }

        public string Title => IsFallbackLive
            ? (string.IsNullOrWhiteSpace(Channel?.CurrentEpgTitle) || Channel.CurrentEpgTitle == "Yükleniyor..." ? "Canlı Yayın" : Channel.CurrentEpgTitle)
            : (Program?.Title ?? "Program");

        public string Subtitle => IsFallbackLive
            ? "EPG verisi yok — İzlemek için tıklayın"
            : $"{Program!.StartTime:HH:mm} - {Program.EndTime:HH:mm}";

        public bool ShowBadge => (IsLive || CanCatchup) && BlockWidth >= 115;
        public string BadgeText => IsLive ? "CANLI" : "TEKRAR";

        public Brush BadgeBackground => IsLive ? BrushLiveBadge : BrushCatchupBadge;

        public string TooltipText => IsFallbackLive
            ? $"{Channel?.PrimaryName}\nCanlı yayını açmak için tıklayın"
            : $"{Program!.Title}\n{Program.StartTime:HH:mm} - {Program.EndTime:HH:mm}" +
              (CanCatchup ? "\n[Catch-up / Geri Sar İzle destekli]" : "") +
              (string.IsNullOrWhiteSpace(Program.Description) ? "" : $"\n\n{Program.Description}");

        public Brush CardBackground => IsLive
            ? BrushLiveBg
            : (CanCatchup ? BrushCatchupBg : (IsPast ? BrushPastBg : BrushStandardBg));

        public Brush CardBorder => IsLive
            ? BrushLiveBorder
            : (CanCatchup ? BrushCatchupBorder : BrushStandardBorder);

        private static Brush FreezeBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private static readonly Brush BrushStandardBg = FreezeBrush(0x1D, 0x24, 0x33);
        private static readonly Brush BrushStandardBorder = FreezeBrush(0x2B, 0x35, 0x4A);
        private static readonly Brush BrushLiveBg = FreezeBrush(0x1E, 0x2B, 0x45);
        private static readonly Brush BrushLiveBorder = FreezeBrush(0x3B, 0x82, 0xF6);
        private static readonly Brush BrushCatchupBg = FreezeBrush(0x16, 0x2C, 0x2F);
        private static readonly Brush BrushCatchupBorder = FreezeBrush(0x14, 0xB8, 0xA6);
        private static readonly Brush BrushPastBg = FreezeBrush(0x15, 0x1A, 0x25);
        private static readonly Brush BrushLiveBadge = FreezeBrush(0x25, 0x63, 0xEB);
        private static readonly Brush BrushCatchupBadge = FreezeBrush(0x0D, 0x94, 0x88);
    }

    public class EpgGuideRow
    {
        public Channel Channel { get; set; } = null!;
        public bool HasEpgPrograms { get; set; }
        public double TimelineWidth { get; set; }
        public double NowLineX { get; set; }
        public bool ShowNowLine { get; set; }
        public List<EpgGuideProgramTile> Programs { get; set; } = new();
    }

    public partial class EpgGuideView : System.Windows.Controls.UserControl
    {
        private const int WindowMinutes = 180; // 3-hour window (6 x 30-min intervals)
        private readonly DatabaseEngine _db = DatabaseEngine.Instance;

        private DateTime _windowStart;
        private double _timelineWidth = 960;
        private bool _loadedOnce = false;
        private bool _suppressGroupChanged = false;

        private List<Channel> _cachedTvChannels = new();
        private List<EpgProgram> _cachedPrograms = new();
        private List<EpgGuideRow> _allRows = new();

        public EpgGuideView()
        {
            InitializeComponent();
            ResetWindowToNow();

            this.Loaded += async (s, e) =>
            {
                if (!_loadedOnce)
                {
                    _loadedOnce = true;
                    await LoadGuideAsync();
                }
            };
        }

        private void ResetWindowToNow()
        {
            DateTime now = DateTime.Now;
            int snappedMinute = now.Minute >= 30 ? 30 : 0;
            _windowStart = new DateTime(now.Year, now.Month, now.Day, now.Hour, snappedMinute, 0);
        }

        private void TimelineHeaderHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double newWidth = Math.Max(780, e.NewSize.Width - 6);
            if (Math.Abs(newWidth - _timelineWidth) > 8)
            {
                _timelineWidth = newWidth;
                RebuildTimelineRows();
            }
        }

        public async Task LoadGuideAsync()
        {
            try
            {
                if (RefreshGuideBtn != null) RefreshGuideBtn.IsEnabled = false;

                DateTime start = _windowStart;
                DateTime end = start.AddMinutes(WindowMinutes);

                var channelsTask = _db.GetAllChannelsAsync();
                var programsTask = _db.GetEpgProgramsInRangeAsync(start, end);
                await Task.WhenAll(channelsTask, programsTask);

                _cachedTvChannels = (await channelsTask)
                    .Where(c => IsLiveTvChannel(c))
                    .ToList();
                _cachedPrograms = await programsTask;

                PopulateGroupCombo();
                RebuildTimelineRows();
            }
            catch (Exception ex)
            {
                LogService.LogError("[EpgGuideView] LoadGuideAsync error", ex);
            }
            finally
            {
                if (RefreshGuideBtn != null) RefreshGuideBtn.IsEnabled = true;
            }
        }

        private static bool IsLiveTvChannel(Channel c)
        {
            if (c is SeriesGroup) return false;
            if (string.IsNullOrWhiteSpace(c.Category)) return true;
            string cat = c.Category.Trim().ToLowerInvariant();
            if (cat.Contains("film") || cat.Contains("movie") || cat == "vod" ||
                cat.Contains("dizi") || cat.Contains("series") ||
                cat.Contains("radyo") || cat.Contains("radio"))
            {
                return false;
            }
            return true;
        }

        private void PopulateGroupCombo()
        {
            if (GroupFilterCombo == null) return;

            string? prevSelection = GroupFilterCombo.SelectedItem as string;
            var groups = _cachedTvChannels
                .Select(c => string.IsNullOrWhiteSpace(c.GroupTitle) ? "Genel" : c.GroupTitle.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g)
                .ToList();

            var items = new List<string> { "Tüm Kategoriler" };
            items.AddRange(groups);

            _suppressGroupChanged = true;
            GroupFilterCombo.ItemsSource = items;
            if (!string.IsNullOrEmpty(prevSelection) && items.Contains(prevSelection))
                GroupFilterCombo.SelectedItem = prevSelection;
            else
                GroupFilterCombo.SelectedIndex = 0;
            _suppressGroupChanged = false;
        }

        private void RebuildTimelineRows()
        {
            DateTime start = _windowStart;
            DateTime end = start.AddMinutes(WindowMinutes);
            DateTime now = DateTime.Now;
            double pxPerMin = _timelineWidth / WindowMinutes;

            // 1. Update 30-min Time Ruler Slots
            var slots = new List<EpgTimeSlot>();
            double slotWidth = 30 * pxPerMin;
            for (int m = 0; m < WindowMinutes; m += 30)
            {
                DateTime tick = start.AddMinutes(m);
                slots.Add(new EpgTimeSlot
                {
                    Label = tick.ToString("HH:mm"),
                    Left = m * pxPerMin,
                    Width = slotWidth
                });
            }
            if (TimeSlotsItems != null) TimeSlotsItems.ItemsSource = slots;

            bool showNow = now >= start && now <= end;
            double nowX = showNow ? (now - start).TotalMinutes * pxPerMin : 0;

            if (NowRulerMarker != null)
            {
                NowRulerMarker.Visibility = showNow ? Visibility.Visible : Visibility.Collapsed;
                Canvas.SetLeft(NowRulerMarker, nowX);
            }

            // 2. Index EPG programs by normalized channel name
            var progLookup = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in _cachedPrograms)
            {
                string key = ChannelUtils.NormalizeForMatch(p.ChannelName);
                if (string.IsNullOrEmpty(key)) continue;
                if (!progLookup.TryGetValue(key, out var list))
                {
                    list = new List<EpgProgram>();
                    progLookup[key] = list;
                }
                list.Add(p);
            }

            // 3. Build channel rows (channels with EPG first, then fallback live channels up to 250 total)
            var epgRows = new List<EpgGuideRow>();
            var fallbackRows = new List<EpgGuideRow>();

            foreach (var ch in _cachedTvChannels)
            {
                var matched = new List<EpgProgram>();
                foreach (var idCandidate in ch.GetEpgIdList())
                {
                    string k = ChannelUtils.NormalizeForMatch(idCandidate);
                    if (!string.IsNullOrEmpty(k) && progLookup.TryGetValue(k, out var list))
                    {
                        matched.AddRange(list);
                    }
                }

                if (matched.Count == 0)
                {
                    string nameKey = ChannelUtils.NormalizeForMatch(ch.CleanName ?? ch.PrimaryName);
                    if (!string.IsNullOrEmpty(nameKey) && progLookup.TryGetValue(nameKey, out var list))
                    {
                        matched.AddRange(list);
                    }
                }

                var tiles = new List<EpgGuideProgramTile>();
                if (matched.Count > 0)
                {
                    var distinctPrograms = matched
                        .Where(p => p.EndTime > start && p.StartTime < end)
                        .OrderBy(p => p.StartTime)
                        .GroupBy(p => p.StartTime)
                        .Select(g => g.First())
                        .ToList();

                    foreach (var p in distinctPrograms)
                    {
                        DateTime clampedStart = p.StartTime < start ? start : p.StartTime;
                        DateTime clampedEnd = p.EndTime > end ? end : p.EndTime;
                        double durationMin = (clampedEnd - clampedStart).TotalMinutes;
                        if (durationMin <= 1) continue;

                        double left = (clampedStart - start).TotalMinutes * pxPerMin + 2;
                        double width = Math.Max(28, durationMin * pxPerMin - 4);
                        bool isLive = now >= p.StartTime && now <= p.EndTime;
                        bool isPast = p.EndTime < now;

                        tiles.Add(new EpgGuideProgramTile
                        {
                            Channel = ch,
                            Program = p,
                            IsLive = isLive,
                            IsPast = isPast,
                            CanCatchup = isPast && XtreamCatchupHelper.CanCatchup(ch, p),
                            Left = left,
                            BlockWidth = width
                        });
                    }
                }

                if (tiles.Count > 0)
                {
                    epgRows.Add(new EpgGuideRow
                    {
                        Channel = ch,
                        HasEpgPrograms = true,
                        TimelineWidth = _timelineWidth,
                        NowLineX = nowX,
                        ShowNowLine = showNow,
                        Programs = tiles
                    });
                }
                else
                {
                    fallbackRows.Add(new EpgGuideRow
                    {
                        Channel = ch,
                        HasEpgPrograms = false,
                        TimelineWidth = _timelineWidth,
                        NowLineX = nowX,
                        ShowNowLine = showNow,
                        Programs = new List<EpgGuideProgramTile>
                        {
                            new EpgGuideProgramTile
                            {
                                Channel = ch,
                                IsFallbackLive = true,
                                IsLive = true,
                                Left = 2,
                                BlockWidth = Math.Max(180, _timelineWidth - 4)
                            }
                        }
                    });
                }
            }

            _allRows = epgRows.Concat(fallbackRows).ToList();
            ApplyFilters();
        }

        private void ApplyFilters()
        {
            if (EpgRowsList == null) return;

            string q = (GuideSearchBox?.Text ?? "").Trim().ToLowerInvariant();
            string? selectedGroup = GroupFilterCombo?.SelectedItem as string;
            bool filterByGroup = !string.IsNullOrEmpty(selectedGroup) && selectedGroup != "Tüm Kategoriler";

            IEnumerable<EpgGuideRow> query = _allRows;

            if (filterByGroup)
            {
                query = query.Where(r =>
                {
                    string g = string.IsNullOrWhiteSpace(r.Channel.GroupTitle) ? "Genel" : r.Channel.GroupTitle.Trim();
                    return string.Equals(g, selectedGroup, StringComparison.OrdinalIgnoreCase);
                });
            }

            if (!string.IsNullOrEmpty(q))
            {
                query = query.Where(r =>
                    (r.Channel.PrimaryName?.ToLowerInvariant().Contains(q) == true) ||
                    r.Programs.Any(p => p.Title.ToLowerInvariant().Contains(q)));
            }

            var allMatched = query.ToList();
            var displayed = allMatched.Take(250).ToList();
            EpgRowsList.ItemsSource = displayed;

            if (EmptyStatePanel != null)
            {
                EmptyStatePanel.Visibility = displayed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            if (GuideSubtitleText != null)
            {
                int groupCount = Math.Max(0, (GroupFilterCombo?.Items.Count ?? 1) - 1);
                DateTime end = _windowStart.AddMinutes(WindowMinutes);
                string countText = allMatched.Count > displayed.Count
                    ? $"{displayed.Count} / {allMatched.Count} kanal"
                    : $"{displayed.Count} kanal";
                GuideSubtitleText.Text = $"{groupCount} kategori — {countText}  •  {_windowStart:HH:mm} - {end:HH:mm}";
            }
        }

        private void GuideSearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilters();

        private void GroupFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_suppressGroupChanged) ApplyFilters();
        }

        private async void Earlier_Click(object sender, RoutedEventArgs e)
        {
            _windowStart = _windowStart.AddHours(-2);
            await LoadGuideAsync();
        }

        private async void Now_Click(object sender, RoutedEventArgs e)
        {
            ResetWindowToNow();
            await LoadGuideAsync();
        }

        private async void Later_Click(object sender, RoutedEventArgs e)
        {
            _windowStart = _windowStart.AddHours(2);
            await LoadGuideAsync();
        }

        private async void RefreshGuideBtn_Click(object sender, RoutedEventArgs e)
        {
            await LoadGuideAsync();
        }

        private void ChannelHeader_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is Channel ch)
            {
                MainWindow.Instance?.LoadChannelToPlayer(ch);
            }
        }

        private void ProgramTile_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is EpgGuideProgramTile tile)
            {
                if (tile.IsPast && tile.Program != null)
                {
                    if (tile.CanCatchup)
                    {
                        MainWindow.Instance?.PlayCatchup(tile.Channel, tile.Program);
                    }
                    else
                    {
                        System.Windows.MessageBox.Show(
                            "Bu kanalın sağlayıcısı geçmiş yayın (Catch-up / Timeshift) desteği sunmuyor.",
                            "Geçmiş Yayın",
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                    }
                    return;
                }

                MainWindow.Instance?.LoadChannelToPlayer(tile.Channel);
            }
        }
    }
}
