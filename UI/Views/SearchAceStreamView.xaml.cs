using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using StreamMesh.Core.Media;
using StreamMesh.Core.Media.Ace;
using StreamMesh.Core.Media.Web;
using StreamMesh.Models;
using StreamMesh.UI.Windows;
using UserControl = System.Windows.Controls.UserControl;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MessageBox = System.Windows.MessageBox;
using Button = System.Windows.Controls.Button;

namespace StreamMesh.UI.Views
{
    public partial class SearchAceStreamView : UserControl
    {
        private readonly GlobalSearchEngine _searchEngine = new GlobalSearchEngine();
        private CancellationTokenSource? _searchCts;

        public SearchAceStreamView()
        {
            InitializeComponent();
        }

        private async void Search_Click(object sender, RoutedEventArgs e)
        {
            await ExecuteSearchAsync();
        }

        private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                await ExecuteSearchAsync();
            }
        }

        private readonly StreamMesh.Core.Database.DatabaseEngine _db = StreamMesh.Core.Database.DatabaseEngine.Instance;

        private async Task ExecuteSearchAsync()
        {
            string query = TxtSearchQuery.Text.Trim();
            string filter = (CmbSourceFilter.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Tümü";

            if (string.IsNullOrWhiteSpace(query))
            {
                TxtResultCount.Text = "Lütfen aramak için bir kanal adı veya etiket ([DE], [TR], vb.) girin.";
                BtnAddAllToLibrary.Visibility = Visibility.Collapsed;
                return;
            }

            _searchCts?.Cancel();
            _searchCts?.Dispose();
            var cts = new CancellationTokenSource();
            _searchCts = cts;
            var token = cts.Token;

            SearchProgressBar.Visibility = Visibility.Visible;
            TxtResultCount.Text = "Sonuçlar taranıyor...";
            BtnAddAllToLibrary.Visibility = Visibility.Collapsed;

            try
            {
                var results = await _searchEngine.SearchGlobalAsync(query, filter, ct: token);
                if (token.IsCancellationRequested) return;

                // Kütüphanede zaten var olan kanalları tespit et ve butonlarını güncelle
                try
                {
                    var existingRawUrls = await _db.GetExistingStreamUrlsAsync();
                    var existingUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var existingAceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var rawUrl in existingRawUrls)
                    {
                        if (!string.IsNullOrWhiteSpace(rawUrl))
                        {
                            string trimmed = rawUrl.Trim();
                            existingUrls.Add(trimmed);
                            if (AceIdExtractor.IsAceStreamUrl(trimmed))
                            {
                                string aceId = AceIdExtractor.ExtractAceId(trimmed);
                                if (!string.IsNullOrWhiteSpace(aceId))
                                    existingAceIds.Add(aceId);
                            }
                        }
                    }

                    foreach (var res in results)
                    {
                        if (string.IsNullOrWhiteSpace(res.Url)) continue;
                        string resUrl = res.Url.Trim();
                        bool alreadyAdded = existingUrls.Contains(resUrl);
                        if (!alreadyAdded && AceIdExtractor.IsAceStreamUrl(resUrl))
                        {
                            string resAceId = AceIdExtractor.ExtractAceId(resUrl);
                            if (!string.IsNullOrWhiteSpace(resAceId) && existingAceIds.Contains(resAceId))
                                alreadyAdded = true;
                        }

                        if (alreadyAdded)
                        {
                            res.IsAdded = true;
                            res.AddButtonText = "✔ Eklendi";
                        }
                    }
                }
                catch { }

                if (token.IsCancellationRequested) return;

                ResultsList.ItemsSource = results;
                TxtResultCount.Text = $"{results.Count} sonuç bulundu.";

                if (results.Count > 0)
                {
                    int unaddedCount = results.Count(x => !x.IsAdded);
                    BtnAddAllToLibrary.Visibility = Visibility.Visible;
                    BtnAddAllToLibrary.IsEnabled = unaddedCount > 0;
                    BtnAddAllToLibrary.Content = unaddedCount > 0
                        ? $"➕ Tümünü Kütüphaneye Ekle ({results.Count} Kanal)"
                        : "✔ Tümü Zaten Kütüphanede";
                    BtnAddAllToLibrary.Background = unaddedCount > 0
                        ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(2, 132, 199))
                        : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129));
                }
                else
                {
                    BtnAddAllToLibrary.Visibility = Visibility.Collapsed;
                }
            }
            catch (OperationCanceledException)
            {
                // Yeni arama başlatıldığı için iptal edildi
            }
            catch (Exception ex)
            {
                TxtResultCount.Text = $"Arama sırasında hata: {ex.Message}";
                BtnAddAllToLibrary.Visibility = Visibility.Collapsed;
            }
            finally
            {
                if (ReferenceEquals(_searchCts, cts))
                {
                    SearchProgressBar.Visibility = Visibility.Collapsed;
                }
            }
        }

        private static Channel CreateChannelFromSearchResult(SearchResultItem item)
        {
            string sourceType = !string.IsNullOrWhiteSpace(item.SourceType)
                ? item.SourceType
                : (item.Source.Contains("AceStream") ? "ACESTREAM" : (item.Url.StartsWith("geil://", StringComparison.OrdinalIgnoreCase) ? "GEILTO" : "M3U"));

            return new Channel
            {
                Id = Guid.NewGuid().ToString(),
                Name = item.Name,
                Url = item.Url,
                SourceType = sourceType,
                GroupTitle = string.IsNullOrEmpty(item.GroupTitle) ? item.Source : item.GroupTitle,
                Category = string.IsNullOrEmpty(item.Category) ? "TV" : item.Category,
                LogoUrl = item.LogoUrl,
                BackdropUrl = item.BackdropUrl,
                Overview = item.Overview,
                ReleaseYear = item.ReleaseYear,
                ImdbRatingValue = item.Rating,
                ImdbId = item.ImdbId,
                EpgId = item.EpgId,
                Language = string.IsNullOrWhiteSpace(item.Language) ? "und" : item.Language,
                IsVerified = sourceType == "WEBSTREAM",
                PlaylistUrl = sourceType == "GEILTO" ? "geil://search" : (sourceType == "WEBSTREAM" ? "webstream://search" : "")
            };
        }

        private static async Task<Channel?> VerifyAndPrepareSearchChannelAsync(SearchResultItem item)
        {
            var ch = CreateChannelFromSearchResult(item);
            if (string.Equals(ch.SourceType, "WEBSTREAM", StringComparison.OrdinalIgnoreCase))
            {
                ch.IsVerified = true;
                return ch;
            }

            if (string.Equals(ch.SourceType, "GEILTO", StringComparison.OrdinalIgnoreCase))
            {
                if (GeilToService.TryParseGeilUrl(ch.Url, out var geilInfo))
                {
                    if (geilInfo.Kind == GeilUrlKind.Movie || geilInfo.Kind == GeilUrlKind.SeriesEpisode)
                    {
                        var verified = await GeilToService.Instance.GetVerifiedVodSourcesAsync(
                            geilInfo.MediaType,
                            geilInfo.TmdbId,
                            geilInfo.Kind == GeilUrlKind.SeriesEpisode ? geilInfo.Season : null,
                            geilInfo.Kind == GeilUrlKind.SeriesEpisode ? geilInfo.Episode : null,
                            maxToVerify: 5).ConfigureAwait(false);
                        if (verified.Count == 0) return null;

                        ch.Url = string.Join(",", verified.Take(4).Select(s =>
                            GeilToService.BuildVodSourceCandidateUrl(
                                s.EmbedUrl,
                                s.DisplayLabel,
                                s.PrimaryLanguage,
                                s.Quality,
                                geilInfo.MediaType,
                                geilInfo.TmdbId,
                                geilInfo.Kind == GeilUrlKind.SeriesEpisode ? geilInfo.Season : null,
                                geilInfo.Kind == GeilUrlKind.SeriesEpisode ? geilInfo.Episode : null)));
                        ch.IsVerified = true;
                        return ch;
                    }

                    var res = await GeilToService.Instance.ResolveGeilUrlAsync(ch.Url).ConfigureAwait(false);
                    if (!res.Success || string.IsNullOrWhiteSpace(res.Url)) return null;
                    var probe = await VideoSourceVerifier.VerifyPlayableMediaAsync(res.Url, res.Headers, 6500).ConfigureAwait(false);
                    if (!probe.IsPlayable) return null;
                    ch.IsVerified = true;
                    return ch;
                }
            }

            return ch;
        }

        private async void AddAllToLibrary_Click(object sender, RoutedEventArgs e)
        {
            if (ResultsList.ItemsSource is not IEnumerable<SearchResultItem> items) return;

            var unaddedList = items.Where(x => !x.IsAdded && !string.IsNullOrWhiteSpace(x.Url)).ToList();
            if (unaddedList.Count == 0)
            {
                MessageBox.Show("Listelenen tüm kanallar zaten kütüphanenizde ekli.", "Bilgi", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            BtnAddAllToLibrary.IsEnabled = false;
            BtnAddAllToLibrary.Content = "⏳ İçerikler Ekleniyor...";

            try
            {
                var channelsToAdd = new List<Channel>();
                int skippedDead = 0;

                foreach (var item in unaddedList)
                {
                    if (string.Equals(item.SourceType, "GEILTO", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(item.Category, "Dizi", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(item.TmdbId))
                    {
                        try
                        {
                            var episodes = await GeilToService.Instance.GetSeriesEpisodeChannelsAsync(item.TmdbId);
                            foreach (var ep in episodes.Take(10))
                            {
                                if (GeilToService.TryParseGeilUrl(ep.Url, out var epInfo))
                                {
                                    var verifiedEps = await GeilToService.Instance.GetVerifiedVodSourcesAsync("series", epInfo.TmdbId, epInfo.Season, epInfo.Episode, 4);
                                    if (verifiedEps.Count > 0)
                                    {
                                        ep.Url = string.Join(",", verifiedEps.Take(4).Select(s =>
                                            GeilToService.BuildVodSourceCandidateUrl(s.EmbedUrl, s.DisplayLabel, s.PrimaryLanguage, s.Quality, "series", epInfo.TmdbId, epInfo.Season, epInfo.Episode)));
                                        ep.IsVerified = true;
                                        channelsToAdd.Add(ep);
                                    }
                                    else skippedDead++;
                                }
                            }
                            continue;
                        }
                        catch { }
                    }

                    var verifiedCh = await VerifyAndPrepareSearchChannelAsync(item);
                    if (verifiedCh != null)
                        channelsToAdd.Add(verifiedCh);
                    else
                        skippedDead++;
                }

                if (channelsToAdd.Count == 0)
                {
                    BtnAddAllToLibrary.IsEnabled = true;
                    BtnAddAllToLibrary.Content = "➕ Tümünü Kütüphaneye Ekle";
                    TxtResultCount.Text = $"⚠️ Seçilen içeriklerin hiçbiri canlı video testinden geçemedi ({skippedDead} açılmayan).";
                    return;
                }

                await _db.SyncIncomingChannelsAsync(channelsToAdd);
                StreamMesh.Core.Database.DatabaseEngine.NotifyDatabaseUpdated();

                foreach (var item in unaddedList)
                {
                    item.IsAdded = true;
                    item.AddButtonText = "✔ Eklendi";
                }

                BtnAddAllToLibrary.Content = $"✔ Tümü Eklendi ({channelsToAdd.Count} Çalışan)";
                BtnAddAllToLibrary.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129));
                TxtResultCount.Text = skippedDead > 0
                    ? $"{channelsToAdd.Count} çalışan içerik kütüphaneye eklendi ({skippedDead} açılmayan elendi)."
                    : $"{channelsToAdd.Count} yeni çalışan içerik kütüphanenize eklendi!";
            }
            catch (Exception ex)
            {
                BtnAddAllToLibrary.IsEnabled = true;
                BtnAddAllToLibrary.Content = "➕ Tekrar Dene";
                MessageBox.Show($"Kanallar eklenirken hata: {ex.Message}", "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void PlayContentId_Click(object sender, RoutedEventArgs e)
        {
            string raw = TxtContentId.Text.Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                MessageBox.Show("Lütfen geçerli bir AceStream Content-ID veya linki girin.", "Uyarı", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string playUrl = raw;
            if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                playUrl = raw;
            }
            else if (raw.StartsWith("acestream://", StringComparison.OrdinalIgnoreCase))
            {
                playUrl = raw;
            }
            else
            {
                playUrl = $"acestream://{raw}";
            }

            var channel = new Channel
            {
                Name = $"AceStream P2P ({(raw.Length > 16 ? raw.Substring(0, 12) + "..." : raw)})",
                Url = playUrl,
                SourceType = "ACESTREAM",
                GroupTitle = "AceStream P2P",
                Category = "TV"
            };

            MainWindow.Instance?.LoadChannelToPlayer(channel);
        }

        private void PreviewResultItem_Click(object sender, RoutedEventArgs e)
        {
            PlayResultItem_Click(sender, e);
        }

        private async void PlayResultItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.CommandParameter is SearchResultItem item)
            {
                if (string.Equals(item.SourceType, "GEILTO", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(item.Category, "Dizi", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(item.TmdbId))
                {
                    btn.IsEnabled = false;
                    try
                    {
                        var episodes = await GeilToService.Instance.GetSeriesEpisodeChannelsAsync(item.TmdbId);
                        if (episodes.Count > 0)
                        {
                            var group = new SeriesGroup(item.Name, episodes);
                            MainWindow.Instance?.OpenVodDetails(group);
                            return;
                        }
                    }
                    catch { }
                    finally
                    {
                        btn.IsEnabled = true;
                    }
                }

                var channel = CreateChannelFromSearchResult(item);
                MainWindow.Instance?.LoadChannelToPlayer(channel);
            }
        }

        private async void AddToLibrary_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.CommandParameter is SearchResultItem item)
            {
                if (item.IsAdded) return;

                try
                {
                    if (string.Equals(item.SourceType, "GEILTO", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(item.Category, "Dizi", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(item.TmdbId))
                    {
                        item.AddButtonText = "⏳ Çalışan bölümler test ediliyor...";
                        var episodes = await GeilToService.Instance.GetSeriesEpisodeChannelsAsync(item.TmdbId);
                        var workingEps = new List<Channel>();
                        foreach (var ep in episodes.Take(12))
                        {
                            if (GeilToService.TryParseGeilUrl(ep.Url, out var epInfo))
                            {
                                var verifiedEps = await GeilToService.Instance.GetVerifiedVodSourcesAsync("series", epInfo.TmdbId, epInfo.Season, epInfo.Episode, 4);
                                if (verifiedEps.Count > 0)
                                {
                                    ep.Url = string.Join(",", verifiedEps.Take(4).Select(s =>
                                        GeilToService.BuildVodSourceCandidateUrl(s.EmbedUrl, s.DisplayLabel, s.PrimaryLanguage, s.Quality, "series", epInfo.TmdbId, epInfo.Season, epInfo.Episode)));
                                    ep.IsVerified = true;
                                    workingEps.Add(ep);
                                }
                            }
                        }

                        if (workingEps.Count > 0)
                        {
                            await _db.SyncIncomingChannelsAsync(workingEps);
                            StreamMesh.Core.Database.DatabaseEngine.NotifyDatabaseUpdated();
                            item.IsAdded = true;
                            item.AddButtonText = $"✔ {workingEps.Count} Çalışan Bölüm Eklendi";
                            return;
                        }

                        item.AddButtonText = "❌ Çalışan Yok";
                        MessageBox.Show("Bu dizinin test edilen bölümlerinde canlı çalışan Türkçe/Almanca video bulunamadı.", "Bilgi", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    item.AddButtonText = "⏳ Video test ediliyor...";
                    var channel = await VerifyAndPrepareSearchChannelAsync(item);
                    if (channel == null)
                    {
                        item.AddButtonText = "❌ Açılamadı";
                        MessageBox.Show($"'{item.Name}' için canlı video testi başarısız oldu, kütüphaneye eklenmedi.", "Çalışmayan Kaynak", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    var db = StreamMesh.Core.Database.DatabaseEngine.Instance;
                    await db.SaveChannelAsync(channel);

                    item.IsAdded = true;
                    item.AddButtonText = "✔ Eklendi";
                }
                catch (Exception ex)
                {
                    item.AddButtonText = "➕ Kütüphaneye Ekle";
                    MessageBox.Show($"Kütüphaneye eklenirken hata: {ex.Message}", "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private async void StartAceEngine_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                bool started = await _searchEngine.StartAceEngineAsync();
                if (started)
                {
                    MessageBox.Show("AceEngine P2P akış motoru başarıyla başlatıldı ve hazır.", "AceEngine", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    MessageBox.Show("AceEngine başlatılamadı. Sisteminizde AceStream kurulu olduğundan emin olun.", "AceEngine Uyarısı", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"AceEngine başlatılırken hata: {ex.Message}", "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
