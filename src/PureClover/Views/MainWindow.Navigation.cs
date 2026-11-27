using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PureClover.Models;
using PureClover.Native;

namespace PureClover.Views;

/// <summary>
/// 地址栏（历史下拉、最近浏览位置、输入补全、手输路径的错误提示）、原生搜索与拖放文件到标签。
/// </summary>
public partial class MainWindow
{
    private const int AddressHistoryLimit = 20;

    private sealed record AddressSuggestion(string Display, string Path)
    {
        public override string ToString() => Display;
    }

    private bool _suppressAddressSuggest;
    private int _addressSuggestSeq;

    private bool _suppressSearch;
    private TabItemViewModel? _pendingSearchTab;
    private DispatcherTimer? _searchDebounce;

    private DispatcherTimer? _dragHoverTimer;
    private TabItemViewModel? _dragHoverTab;

    #region 地址栏

    /// <summary>手输地址：先按路径/Shell 名解析；解析不了时与系统地址栏一样尝试作为命令或网址打开。</summary>
    private void NavigateFromAddressBar(string target)
    {
        var tab = _activeTab;
        if (tab == null || string.IsNullOrWhiteSpace(target)) return;
        if (tab.BrowserHost.Navigate(target, focusView: true, strict: true)) return;

        bool looksLikePath = target.Contains('\\') || target.Contains('/') || (target.Length >= 2 && target[1] == ':');
        if (!looksLikePath)
        {
            try
            {
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                return;
            }
            catch (Win32Exception)
            {
                // 不是可执行的命令，落到下面的统一提示
            }
        }
        MessageBox.Show(this, $"Windows 找不到“{target}”。请检查拼写并重试。", "PureClover", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private void RememberAddressHistory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var list = _settingsService.Current.AddressHistory;
        list.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, path);
        if (list.Count > AddressHistoryLimit) list.RemoveRange(AddressHistoryLimit, list.Count - AddressHistoryLimit);
    }

    private string DescribeLocation(string path)
    {
        if (ExplorerBrowserHost.IsSearchPath(path))
            return ExplorerBrowserHost.GetSearchDisplayName(path) ?? "搜索结果";
        if (path.StartsWith("::{") || path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            return ExplorerBrowserHost.GetShellDisplayName(path) ?? path;
        return path;
    }

    private void OnAddressHistoryClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = AddressBarBorder,
            Placement = PlacementMode.Bottom,
            MinWidth = AddressBarBorder.ActualWidth
        };
        foreach (var path in _settingsService.Current.AddressHistory)
        {
            var captured = path;
            var mi = MakeMenuItem(DescribeLocation(path), () => NavigateActiveTab(captured));
            mi.Icon = new Image { Source = _iconService.GetIconForPath(path), Width = 16, Height = 16 };
            menu.Items.Add(mi);
        }
        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = "（暂无历史位置）", IsEnabled = false });
        menu.IsOpen = true;
    }

    /// <summary>“最近浏览的位置”：当前标签的前进/后退历史，最新在上，当前位置打勾。</summary>
    private void OnRecentLocationsClick(object sender, RoutedEventArgs e)
    {
        var host = _activeTab?.BrowserHost;
        if (host == null) return;
        var menu = new ContextMenu { PlacementTarget = BtnRecentLocations, Placement = PlacementMode.Bottom };
        var entries = host.History;
        int current = host.HistoryIndex;
        int from = Math.Min(entries.Count - 1, current + 7);
        int to = Math.Max(0, current - 8);
        for (int i = from; i >= to; i--)
        {
            int index = i;
            var mi = MakeMenuItem(entries[i].DisplayName, () => host.GoToHistoryIndex(index));
            mi.ToolTip = entries[i].Path;
            mi.IsChecked = i == current;
            menu.Items.Add(mi);
        }
        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = "（暂无）", IsEnabled = false });
        menu.IsOpen = true;
    }

    private async void OnAddressTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressAddressSuggest || AddressTextBox.Visibility != Visibility.Visible) return;

        string text = AddressTextBox.Text;
        int slash = text.LastIndexOf('\\');
        string dir = slash >= 0 ? text[..(slash + 1)] : string.Empty;
        if (slash < 0 || !System.IO.Path.IsPathRooted(dir))
        {
            AddressSuggestPopup.IsOpen = false;
            return;
        }
        string prefix = text[(slash + 1)..];
        int seq = ++_addressSuggestSeq;
        var items = await Task.Run(() => ListSubfolderSuggestions(dir, prefix));
        if (seq != _addressSuggestSeq || AddressTextBox.Visibility != Visibility.Visible) return;

        if (items.Count == 0)
        {
            AddressSuggestPopup.IsOpen = false;
            return;
        }
        if (AddressSuggestList.ItemContainerStyle == null)
        {
            // 列表项不可获得焦点：点击补全项时文本框不能失焦，否则编辑状态会先被退出
            var style = new Style(typeof(ListBoxItem));
            style.Setters.Add(new Setter(FocusableProperty, false));
            AddressSuggestList.ItemContainerStyle = style;
        }
        AddressSuggestList.ItemsSource = items;
        AddressSuggestList.SelectedIndex = -1;
        AddressSuggestPopup.IsOpen = true;
    }

    private static List<AddressSuggestion> ListSubfolderSuggestions(string dir, string prefix)
    {
        var result = new List<AddressSuggestion>();
        if (prefix.IndexOfAny(new[] { '*', '?' }) >= 0 || !Directory.Exists(dir)) return result;
        var opts = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
        try
        {
            foreach (var d in Directory.EnumerateDirectories(dir, prefix + "*", opts).Take(40))
                result.Add(new AddressSuggestion(d, d));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        result.Sort((a, b) => NativeMethods.StrCmpLogicalW(a.Display, b.Display));
        return result;
    }

    private void HandleAddressSuggestNavigationKey(KeyEventArgs e)
    {
        if (!AddressSuggestPopup.IsOpen || AddressSuggestList.Items.Count == 0) return;
        int count = AddressSuggestList.Items.Count;
        switch (e.Key)
        {
            case Key.Down:
                AddressSuggestList.SelectedIndex = Math.Min(count - 1, AddressSuggestList.SelectedIndex + 1);
                AddressSuggestList.ScrollIntoView(AddressSuggestList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Up:
                AddressSuggestList.SelectedIndex = Math.Max(-1, AddressSuggestList.SelectedIndex - 1);
                if (AddressSuggestList.SelectedItem != null) AddressSuggestList.ScrollIntoView(AddressSuggestList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Tab:
                var pick = AddressSuggestList.SelectedItem as AddressSuggestion ?? AddressSuggestList.Items[0] as AddressSuggestion;
                if (pick != null)
                {
                    // 补全为“目录\”，继续输入即可补下一级
                    AddressTextBox.Text = pick.Path.TrimEnd('\\') + "\\";
                    AddressTextBox.CaretIndex = AddressTextBox.Text.Length;
                }
                e.Handled = true;
                break;
        }
    }

    private void OnAddressSuggestClick(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not AddressSuggestion pick) return;
        e.Handled = true;
        AddressSuggestPopup.IsOpen = false;
        ExitAddressEditMode();
        NavigateFromAddressBar(pick.Path);
    }

    #endregion

    #region 原生搜索（结果直接显示在文件列表里，与系统资源管理器一致）

    private void ScheduleNativeSearch()
    {
        if (_suppressSearch) return;
        _searchDebounce ??= CreateSearchDebounce();
        _searchDebounce.Stop();
        if (string.IsNullOrWhiteSpace(SearchTextBox.Text))
        {
            ExitSearch();
            return;
        }
        _searchDebounce.Start();
    }

    private DispatcherTimer CreateSearchDebounce()
    {
        // 与系统一致：停止输入片刻后自动搜索
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        timer.Tick += (_, _) => RunNativeSearchNow();
        return timer;
    }

    private void RunNativeSearchNow()
    {
        _searchDebounce?.Stop();
        var tab = _activeTab;
        string keyword = SearchTextBox.Text.Trim();
        if (tab == null) return;
        if (keyword.Length == 0)
        {
            ExitSearch();
            return;
        }

        string origin = tab.SearchOriginPath ?? tab.Path;
        if (!Directory.Exists(origin))
        {
            // 此电脑、回收站等虚拟位置没有可限定的目录范围，沿用目录内快速搜索的提示
            ExecuteLocalSearch();
            return;
        }

        string display = $"“{keyword}”的搜索结果";
        string url = ExplorerBrowserHost.SearchScheme +
                     $"displayname={Uri.EscapeDataString(display)}" +
                     $"&crumb=System.Generic.String%3A{Uri.EscapeDataString(keyword)}" +
                     $"&crumb=location:{Uri.EscapeDataString(origin)}";

        tab.SearchOriginPath = origin;
        tab.SearchKeyword = keyword;
        _pendingSearchTab = tab;
        if (!tab.BrowserHost.Navigate(url, strict: true))
            FallBackToLocalSearch(tab);
    }

    /// <summary>系统不接受 search-ms 导航时，退回到目录内快速搜索（弹出列表）。</summary>
    private void FallBackToLocalSearch(TabItemViewModel tab)
    {
        if (ReferenceEquals(_pendingSearchTab, tab)) _pendingSearchTab = null;
        tab.SearchOriginPath = null;
        tab.SearchKeyword = null;
        if (tab == _activeTab) ExecuteLocalSearch();
    }

    private void OnTabNavigationFailed(TabItemViewModel tab)
    {
        if (ReferenceEquals(_pendingSearchTab, tab))
            FallBackToLocalSearch(tab);
    }

    /// <summary>清空搜索框：回到发起搜索前的目录。</summary>
    private void ExitSearch()
    {
        var tab = _activeTab;
        if (tab?.SearchOriginPath is not string origin) return;
        tab.SearchOriginPath = null;
        tab.SearchKeyword = null;
        var host = tab.BrowserHost;
        int idx = host.HistoryIndex;
        if (idx > 0 && string.Equals(host.History[idx - 1].Path, origin, StringComparison.OrdinalIgnoreCase))
            host.GoBack();
        else
            host.Navigate(origin);
    }

    /// <summary>切换标签或离开搜索结果时，让搜索框显示该标签自己的关键字。</summary>
    private void SyncSearchBoxWithActiveTab()
    {
        // 正在搜索框里继续输入时，上一次搜索的结果页加载完成不能把输入改回旧关键字
        if (SearchTextBox.IsKeyboardFocusWithin && _activeTab?.SearchOriginPath != null) return;
        string text = _activeTab?.SearchKeyword ?? string.Empty;
        if (SearchTextBox.Text == text) return;
        _suppressSearch = true;
        SearchTextBox.Text = text;
        _suppressSearch = false;
    }

    #endregion

    #region 拖放文件到标签

    /// <summary>与资源管理器一致：同一磁盘默认移动、跨磁盘默认复制；按住 Ctrl 复制、Shift 移动。</summary>
    private static DragDropEffects GetFileDropEffect(DragEventArgs e, string targetDir)
    {
        if (!Directory.Exists(targetDir) || e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
            return DragDropEffects.None;
        if (paths.Any(p => string.Equals(p.TrimEnd('\\'), targetDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
            return DragDropEffects.None;

        DragDropEffects wanted;
        if (e.KeyStates.HasFlag(DragDropKeyStates.ControlKey)) wanted = DragDropEffects.Copy;
        else if (e.KeyStates.HasFlag(DragDropKeyStates.ShiftKey)) wanted = DragDropEffects.Move;
        else
        {
            string targetRoot = System.IO.Path.GetPathRoot(targetDir) ?? string.Empty;
            bool sameVolume = paths.All(p => string.Equals(System.IO.Path.GetPathRoot(p), targetRoot, StringComparison.OrdinalIgnoreCase));
            wanted = sameVolume ? DragDropEffects.Move : DragDropEffects.Copy;
        }
        if (!e.AllowedEffects.HasFlag(wanted))
            wanted = e.AllowedEffects.HasFlag(DragDropEffects.Copy) ? DragDropEffects.Copy : DragDropEffects.None;
        return wanted;
    }

    private void DropFilesInto(DragEventArgs e, string targetDir)
    {
        var effect = GetFileDropEffect(e, targetDir);
        if (effect == DragDropEffects.None || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        e.Effects = effect;
        var sources = paths.ToList();
        // 拖放回调返回前拖动源一直被阻塞，复制/移动放到回调之后执行
        Dispatcher.BeginInvoke(() =>
        {
            if (effect == DragDropEffects.Move) ShellFileOperations.Move(sources, targetDir, OwnerHwnd);
            else ShellFileOperations.Copy(sources, targetDir, OwnerHwnd);
        });
    }

    /// <summary>拖着文件在非当前标签上停留片刻即切换过去，方便继续往子目录里拖。</summary>
    private void BeginTabDragHover(TabItemViewModel tab, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || tab == _activeTab) return;
        _dragHoverTab = tab;
        _dragHoverTimer ??= CreateDragHoverTimer();
        _dragHoverTimer.Stop();
        _dragHoverTimer.Start();
    }

    private void EndTabDragHover(TabItemViewModel tab)
    {
        if (_dragHoverTab != tab) return;
        _dragHoverTab = null;
        _dragHoverTimer?.Stop();
    }

    private DispatcherTimer CreateDragHoverTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_dragHoverTab != null && _tabs.Contains(_dragHoverTab))
                ActivateTab(_dragHoverTab);
            _dragHoverTab = null;
        };
        return timer;
    }

    #endregion
}
