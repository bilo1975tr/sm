using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using StreamMesh.Core.Database;
using StreamMesh.Core.Media;
using StreamMesh.Models;
using StreamMesh.UI.Windows;

namespace StreamMesh.UI.Views
{
    public partial class MediaDetailsView : System.Windows.Controls.UserControl, INotifyPropertyChanged
    {
        private readonly DatabaseEngine _db = DatabaseEngine.Instance;
        private readonly MetadataEngine _meta = new MetadataEngine();

        public Channel Media { get; }
        public ObservableCollection<string> CastList { get; } = new();

        public bool HasCast => CastList.Count > 0;
        public bool HasRating => !string.IsNullOrWhiteSpace(Media?.ImdbRating) || !string.IsNullOrWhiteSpace(Media?.ImdbId);

        public string RatingDisplay => !string.IsNullOrWhiteSpace(Media?.ImdbRating)
            ? $"★ {Media.ImdbRating}/10"
            : (!string.IsNullOrWhiteSpace(Media?.ImdbId) ? $"IMDb {Media.ImdbId}" : "");

        public string HeroImageUrl => !string.IsNullOrWhiteSpace(Media?.BackdropUrl) ? Media.BackdropUrl : (Media?.PrimaryLogoUrl ?? "");
        public string OverviewText => !string.IsNullOrWhiteSpace(Media?.Overview)
            ? Media.Overview
            : "Bu içerik için açıklama henüz yüklenmedi. Sağ üstteki yenile butonunu deneyebilir veya doğrudan izlemeye başlayabilirsiniz.";

        public string PlayButtonText => Media.HasResumePosition ? "⏯ İzlemeye Devam Et" : "▶ Şimdi İzle";
        public string FavoriteButtonText => Media.IsFavorite ? "★ Favorilerde" : "★ Favorilere Ekle";

        public MediaDetailsView(Channel media)
        {
            InitializeComponent();
            Media = media;
            ParseCast();
            DataContext = this;
            _ = LoadRealMetadataAsync();
        }

        private void ParseCast()
        {
            CastList.Clear();
            if (!string.IsNullOrWhiteSpace(Media?.Cast))
            {
                foreach (var c in Media.Cast.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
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
                await _meta.EnrichChannelAsync(Media);
                Dispatcher.Invoke(() =>
                {
                    ParseCast();
                    OnPropertyChanged(nameof(HeroImageUrl));
                    OnPropertyChanged(nameof(OverviewText));
                    OnPropertyChanged(nameof(HasRating));
                    OnPropertyChanged(nameof(RatingDisplay));
                    OnPropertyChanged(nameof(Media));
                });
            }
            catch { }
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            MainWindow.Instance?.GoBackFromDetails();
        }

        private void PlayMain_Click(object sender, RoutedEventArgs e)
        {
            MainWindow.Instance?.LoadChannelToPlayer(Media);
        }

        private void PlayTrailer_Click(object sender, RoutedEventArgs e)
        {
            string query = Media?.PrimaryName ?? Media?.Name ?? "";
            if (!string.IsNullOrEmpty(query))
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = $"https://www.youtube.com/results?search_query={Uri.EscapeDataString(query)}+fragman",
                        UseShellExecute = true
                    });
                }
                catch { }
            }
        }

        private void EditMedia_Click(object sender, RoutedEventArgs e)
        {
            var editWin = new EditChannelWindow(Media);
            editWin.Owner = Window.GetWindow(this);
            editWin.ShowDialog();
            OnPropertyChanged(nameof(Media));
        }

        private async void RefreshMetadata_Click(object sender, RoutedEventArgs e)
        {
            if (RefreshMetaBtn != null) RefreshMetaBtn.IsEnabled = false;
            try
            {
                await _meta.EnrichChannelAsync(Media);
                ParseCast();
                OnPropertyChanged(nameof(HeroImageUrl));
                OnPropertyChanged(nameof(OverviewText));
                OnPropertyChanged(nameof(HasRating));
                OnPropertyChanged(nameof(RatingDisplay));
                OnPropertyChanged(nameof(Media));
            }
            finally
            {
                if (RefreshMetaBtn != null) RefreshMetaBtn.IsEnabled = true;
            }
        }

        private async void ToggleFavorite_Click(object sender, RoutedEventArgs e)
        {
            Media.IsFavorite = !Media.IsFavorite;
            await _db.SaveChannelAsync(Media);
            OnPropertyChanged(nameof(FavoriteButtonText));
            OnPropertyChanged(nameof(Media));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
