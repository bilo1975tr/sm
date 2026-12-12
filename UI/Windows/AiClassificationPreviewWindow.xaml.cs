using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using StreamMesh.Core.Database;
using StreamMesh.Core.Media.Ai;

namespace StreamMesh.UI.Windows
{
    public partial class AiClassificationPreviewWindow : Window
    {
        private readonly ClassificationAnalysisReport _report;
        private List<ChannelClassificationChange> _filtered = new();

        public int AppliedUpdatedCount { get; private set; }
        public int AppliedDeletedCount { get; private set; }

        public AiClassificationPreviewWindow(ClassificationAnalysisReport report)
        {
            InitializeComponent();
            _report = report ?? new ClassificationAnalysisReport();
            BindReportStats();
            ApplyFilter();
            BtnRollback.IsEnabled = DatabaseEngine.Instance.HasAnyClassificationBackup();
        }

        private void BindReportStats()
        {
            StatTotalText.Text = _report.TotalScanned.ToString("N0");
            StatFilmToSeriesText.Text = _report.FilmToSeriesCount.ToString("N0");
            StatLangResolvedText.Text = _report.LanguageResolvedCount.ToString("N0");
            StatCameraText.Text = _report.ToCameraCount.ToString("N0");
            StatRadioText.Text = _report.ToRadioCount.ToString("N0");
            StatRemoveUndText.Text = _report.UnknownToRemoveCount.ToString("N0");
            StatIptvOrgText.Text = _report.IptvOrgMatchedCount.ToString("N0");

            HeaderSubtitleText.Text = _report.Changes.Count == 0
                ? "Harika! Kütüphanenizde düzeltilecek veya temizlenecek sorunlu kayıt bulunamadı."
                : $"Toplam {_report.Changes.Count:N0} iyileştirme / temizlik önerisi hazırlandı. Onayladığınız satırlar uygulanacaktır.";

            UpdateApplyButtonCount();
        }

        private void FilterChanged(object sender, EventArgs e)
        {
            if (_report == null || FilterCombo == null || SearchBox == null) return;
            ApplyFilter();
        }

        private void ApplyFilter()
        {
            string mode = "ALL";
            if (FilterCombo.SelectedItem is System.Windows.Controls.ComboBoxItem cbi && cbi.Tag != null)
            {
                mode = cbi.Tag.ToString() ?? "ALL";
            }

            string q = (SearchBox.Text ?? "").Trim().ToLowerInvariant();

            IEnumerable<ChannelClassificationChange> seq = _report.Changes;
            seq = mode switch
            {
                "CAT" => seq.Where(c => !c.IsMarkedForRemoval && c.CategoryChanged),
                "LANG" => seq.Where(c => !c.IsMarkedForRemoval && c.LanguageChanged),
                "CAMRAD" => seq.Where(c => !c.IsMarkedForRemoval && (c.NewCategory == "Kamera" || c.NewCategory == "Radyo")),
                "GROUP" => seq.Where(c => !c.IsMarkedForRemoval && c.GroupChanged),
                "REMOVE" => seq.Where(c => c.IsMarkedForRemoval),
                _ => seq
            };

            if (!string.IsNullOrEmpty(q))
            {
                seq = seq.Where(c =>
                    c.ChannelName.ToLowerInvariant().Contains(q) ||
                    c.OldGroupTitle.ToLowerInvariant().Contains(q) ||
                    c.NewGroupTitle.ToLowerInvariant().Contains(q) ||
                    c.DecisionSource.ToLowerInvariant().Contains(q) ||
                    c.SummaryDetail.ToLowerInvariant().Contains(q));
            }

            _filtered = seq.ToList();
            ChangesListView.ItemsSource = _filtered;
            VisibleCountText.Text = $"{_filtered.Count:N0} / {_report.Changes.Count:N0} öneri gösteriliyor";
        }

        private void UpdateApplyButtonCount()
        {
            int selectedCount = _report.Changes.Count(c => c.IsSelected);
            BtnApply.Content = $"Seçilenleri Uygula ({selectedCount:N0})";
            BtnApply.IsEnabled = selectedCount > 0;
        }

        private void RowCheck_Changed(object sender, RoutedEventArgs e)
        {
            UpdateApplyButtonCount();
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var c in _filtered) c.IsSelected = true;
            ChangesListView.Items.Refresh();
            UpdateApplyButtonCount();
        }

        private void DeselectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var c in _filtered) c.IsSelected = false;
            ChangesListView.Items.Refresh();
            UpdateApplyButtonCount();
        }

        private async void Rollback_Click(object sender, RoutedEventArgs e)
        {
            if (System.Windows.MessageBox.Show(
                    "Son uygulanan Yapay Zekâ sınıflandırma ve temizlik işlemi geri alınsın mı? Önceki tüm kanallar, kategoriler ve diller yedeğinden geri yüklenecektir.",
                    "Son İşlemi Geri Al (Rollback)",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            BtnRollback.IsEnabled = false;
            int restored = await DatabaseEngine.Instance.RollbackLastClassificationBatchAsync();
            System.Windows.MessageBox.Show(
                $"{restored:N0} kayıt başarıyla geri yüklendi.",
                "Geri Alma Tamamlandı",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            DialogResult = true;
            Close();
        }

        private async void Apply_Click(object sender, RoutedEventArgs e)
        {
            BtnApply.IsEnabled = false;
            BtnApply.Content = "Uygulanıyor...";

            try
            {
                var (upd, del) = await MediaIntelligenceEngine.Instance.ApplyChangesAsync(_report.Changes);
                AppliedUpdatedCount = upd;
                AppliedDeletedCount = del;

                System.Windows.MessageBox.Show(
                    $"Değişiklikler başarıyla uygulandı.\n\n• Güncellenen kanal: {upd:N0}\n• Temizlenen (und/filtre dışı): {del:N0}\n\nİsterseniz 'Son İşlemi Geri Al (Rollback)' ile eski haline dönebilirsiniz.",
                    "Birleşik Medya Zekâsı",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);

                DialogResult = true;
                Close();
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Değişiklikler uygulanırken hata oluştu: {ex.Message}", "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
                BtnApply.IsEnabled = true;
                UpdateApplyButtonCount();
            }
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
