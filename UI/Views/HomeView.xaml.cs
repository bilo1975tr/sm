using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using StreamMesh.Models;
using StreamMesh.UI.ViewModels;
using StreamMesh.UI.Windows;
using StreamMesh.Core.Utils;

namespace StreamMesh.UI.Views
{
    public class MediaCardTemplateSelector : DataTemplateSelector
    {
        public DataTemplate? TvTemplate { get; set; }
        public DataTemplate? VodTemplate { get; set; }

        public override DataTemplate? SelectTemplate(object item, DependencyObject container)
        {
            if (item is Channel ch && ch.IsVodMedia)
            {
                return VodTemplate ?? base.SelectTemplate(item, container);
            }
            return TvTemplate ?? base.SelectTemplate(item, container);
        }
    }

    public partial class HomeView : System.Windows.Controls.UserControl
    {
        private HomeViewModel _vm;
        private System.Windows.Point _dragStartPoint;
        private bool _suppressNextMouseUp;

        private double _savedGridOffset;
        private double _savedListOffset;
        private double _savedGroupSidebarOffset;
        private string? _lastSelectedChannelId;
        private string? _lastSelectedSeriesName;
        private bool _restoreScrollOnNextLoad;
        private bool _isRestoringScroll;

        private (string Category, string Group, int Page, double GridOffset, double ListOffset, double GroupOffset)? _savedHomeModeState;

        public string CurrentCategory => _vm.ActiveCategory;

        public HomeView()
        {
            InitializeComponent();
            _vm = new HomeViewModel();
            DataContext = _vm;

            Loaded += HomeView_Loaded;
            Unloaded += HomeView_Unloaded;
            _vm.PageRendering += HomeViewModel_PageRendering;
            _vm.PageRendered += HomeViewModel_PageRendered;

            ChannelGrid.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(ChannelGrid_ScrollChanged), true);
            ChannelList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(ChannelList_ScrollChanged), true);
            GroupListBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(GroupListBox_ScrollChanged), true);
        }

        public Channel? GetAdjacentChannel(Channel? current, int offset) => _vm.GetAdjacentChannel(current, offset);
        public System.Collections.Generic.IReadOnlyList<Channel>? GetLoadedChannelsSnapshot() => _vm.GetLoadedChannelsSnapshot();

        private void HomeView_Unloaded(object sender, RoutedEventArgs e)
        {
            _restoreScrollOnNextLoad = true;
        }

        private void HomeView_Loaded(object sender, RoutedEventArgs e)
        {
            SyncCategoryButtonsUi(_vm.ActiveCategory);
            if (_restoreScrollOnNextLoad)
            {
                _restoreScrollOnNextLoad = false;
                ScheduleRestoreScrollAndSelection();
            }
        }

        private void HomeViewModel_PageRendering(object? sender, EventArgs e)
        {
            CaptureScrollOffsets();
        }

        private void HomeViewModel_PageRendered(object? sender, bool resetScroll)
        {
            if (resetScroll)
            {
                _savedGridOffset = 0;
                _savedListOffset = 0;
                if (IsLoaded)
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                    {
                        _isRestoringScroll = true;
                        try
                        {
                            FindVisualChild<ScrollViewer>(ChannelGrid)?.ScrollToVerticalOffset(0);
                            FindVisualChild<ScrollViewer>(ChannelList)?.ScrollToVerticalOffset(0);
                        }
                        finally
                        {
                            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => _isRestoringScroll = false));
                        }
                    }));
                }
            }
            else
            {
                ScheduleRestoreScrollAndSelection();
            }
        }

        private void ChannelGrid_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_isRestoringScroll || !IsLoaded || ChannelGrid.Visibility != Visibility.Visible) return;
            if (e.ExtentHeightChange == 0 && e.ViewportHeight > 0 && _vm.DisplayedChannels.Count > 0)
            {
                _savedGridOffset = e.VerticalOffset;
            }
        }

        private void ChannelList_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_isRestoringScroll || !IsLoaded || ChannelList.Visibility != Visibility.Visible) return;
            if (e.ExtentHeightChange == 0 && e.ViewportHeight > 0 && _vm.DisplayedChannels.Count > 0)
            {
                _savedListOffset = e.VerticalOffset;
            }
        }

        private void GroupListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_isRestoringScroll || !IsLoaded) return;
            if (e.ExtentHeightChange == 0 && e.ViewportHeight > 0 && _vm.FilteredGroupCategories.Count > 0)
            {
                _savedGroupSidebarOffset = e.VerticalOffset;
            }
        }

        private void CaptureScrollOffsets()
        {
            if (_isRestoringScroll || !IsLoaded) return;

            if (ChannelGrid.Visibility == Visibility.Visible && _vm.DisplayedChannels.Count > 0)
            {
                var sv = FindVisualChild<ScrollViewer>(ChannelGrid);
                if (sv != null && sv.ViewportHeight > 0) _savedGridOffset = sv.VerticalOffset;
            }
            else if (ChannelList.Visibility == Visibility.Visible && _vm.DisplayedChannels.Count > 0)
            {
                var sv = FindVisualChild<ScrollViewer>(ChannelList);
                if (sv != null && sv.ViewportHeight > 0) _savedListOffset = sv.VerticalOffset;
            }

            var gsv = FindVisualChild<ScrollViewer>(GroupListBox);
            if (gsv != null && gsv.ViewportHeight > 0) _savedGroupSidebarOffset = gsv.VerticalOffset;
        }

        private bool IsMatchingSelectedChannel(Channel? ch)
        {
            if (ch == null) return false;
            if (!string.IsNullOrEmpty(_lastSelectedChannelId) &&
                string.Equals(ch.Id, _lastSelectedChannelId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (ch is SeriesGroup &&
                !string.IsNullOrEmpty(_lastSelectedSeriesName) &&
                string.Equals(ch.Name, _lastSelectedSeriesName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        private void RememberSelectedItem(Channel? item)
        {
            CaptureScrollOffsets();
            if (item == null) return;

            _lastSelectedChannelId = item.Id;
            _lastSelectedSeriesName = item is SeriesGroup ? item.Name : null;

            foreach (var ch in _vm.DisplayedChannels)
            {
                ch.IsSelected = ReferenceEquals(ch, item) || IsMatchingSelectedChannel(ch);
            }

            if (ChannelGrid.Visibility == Visibility.Visible)
                ChannelGrid.SelectedItem = item;
            else
                ChannelList.SelectedItem = item;
        }

        private void ScheduleRestoreScrollAndSelection()
        {
            if (!IsLoaded) return;
            _isRestoringScroll = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                RestoreScrollAndSelectionCore();
                Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
                {
                    RestoreScrollAndSelectionCore();
                    _isRestoringScroll = false;
                }));
            }));
        }

        private void RestoreScrollAndSelectionCore()
        {
            if (!IsLoaded) return;

            Channel? matched = null;
            foreach (var ch in _vm.DisplayedChannels)
            {
                bool isMatch = IsMatchingSelectedChannel(ch);
                ch.IsSelected = isMatch;
                if (isMatch && matched == null) matched = ch;
            }

            if (ChannelGrid.Visibility == Visibility.Visible)
            {
                ChannelGrid.SelectedItem = matched;
                ChannelGrid.UpdateLayout();
                var sv = FindVisualChild<ScrollViewer>(ChannelGrid);
                if (sv != null)
                {
                    if (_savedGridOffset > 0)
                        sv.ScrollToVerticalOffset(_savedGridOffset);
                    else if (matched != null)
                        ChannelGrid.ScrollIntoView(matched);
                }
            }
            else if (ChannelList.Visibility == Visibility.Visible)
            {
                ChannelList.SelectedItem = matched;
                ChannelList.UpdateLayout();
                var sv = FindVisualChild<ScrollViewer>(ChannelList);
                if (sv != null)
                {
                    if (_savedListOffset > 0)
                        sv.ScrollToVerticalOffset(_savedListOffset);
                    else if (matched != null)
                        ChannelList.ScrollIntoView(matched);
                }
            }

            var gsv = FindVisualChild<ScrollViewer>(GroupListBox);
            if (gsv != null && _savedGroupSidebarOffset > 0)
            {
                GroupListBox.UpdateLayout();
                gsv.ScrollToVerticalOffset(_savedGroupSidebarOffset);
            }
        }

        private static T? FindVisualChild<T>(DependencyObject? parent) where T : DependencyObject
        {
            if (parent == null) return null;
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typed) return typed;
                var nested = FindVisualChild<T>(child);
                if (nested != null) return nested;
            }
            return null;
        }

        public void SaveHomeModeSnapshot()
        {
            CaptureScrollOffsets();
            _savedHomeModeState = (_vm.ActiveCategory, _vm.SelectedGroup, _vm.CurrentPage,
                _savedGridOffset, _savedListOffset, _savedGroupSidebarOffset);
        }

        public void RestoreHomeModeSnapshot()
        {
            if (_savedHomeModeState is { } s)
            {
                _savedHomeModeState = null;
                _savedGridOffset = s.GridOffset;
                _savedListOffset = s.ListOffset;
                _savedGroupSidebarOffset = s.GroupOffset;
                SyncCategoryButtonsUi(s.Category);
                _vm.RestoreState(s.Category, s.Group, s.Page);
            }
            else
            {
                SelectCategory("All");
            }
        }

        private void Card_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is Channel item)
            {
                _vm.CurrentBackdrop = !string.IsNullOrEmpty(item.BackdropUrl) ? item.BackdropUrl : item.PrimaryLogoUrl;
            }
        }

        private void OpenVodItem(Channel item)
        {
            RememberSelectedItem(item);
            MainWindow.Instance?.OpenVodDetails(item);
        }

        private void Card_Click(object sender, MouseButtonEventArgs e)
        {
            if (_suppressNextMouseUp)
            {
                _suppressNextMouseUp = false;
                return;
            }

            try
            {
                if (sender is FrameworkElement fe && fe.DataContext is Channel item)
                {
                    RememberSelectedItem(item);
                    if (item.IsVodMedia)
                    {
                        OpenVodItem(item);
                        return;
                    }

                    MainWindow.Instance?.LoadChannelToPlayer(item);
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("HomeView.Card_Click error", ex);
                System.Windows.MessageBox.Show($"İçerik açılırken bir hata oluştu: {ex.Message}", "Hata", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // Drag & Drop Merge Logic (Live TV)
        private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _dragStartPoint = e.GetPosition(null);
        }

        private void Card_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                System.Windows.Point pos = e.GetPosition(null);
                if (Math.Abs(pos.X - _dragStartPoint.X) > SystemParameters.MinimumHorizontalDragDistance ||
                    Math.Abs(pos.Y - _dragStartPoint.Y) > SystemParameters.MinimumVerticalDragDistance)
                {
                    if (sender is FrameworkElement fe && fe.DataContext is Channel ch && !(ch is SeriesGroup))
                    {
                        _suppressNextMouseUp = true;
                        System.Windows.DragDrop.DoDragDrop(fe, ch, System.Windows.DragDropEffects.Move);
                    }
                }
            }
        }

        private async void Card_Drop(object sender, System.Windows.DragEventArgs e)
        {
            if (e.Data.GetData(typeof(Channel)) is Channel source && sender is FrameworkElement fe && fe.DataContext is Channel target)
            {
                if (source.Id == target.Id) return;

                if (System.Windows.MessageBox.Show($"{source.Name} kanalını {target.Name} ile birleştirmek istiyor musunuz?\n\nBu işlem tüm yayın linklerini tek kartta toplar.", "Kanal Birleştir", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    await _vm.MergeChannelsAsync(source, target);
                }
            }
        }

        private void ToggleSidebar_Click(object sender, RoutedEventArgs e)
        {
            _vm.ToggleGroupSidebar();
        }

        private void SyncCategoryButtonsUi(string tag)
        {
            var inactiveBg = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#22293B"));
            var activeBg = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#2563EB"));

            foreach (var child in CategoryPanel.Children)
            {
                if (child is System.Windows.Controls.Button b)
                {
                    bool isMatch = string.Equals(b.Tag as string, tag, StringComparison.OrdinalIgnoreCase);
                    b.Background = isMatch ? activeBg : inactiveBg;
                    b.Foreground = System.Windows.Media.Brushes.White;
                }
            }
        }

        public void SelectCategory(string tag)
        {
            SyncCategoryButtonsUi(tag);
            _vm.SetCategory(tag);
        }

        private void Category_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag)
            {
                SelectCategory(tag);
            }
        }

        private void GroupChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string groupName)
            {
                _vm.SetGroup(groupName);
            }
        }

        private void SourceChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string sourceId)
            {
                _vm.SetSource(sourceId);
            }
        }

        private async void RefreshSource_Click(object sender, RoutedEventArgs e)
        {
            string? sourceId = null;
            if (sender is FrameworkElement fe)
            {
                if (fe.DataContext is SourceFilterItem sfi) sourceId = sfi.Id;
                else if (fe.Tag is string s) sourceId = s;
            }

            if (!string.IsNullOrEmpty(sourceId))
            {
                await _vm.RefreshSourceAsync(sourceId);
            }
        }

        private async void PurgeSource_Click(object sender, RoutedEventArgs e)
        {
            string? sourceId = null;
            if (sender is FrameworkElement fe)
            {
                if (fe.DataContext is SourceFilterItem sfi) sourceId = sfi.Id;
                else if (fe.Tag is string s) sourceId = s;
            }

            if (!string.IsNullOrEmpty(sourceId))
            {
                await _vm.PurgeSourceAsync(sourceId);
            }
        }

        private void DirectPlay_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is FrameworkElement fe && fe.DataContext is Channel channel)
            {
                RememberSelectedItem(channel);
                if (channel is SeriesGroup series)
                {
                    OpenVodItem(series);
                    return;
                }
                MainWindow.Instance?.LoadChannelToPlayer(channel);
            }
        }

        private void Sort_SelectionChanged(object sender, SelectionChangedEventArgs e) { _vm?.SetSort(SortComboBox.SelectedIndex); }
        private void Prev_Click(object sender, RoutedEventArgs e) { _vm.PrevPage(); }
        private void Next_Click(object sender, RoutedEventArgs e) { _vm.NextPage(); }

        private void PlayContext_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.MenuItem mi && mi.CommandParameter is Channel ch)
            {
                RememberSelectedItem(ch);
                if (ch is SeriesGroup series)
                {
                    OpenVodItem(series);
                    return;
                }
                MainWindow.Instance?.LoadChannelToPlayer(ch);
            }
        }

        private void DetailsContext_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.MenuItem mi && mi.CommandParameter is Channel ch)
            {
                OpenVodItem(ch);
            }
        }

        private void EditContext_Click(object sender, RoutedEventArgs e)
        {
            Channel? ch = null;
            if (sender is System.Windows.Controls.MenuItem mi && mi.CommandParameter is Channel c1) ch = c1;
            else if (sender is System.Windows.Controls.Button btn && btn.CommandParameter is Channel c2) ch = c2;

            if (ch != null)
            {
                RememberSelectedItem(ch);
                var editWin = new EditChannelWindow(ch);
                editWin.Owner = Window.GetWindow(this);
                if (editWin.ShowDialog() == true) _ = _vm.LoadDataAsync();
            }
        }

        private async void FavContext_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            Channel? ch = null;
            if (sender is System.Windows.Controls.MenuItem mi && mi.CommandParameter is Channel c1) ch = c1;
            else if (sender is System.Windows.Controls.Button btn && btn.CommandParameter is Channel c2) ch = c2;

            if (ch != null)
            {
                await _vm.ToggleFavoriteAsync(ch);
            }
        }

        private async void DeleteContext_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.MenuItem mi && mi.CommandParameter is Channel ch)
            {
                if (System.Windows.MessageBox.Show($"{ch.Name} silinecek. Emin misiniz?", "Kanal Sil", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                {
                    await _vm.DeleteChannelAsync(ch);
                }
            }
        }

        private void ToggleView_Click(object sender, RoutedEventArgs e)
        {
            if (ChannelGrid.Visibility == Visibility.Visible)
            {
                ChannelGrid.Visibility = Visibility.Collapsed;
                ChannelList.Visibility = Visibility.Visible;
            }
            else
            {
                ChannelGrid.Visibility = Visibility.Visible;
                ChannelList.Visibility = Visibility.Collapsed;
            }
        }

        private void ValidateChannels_Click(object sender, RoutedEventArgs e)
        {
            _ = _vm.StartValidationAsync();
        }

        private void CancelValidation_Click(object sender, RoutedEventArgs e)
        {
            _vm.CancelValidation();
        }

        private void OpenSettings_Click(object sender, RoutedEventArgs e)
        {
            MainWindow.Instance?.NavigateTo("Settings");
        }
    }
}
