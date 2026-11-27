using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using PureClover.Models;
using PureClover.Native;
using PureClover.Services;

namespace PureClover.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly BookmarkService _bookmarkService;
    private readonly IconService _iconService = new();
    private readonly ObservableCollection<TerminalRowItem> _terminalRows = new();

    public bool SettingsSaved { get; private set; }
    public bool BookmarksChanged { get; private set; }

    private sealed record ShortcutRow(string Key, string Description);

    private sealed class TerminalRowItem
    {
        public TerminalProfile Profile { get; init; } = null!;
        public bool Enabled
        {
            get => Profile.Enabled;
            set => Profile.Enabled = value;
        }
        public string Name => Profile.Name;
        public string Subtitle => string.IsNullOrWhiteSpace(Profile.Arguments)
            ? Profile.ExecutablePath
            : $"{Profile.ExecutablePath}  {Profile.Arguments}";
        public ImageSource? Icon { get; init; }
        public Visibility PrimaryBadgeVisibility { get; set; } = Visibility.Collapsed;
        public string OrderLabel { get; set; } = string.Empty;
    }

    internal SettingsWindow(SettingsService settingsService, BookmarkService bookmarkService, int initialTabIndex = 0)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _bookmarkService = bookmarkService;

        LoadValues();
        TxtVersion.Text = $"PureClover {App.AppVersion} · 100% 离线纯净";
        LoadTerminals();
        LoadShortcutsTable();

        if (initialTabIndex >= 0 && initialTabIndex < SettingsTabControl.Items.Count)
            SettingsTabControl.SelectedIndex = initialTabIndex;

        Loaded += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.SetDarkTitleBar(hwnd, ThemeService.IsDarkActive);
        };
    }

    private void LoadShortcutsTable()
    {
        ShortcutListView.ItemsSource = new List<ShortcutRow>
        {
            new("CTRL + N", "打开一个新的 PureClover 窗口"),
            new("CTRL + T", "新建标签页"),
            new("CTRL + W", "关闭当前标签页"),
            new("CTRL + SHIFT + T", "重新打开关闭的标签页"),
            new("CTRL + D", "添加当前标签页为书签"),
            new("CTRL + SHIFT + D", "为所有打开的标签页添加书签"),
            new("CTRL + TAB", "切换到下一个标签页"),
            new("CTRL + SHIFT + TAB", "切换到前一个标签页"),
            new("CTRL + SHIFT + B", "显示或隐藏书签栏"),
            new("CTRL + 1 ~ 8 / 9", "切换到第 1~8 个 / 最后一个标签页"),
            new("CTRL + L / ALT + D", "聚焦并编辑地址栏路径"),
            new("CTRL + F / CTRL + E / F3", "聚焦搜索框（结果直接显示在文件列表中）"),
            new("CTRL + \\", "开启 / 退出双栏（点击哪一栏，地址栏和功能区就作用于哪一栏）"),
            new("CTRL + P", "快速跳转：搜索已打开的标签、书签、常用目录和最近位置"),
            new("CTRL + SHIFT + C", "复制选中项（未选中时为当前目录）的完整路径"),
            new("F4", "编辑地址栏路径"),
            new("CTRL + SHIFT + N", "新建文件夹"),
            new("ALT + P / ALT + SHIFT + P", "显示或隐藏预览窗格 / 详细信息窗格"),
            new("CTRL + F1", "展开或最小化功能区"),
            new("ALT + ← / →", "后退 / 前进（亦支持鼠标侧键）"),
            new("ALT + ↑", "上移一级（亦支持双击列表空白处）"),
            new("BACKSPACE", "后退（与 Windows 10 资源管理器一致）"),
            new("F5", "刷新当前文件夹视图"),
        };
    }

    private void LoadValues()
    {
        var s = _settingsService.Current;
        ChkConfirmExit.IsChecked = s.ConfirmOnExitMultipleTabs;
        ChkMiddleClickNewTab.IsChecked = s.MiddleClickOpensNewTab;
        ChkDoubleClickUp.IsChecked = s.DoubleClickToNavigateUp;
        ChkDoubleClickClose.IsChecked = s.DoubleClickToCloseTab;
        ChkWheelSwitchTabs.IsChecked = s.MouseWheelSwitchTabs;
        ChkDetachTab.IsChecked = s.DetachTabOnDrag;
        ChkRestoreLastTabs.IsChecked = s.RestoreLastTabs;
        ChkCatchExplorer.IsChecked = s.CatchExplorerWindows;
        ChkRunAtStartup.IsChecked = StartupService.IsEnabled();
        ChkWinE.IsChecked = s.TakeOverWinE || WinEService.IsEnabled();
        ChkKeepInBackground.IsChecked = s.KeepRunningInBackground;
        ChkShowTrayIcon.IsChecked = s.ShowTrayIcon;
        TxtDefaultPath.Text = s.DefaultNewTabPath;

        SelectComboByTag(CmbTheme, ((int)s.ThemeMode).ToString());
        SelectComboByTag(CmbViewMode, s.DefaultViewMode.ToString());
        SelectComboByTag(CmbBookmarkOpenMode, ((int)s.BookmarkOpenMode).ToString());
        ChkBookmarkReuseTab.IsChecked = s.BookmarkReuseExistingTab;
    }

    private void LoadTerminals()
    {
        TerminalService.EnsureInitialized(_settingsService.Current);
        _terminalRows.Clear();
        foreach (var p in _settingsService.Current.Terminals)
            _terminalRows.Add(CreateRow(p.Clone()));

        RefreshTerminalRowBadges();
        TerminalListBox.ItemsSource = _terminalRows;
        if (_terminalRows.Count > 0) TerminalListBox.SelectedIndex = 0;
    }

    private TerminalRowItem CreateRow(TerminalProfile profile)
    {
        var icon = File.Exists(profile.ExecutablePath) ? _iconService.GetIconForPath(profile.ExecutablePath) : null;
        return new TerminalRowItem { Profile = profile, Icon = icon };
    }

    private void RefreshTerminalRowBadges()
    {
        bool assignedPrimary = false;
        for (int i = 0; i < _terminalRows.Count; i++)
        {
            var row = _terminalRows[i];
            if (!assignedPrimary && row.Enabled)
            {
                row.PrimaryBadgeVisibility = Visibility.Visible;
                row.OrderLabel = "#1 首选";
                assignedPrimary = true;
            }
            else
            {
                row.PrimaryBadgeVisibility = Visibility.Collapsed;
                row.OrderLabel = $"#{i + 1}";
            }
        }
        TerminalListBox.Items.Refresh();
    }

    private void OnTerminalEnabledChanged(object sender, RoutedEventArgs e) => RefreshTerminalRowBadges();

    private void OnSetPrimaryTerminalClick(object sender, RoutedEventArgs e)
    {
        int idx = TerminalListBox.SelectedIndex;
        if (idx < 0) return;
        var row = _terminalRows[idx];
        row.Enabled = true;
        if (idx > 0)
        {
            _terminalRows.RemoveAt(idx);
            _terminalRows.Insert(0, row);
        }
        TerminalListBox.SelectedIndex = 0;
        RefreshTerminalRowBadges();
    }

    private void OnMoveTerminalUpClick(object sender, RoutedEventArgs e)
    {
        int idx = TerminalListBox.SelectedIndex;
        if (idx <= 0) return;
        _terminalRows.Move(idx, idx - 1);
        TerminalListBox.SelectedIndex = idx - 1;
        RefreshTerminalRowBadges();
    }

    private void OnMoveTerminalDownClick(object sender, RoutedEventArgs e)
    {
        int idx = TerminalListBox.SelectedIndex;
        if (idx < 0 || idx >= _terminalRows.Count - 1) return;
        _terminalRows.Move(idx, idx + 1);
        TerminalListBox.SelectedIndex = idx + 1;
        RefreshTerminalRowBadges();
    }

    private void OnAddTerminalClick(object sender, RoutedEventArgs e)
    {
        var dlg = new TerminalEditDialog("新增终端 / 打开方式") { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _terminalRows.Add(CreateRow(dlg.ResultProfile));
            TerminalListBox.SelectedIndex = _terminalRows.Count - 1;
            RefreshTerminalRowBadges();
        }
    }

    private void OnEditTerminalClick(object sender, RoutedEventArgs e)
    {
        int idx = TerminalListBox.SelectedIndex;
        if (idx < 0) return;
        var current = _terminalRows[idx];
        var dlg = new TerminalEditDialog("编辑终端", current.Profile) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _terminalRows[idx] = CreateRow(dlg.ResultProfile);
            TerminalListBox.SelectedIndex = idx;
            RefreshTerminalRowBadges();
        }
    }

    private void OnDeleteTerminalClick(object sender, RoutedEventArgs e)
    {
        int idx = TerminalListBox.SelectedIndex;
        if (idx < 0) return;
        if (_terminalRows.Count <= 1)
        {
            MessageBox.Show(this, "请至少保留一个终端配置。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _terminalRows.RemoveAt(idx);
        TerminalListBox.SelectedIndex = Math.Min(idx, _terminalRows.Count - 1);
        RefreshTerminalRowBadges();
    }

    private void OnRedetectTerminalsClick(object sender, RoutedEventArgs e)
    {
        var detected = TerminalService.DetectInstalledTerminals();
        int added = 0;
        foreach (var d in detected)
        {
            bool exists = _terminalRows.Any(r =>
                string.Equals(r.Profile.Id, d.Id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r.Profile.ExecutablePath, d.ExecutablePath, StringComparison.OrdinalIgnoreCase));
            if (!exists)
            {
                _terminalRows.Add(CreateRow(d));
                added++;
            }
        }
        RefreshTerminalRowBadges();
        MessageBox.Show(this, added > 0 ? $"新探测并补充了 {added} 个本机终端。" : "当前已包含本机探测到的全部终端。", "自动探测", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static void SelectComboByTag(ComboBox cb, string tag)
    {
        foreach (ComboBoxItem item in cb.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal))
            {
                cb.SelectedItem = item;
                return;
            }
        }
        if (cb.Items.Count > 0) cb.SelectedIndex = 0;
    }

    private void OnBrowseDefaultPath(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择新建标签页默认打开的目录" };
        if (dlg.ShowDialog(this) == true)
            TxtDefaultPath.Text = dlg.FolderName;
    }

    private void OnImportHtml(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "从 HTML 文件导入书签",
            Filter = "HTML 书签文件 (*.html;*.htm)|*.html;*.htm|JSON/Clover 书签 (*.json;Bookmarks)|*.json;Bookmarks|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true)
        {
            int added = _bookmarkService.ImportFromFile(dlg.FileName);
            BookmarksChanged = true;
            MessageBox.Show(this, $"已导入 {added} 条本地目录书签（已自动跳过所有网页推广链接）。", "导入完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OnExportHtml(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "将书签导出到 HTML 文件",
            FileName = $"bookmarks_{DateTime.Now:yyyyMMdd}.html",
            Filter = "HTML 书签文件 (*.html)|*.html"
        };
        if (dlg.ShowDialog(this) == true)
        {
            _bookmarkService.ExportToHtml(dlg.FileName);
            MessageBox.Show(this, "书签已导出为标准 HTML 文件。", "导出完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OnImportLegacyClover(object sender, RoutedEventArgs e)
    {
        string path = BookmarkService.LegacyCloverBookmarksPath;
        if (!File.Exists(path))
        {
            MessageBox.Show(this, $"未找到旧版 Clover 书签文件：\n{path}", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        int added = _bookmarkService.ImportFromFile(path);
        BookmarksChanged = true;
        MessageBox.Show(this, $"已安全导入 {added} 条旧版 Clover 本地书签。", "导入完成", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnExportJson(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "导出 JSON 书签备份",
            FileName = $"PureClover_Bookmarks_{DateTime.Now:yyyyMMdd}.json",
            Filter = "JSON 文件 (*.json)|*.json"
        };
        if (dlg.ShowDialog(this) == true)
        {
            _bookmarkService.ExportToJson(dlg.FileName);
            MessageBox.Show(this, "书签已备份为 JSON 文件。", "导出完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OnOpenDataDir(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", _settingsService.DataDirectory) { UseShellExecute = true });
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var s = _settingsService.Current;
        s.ConfirmOnExitMultipleTabs = ChkConfirmExit.IsChecked == true;
        s.MiddleClickOpensNewTab = ChkMiddleClickNewTab.IsChecked == true;
        s.DoubleClickToNavigateUp = ChkDoubleClickUp.IsChecked == true;
        s.DoubleClickToCloseTab = ChkDoubleClickClose.IsChecked == true;
        s.MouseWheelSwitchTabs = ChkWheelSwitchTabs.IsChecked == true;
        s.DetachTabOnDrag = ChkDetachTab.IsChecked == true;
        s.RestoreLastTabs = ChkRestoreLastTabs.IsChecked == true;
        s.CatchExplorerWindows = ChkCatchExplorer.IsChecked == true;
        s.RunAtStartup = ChkRunAtStartup.IsChecked == true;
        s.DefaultNewTabPath = TxtDefaultPath.Text.Trim();

        if (CmbTheme.SelectedItem is ComboBoxItem themeItem && int.TryParse(themeItem.Tag?.ToString(), out int tm))
            s.ThemeMode = (AppThemeMode)tm;

        if (CmbViewMode.SelectedItem is ComboBoxItem vmItem && uint.TryParse(vmItem.Tag?.ToString(), out uint vm))
            s.DefaultViewMode = vm;

        if (CmbBookmarkOpenMode.SelectedItem is ComboBoxItem bmItem && int.TryParse(bmItem.Tag?.ToString(), out int bm))
            s.BookmarkOpenMode = (BookmarkOpenMode)bm;
        s.BookmarkReuseExistingTab = ChkBookmarkReuseTab.IsChecked == true;
        s.KeepRunningInBackground = ChkKeepInBackground.IsChecked == true;
        s.ShowTrayIcon = ChkShowTrayIcon.IsChecked == true;

        // 保存终端顺序与启用状态
        s.Terminals = _terminalRows.Select(r => r.Profile.Clone()).ToList();

        StartupService.SetEnabled(s.RunAtStartup);
        try
        {
            s.TakeOverWinE = ChkWinE.IsChecked == true;
            if (s.TakeOverWinE) WinEService.Enable();
            else WinEService.Disable();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            MessageBox.Show(this, $"设置 Win+E 失败：{ex.Message}", "PureClover", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        _settingsService.Save();

        SettingsSaved = true;
        DialogResult = true;
    }
}
