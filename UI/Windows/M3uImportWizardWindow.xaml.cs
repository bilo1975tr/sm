using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using StreamMesh.Core.Media;
using StreamMesh.Core.Media.Ai;

namespace StreamMesh.UI.Windows
{
    public partial class M3uImportWizardWindow : Window
    {
        public M3uImportOptions Options { get; private set; } = new M3uImportOptions();

        private bool _updatingLangBoxes;

        public M3uImportWizardWindow(string sourceUrlOrPath, M3uPreScanSummary summary)
        {
            InitializeComponent();
            PopulateSummary(sourceUrlOrPath, summary);
        }

        private void PopulateSummary(string sourceUrlOrPath, M3uPreScanSummary summary)
        {
            SourceSummaryText.Text = sourceUrlOrPath;
            TotalCountBadge.Text = $"{summary.TotalEntries:N0} Girdi";

            string cats = summary.InferredCategoryCounts.Count > 0
                ? string.Join(", ", summary.InferredCategoryCounts.OrderByDescending(x => x.Value).Select(x => $"{x.Key}: {x.Value}"))
                : "Henüz örneklenemedi";

            string langs = summary.DetectedLanguageCounts.Count > 0
                ? string.Join(", ", summary.DetectedLanguageCounts.OrderByDescending(x => x.Value).Take(5).Select(x => $"{OfflineLanguageDetector.GetDisplayName(x.Key)} ({x.Value})"))
                : "Tespit edilemedi";

            PreScanInferredText.Text = $"Ön Tarama Tür Dağılımı: {cats}   |   Diller: {langs}";
            PreScanGroupsText.Text = summary.SampleGroups.Count > 0
                ? $"Örnek Gruplar: {string.Join(" • ", summary.SampleGroups)}"
                : (summary.SampleNames.Count > 0 ? $"Örnek Yayınlar: {string.Join(" • ", summary.SampleNames.Take(4))}" : "");

            // Pre-select suggested content type if clear consensus >=90%
            switch (summary.SuggestedContentType)
            {
                case "TV": RadioContentTv.IsChecked = true; break;
                case "Film": RadioContentFilm.IsChecked = true; break;
                case "Dizi": RadioContentDizi.IsChecked = true; break;
                case "Radyo": RadioContentRadyo.IsChecked = true; break;
                case "Kamera": RadioContentKamera.IsChecked = true; break;
                default: RadioContentMixed.IsChecked = true; break;
            }

            if (summary.IsSingleLanguageSuggested && !string.IsNullOrWhiteSpace(summary.SuggestedLanguageCode))
            {
                RadioLangSingle.IsChecked = true;
                SelectSingleComboByTag(summary.SuggestedLanguageCode);
            }
        }

        private void SelectSingleComboByTag(string isoCode)
        {
            for (int i = 0; i < SingleLangCombo.Items.Count; i++)
            {
                if (SingleLangCombo.Items[i] is System.Windows.Controls.ComboBoxItem item &&
                    string.Equals(item.Tag?.ToString(), isoCode, StringComparison.OrdinalIgnoreCase))
                {
                    SingleLangCombo.SelectedIndex = i;
                    return;
                }
            }
        }

        private void LangMode_Changed(object sender, RoutedEventArgs e)
        {
            if (MultiLangPanel == null || SingleLangCombo == null) return;
            bool isSingle = RadioLangSingle.IsChecked == true;
            MultiLangPanel.IsEnabled = !isSingle;
            MultiLangPanel.Opacity = isSingle ? 0.5 : 1.0;
            SingleLangCombo.IsEnabled = isSingle;
        }

        private void ChkLangAll_Checked(object sender, RoutedEventArgs e)
        {
            if (_updatingLangBoxes) return;
            _updatingLangBoxes = true;
            try
            {
                foreach (var cb in GetSpecificLangBoxes())
                {
                    cb.IsChecked = false;
                }
            }
            finally { _updatingLangBoxes = false; }
        }

        private void SpecificLang_Changed(object sender, RoutedEventArgs e)
        {
            if (_updatingLangBoxes) return;
            _updatingLangBoxes = true;
            try
            {
                bool anyChecked = GetSpecificLangBoxes().Any(cb => cb.IsChecked == true);
                ChkLangAll.IsChecked = !anyChecked;
            }
            finally { _updatingLangBoxes = false; }
        }

        private IEnumerable<System.Windows.Controls.CheckBox> GetSpecificLangBoxes()
        {
            return new[]
            {
                ChkLangTr, ChkLangDe, ChkLangEn, ChkLangFr, ChkLangEs, ChkLangRu, ChkLangAr, ChkLangAz
            };
        }

        private void Confirm_Click(object sender, RoutedEventArgs e)
        {
            string contentHint = "MIXED";
            if (RadioContentTv.IsChecked == true) contentHint = "TV";
            else if (RadioContentFilm.IsChecked == true) contentHint = "Film";
            else if (RadioContentDizi.IsChecked == true) contentHint = "Dizi";
            else if (RadioContentRadyo.IsChecked == true) contentHint = "Radyo";
            else if (RadioContentKamera.IsChecked == true) contentHint = "Kamera";

            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string langMode = RadioLangSingle.IsChecked == true ? "SINGLE_LANGUAGE" : "AUTO_MIXED";
            string singleIso = "tr";

            if (langMode == "SINGLE_LANGUAGE")
            {
                if (SingleLangCombo.SelectedItem is System.Windows.Controls.ComboBoxItem cbi && cbi.Tag != null)
                {
                    singleIso = cbi.Tag.ToString() ?? "tr";
                }
            }
            else if (ChkLangAll.IsChecked != true)
            {
                foreach (var cb in GetSpecificLangBoxes())
                {
                    if (cb.IsChecked == true && cb.Tag != null)
                    {
                        allowed.Add(cb.Tag.ToString()!);
                    }
                }
            }

            Options = new M3uImportOptions
            {
                ContentTypeHint = contentHint,
                LanguageMode = langMode,
                SingleLanguageCode = singleIso,
                AllowedLanguages = allowed,
                ExcludeUnknownLanguage = ChkExcludeUnd.IsChecked == true,
                EnrichWithIptvOrg = ChkUseIptvOrg.IsChecked == true,
                GroupMultiEpisodeSeries = ChkGroupSeries.IsChecked == true
            };

            DialogResult = true;
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
