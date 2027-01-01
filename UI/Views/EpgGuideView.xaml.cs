using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using StreamMesh.Core.Database;
using StreamMesh.Core.Media;
using StreamMesh.Core.Media.Iptv;
using StreamMesh.Core.Utils;
using StreamMesh.Models;
using StreamMesh.UI.ViewModels;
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

    internal sealed class EpgChannelEntry
    {
        public Channel Channel { get; init; } = null!;
        public string GroupName { get; init; } = "Genel";
        public bool HasEpgPrograms { get; set; }
        public bool ProgramsResolved { get; set; }
        public List<EpgProgram>? Programs { get; set; }
    }

    public partial class EpgGuideView : System.Windows.Controls.UserControl
    {
        private const int WindowMinutes = 180; // 3-hour window (6 x 30-min intervals)
        private const int PageSize = HomeViewModel.DefaultPageSize; // Match Library page size (48)
        private readonly DatabaseEngine _db = DatabaseEngine.Instance;

        private DateTime _windowStart;
        private double _timelineWidth = 960;
        private bool _hasLoadedOnce = false;
        private volatile bool _channelsDirty = true;
        private volatile bool _programsDirty = true;
        private bool _suppressGroupChanged = false;
        private int _loadVersion = 0;
        private Task? _activeLoadTask;

        private int _currentPage = 1;
        private int _totalPages = 1;
        private readonly DispatcherTimer _searchDebounceTimer;

        private List<Channel> _cachedTvChannels = new();
        private List<string> _cachedGroups = new();
        private List<EpgChannelEntry> _allEntries = new();
        private List<EpgChannelEntry> _filteredEntries = new();
        private List<EpgProgram> _cachedPrograms = new();
        private Dictionary<string, List<EpgProgram>> _byChannelIndex = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, List<EpgProgram>> _byNormKeyIndex = new(StringComparer.OrdinalIgnoreCase);

        public EpgGuideView()
        {
            InitializeComponent();
            ResetWindowToNow();

            _searchDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            _searchDebounceTimer.Tick += (s, e) =>
            {
                _searchDebounceTimer.Stop();
                _currentPage = 1;
                ApplyFilters();
            };

            this.Loaded += async (s, e) =>
            {
                DatabaseEngine.OnDatabaseUpdated -= OnExternalDatabaseUpdated;
                DatabaseEngine.OnDatabaseUpdated += OnExternalDatabaseUpdated;
                if (!_hasLoadedOnce || _channelsDirty || _programsDirty)
                {
                    await EnsureLoadedAsync();
                }
            };

            this.Unloaded += (s, e) =>
            {
                DatabaseEngine.OnDatabaseUpdated -= OnExternalDatabaseUpdated;
                _searchDebounceTimer.Stop();
            };
        }

        private void OnExternalDatabaseUpdated(object? sender, EventArgs e)
        {
            _channelsDirty = true;
            _programsDirty = true;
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
                if (_hasLoadedOnce && _filteredEntries.Count > 0)
                {
                    RenderCurrentPage();
                }
                else
                {
                    UpdateTimeRuler(DateTime.Now);
                }
            }
        }

        public Task EnsureLoadedAsync()
        {
            if (!_hasLoadedOnce || _channelsDirty || _programsDirty)
            {
                if (_activeLoadTask != null && !_activeLoadTask.IsCompleted)
                {
                    return _activeLoadTask;
                }
                _activeLoadTask = LoadGuideAsync(
                    forceReloadChannels: !_hasLoadedOnce || _channelsDirty,
                    forceReloadPrograms: !_hasLoadedOnce || _programsDirty,
                    bypassLibraryCache: false);
                return _activeLoadTask;
            }

            // Already loaded and fresh — just refresh time ruler/current page cleanly
            RenderCurrentPage();
            return Task.CompletedTask;
        }

        public async Task LoadGuideAsync(bool forceReloadChannels = true, bool forceReloadPrograms = true, bool bypassLibraryCache = false)
        {
            int version = Interlocked.Increment(ref _loadVersion);
            try
            {
                if (RefreshGuideBtn != null) RefreshGuideBtn.IsEnabled = false;
                if (!_hasLoadedOnce && GuideSubtitleText != null)
                {
                    GuideSubtitleText.Text = "Yükleniyor...";
                }

                DateTime start = _windowStart;
                DateTime end = start.AddMinutes(WindowMinutes);

                // Fetch channels (reusing Library snapshot when available) and EPG programs in parallel
                bool needChannels = forceReloadChannels || _cachedTvChannels.Count == 0 || _channelsDirty;
                bool needPrograms = forceReloadPrograms || _programsDirty;

                List<Channel>? liveChannels = null;
                List<string>? groups = null;
                if (needChannels)
                {
                    var cachedSnapshot = bypassLibraryCache ? null : MainWindow.Instance?.GetCachedLibraryChannels();
                    IReadOnlyList<Channel> sourceChannels = cachedSnapshot ?? await _db.GetLightweightChannelsAsync();

                    var (filteredLive, computedGroups) = await Task.Run(() =>
                    {
                        var live = new List<Channel>();
                        var groupSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        for (int i = 0; i < sourceChannels.Count; i++)
                        {
                            var c = sourceChannels[i];
                            if (!IsLiveTvChannel(c)) continue;
                            live.Add(c);
                            string g = string.IsNullOrWhiteSpace(c.GroupTitle) ? "Genel" : c.GroupTitle.Trim();
                            groupSet.Add(g);
                        }
                        var sortedGroups = groupSet.OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ToList();
                        return (live, sortedGroups);
                    });

                    if (version != _loadVersion) return;
                    liveChannels = filteredLive;
                    groups = computedGroups;
                }
                else
                {
                    liveChannels = _cachedTvChannels;
                    groups = _cachedGroups;
                }

                List<EpgProgram>? programs = null;
                if (needPrograms)
                {
                    programs = await _db.GetEpgProgramsInRangeAsync(start, end);
                    if (version != _loadVersion) return;
                }

                // Fast O(1) dictionary pre-screen off the UI thread; full MatchChannelPrograms runs lazily only for the 48 visible rows per page
                List<EpgChannelEntry> builtEntries;
                Dictionary<string, List<EpgProgram>> nextByChannel = _byChannelIndex;
                Dictionary<string, List<EpgProgram>> nextByNormKey = _byNormKeyIndex;
                List<EpgProgram> nextPrograms = _cachedPrograms;

                if (needChannels || needPrograms || _allEntries.Count == 0)
                {
                    var channelsForBuild = liveChannels;
                    var programsForBuild = needPrograms ? (programs ?? new List<EpgProgram>()) : _cachedPrograms;
                    bool rebuildIndex = needPrograms || (_byChannelIndex.Count == 0 && programsForBuild.Count > 0);

                    var (orderedEntries, builtByChannel, builtByNormKey) = await Task.Run(() =>
                    {
                        var byChannel = rebuildIndex
                            ? EpgService.BuildProgramIndex(programsForBuild)
                            : (ByChannel: _byChannelIndex, ByNormKey: _byNormKeyIndex);
                        bool hasAnyPrograms = programsForBuild.Count > 0;

                        var epgFavs = new List<EpgChannelEntry>();
                        var epgOthers = new List<EpgChannelEntry>();
                        var fallbackFavs = new List<EpgChannelEntry>();
                        var fallbackOthers = new List<EpgChannelEntry>();

                        for (int i = 0; i < channelsForBuild.Count; i++)
                        {
                            var ch = channelsForBuild[i];
                            string groupName = string.IsNullOrWhiteSpace(ch.GroupTitle) ? "Genel" : ch.GroupTitle.Trim();
                            bool likelyHasEpg = hasAnyPrograms && HasQuickEpgMatch(ch, byChannel.ByChannel);

                            var entry = new EpgChannelEntry
                            {
                                Channel = ch,
                                GroupName = groupName,
                                HasEpgPrograms = likelyHasEpg,
                                ProgramsResolved = !hasAnyPrograms,
                                Programs = null
                            };

                            if (likelyHasEpg)
                            {
                                if (ch.IsFavorite) epgFavs.Add(entry);
                                else epgOthers.Add(entry);
                            }
                            else
                            {
                                if (ch.IsFavorite) fallbackFavs.Add(entry);
                                else fallbackOthers.Add(entry);
                            }
                        }

                        var ordered = new List<EpgChannelEntry>(channelsForBuild.Count);
                        ordered.AddRange(epgFavs);
                        ordered.AddRange(epgOthers);
                        ordered.AddRange(fallbackFavs);
                        ordered.AddRange(fallbackOthers);
                        return (ordered, byChannel.ByChannel, byChannel.ByNormKey);
                    });

                    if (version != _loadVersion) return;
                    builtEntries = orderedEntries;
                    nextByChannel = builtByChannel;
                    nextByNormKey = builtByNormKey;
                    nextPrograms = programsForBuild;
                }
                else
                {
                    builtEntries = _allEntries;
                }

                _cachedTvChannels = liveChannels;
                _cachedGroups = groups;
                _cachedPrograms = nextPrograms;
                _byChannelIndex = nextByChannel;
                _byNormKeyIndex = nextByNormKey;
                _allEntries = builtEntries;
                _channelsDirty = false;
                _programsDirty = false;
                _hasLoadedOnce = true;

                if (needChannels)
                {
                    PopulateGroupCombo(_cachedGroups);
                }

                ApplyFilters();
            }
            catch (Exception ex)
            {
                LogService.LogError("[EpgGuideView] LoadGuideAsync error", ex);
            }
            finally
            {
                if (version == _loadVersion && RefreshGuideBtn != null)
                {
                    RefreshGuideBtn.IsEnabled = true;
                }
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

        private void PopulateGroupCombo(List<string> groups)
        {
            if (GroupFilterCombo == null) return;

            string? prevSelection = GroupFilterCombo.SelectedItem as string;
            var items = new List<string>(groups.Count + 1) { "Tüm Kategoriler" };
            items.AddRange(groups);

            _suppressGroupChanged = true;
            GroupFilterCombo.ItemsSource = items;
            if (!string.IsNullOrEmpty(prevSelection) && items.Contains(prevSelection))
                GroupFilterCombo.SelectedItem = prevSelection;
            else
                GroupFilterCombo.SelectedIndex = 0;
            _suppressGroupChanged = false;
        }

        private static bool HasQuickEpgMatch(Channel ch, Dictionary<string, List<EpgProgram>> byChannel)
        {
            if (byChannel.Count == 0 || ch == null) return false;
            if (!string.IsNullOrWhiteSpace(ch.EpgId))
            {
                if (ch.EpgId.IndexOf(',') >= 0)
                {
                    var parts = ch.EpgId.Split(',', StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < parts.Length; i++)
                    {
                        string id = parts[i].Trim();
                        if (id.Length > 0 && byChannel.ContainsKey(id)) return true;
                    }
                }
                else if (byChannel.ContainsKey(ch.EpgId.Trim()))
                {
                    return true;
                }
            }
            if (!string.IsNullOrWhiteSpace(ch.PrimaryName) && byChannel.ContainsKey(ch.PrimaryName.Trim()))
                return true;
            if (!string.IsNullOrWhiteSpace(ch.Name) && byChannel.ContainsKey(ch.Name.Trim()))
                return true;
            return false;
        }

        private void EnsureEntryProgramsResolved(EpgChannelEntry entry, DateTime start, DateTime end)
        {
            if (entry.ProgramsResolved) return;
            entry.ProgramsResolved = true;

            if (_byChannelIndex.Count == 0 && _byNormKeyIndex.Count == 0)
            {
                entry.Programs = null;
                entry.HasEpgPrograms = false;
                return;
            }

            var matched = EpgService.MatchChannelPrograms(entry.Channel, _byChannelIndex, _byNormKeyIndex);
            if (matched.Count > 0)
            {
                var distinct = matched
                    .Where(p => p.EndTime > start && p.StartTime < end)
                    .OrderBy(p => p.StartTime)
                    .GroupBy(p => p.StartTime)
                    .Select(g => g.First())
                    .ToList();
                if (distinct.Count > 0)
                {
                    entry.Programs = distinct;
                    entry.HasEpgPrograms = true;
                    return;
                }
            }

            entry.Programs = null;
            entry.HasEpgPrograms = false;
        }

        private void ApplyFilters()
        {
            if (EpgRowsList == null) return;

            string q = (GuideSearchBox?.Text ?? "").Trim();
            string? selectedGroup = GroupFilterCombo?.SelectedItem as string;
            bool filterByGroup = !string.IsNullOrEmpty(selectedGroup) && selectedGroup != "Tüm Kategoriler";
            bool hasQuery = !string.IsNullOrEmpty(q);

            if (!filterByGroup && !hasQuery)
            {
                _filteredEntries = _allEntries;
            }
            else
            {
                HashSet<string>? matchingProgramChannelNames = null;
                if (hasQuery && _cachedPrograms.Count > 0)
                {
                    matchingProgramChannelNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int p = 0; p < _cachedPrograms.Count; p++)
                    {
                        var prog = _cachedPrograms[p];
                        if (prog.Title?.Contains(q, StringComparison.OrdinalIgnoreCase) == true &&
                            !string.IsNullOrWhiteSpace(prog.ChannelName))
                        {
                            var names = EpgService.SplitEpgNames(prog.ChannelName);
                            for (int n = 0; n < names.Length; n++)
                            {
                                string nm = names[n].Trim();
                                if (nm.Length > 0) matchingProgramChannelNames.Add(nm);
                            }
                        }
                    }
                }

                var matched = new List<EpgChannelEntry>();
                for (int i = 0; i < _allEntries.Count; i++)
                {
                    var entry = _allEntries[i];
                    if (filterByGroup && !string.Equals(entry.GroupName, selectedGroup, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (hasQuery)
                    {
                        bool nameMatch = entry.Channel.PrimaryName?.Contains(q, StringComparison.OrdinalIgnoreCase) == true;
                        if (!nameMatch)
                        {
                            bool progMatch = false;
                            if (entry.Programs != null)
                            {
                                for (int p = 0; p < entry.Programs.Count; p++)
                                {
                                    if (entry.Programs[p].Title?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
                                    {
                                        progMatch = true;
                                        break;
                                    }
                                }
                            }
                            else if (matchingProgramChannelNames != null && matchingProgramChannelNames.Count > 0)
                            {
                                var ch = entry.Channel;
                                if ((!string.IsNullOrWhiteSpace(ch.EpgId) && matchingProgramChannelNames.Contains(ch.EpgId.Trim())) ||
                                    (!string.IsNullOrWhiteSpace(ch.PrimaryName) && matchingProgramChannelNames.Contains(ch.PrimaryName.Trim())) ||
                                    (!string.IsNullOrWhiteSpace(ch.Name) && matchingProgramChannelNames.Contains(ch.Name.Trim())))
                                {
                                    progMatch = true;
                                }
                            }
                            if (!progMatch) continue;
                        }
                    }

                    matched.Add(entry);
                }
                _filteredEntries = matched;
            }

            _totalPages = Math.Max(1, (int)Math.Ceiling(_filteredEntries.Count / (double)PageSize));
            _currentPage = Math.Clamp(_currentPage, 1, _totalPages);

            RenderCurrentPage();
        }

        private (bool ShowNow, double NowX, double PxPerMin) UpdateTimeRuler(DateTime now)
        {
            DateTime start = _windowStart;
            DateTime end = start.AddMinutes(WindowMinutes);
            double pxPerMin = _timelineWidth / WindowMinutes;

            var slots = new List<EpgTimeSlot>(WindowMinutes / 30);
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

            return (showNow, nowX, pxPerMin);
        }

        private void RenderCurrentPage()
        {
            if (EpgRowsList == null) return;

            DateTime start = _windowStart;
            DateTime end = start.AddMinutes(WindowMinutes);
            DateTime now = DateTime.Now;
            var (showNow, nowX, pxPerMin) = UpdateTimeRuler(now);

            int totalCount = _filteredEntries.Count;
            _totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)PageSize));
            _currentPage = Math.Clamp(_currentPage, 1, _totalPages);

            int skip = (_currentPage - 1) * PageSize;
            int take = Math.Min(PageSize, Math.Max(0, totalCount - skip));

            // Build WPF row & program tile objects ONLY for the visible page (48 channels)
            var displayedRows = new List<EpgGuideRow>(take);
            for (int i = 0; i < take; i++)
            {
                var entry = _filteredEntries[skip + i];
                EnsureEntryProgramsResolved(entry, start, end);
                var ch = entry.Channel;
                var tiles = new List<EpgGuideProgramTile>();

                if (entry.Programs != null && entry.Programs.Count > 0)
                {
                    for (int pIdx = 0; pIdx < entry.Programs.Count; pIdx++)
                    {
                        var p = entry.Programs[pIdx];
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

                if (tiles.Count == 0)
                {
                    tiles.Add(new EpgGuideProgramTile
                    {
                        Channel = ch,
                        IsFallbackLive = true,
                        IsLive = true,
                        Left = 2,
                        BlockWidth = Math.Max(180, _timelineWidth - 4)
                    });
                }

                displayedRows.Add(new EpgGuideRow
                {
                    Channel = ch,
                    HasEpgPrograms = entry.HasEpgPrograms,
                    TimelineWidth = _timelineWidth,
                    NowLineX = nowX,
                    ShowNowLine = showNow,
                    Programs = tiles
                });
            }

            EpgRowsList.ItemsSource = displayedRows;

            if (EmptyStatePanel != null)
            {
                EmptyStatePanel.Visibility = displayedRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            if (GuideSubtitleText != null)
            {
                int groupCount = Math.Max(0, _cachedGroups.Count);
                string countText = totalCount > 0
                    ? $"{skip + 1}–{skip + displayedRows.Count} / {totalCount} kanal"
                    : "0 kanal";
                GuideSubtitleText.Text = $"{groupCount} kategori — {countText}  •  {start:HH:mm} - {end:HH:mm}";
            }

            if (PageInfoText != null)
            {
                PageInfoText.Text = $"Sayfa {_currentPage} / {_totalPages}";
            }
            if (PrevPageBtn != null)
            {
                PrevPageBtn.IsEnabled = _currentPage > 1;
            }
            if (NextPageBtn != null)
            {
                NextPageBtn.IsEnabled = _currentPage < _totalPages;
            }
        }

        private void ScrollToTop()
        {
            if (EpgRowsList != null && EpgRowsList.Items.Count > 0)
            {
                EpgRowsList.ScrollIntoView(EpgRowsList.Items[0]);
            }
        }

        private void PrevPage_Click(object sender, RoutedEventArgs e)
        {
            if (_currentPage <= 1) return;
            _currentPage--;
            RenderCurrentPage();
            ScrollToTop();
        }

        private void NextPage_Click(object sender, RoutedEventArgs e)
        {
            if (_currentPage >= _totalPages) return;
            _currentPage++;
            RenderCurrentPage();
            ScrollToTop();
        }

        private void GuideSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_hasLoadedOnce) return;
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
        }

        private void GroupFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressGroupChanged) return;
            _currentPage = 1;
            ApplyFilters();
            ScrollToTop();
        }

        private async void Earlier_Click(object sender, RoutedEventArgs e)
        {
            _windowStart = _windowStart.AddHours(-2);
            await LoadGuideAsync(forceReloadChannels: false, forceReloadPrograms: true);
            ScrollToTop();
        }

        private async void Now_Click(object sender, RoutedEventArgs e)
        {
            ResetWindowToNow();
            await LoadGuideAsync(forceReloadChannels: false, forceReloadPrograms: true);
            ScrollToTop();
        }

        private async void Later_Click(object sender, RoutedEventArgs e)
        {
            _windowStart = _windowStart.AddHours(2);
            await LoadGuideAsync(forceReloadChannels: false, forceReloadPrograms: true);
            ScrollToTop();
        }

        private async void RefreshGuideBtn_Click(object sender, RoutedEventArgs e)
        {
            await LoadGuideAsync(forceReloadChannels: true, forceReloadPrograms: true, bypassLibraryCache: true);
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
