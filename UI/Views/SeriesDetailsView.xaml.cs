using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using StreamMesh.Core.Database;
using StreamMesh.Core.Media;
using StreamMesh.Models;
using StreamMesh.UI.Windows;
using Button = System.Windows.Controls.Button;

namespace StreamMesh.UI.Views
{
    public class EpisodeCardItem
    {
        public Channel Episode { get; set; } = null!;
        public string EpisodeCode { get; set; } = "E1";
        public string EpisodeTitle { get; set; } = "";
        public bool IsHighlighted { get; set; }
    }

    public class SeasonTabItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        public int SeasonNumber { get; set; }
        public string Title => $"Sezon {SeasonNumber}";
        public List<EpisodeCardItem> Episodes { get; set; } = new();

        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public partial class SeriesDetailsView : System.Windows.Controls.UserControl, INotifyPropertyChanged
    {
        private readonly DatabaseEngine _db = DatabaseEngine.Instance;
        private readonly MetadataEngine _meta = new MetadataEngine();

        public SeriesGroup Series { get; }
        public ObservableCollection<string> CastList { get; } = new();
        public ObservableCollection<SeasonTabItem> Seasons { get; } = new();
        public ObservableCollection<EpisodeCardItem> DisplayedEpisodes { get; } = new();

        public bool HasCast => CastList.Count > 0;
        public bool HasRating => !string.IsNullOrWhiteSpace(Series?.ImdbRating) || !string.IsNullOrWhiteSpace(Series?.ImdbId);

        public string RatingDisplay => !string.IsNullOrWhiteSpace(Series?.ImdbRating)
            ? $"★ {Series.ImdbRating}/10"
            : (!string.IsNullOrWhiteSpace(Series?.ImdbId) ? $"IMDb {Series.ImdbId}" : "");

        public string SummaryStatsText => Series.SeasonCount > 0
            ? $"{Series.SeasonCount} Sezon · {Series.EpisodeCount} Bölüm"
            : $"{Series.EpisodeCount} Bölüm";

        public string OverviewText => !string.IsNullOrWhiteSpace(Series?.Overview)
            ? Series.Overview
            : "Bu dizi için özet bilgisi bulunmuyor. Sağ üstteki yenile butonunu kullanarak meta verileri güncelleyebilir veya bölümlerden birine tıklayarak hemen izleyebilirsiniz.";

        public bool IsFavorite => Series.IsFavorite || Series.Episodes.Any(e => e.IsFavorite);
        public string FavoriteButtonText => IsFavorite ? "★ Favorilerde" : "★ Favorilere Ekle";

        public bool IsSingleSeason => Seasons.Count <= 1;
        public bool HasMultipleSeasons => Seasons.Count > 1;
        public string SingleSeasonHeading => Seasons.Count == 1 ? Seasons[0].Title : "Bölümler";

        public SeriesDetailsView(SeriesGroup series)
        {
            InitializeComponent();
            Series = series;
            BuildSeasonTabs();
            ParseCast();
            DataContext = this;
            _ = LoadRealMetadataAsync();
        }

        private void BuildSeasonTabs()
        {
            Seasons.Clear();
            var grouped = Series.Episodes
                .GroupBy(e => e.SeasonNumber > 0 ? e.SeasonNumber : 1)
                .OrderBy(g => g.Key)
                .ToList();

            var nextResumeEp = Series.Episodes.FirstOrDefault(e => e.LastPositionMs > 0)
                               ?? Series.Episodes.FirstOrDefault(e => !e.IsWatched)
                               ?? Series.Episodes.FirstOrDefault();

            foreach (var grp in grouped)
            {
                int fallbackIndex = 1;
                var cards = grp
                    .OrderBy(e => e.EpisodeNumber > 0 ? e.EpisodeNumber : int.MaxValue)
                    .ThenBy(e => e.Name)
                    .Select(ep =>
                    {
                        int epNum = ep.EpisodeNumber > 0 ? ep.EpisodeNumber : fallbackIndex;
                        fallbackIndex++;
                        string clean = !string.IsNullOrWhiteSpace(ep.CleanName) ? ep.CleanName : ep.PrimaryName;
                        if (string.Equals(clean, Series.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            clean = ep.PrimaryName;
                        }
                        return new EpisodeCardItem
                        {
                            Episode = ep,
                            EpisodeCode = $"E{epNum}",
                            EpisodeTitle = clean,
                            IsHighlighted = nextResumeEp != null && ep.Id == nextResumeEp.Id
                        };
                    })
                    .ToList();

                Seasons.Add(new SeasonTabItem
                {
                    SeasonNumber = grp.Key,
                    Episodes = cards
                });
            }

            if (Seasons.Count > 0)
            {
                var targetSeason = nextResumeEp != null
                    ? Seasons.FirstOrDefault(s => s.Episodes.Any(x => x.Episode.Id == nextResumeEp.Id)) ?? Seasons[0]
                    : Seasons[0];
                SelectSeason(targetSeason);
            }

            OnPropertyChanged(nameof(IsSingleSeason));
            OnPropertyChanged(nameof(HasMultipleSeasons));
            OnPropertyChanged(nameof(SingleSeasonHeading));
        }

        private void SelectSeason(SeasonTabItem season)
        {
            foreach (var s in Seasons) s.IsSelected = ReferenceEquals(s, season);
            DisplayedEpisodes.Clear();
            foreach (var ep in season.Episodes) DisplayedEpisodes.Add(ep);
        }

        private void ParseCast()
        {
            CastList.Clear();
            if (!string.IsNullOrWhiteSpace(Series?.Cast))
            {
                foreach (var c in Series.Cast.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = c.Trim();
                    if (!string.IsNullOrEmpty(trimmed) && !CastList.Contains(trimmed))
                    {
                        CastList.Add(trimmed);
                    }
                }
            }
            OnPropertyChanged(nameof(HasCast));
        }

        private async System.Threading.Tasks.Task LoadRealMetadataAsync()
        {
            try
            {
                await _meta.EnrichChannelAsync(Series);
                Dispatcher.Invoke(() =>
                {
                    ParseCast();
                    OnPropertyChanged(nameof(OverviewText));
                    OnPropertyChanged(nameof(HasRating));
                    OnPropertyChanged(nameof(RatingDisplay));
                    OnPropertyChanged(nameof(Series));
                });
            }
            catch { }
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            MainWindow.Instance?.GoBackFromDetails();
        }

        private async void RefreshMetadata_Click(object sender, RoutedEventArgs e)
        {
            if (RefreshMetaBtn != null) RefreshMetaBtn.IsEnabled = false;
            try
            {
                await _meta.EnrichChannelAsync(Series);
                ParseCast();
                OnPropertyChanged(nameof(OverviewText));
                OnPropertyChanged(nameof(HasRating));
                OnPropertyChanged(nameof(RatingDisplay));
                OnPropertyChanged(nameof(Series));
            }
            finally
            {
                if (RefreshMetaBtn != null) RefreshMetaBtn.IsEnabled = true;
            }
        }

        private async void ToggleFavorite_Click(object sender, RoutedEventArgs e)
        {
            bool nextState = !IsFavorite;
            Series.IsFavorite = nextState;
            foreach (var ep in Series.Episodes)
            {
                ep.IsFavorite = nextState;
            }

            if (Series.Episodes.Count > 0)
            {
                await _db.SaveChannelsBatchAsync(Series.Episodes, clearFirst: false, notifyUpdated: true);
            }

            OnPropertyChanged(nameof(IsFavorite));
            OnPropertyChanged(nameof(FavoriteButtonText));
        }

        private void SeasonTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is SeasonTabItem season)
            {
                SelectSeason(season);
            }
        }

        private void EpisodeCard_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is EpisodeCardItem card)
            {
                MainWindow.Instance?.LoadChannelToPlayer(card.Episode);
            }
        }

        private void PlayEpisodeContext_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.MenuItem mi && mi.CommandParameter is EpisodeCardItem card)
            {
                MainWindow.Instance?.LoadChannelToPlayer(card.Episode);
            }
        }

        private async void ToggleWatchedContext_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.MenuItem mi && mi.CommandParameter is EpisodeCardItem card)
            {
                card.Episode.IsWatched = !card.Episode.IsWatched;
                await _db.SaveChannelAsync(card.Episode);
            }
        }

        private void EditEpisodeContext_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.MenuItem mi && mi.CommandParameter is EpisodeCardItem card)
            {
                var editWin = new EditChannelWindow(card.Episode);
                editWin.Owner = Window.GetWindow(this);
                editWin.ShowDialog();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
