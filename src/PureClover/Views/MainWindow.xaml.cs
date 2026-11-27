using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using PureClover.Models;
using PureClover.Native;
using PureClover.Services;

namespace PureClover.Views;

public partial class MainWindow : Window
{
    private readonly App _app;
    private readonly SettingsService _settingsService;
    private readonly BookmarkService _bookmarkService;
    private readonly IconService _iconService;
    // 启动或从托盘恢复时要还原的窗口会话（位置尺寸 + 标签），新开的普通窗口为 null
    private readonly SavedWindowEntry? _restore;

    private readonly List<TabItemViewModel> _tabs = new();
    private TabItemViewModel? _activeTab;

    // 进程内当前 UI 线程 Win32 消息钩子（彻底穿透 IExplorerBrowser / DirectUIHWND）
    private IntPtr _getMessageHook = IntPtr.Zero;
    private NativeMethods.HookProc? _hookProcDelegate;

    // 双击空白处返回上级状态追踪
    private uint _lastBlankClickTime;
    private NativeMethods.POINT _lastBlankClickPt;
    private IntPtr _lastBlankClickHwnd;

    // 标签拖拽重排 & 拖出分离新窗口

    // 本地目录搜索取消令牌
    private CancellationTokenSource? _searchCts;

    private bool _viewsDarkApplied;

    // 标签宽度只在变化时才重建标签条（窗口拖动缩放会连续触发 SizeChanged）
    private double _lastTabWidth = double.NaN;

    private sealed class SearchResultItem
    {
        public string Name { get; init; } = string.Empty;
        public string FullPath { get; init; } = string.Empty;
        public string RelativeDir { get; init; } = string.Empty;
        public bool IsDirectory { get; init; }
        public ImageSource? Icon { get; init; }
    }

    internal MainWindow(
        App app,
        SettingsService settingsService,
        BookmarkService bookmarkService,
        IconService iconService,
        string? initialPath,
        SavedWindowEntry? restore,
        HistorySnapshot? firstTabHistory = null)
    {
        InitializeComponent();
        // 首个标签在 Loaded 时才创建，这里先复制一份，用完即释放

        _app = app;
        _settingsService = settingsService;
        _bookmarkService = bookmarkService;
        _iconService = iconService;
        _restore = restore;

        if (_restore != null)
            RestoreWindowGeometry(_restore);
        SourceInitialized += (_, _) => FitIntoWorkArea();

        ApplyUiSettings();
        RebuildBookmarkBar();

        _bookmarkService.BookmarksChanged += OnGlobalBookmarksChanged;
        InitializeTabDrag();

        Loaded += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.SetDarkTitleBar(hwnd, ThemeService.IsDarkActive);
            TerminalService.EnsureInitialized(_settingsService.Current);
            InstallThreadMessageHook();
            AppMenuIcon.Source = LoadAppIconFrame(16);
            InitializeInitialTabs(initialPath, firstTabHistory);
            UpdatePrimaryTerminalButtonVisual();
            InitializeRibbon();
        };
    }

    private void OnGlobalBookmarksChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(RebuildBookmarkBar);
    }

    internal void ApplyLiveSettings()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.SetDarkTitleBar(hwnd, ThemeService.IsDarkActive);
        ApplyUiSettings();
        UpdatePrimaryTerminalButtonVisual();
        ApplyPaneSettings();
        // 只在深色生效或从深色切回浅色时改视图主题类，从未用过深色就不碰系统默认外观
        if (ThemeService.IsDarkActive || _viewsDarkApplied)
        {
            foreach (var tab in _tabs)
                tab.BrowserHost.ApplyDarkMode(ThemeService.IsDarkActive);
            _viewsDarkApplied = ThemeService.IsDarkActive;
        }
        RebuildTabStrip();
        RebuildBookmarkBar();
        SyncActiveTabChrome();
        RefreshPinnedRibbon();
    }

    #region 进程内线程级 Win32 消息钩子（100% 穿透 DirectUIHWND）

    private void InstallThreadMessageHook()
    {
        if (_getMessageHook != IntPtr.Zero) return;
        _hookProcDelegate = OnGetMessageHook;
        uint tid = NativeMethods.GetCurrentThreadId();
        _getMessageHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_GETMESSAGE, _hookProcDelegate, IntPtr.Zero, tid);
    }

    private void UninstallThreadMessageHook()
    {
        if (_getMessageHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_getMessageHook);
            _getMessageHook = IntPtr.Zero;
            _hookProcDelegate = null;
        }
    }

    private IntPtr OnGetMessageHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (int)wParam == NativeMethods.PM_REMOVE && IsActive && _activeTab != null)
        {
            var msg = Marshal.PtrToStructure<NativeMethods.WIN32MSG>(lParam);
            bool consume = HandleInterceptedMessage(msg);
            if (!consume && IsKeyboardMessage(msg.message) && _activeTab.BrowserHost.ContainsWindow(msg.hwnd))
            {
                consume = _activeTab.BrowserHost.TranslateAccelerator(lParam);
            }
            if (consume)
            {
                msg.message = NativeMethods.WM_NULL;
                Marshal.StructureToPtr(msg, lParam, false);
            }
        }
        return NativeMethods.CallNextHookEx(_getMessageHook, nCode, wParam, lParam);
    }

    private static bool IsKeyboardMessage(uint message) =>
        message is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN or NativeMethods.WM_KEYUP or NativeMethods.WM_SYSKEYUP;

    private bool HandleInterceptedMessage(NativeMethods.WIN32MSG msg)
    {
        if (_activeTab == null) return false;

        // 0. 双栏：在另一栏里按下鼠标，先把它切为当前操作栏，后续逻辑（双击空白、中键）都针对这一栏
        if (IsSplit && msg.message is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_LBUTTONDBLCLK or NativeMethods.WM_RBUTTONDOWN or NativeMethods.WM_MBUTTONDOWN)
        {
            var other = _paneTabs[0] == _activeTab ? _paneTabs[1] : _paneTabs[0];
            if (other != null && other.BrowserHost.ContainsWindow(msg.hwnd))
                FocusPane(other);
        }

        // 1. 全量原版 Clover + 增强快捷键
        if (msg.message == NativeMethods.WM_KEYDOWN || msg.message == NativeMethods.WM_SYSKEYDOWN)
        {
            int vk = (int)msg.wParam;
            bool ctrl = NativeMethods.IsKeyDown(NativeMethods.VK_CONTROL);
            bool shift = NativeMethods.IsKeyDown(NativeMethods.VK_SHIFT);
            bool alt = NativeMethods.IsKeyDown(NativeMethods.VK_MENU);

            if (ctrl && !alt)
            {
                if (vk == 'N' && !shift)
                {
                    Dispatcher.BeginInvoke(() => OpenNewIndependentWindow());
                    return true;
                }
                if (vk == NativeMethods.VK_OEM_5 && !shift)
                {
                    Dispatcher.BeginInvoke(ToggleSplit);
                    return true;
                }
                if (vk == 'P' && !shift)
                {
                    Dispatcher.BeginInvoke(ShowQuickJump);
                    return true;
                }
                if (vk == 'C' && shift && !IsTextInputFocused())
                {
                    Dispatcher.BeginInvoke(() => CopyPaths(GetCopyTargets(), CopyPathFormat.Plain));
                    return true;
                }
                if (vk == 'N' && shift)
                {
                    Dispatcher.BeginInvoke(() => RunViewCommand(RibbonCommand.NewFolder));
                    return true;
                }
                if (vk == NativeMethods.VK_F1 && !shift)
                {
                    Dispatcher.BeginInvoke(ToggleRibbonPinned);
                    return true;
                }
                if (vk == 'T')
                {
                    if (shift) Dispatcher.BeginInvoke(ReopenLastClosedTab);
                    else Dispatcher.BeginInvoke(() => CreateTab(GetDefaultNewTabPath()));
                    return true;
                }
                if ((vk == 'W' && !shift) || vk == NativeMethods.VK_F4)
                {
                    var target = _activeTab;
                    Dispatcher.BeginInvoke(() => CloseTab(target));
                    return true;
                }
                if (vk == 'D')
                {
                    if (shift) Dispatcher.BeginInvoke(BookmarkAllOpenTabs);
                    else Dispatcher.BeginInvoke(() => OnStarBookmarkClick(this, new RoutedEventArgs()));
                    return true;
                }
                if (vk == 'L' && !shift)
                {
                    Dispatcher.BeginInvoke(EnterAddressEditMode);
                    return true;
                }
                if ((vk == 'F' || vk == 'E') && !shift)
                {
                    Dispatcher.BeginInvoke(() => FocusTextInput(SearchTextBox));
                    return true;
                }
                if (vk == 'B' && shift)
                {
                    Dispatcher.BeginInvoke(ToggleBookmarkBar);
                    return true;
                }
                if (vk == NativeMethods.VK_TAB)
                {
                    int delta = shift ? -1 : 1;
                    Dispatcher.BeginInvoke(() => SwitchTabByOffset(delta));
                    return true;
                }
                if (vk >= '1' && vk <= '9' && !shift)
                {
                    int idx = vk == '9' ? _tabs.Count - 1 : (vk - '1');
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (idx >= 0 && idx < _tabs.Count) ActivateTab(_tabs[idx]);
                    });
                    return true;
                }
            }

            if (alt && !ctrl)
            {
                if (vk == 'P')
                {
                    Dispatcher.BeginInvoke(() => TogglePane(shift ? PaneKind.Details : PaneKind.Preview));
                    return true;
                }
                if (vk == 'D')
                {
                    Dispatcher.BeginInvoke(EnterAddressEditMode);
                    return true;
                }
                if (vk == NativeMethods.VK_LEFT)
                {
                    Dispatcher.BeginInvoke(() => _activeTab?.BrowserHost.GoBack());
                    return true;
                }
                if (vk == NativeMethods.VK_RIGHT)
                {
                    Dispatcher.BeginInvoke(() => _activeTab?.BrowserHost.GoForward());
                    return true;
                }
                if (vk == NativeMethods.VK_UP)
                {
                    Dispatcher.BeginInvoke(() => _activeTab?.BrowserHost.GoUp());
                    return true;
                }
            }

            if (!ctrl && !alt && !shift)
            {
                if (vk == NativeMethods.VK_F5)
                {
                    Dispatcher.BeginInvoke(() => _activeTab?.BrowserHost.RefreshView());
                    return true;
                }
                // 与系统资源管理器一致：F3 定位搜索框，F4 进入地址栏编辑
                if (vk == NativeMethods.VK_F3)
                {
                    Dispatcher.BeginInvoke(() => FocusTextInput(SearchTextBox));
                    return true;
                }
                if (vk == NativeMethods.VK_F4)
                {
                    Dispatcher.BeginInvoke(EnterAddressEditMode);
                    return true;
                }
                // Win10 资源管理器（及原版 Clover）里 Backspace 是“后退”，不是“上一层”（上一层是 Alt+↑）
                if (vk == NativeMethods.VK_BACK && !IsTextInputFocused())
                {
                    Dispatcher.BeginInvoke(() => _activeTab?.BrowserHost.GoBack());
                    return true;
                }
            }
        }
        // 2. 鼠标侧键后退 / 前进
        else if (msg.message == NativeMethods.WM_XBUTTONUP)
        {
            int xbtn = (int)((msg.wParam.ToInt64() >> 16) & 0xFFFF);
            if (xbtn == NativeMethods.XBUTTON1)
            {
                Dispatcher.BeginInvoke(() => _activeTab?.BrowserHost.GoBack());
                return true;
            }
            if (xbtn == NativeMethods.XBUTTON2)
            {
                Dispatcher.BeginInvoke(() => _activeTab?.BrowserHost.GoForward());
                return true;
            }
        }
        // 3. 双击文件夹空白处跳到上层目录。
        //    必须在第二次按下送达视图之前判定：等双击处理完再看“路径没变且无选中”，会在双击文件夹、
        //    视图已切换但导航完成事件还没到的间隙误判为空白双击，从刚进入的目录再退一层，落到错误位置。
        //    第一次单击落在条目上会立即选中它，所以第二次按下时选区为 0 即说明点的是空白处。
        else if ((msg.message == NativeMethods.WM_LBUTTONDOWN || msg.message == NativeMethods.WM_LBUTTONDBLCLK) &&
                 _settingsService.Current.DoubleClickToNavigateUp &&
                 _activeTab.BrowserHost.ContainsWindow(msg.hwnd) &&
                 NativeMethods.IsShellFileListWindow(msg.hwnd))
        {
            bool isSecondClick = msg.message == NativeMethods.WM_LBUTTONDBLCLK ||
                (_lastBlankClickHwnd == msg.hwnd &&
                 (msg.time - _lastBlankClickTime) <= NativeMethods.GetDoubleClickTime() &&
                 Math.Abs(msg.pt.X - _lastBlankClickPt.X) <= Math.Max(4, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXDOUBLECLK) / 2) &&
                 Math.Abs(msg.pt.Y - _lastBlankClickPt.Y) <= Math.Max(4, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYDOUBLECLK) / 2));

            if (!isSecondClick)
            {
                _lastBlankClickTime = msg.time;
                _lastBlankClickPt = msg.pt;
                _lastBlankClickHwnd = msg.hwnd;
                return false;
            }

            _lastBlankClickTime = 0;
            _lastBlankClickHwnd = IntPtr.Zero;
            if (NativeMethods.IsKeyDown(NativeMethods.VK_CONTROL) || NativeMethods.IsKeyDown(NativeMethods.VK_SHIFT) ||
                NativeMethods.IsKeyDown(NativeMethods.VK_MENU))
                return false;

            if (_activeTab.BrowserHost.IsDetailsView())
            {
                // 详细信息视图顶部是列标题，双击列分隔线是“自动调整列宽”，不能当成空白
                var clientPt = msg.pt;
                NativeMethods.ScreenToClient(msg.hwnd, ref clientPt);
                uint dpi = NativeMethods.GetDpiForWindow(msg.hwnd);
                if (clientPt.Y <= 28 * (dpi == 0 ? 96 : dpi) / 96) return false;
            }

            if (_activeTab.BrowserHost.GetSelectedCount() != 0) return false;

            var host = _activeTab.BrowserHost;
            Dispatcher.BeginInvoke(() => host.GoUp());
            return true; // 吞掉第二次按下，避免视图再把它当作框选起点
        }
        // 4. 鼠标中键点选文件夹时新建标签页
        else if (msg.message == NativeMethods.WM_MBUTTONUP)
        {
            if (_settingsService.Current.MiddleClickOpensNewTab && _activeTab.BrowserHost.ContainsWindow(msg.hwnd))
            {
                var capturedTab = _activeTab;
                var screenPt = msg.pt;
                _ = OpenFolderAtPointInNewTabAsync(capturedTab, screenPt);
                return true;
            }
        }

        return false;
    }

    private bool IsTextInputFocused()
    {
        if (AddressTextBox.IsKeyboardFocusWithin || SearchTextBox.IsKeyboardFocusWithin)
            return true;
        IntPtr focus = NativeMethods.GetFocus();
        string cls = NativeMethods.GetWindowClassName(focus);
        return cls.Equals("Edit", StringComparison.OrdinalIgnoreCase) ||
               cls.Contains("SearchEdit", StringComparison.OrdinalIgnoreCase);
    }

    private async Task OpenFolderAtPointInNewTabAsync(TabItemViewModel tab, NativeMethods.POINT pt)
    {
        // UI Automation 客户端不能在拥有目标窗口的 UI 线程上调用（会和自身的 Provider 互等而卡死），放到后台线程取名字
        string? name = await Task.Run(() => GetListItemNameAtPoint(pt));
        if (string.IsNullOrWhiteSpace(name) || !_tabs.Contains(tab)) return;

        string? folderPath = tab.BrowserHost.FindFolderPathByDisplayName(name);
        if (folderPath == null)
        {
            // 左侧导航树里的节点不在当前视图条目中，只能识别“本地磁盘 (D:)”这类盘符
            int idx = name.LastIndexOf(":)", StringComparison.Ordinal);
            if (idx >= 2 && name[idx - 2] == '(' && char.IsLetter(name[idx - 1]))
                folderPath = $"{name[idx - 1]}:\\";
        }
        if (folderPath != null)
            CreateTab(folderPath, activate: true);
    }

    private static string? GetListItemNameAtPoint(NativeMethods.POINT pt)
    {
        try
        {
            var node = AutomationElement.FromPoint(new Point(pt.X, pt.Y));
            var walker = TreeWalker.ControlViewWalker;
            for (int depth = 0; depth < 6 && node != null; depth++)
            {
                var ct = node.Current.ControlType;
                if (ct == ControlType.ListItem || ct == ControlType.DataItem || ct == ControlType.TreeItem)
                    return node.Current.Name;
                node = walker.GetParent(node);
            }
        }
        catch (ElementNotAvailableException) { }
        catch (COMException) { }
        return null;
    }

    #endregion

    #region 初始化、多窗口与会话恢复

    private void RestoreWindowGeometry(SavedWindowEntry entry)
    {
        if (entry.Width >= MinWidth && entry.Height >= MinHeight)
        {
            Width = entry.Width;
            Height = entry.Height;
        }
        if (!double.IsNaN(entry.Left) && !double.IsNaN(entry.Top))
        {
            Left = entry.Left;
            Top = entry.Top;
            WindowStartupLocation = WindowStartupLocation.Manual;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (entry.IsMaximized)
            WindowState = WindowState.Maximized;
    }

    /// <summary>当前窗口的会话快照（搜索结果页保存发起搜索前的目录）。</summary>
    internal SavedWindowEntry CaptureSession()
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        return new SavedWindowEntry
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Width = bounds.Width,
            Height = bounds.Height,
            IsMaximized = WindowState == WindowState.Maximized,
            Tabs = _tabs.Select(t => new SavedTabEntry { Path = t.SearchOriginPath ?? t.Path, IsPinned = t.IsPinned }).ToList(),
            ActiveTabIndex = _activeTab != null ? Math.Max(0, _tabs.IndexOf(_activeTab)) : 0,
            SplitLeftIndex = IsSplit ? _tabs.IndexOf(_paneTabs[0]!) : -1,
            SplitRightIndex = IsSplit ? _tabs.IndexOf(_paneTabs[1]!) : -1
        };
    }

    /// <summary>
    /// 隐藏待命前按“启动时恢复上次标签”设置整理标签：不恢复时只留固定标签和一个新标签，
    /// 被换掉的标签进入“最近关闭”，可以找回。在隐藏状态下完成，再次显示时已就绪。
    /// </summary>
    private void PrepareForReuse()
    {
        SearchResultsPopup.IsOpen = false;
        if (_settingsService.Current.RestoreLastTabs) return;
        if (IsSplit) ExitSplit();
        var old = _tabs.Where(t => !t.IsPinned).ToList();
        CreateTab(GetDefaultNewTabPath(), activate: true);
        foreach (var t in old)
            CloseTab(t);
    }

    internal void BringToFront()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        NativeMethods.SetForegroundWindow(new WindowInteropHelper(this).Handle);
    }

    internal void OpenSettingsFromTray() => OpenSettingsDialog(initialTabIndex: 0);

    /// <summary>
    /// 保存的位置/尺寸可能超出当前显示器工作区（换了显示器、分辨率或 DPI，或新窗口按偏移逐个下移），
    /// 窗口底部会压在任务栏下或出屏，原生状态栏就看不到了。按物理像素收进最近显示器的工作区。
    /// </summary>
    private void FitIntoWorkArea()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(hwnd, out var rc)) return;
        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST), ref mi)) return;

        var work = mi.rcWork;
        int w = Math.Min(rc.Right - rc.Left, work.Right - work.Left);
        int h = Math.Min(rc.Bottom - rc.Top, work.Bottom - work.Top);
        int x = Math.Clamp(rc.Left, work.Left, work.Right - w);
        int y = Math.Clamp(rc.Top, work.Top, work.Bottom - h);
        if (x != rc.Left || y != rc.Top || w != rc.Right - rc.Left || h != rc.Bottom - rc.Top)
            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    private void ApplyUiSettings()
    {
        var s = _settingsService.Current;
        BookmarkBarBorder.Visibility = s.ShowBookmarkBar ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <param name="cliHistory">拖动分离出来的窗口：原标签的浏览历史，交给第一个标签。</param>
    private void InitializeInitialTabs(string? cliPath, HistorySnapshot? cliHistory)
    {
        var s = _settingsService.Current;
        if (!string.IsNullOrWhiteSpace(cliPath))
        {
            CreateTab(cliPath, activate: true, history: cliHistory);
            return;
        }

        if (_restore != null && _restore.Tabs.Count > 0)
        {
            if (s.RestoreLastTabs || _restore.AlwaysOpenAllTabs)
            {
                foreach (var entry in _restore.Tabs)
                    CreateTab(entry.Path, activate: false, isPinned: entry.IsPinned);
                ActivateTab(_tabs[Math.Clamp(_restore.ActiveTabIndex, 0, _tabs.Count - 1)]);
                int l = _restore.SplitLeftIndex, r = _restore.SplitRightIndex;
                if (l >= 0 && r >= 0 && l != r && l < _tabs.Count && r < _tabs.Count)
                    EnterSplit(_tabs[l], _tabs[r]);
                return;
            }
            // 不恢复上次标签时仍保留固定标签
            foreach (var entry in _restore.Tabs.Where(t => t.IsPinned))
                CreateTab(entry.Path, activate: false, isPinned: true);
        }
        CreateTab(GetDefaultNewTabPath(), activate: true);
    }

    private string GetDefaultNewTabPath()
    {
        var configured = _settingsService.Current.DefaultNewTabPath;
        return string.IsNullOrWhiteSpace(configured) ? ShellGuids.ThisPcParsingName : configured;
    }

    private MainWindow OpenNewIndependentWindow(string? path = null, double? left = null, double? top = null, HistorySnapshot? history = null)
    {
        double targetLeft = left ?? (Left + 28);
        double targetTop = top ?? (Top + 28);
        var win = _app.CreateNewWindow(path ?? GetDefaultNewTabPath(), restore: null, left: targetLeft, top: targetTop,
            history: history);
        win.Show();
        win.Activate();
        return win;
    }

    public void HandleExternalOpenRequest(string path)
    {
        if (!IsVisible)
        {
            // 后台隐藏待命的窗口：标签已在隐藏时准备好，直接显示；带路径（接管的系统窗口）时在新标签里打开该目录，
            // 不恢复上次标签的设置下则直接用那个空白新标签打开
            BringToFront();
            if (!string.IsNullOrWhiteSpace(path))
            {
                if (_settingsService.Current.RestoreLastTabs) CreateTab(path, activate: true);
                else NavigateActiveTab(path);
            }
            return;
        }

        BringToFront();
        string target = string.IsNullOrWhiteSpace(path) ? GetDefaultNewTabPath() : path;
        CreateTab(target, activate: true);
    }

    #endregion

    #region 标签页核心管理

    /// <param name="history">带过来的浏览历史（分离 / 合并 / 复制 / 重新打开关闭的标签），所有权交给新标签；为 null 时按 path 打开。</param>
    /// <param name="insertIndex">插入位置（合并时由落点决定），-1 为追加到末尾。</param>
    private TabItemViewModel CreateTab(string path, bool activate = true, bool isPinned = false,
        HistorySnapshot? history = null, int insertIndex = -1)
    {
        var s = _settingsService.Current;
        var host = new ExplorerBrowserHost(path, s.ShowNavigationPane, s.ShowPreviewPane, s.ShowDetailsPane,
            (FOLDERVIEWMODE)s.DefaultViewMode, history: history)
        {
            Visibility = Visibility.Collapsed
        };

        var tab = new TabItemViewModel(host)
        {
            Path = string.IsNullOrWhiteSpace(path) ? ShellGuids.ThisPcParsingName : path,
            Title = GuessInitialTitle(path),
            IsPinned = isPinned,
            Icon = _iconService.GetIconForPath(path)
        };

        host.NavigationCompleted += (_, e) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                string effective = !string.IsNullOrEmpty(e.FileSystemPath) ? e.FileSystemPath : e.ParsingPath;
                tab.Title = e.DisplayName;
                tab.Path = effective;
                tab.Icon = _iconService.GetIconForPidl(e.Pidl, effective);
                // 搜索结果页：解析名通常是 search-ms:，以防系统返回别的形式，也认可由本标签刚发起的搜索
                bool isSearchResult = ExplorerBrowserHost.IsSearchPath(effective) || ReferenceEquals(_pendingSearchTab, tab);
                if (ReferenceEquals(_pendingSearchTab, tab)) _pendingSearchTab = null;
                if (!isSearchResult)
                {
                    tab.SearchOriginPath = null;
                    tab.SearchKeyword = null;
                    RememberAddressHistory(effective);
                    RecordFolderVisit(effective);
                }
                if (ThemeService.IsDarkActive)
                {
                    host.ApplyDarkMode(true);
                    _viewsDarkApplied = true;
                }

                RebuildTabStrip();
                if (_activeTab == tab)
                {
                    SyncActiveTabChrome();
                    RefreshPinnedRibbon();
                }
            });
        };

        host.NavigationFailed += (_, _) => Dispatcher.BeginInvoke(() => OnTabNavigationFailed(tab));

        // 原生浏览器在首次激活时才放进可视树创建，恢复多个标签时不用一次性初始化全部 ExplorerBrowser

        if (isPinned)
        {
            int insertIdx = _tabs.Count(t => t.IsPinned);
            _tabs.Insert(insertIdx, tab);
        }
        else if (insertIndex >= 0)
        {
            _tabs.Insert(Math.Clamp(insertIndex, _tabs.Count(t => t.IsPinned), _tabs.Count), tab);
        }
        else
        {
            _tabs.Add(tab);
        }

        if (activate || _activeTab == null)
            ActivateTab(tab);
        else
            RebuildTabStrip();

        return tab;
    }

    private static string GuessInitialTitle(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Equals(ShellGuids.ThisPcParsingName, StringComparison.OrdinalIgnoreCase))
            return "此电脑";
        string trimmed = path.TrimEnd('\\');
        string name = System.IO.Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? path : name;
    }

    private void ActivateTab(TabItemViewModel tab)
    {
        if (!_tabs.Contains(tab)) return;
        if (_activeTab != null && _activeTab != tab) _previousActiveTab = _activeTab;
        if (IsSplit && !IsPaneTab(tab))
        {
            // 双栏时点了一个不在两栏里的标签：替换当前操作的那一栏
            _paneTabs[_paneTabs[1] == _activeTab ? 1 : 0] = tab;
        }
        _activeTab = tab;
        foreach (var t in _tabs)
            t.IsSelected = t == tab;
        LayoutPanes();

        RebuildTabStrip();
        SyncActiveTabChrome();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_activeTab == tab && IsActive) tab.BrowserHost.FocusViewWhenReady();
        });
    }

    private void CloseTab(TabItemViewModel tab, bool recordHistory = true)
    {
        int idx = _tabs.IndexOf(tab);
        if (idx < 0) return;

        if (recordHistory && !string.IsNullOrWhiteSpace(tab.Path))
            _app.RecordClosedTab(tab.SearchOriginPath ?? tab.Path, tab.Title, tab.BrowserHost.ExportHistory());

        // 关掉双栏中的一栏：退出双栏，焦点交给另一栏
        TabItemViewModel? otherPane = null;
        if (IsPaneTab(tab))
        {
            otherPane = _paneTabs[0] == tab ? _paneTabs[1] : _paneTabs[0];
            _paneTabs[0] = _paneTabs[1] = null;
        }
        if (_previousActiveTab == tab) _previousActiveTab = null;

        _tabs.RemoveAt(idx);
        BrowserContainer.Children.Remove(tab.BrowserHost);
        tab.BrowserHost.Dispose();

        if (_tabs.Count == 0)
        {
            Close();
            return;
        }

        if (_activeTab == tab)
        {
            int nextIdx = Math.Min(idx, _tabs.Count - 1);
            ActivateTab(otherPane ?? _tabs[nextIdx]);
        }
        else
        {
            LayoutPanes();
            RebuildTabStrip();
        }
    }

    private void ReopenLastClosedTab() => ReopenClosedTab(0);

    private void ReopenClosedTab(int index)
    {
        if (_app.TakeClosedTab(index) is not { } rec) return;
        CreateTab(rec.Path, activate: true, history: rec.History);
    }

    /// <summary>“最近关闭的标签页”子菜单：最近的在上，带关闭时间，点击即恢复（含浏览历史）。</summary>
    private MenuItem BuildRecentlyClosedMenu()
    {
        var root = new MenuItem { Header = "最近关闭的标签页" };
        var list = _app.ClosedTabs;
        for (int i = 0; i < list.Count; i++)
        {
            int index = i;
            var rec = list[i];
            var mi = MakeMenuItem(i == 0 ? $"{rec.Title}    (Ctrl+Shift+T)" : rec.Title, () => ReopenClosedTab(index));
            mi.ToolTip = $"{rec.Path}\n关闭于 {rec.ClosedUtc.ToLocalTime():MM-dd HH:mm}";
            mi.Icon = new Image { Source = _iconService.GetIconForPath(rec.Path), Width = 16, Height = 16 };
            root.Items.Add(mi);
        }
        if (list.Count == 0)
            root.Items.Add(new MenuItem { Header = "（暂无）", IsEnabled = false });
        return root;
    }

    private void SwitchTabByOffset(int delta)
    {
        if (_tabs.Count <= 1 || _activeTab == null) return;
        int cur = _tabs.IndexOf(_activeTab);
        int next = (cur + delta) % _tabs.Count;
        if (next < 0) next += _tabs.Count;
        ActivateTab(_tabs[next]);
    }

    private void TogglePinTab(TabItemViewModel tab)
    {
        tab.IsPinned = !tab.IsPinned;
        _tabs.Remove(tab);
        int pinCount = _tabs.Count(t => t.IsPinned);
        _tabs.Insert(pinCount, tab);
        RebuildTabStrip();
    }

    private void BookmarkAllOpenTabs()
    {
        if (_tabs.Count == 0) return;
        var dlg = new BookmarkEditDialog("为所有打开的标签页添加书签", $"标签组 {DateTime.Now:MM-dd HH:mm}", string.Empty, isFolder: true)
        {
            Owner = this
        };
        if (dlg.ShowDialog() == true)
        {
            _bookmarkService.AddAllTabsAsFolder(dlg.BookmarkName, _tabs.Select(t => (t.Title, t.Path)));
            RebuildBookmarkBar();
        }
    }

    private void SyncActiveTabChrome()
    {
        if (_activeTab == null) return;
        Title = $"{_activeTab.Title} - PureClover";
        BtnBack.IsEnabled = _activeTab.BrowserHost.CanGoBack;
        BtnForward.IsEnabled = _activeTab.BrowserHost.CanGoForward;
        CurrentPathIcon.Source = _activeTab.Icon;
        SearchPlaceholder.Text = $"在 {_activeTab.Title} 中搜索";

        BtnUp.IsEnabled = _activeTab.BrowserHost.CanGoUp;
        RebuildBreadcrumbs();
        UpdateStarGlyph();
        SyncSearchBoxWithActiveTab();
    }

    #endregion

    #region 经典 Chrome/Clover 梯形融合标签栏与拖出分离新窗口

    private double ComputeNormalTabWidth()
    {
        // 标签条可用宽度 = 标签区宽度 - 新建按钮 - 始终保留的拖动窗口空白；相邻标签重叠 9px。
        // 标签再多也只压缩标签宽度，不侵占右侧这块拖动区（Chrome 的做法）
        double stripWidth = TabStripHost.ActualWidth > 0 ? TabStripHost.ActualWidth : ActualWidth - 170;
        double availWidth = Math.Max(160, stripWidth - 36 - WindowDragReserve);
        int pinCount = _tabs.Count(t => t.IsPinned);
        int normalCount = Math.Max(1, _tabs.Count - pinCount);
        double overlap = 9 * Math.Max(0, _tabs.Count - 1);
        return Math.Floor(Math.Clamp((availWidth + overlap - pinCount * 46) / normalCount, MinTabWidth, 220));
    }

    private const double WindowDragReserve = 110;
    private const double MinTabWidth = 46;
    // 窄于此宽度的普通标签只显示图标（与固定标签同样式），标题放到悬停提示里
    private const double CompactTabWidth = 92;
    // 不显示标题时，窄于此宽度就放不下“图标 + 关闭”两个位置
    private const double TwoSlotTabWidth = 62;

    private void RebuildTabStrip()
    {
        // 拖动中重建会销毁正在移动的标签元素；松手归位后 FinishTabDrag 会统一重建
        if (_isTabDragging) return;
        TabStripPanel.Children.Clear();
        double normalWidth = ComputeNormalTabWidth();
        _lastTabWidth = normalWidth;

        for (int i = 0; i < _tabs.Count; i++)
        {
            var tab = _tabs[i];
            var el = BuildTrapezoidTabElement(tab, i, normalWidth);
            TabStripPanel.Children.Add(el);
        }
    }

    private Grid BuildTrapezoidTabElement(TabItemViewModel tab, int index, double normalWidth)
    {
        // 双栏时两栏的标签都画成“已打开”样式，标题颜色区分当前操作的那一栏
        bool active = tab == _activeTab || IsPaneTab(tab);
        double w = tab.IsPinned ? 46 : normalWidth;
        bool iconOnly = tab.IsPinned || w < CompactTabWidth;
        double h = 27;

        var root = new Grid
        {
            Width = w,
            Height = h,
            Margin = index == 0 ? new Thickness(0) : new Thickness(-9, 0, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = tab.Path.StartsWith("::{") || ExplorerBrowserHost.IsSearchPath(tab.Path) ? tab.Title : $"{tab.Title}\n{tab.Path}",
            AllowDrop = true,
            Background = Brushes.Transparent
        };
        Panel.SetZIndex(root, active ? 100 : (50 - index));
        WindowChrome.SetIsHitTestVisibleInChrome(root, true);

        var bgPath = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(BuildTabOutline(w, active ? h : h - 1)),
            Fill = (Brush)FindResource(active ? "TabActiveBackground" : "TabInactiveBackground"),
            Stroke = (Brush)FindResource("TabBorderBrush"),
            StrokeThickness = 1,
            StrokeLineJoin = PenLineJoin.Round
        };
        root.Children.Add(bgPath);

        // 激活标签盖住标签栏底部的 1px 基线，与下方书签栏连成一体
        if (active)
        {
            var bottomMask = new Border
            {
                Height = 1,
                Margin = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = (Brush)FindResource("TabActiveBackground")
            };
            root.Children.Add(bottomMask);
        }

        root.MouseEnter += (_, _) =>
        {
            if (tab != _activeTab)
                bgPath.Fill = (Brush)FindResource("TabHoverBackground");
        };
        root.MouseLeave += (_, _) =>
        {
            if (tab != _activeTab)
                bgPath.Fill = (Brush)FindResource("TabInactiveBackground");
        };

        // 鼠标交互：中键关闭、双击关闭、单击激活、拖拽重排 / 拖出分离新窗口
        root.MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                e.Handled = true;
                CloseTab(tab);
            }
        };
        root.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (e.ClickCount == 2 && _settingsService.Current.DoubleClickToCloseTab)
            {
                CloseTab(tab);
                return;
            }
            // 拖动排序 / 拖出分离由标签条统一接管（见 MainWindow.TabDrag.cs）
            BeginTabPress(tab, e);
        };
        root.DragEnter += (_, e) => BeginTabDragHover(tab, e);
        root.DragLeave += (_, _) => EndTabDragHover(tab);
        root.DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = GetFileDropEffect(e, tab.Path);
                e.Handled = true;
            }
        };
        root.Drop += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                EndTabDragHover(tab);
                DropFilesInto(e, tab.Path);
                e.Handled = true;
            }
        };

        // 右键菜单按需构建：每次重建标签条都为每个标签预建菜单（含终端图标查询）代价很高
        root.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            var menu = BuildTabContextMenu(tab);
            menu.PlacementTarget = root;
            menu.IsOpen = true;
        };

        // 内容布局（与 Chrome 一致）：
        //  宽：图标 + 标题 + 关闭；窄（不显示标题）：图标 + 关闭；
        //  特别窄（只放得下一个图标位）：平时显示图标，当前标签或鼠标悬停时换成关闭按钮。固定标签始终只显示图标。
        bool showTitle = !iconOnly;
        bool singleSlot = !tab.IsPinned && iconOnly && w < TwoSlotTabWidth;
        bool hasClose = !tab.IsPinned;

        var content = new Grid
        {
            Margin = showTitle ? new Thickness(15, 1, 12, 0) : new Thickness(12, 1, 12, 0),
            HorizontalAlignment = showTitle ? HorizontalAlignment.Stretch : HorizontalAlignment.Center
        };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = showTitle ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconImg = new Image
        {
            Source = tab.Icon,
            Width = 16,
            Height = 16,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetColumn(iconImg, 0);
        content.Children.Add(iconImg);

        if (showTitle)
        {
            var title = new TextBlock
            {
                Text = tab.Title,
                FontSize = 12,
                Foreground = (Brush)FindResource(tab == _activeTab ? "PrimaryText" : "SecondaryText"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 4, 1),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(title, 1);
            content.Children.Add(title);
        }

        if (hasClose)
        {
            var closeBtn = new Button
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = showTitle || singleSlot ? new Thickness(0) : new Thickness(4, 0, 0, 0),
                Style = (Style)FindResource("TabCloseButton"),
                ToolTip = "关闭标签页 (Ctrl+W)"
            };
            closeBtn.Click += (_, e) =>
            {
                e.Handled = true;
                CloseTab(tab);
            };
            Grid.SetColumn(closeBtn, singleSlot ? 0 : 2);
            content.Children.Add(closeBtn);

            if (singleSlot)
            {
                // 一个位置轮流显示：当前标签显示关闭按钮，其他标签悬停时才把图标换成关闭按钮
                void ShowClose(bool show)
                {
                    closeBtn.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                    iconImg.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
                }
                ShowClose(tab == _activeTab);
                root.MouseEnter += (_, _) => ShowClose(true);
                root.MouseLeave += (_, _) => ShowClose(tab == _activeTab);
            }
        }

        root.Children.Add(content);
        return root;
    }

    /// <summary>
    /// 标签轮廓（Chrome / Clover 式梯形，底部不闭合）。水平线落在 0.5 像素上，1px 描边落在整像素内，
    /// 不会因为跨两个像素而发灰发糊；底部两侧是外翻的小圆脚，与相邻标签自然衔接。
    /// </summary>
    private static string BuildTabOutline(double w, double bottom)
    {
        const double slant = 11;   // 底边外侧到顶边内侧的水平距离
        const double r = 3;        // 顶部圆角
        string F(double v) => v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        return $"M 0,{F(bottom)} Q 3,{F(bottom)} 3.8,{F(bottom - 3)} " +
               $"L {F(slant - 1.4)},{F(r + 0.2)} Q {F(slant)},0.5 {F(slant + r)},0.5 " +
               $"L {F(w - slant - r)},0.5 Q {F(w - slant)},0.5 {F(w - slant + 1.4)},{F(r + 0.2)} " +
               $"L {F(w - 3.8)},{F(bottom - 3)} Q {F(w - 3)},{F(bottom)} {F(w)},{F(bottom)}";
    }

    /// <summary>从程序图标里取与目标尺寸（按当前 DPI 换算成像素）最接近的那一帧，直接显示不缩放才清晰。</summary>
    private ImageSource LoadAppIconFrame(double dipSize)
    {
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int wanted = (int)Math.Round(dipSize * scale);
        var decoder = new System.Windows.Media.Imaging.IconBitmapDecoder(
            new Uri("pack://application:,,,/Assets/PureClover.ico"),
            System.Windows.Media.Imaging.BitmapCreateOptions.None,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        return decoder.Frames
            .OrderBy(f => f.PixelWidth >= wanted ? 0 : 1)        // 优先不小于目标的帧（缩小比放大清晰）
            .ThenBy(f => Math.Abs(f.PixelWidth - wanted))
            .ThenByDescending(f => f.Format.BitsPerPixel)
            .First();
    }

    private ContextMenu BuildTabContextMenu(TabItemViewModel tab)
    {
        var menu = new ContextMenu();
        menu.Items.Add(MakeMenuItem("新建标签页 (Ctrl+T)", () => CreateTab(GetDefaultNewTabPath())));
        menu.Items.Add(MakeMenuItem("复制当前标签页", () => CreateTab(tab.Path, history: tab.BrowserHost.ExportHistory())));
        menu.Items.Add(MakeMenuItem("在新窗口中分离打开", () =>
        {
            string p = tab.Path;
            if (_tabs.Count > 1) CloseTab(tab, recordHistory: false);
            OpenNewIndependentWindow(p);
        }));
        menu.Items.Add(MakeMenuItem(tab.IsPinned ? "取消固定标签页" : "固定标签页", () => TogglePinTab(tab)));
        if (IsPaneTab(tab))
            menu.Items.Add(MakeMenuItem("退出双栏 (Ctrl+\\)", ExitSplit));
        else
            menu.Items.Add(MakeMenuItem("在另一栏中打开（双栏）", () => OpenInSplit(tab)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("添加到书签栏 (Ctrl+D)", () => AddPathToBookmarksWithDialog(tab.Title, tab.Path)));
        menu.Items.Add(MakeMenuItem("为所有标签页添加书签 (Ctrl+Shift+D)", BookmarkAllOpenTabs));
        menu.Items.Add(BuildCopyPathMenu("复制文件夹路径", () => new List<string> { tab.Path }));
        var primaryTerm = TerminalService.GetPrimaryTerminal(_settingsService.Current);
        if (primaryTerm != null)
        {
            menu.Items.Add(MakeMenuItem($"在此处打开 {primaryTerm.Name}", () => LaunchTerminal(primaryTerm, tab.Path)));
        }
        var enabledTerms = TerminalService.GetEnabledTerminals(_settingsService.Current);
        if (enabledTerms.Count > 1)
        {
            var moreMenu = new MenuItem { Header = "使用其他终端打开" };
            foreach (var term in enabledTerms.Skip(1))
            {
                var captured = term;
                var sub = MakeMenuItem(captured.Name, () => LaunchTerminal(captured, tab.Path));
                var termIcon = _iconService.GetIconForPath(captured.ExecutablePath);
                if (termIcon != null)
                    sub.Icon = new Image { Source = termIcon, Width = 16, Height = 16 };
                moreMenu.Items.Add(sub);
            }
            menu.Items.Add(moreMenu);
        }
        menu.Items.Add(MakeMenuItem("在系统原版资源管理器中打开", () => OpenInSystemExplorer(tab.Path)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("关闭标签页 (Ctrl+W)", () => CloseTab(tab)));
        menu.Items.Add(MakeMenuItem("关闭其他标签页", () =>
        {
            foreach (var o in _tabs.Where(t => t != tab && !t.IsPinned).ToList()) CloseTab(o);
        }));
        menu.Items.Add(MakeMenuItem("关闭右侧标签页", () =>
        {
            int idx = _tabs.IndexOf(tab);
            foreach (var r in _tabs.Skip(idx + 1).Where(t => !t.IsPinned).ToList()) CloseTab(r);
        }));
        menu.Items.Add(BuildRecentlyClosedMenu());
        return menu;
    }

    private static MenuItem MakeMenuItem(string header, Action action)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += (_, _) => action();
        return mi;
    }

    #endregion

    #region 书签栏 UI 与交互

    private void RebuildBookmarkBar()
    {
        BookmarkBarPanel.Children.Clear();

        foreach (var item in _bookmarkService.Store.BookmarkBar)
            BookmarkBarPanel.Children.Add(BuildBookmarkButton(item, _bookmarkService.Store.BookmarkBar));

        if (_bookmarkService.Store.BookmarkBar.Count == 0)
        {
            BookmarkBarPanel.Children.Add(new TextBlock
            {
                Text = "将文件夹拖放到此处，或按 Ctrl+D 收藏当前目录",
                FontSize = 12,
                Foreground = (Brush)FindResource("MutedText"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 1, 0, 1)
            });
        }

        BtnOtherBookmarks.Visibility = _bookmarkService.Store.OtherBookmarks.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        UpdateStarGlyph();
    }

    private Button BuildBookmarkButton(BookmarkItem item, ObservableCollection<BookmarkItem> ownerList)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (item.Icon != null)
        {
            panel.Children.Add(new Image
            {
                Source = item.Icon,
                Width = 16,
                Height = 16,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        panel.Children.Add(new TextBlock
        {
            Text = item.IsFolder ? $"{item.Name} ▾" : item.Name,
            FontSize = 12,
            Foreground = (Brush)FindResource("PrimaryText"),
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 145,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var btn = new Button
        {
            Content = panel,
            Height = 22,
            Padding = new Thickness(6, 0, 7, 0),
            Margin = new Thickness(0, 0, 2, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = item.IsFolder ? $"{item.Name}（{item.Children.Count} 项）" : item.Path,
            FocusVisualStyle = null,
            Template = BuildFlatPillButtonTemplate()
        };

        btn.Click += (_, _) =>
        {
            if (item.IsFolder) ShowBookmarkFolderPopup(btn, item);
            else OpenBookmarkWithModifiers(item.Path);
        };

        btn.MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                e.Handled = true;
                if (item.IsFolder)
                {
                    foreach (var child in item.Children.Where(c => !c.IsFolder))
                        CreateTab(child.Path, activate: false);
                }
                else OpenBookmark(item.Path, alternate: true);
            }
        };

        btn.ContextMenu = BuildBookmarkItemContextMenu(item, ownerList);
        return btn;
    }

    private ControlTemplate BuildFlatPillButtonTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var borderFactory = new FrameworkElementFactory(typeof(Border), "Bd");
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
        borderFactory.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        borderFactory.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });

        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(cp);

        template.VisualTree = borderFactory;

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, FindResource("HoverBackground"), "Bd"));
        template.Triggers.Add(hoverTrigger);
        return template;
    }

    private ContextMenu BuildBookmarkItemContextMenu(BookmarkItem item, ObservableCollection<BookmarkItem> ownerList)
    {
        var menu = new ContextMenu();
        if (!item.IsFolder)
        {
            menu.Items.Add(MakeMenuItem("在当前标签打开", () => NavigateActiveTab(item.Path)));
            menu.Items.Add(MakeMenuItem("在新标签中打开", () => CreateTab(item.Path, activate: true)));
            menu.Items.Add(MakeMenuItem("在新标签中后台打开", () => CreateTab(item.Path, activate: false)));
            menu.Items.Add(MakeMenuItem("在新窗口中打开", () => OpenNewIndependentWindow(item.Path)));
            menu.Items.Add(new Separator());
        }
        else
        {
            menu.Items.Add(MakeMenuItem("全部在新标签中打开", () =>
            {
                foreach (var c in item.Children.Where(x => !x.IsFolder)) CreateTab(c.Path, activate: false);
            }));
            menu.Items.Add(MakeMenuItem("添加当前目录到此文件夹", () =>
            {
                if (_activeTab != null) _bookmarkService.AddBookmark(_activeTab.Title, _activeTab.Path, item.Children);
            }));
            menu.Items.Add(new Separator());
        }

        menu.Items.Add(MakeMenuItem("编辑...", () => EditBookmarkItem(item)));
        int idx = ownerList.IndexOf(item);
        if (idx > 0)
            menu.Items.Add(MakeMenuItem("向左移动", () => { ownerList.Move(idx, idx - 1); _bookmarkService.Save(); }));
        if (idx >= 0 && idx < ownerList.Count - 1)
            menu.Items.Add(MakeMenuItem("向右移动", () => { ownerList.Move(idx, idx + 1); _bookmarkService.Save(); }));
        menu.Items.Add(MakeMenuItem("删除", () => _bookmarkService.RemoveBookmark(item)));
        return menu;
    }

    private void ShowBookmarkFolderPopup(UIElement anchor, BookmarkItem folder)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        if (folder.Children.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "（空文件夹）", IsEnabled = false });
        }
        else
        {
            foreach (var child in folder.Children)
            {
                menu.Items.Add(BuildBookmarkMenuItem(child, menu));
            }
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("将当前目录添加到此文件夹", () =>
        {
            if (_activeTab != null) _bookmarkService.AddBookmark(_activeTab.Title, _activeTab.Path, folder.Children);
        }));
        menu.IsOpen = true;
    }

    /// <summary>书签文件夹下拉里的一项；子文件夹展开为子菜单（支持多级）。</summary>
    private MenuItem BuildBookmarkMenuItem(BookmarkItem item, ContextMenu rootMenu)
    {
        var mi = new MenuItem
        {
            Header = item.Name,
            ToolTip = item.IsFolder ? null : item.Path,
            Icon = item.Icon != null ? new Image { Source = item.Icon, Width = 16, Height = 16 } : null
        };
        if (item.IsFolder)
        {
            foreach (var child in item.Children)
                mi.Items.Add(BuildBookmarkMenuItem(child, rootMenu));
            if (item.Children.Count == 0)
                mi.Items.Add(new MenuItem { Header = "（空文件夹）", IsEnabled = false });
            return mi;
        }
        mi.Click += (_, _) => OpenBookmarkWithModifiers(item.Path);
        // 中键点菜单项：与书签栏一致，按“相反”方式打开
        mi.PreviewMouseUp += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle) return;
            e.Handled = true;
            rootMenu.IsOpen = false;
            OpenBookmark(item.Path, alternate: true);
        };
        return mi;
    }

    private void OpenBookmarkWithModifiers(string path)
    {
        var mods = Keyboard.Modifiers;
        if (mods.HasFlag(ModifierKeys.Shift)) OpenNewIndependentWindow(path);
        else OpenBookmark(path, alternate: mods.HasFlag(ModifierKeys.Control));
    }

    /// <summary>
    /// 按设置打开书签。alternate 为 true（Ctrl+单击、中键）时用“相反”方式：
    /// 设置为当前标签打开 → 新标签打开；设置为新标签打开 → 当前标签打开。
    /// </summary>
    private void OpenBookmark(string path, bool alternate)
    {
        var s = _settingsService.Current;
        var mode = s.BookmarkOpenMode;
        if (alternate)
            mode = mode == BookmarkOpenMode.CurrentTab ? BookmarkOpenMode.NewTab : BookmarkOpenMode.CurrentTab;

        if (s.BookmarkReuseExistingTab)
        {
            string key = path.TrimEnd('\\');
            var existing = _tabs.FirstOrDefault(t => string.Equals(t.Path.TrimEnd('\\'), key, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                // 后台打开模式下目标已存在就什么都不做，保持停留在当前标签
                if (existing != _activeTab && mode != BookmarkOpenMode.NewBackgroundTab) ActivateTab(existing);
                return;
            }
        }

        switch (mode)
        {
            case BookmarkOpenMode.NewTab: CreateTab(path, activate: true); break;
            case BookmarkOpenMode.NewBackgroundTab: CreateTab(path, activate: false); break;
            default: NavigateActiveTab(path); break;
        }
    }

    private void OnBookmarkBarRightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement fe && FindAncestor<Button>(fe) != null)
            return;

        var menu = new ContextMenu();
        menu.Items.Add(MakeMenuItem("添加当前目录到书签栏 (Ctrl+D)", () =>
        {
            if (_activeTab != null) AddPathToBookmarksWithDialog(_activeTab.Title, _activeTab.Path);
        }));
        menu.Items.Add(MakeMenuItem("为所有打开的标签页添加书签 (Ctrl+Shift+D)", BookmarkAllOpenTabs));
        menu.Items.Add(MakeMenuItem("新建书签...", () => AddPathToBookmarksWithDialog(string.Empty, string.Empty)));
        menu.Items.Add(MakeMenuItem("新建书签文件夹...", () =>
        {
            var dlg = new BookmarkEditDialog("新建书签文件夹", "新建文件夹", string.Empty, isFolder: true) { Owner = this };
            if (dlg.ShowDialog() == true) _bookmarkService.AddFolder(dlg.BookmarkName);
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("隐藏书签栏 (Ctrl+Shift+B)", ToggleBookmarkBar));
        menu.IsOpen = true;
    }

    private void OnOtherBookmarksClick(object sender, RoutedEventArgs e)
    {
        var pseudo = new BookmarkItem { Name = "其他书签", IsFolder = true, Children = _bookmarkService.Store.OtherBookmarks };
        ShowBookmarkFolderPopup(BtnOtherBookmarks, pseudo);
    }

    private void OnBookmarkBarDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnBookmarkBarDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            foreach (var p in paths)
            {
                if (Directory.Exists(p))
                    _bookmarkService.AddBookmark(System.IO.Path.GetFileName(p.TrimEnd('\\')), p);
            }
        }
    }

    private void AddPathToBookmarksWithDialog(string name, string path)
    {
        var dlg = new BookmarkEditDialog("添加到书签栏", name, path, isFolder: false) { Owner = this };
        if (dlg.ShowDialog() == true)
            _bookmarkService.AddBookmark(dlg.BookmarkName, dlg.BookmarkPath);
    }

    private void EditBookmarkItem(BookmarkItem item)
    {
        var dlg = new BookmarkEditDialog(item.IsFolder ? "重命名文件夹" : "编辑书签", item.Name, item.Path, item.IsFolder) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            item.Name = dlg.BookmarkName;
            if (!item.IsFolder)
            {
                item.Path = dlg.BookmarkPath;
                item.Icon = _iconService.GetIconForPath(item.Path);
            }
            _bookmarkService.Save();
        }
    }

    private void UpdateStarGlyph()
    {
        if (_activeTab == null) return;
        bool bookmarked = _bookmarkService.FindByPath(_activeTab.Path) != null;
        BtnStarBookmark.Content = bookmarked ? "\uE735" : "\uE734";
        BtnStarBookmark.Foreground = (Brush)FindResource(bookmarked ? "AccentBrush" : "SecondaryText");
        BtnStarBookmark.ToolTip = bookmarked ? "已收藏（点击可移除）" : "收藏当前目录到书签栏 (Ctrl+D)";
    }

    private void OnStarBookmarkClick(object sender, RoutedEventArgs e)
    {
        if (_activeTab == null) return;
        var existing = _bookmarkService.FindByPath(_activeTab.Path);
        if (existing != null)
        {
            var res = MessageBox.Show(this, $"“{existing.Name}”已在书签栏中，是否从书签栏移除？", "书签", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res == MessageBoxResult.Yes)
                _bookmarkService.RemoveBookmark(existing);
        }
        else
        {
            AddPathToBookmarksWithDialog(_activeTab.Title, _activeTab.Path);
        }
    }

    #endregion

    #region 面包屑地址栏与本地目录搜索

    // 面包屑按钮持有的 PIDL，重建时统一释放
    private readonly List<IntPtr> _breadcrumbPidls = new();

    /// <summary>
    /// 按当前位置在 Shell 命名空间中的层级生成面包屑（与系统地址栏一致：经“此电脑”打开的“下载”显示为
    /// 此电脑 › 下载，而不是 C: › 用户 › … › Downloads），每级后面的箭头列出该级下的子文件夹。
    /// </summary>
    private void RebuildBreadcrumbs()
    {
        BreadcrumbPanel.Children.Clear();
        foreach (var p in _breadcrumbPidls) ShellPidl.Free(p);
        _breadcrumbPidls.Clear();

        var tab = _activeTab;
        if (tab == null) return;
        IntPtr current = tab.BrowserHost.CurrentPidl;
        if (current == IntPtr.Zero)
        {
            // 标签首次导航尚未完成
            BreadcrumbPanel.Children.Add(MakeBreadcrumbText(tab.Title));
            return;
        }

        var chain = ShellPidl.GetAncestry(current);
        _breadcrumbPidls.AddRange(chain.Select(c => c.Pidl));
        bool withChevrons = !ExplorerBrowserHost.IsSearchPath(tab.Path);

        if (withChevrons && !ShellPidl.IsDesktop(chain[0].Pidl))
        {
            // 最前面的箭头列出桌面层级（快速访问、此电脑、网络……）
            IntPtr root = ShellPidl.GetRoot(current);
            _breadcrumbPidls.Add(root);
            BreadcrumbPanel.Children.Add(MakeBreadcrumbChevron(root, chain[0].Pidl));
        }
        for (int i = 0; i < chain.Count; i++)
        {
            BreadcrumbPanel.Children.Add(MakeBreadcrumbButton(chain[i].Label, chain[i].Pidl));
            if (withChevrons)
                BreadcrumbPanel.Children.Add(MakeBreadcrumbChevron(chain[i].Pidl, i + 1 < chain.Count ? chain[i + 1].Pidl : IntPtr.Zero));
        }

        // 路径过长时与系统地址栏一样保留末端（当前目录）可见
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => BreadcrumbScroll.ScrollToRightEnd());
    }

    private TextBlock MakeBreadcrumbText(string label)
    {
        var tb = new TextBlock { Text = label, FontSize = 12, Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
        return tb;
    }

    private Button MakeBreadcrumbButton(string label, IntPtr pidl)
    {
        var btn = new Button
        {
            Content = new TextBlock { Text = label, FontSize = 12, Foreground = (Brush)FindResource("PrimaryText") },
            Height = 20,
            Padding = new Thickness(4, 0, 4, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Arrow,
            Template = BuildFlatPillButtonTemplate()
        };
        btn.Click += (_, e) =>
        {
            e.Handled = true;
            _activeTab?.BrowserHost.NavigateToPidl(pidl, focusView: true);
        };
        btn.MouseDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle) return;
            e.Handled = true;
            string? target = ShellPidl.GetDisplayName(pidl, SIGDN.FILESYSPATH) ?? ShellPidl.GetDisplayName(pidl, SIGDN.DESKTOPABSOLUTEPARSING);
            if (target != null) CreateTab(target, activate: false);
        };
        return btn;
    }

    /// <summary>分隔箭头：与系统地址栏一样，点击列出该层下的子文件夹，当前所在的子文件夹加粗。</summary>
    private Button MakeBreadcrumbChevron(IntPtr parentPidl, IntPtr currentChildPidl)
    {
        var btn = new Button
        {
            Content = new TextBlock
            {
                Text = "\uE76C",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 8,
                Foreground = (Brush)FindResource("SecondaryText")
            },
            Width = 16,
            Height = 20,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Arrow,
            Template = BuildFlatPillButtonTemplate()
        };
        btn.Click += async (_, e) =>
        {
            e.Handled = true;
            // 面包屑可能在枚举期间因导航完成而重建并释放原 PIDL，这里各自复制一份
            IntPtr parent = ShellPidl.Clone(parentPidl);
            IntPtr currentChild = ShellPidl.Clone(currentChildPidl);
            bool includeHidden = ShellViewOptions.ShowHiddenItems;
            var children = await Task.Run(() => ShellPidl.ListChildFolders(parent, includeHidden));
            ShellPidl.Free(parent);

            var menu = new ContextMenu
            {
                PlacementTarget = btn,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                MaxHeight = 520
            };
            if (children.Count == 0)
                menu.Items.Add(new MenuItem { Header = "（没有子文件夹）", IsEnabled = false });
            foreach (var (label, childPidl) in children)
            {
                var mi = new MenuItem
                {
                    Header = label,
                    Icon = new Image { Source = _iconService.GetIconForPidl(childPidl, string.Empty), Width = 16, Height = 16 },
                    FontWeight = ShellPidl.AreEqual(childPidl, currentChild) ? FontWeights.Bold : FontWeights.Normal
                };
                mi.Click += (_, _) => _activeTab?.BrowserHost.NavigateToPidl(childPidl, focusView: true);
                menu.Items.Add(mi);
            }
            ShellPidl.Free(currentChild);
            // 菜单项点击（浏览器会自行复制 PIDL）处理完之后再释放
            menu.Closed += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                foreach (var c in children) ShellPidl.Free(c.Pidl);
            });
            menu.IsOpen = true;
        };
        return btn;
    }

    private void EnterAddressEditMode()
    {
        if (_activeTab == null) return;
        BreadcrumbLayer.Visibility = Visibility.Collapsed;
        AddressTextBox.Visibility = Visibility.Visible;
        _suppressAddressSuggest = true;
        AddressTextBox.Text = _activeTab.Path.StartsWith("::{") || _activeTab.Path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ||
                              ExplorerBrowserHost.IsSearchPath(_activeTab.Path)
            ? _activeTab.Title
            : _activeTab.Path;
        _suppressAddressSuggest = false;
        // 推迟到输入处理之后：同步聚焦时，触发编辑的那次鼠标抬起会落到文本框上，把全选变成光标定位
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (AddressTextBox.Visibility != Visibility.Visible) return;
            FocusTextInput(AddressTextBox);
        });
    }

    /// <summary>
    /// 把键盘焦点交给 WPF 文本框并全选。焦点在原生文件列表（子窗口）里时，WPF 窗口本身没有 Win32 焦点，
    /// 直接 Keyboard.Focus 会静默失败（文本框不获得焦点、全选不显示高亮），要先把 Win32 焦点拿回主窗口。
    /// </summary>
    private void FocusTextInput(TextBox box)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (NativeMethods.GetFocus() != hwnd)
            NativeMethods.SetFocus(hwnd);
        Keyboard.Focus(box);
        box.SelectAll();
    }

    private void ExitAddressEditMode()
    {
        AddressTextBox.Visibility = Visibility.Collapsed;
        BreadcrumbLayer.Visibility = Visibility.Visible;
    }

    private void OnAddressBlankClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindAncestor<Button>(d) != null)
            return;
        e.Handled = true;
        EnterAddressEditMode();
    }

    private void OnAddressTextBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            string target = AddressSuggestPopup.IsOpen && AddressSuggestList.SelectedItem is AddressSuggestion sel
                ? sel.Path
                : AddressTextBox.Text.Trim();
            AddressSuggestPopup.IsOpen = false;
            ExitAddressEditMode();
            NavigateFromAddressBar(target);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (AddressSuggestPopup.IsOpen) AddressSuggestPopup.IsOpen = false;
            else ExitAddressEditMode();
            e.Handled = true;
        }
        else
        {
            HandleAddressSuggestNavigationKey(e);
        }
    }

    private void OnAddressTextBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // 点击补全列表时焦点不离开文本框（列表不可聚焦），这里只处理真正离开
        AddressSuggestPopup.IsOpen = false;
        ExitAddressEditMode();
    }

    private void NavigateActiveTab(string path) => _activeTab?.BrowserHost.Navigate(path, focusView: true);

    // 本地目录搜索
    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ScheduleNativeSearch();
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            RunNativeSearchNow();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchResultsPopup.IsOpen = false;
            SearchTextBox.Clear(); // 清空即退出搜索、回到原目录
            _activeTab?.BrowserHost.FocusView();
            e.Handled = true;
        }
    }

    private void OnSearchTriggerClick(object sender, RoutedEventArgs e) => RunNativeSearchNow();
    private void OnCloseSearchPopupClick(object sender, RoutedEventArgs e) => SearchResultsPopup.IsOpen = false;

    private async void ExecuteLocalSearch()
    {
        string keyword = SearchTextBox.Text.Trim();
        if (string.IsNullOrEmpty(keyword) || _activeTab == null) return;

        string rootDir = _activeTab.Path;
        if (!Directory.Exists(rootDir))
        {
            SearchStatusText.Text = "请在具体磁盘或文件夹内搜索";
            SearchResultsList.ItemsSource = null;
            SearchResultsPopup.IsOpen = true;
            return;
        }

        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        SearchStatusText.Text = $"正在搜索“{keyword}”...";
        SearchResultsList.ItemsSource = null;
        SearchResultsPopup.IsOpen = true;

        var rawMatches = await Task.Run(() =>
        {
            var found = new List<(string FullPath, bool IsDir)>();
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.System
            };
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(rootDir, "*", opts))
                {
                    if (token.IsCancellationRequested) break;
                    string name = System.IO.Path.GetFileName(entry);
                    if (name.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add((entry, Directory.Exists(entry)));
                        if (found.Count >= 120) break;
                    }
                }
            }
            catch { }
            return found;
        }, token);

        if (token.IsCancellationRequested) return;

        var uiItems = rawMatches.Select(m => new SearchResultItem
        {
            Name = System.IO.Path.GetFileName(m.FullPath),
            FullPath = m.FullPath,
            RelativeDir = System.IO.Path.GetRelativePath(rootDir, System.IO.Path.GetDirectoryName(m.FullPath) ?? rootDir),
            IsDirectory = m.IsDir,
            Icon = _iconService.GetIconForPath(m.FullPath)
        }).ToList();

        SearchResultsList.ItemsSource = uiItems;
        SearchStatusText.Text = uiItems.Count >= 120
            ? "已找到超过 120 个匹配项（仅显示前 120 项，双击打开）"
            : $"共找到 {uiItems.Count} 个匹配项（双击打开）";
    }

    private void OnSearchResultDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SearchResultsList.SelectedItem is not SearchResultItem item) return;
        SearchResultsPopup.IsOpen = false;
        if (item.IsDirectory)
        {
            NavigateActiveTab(item.FullPath);
        }
        else
        {
            try
            {
                Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
            }
            catch { }
        }
    }

    #endregion

    #region 工具栏与窗口事件处理

    private void OnCloverMenuClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = CloverMenuBtn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        menu.Items.Add(MakeMenuItem("新建窗口 (Ctrl+N)", () => OpenNewIndependentWindow()));
        menu.Items.Add(MakeMenuItem("新建标签页 (Ctrl+T)", () => CreateTab(GetDefaultNewTabPath())));
        menu.Items.Add(BuildRecentlyClosedMenu());
        menu.Items.Add(BuildWorkspaceMenu());
        menu.Items.Add(MakeMenuItem(IsSplit ? "退出双栏 (Ctrl+\\)" : "双栏 (Ctrl+\\)", ToggleSplit));
        menu.Items.Add(MakeMenuItem("快速跳转... (Ctrl+P)", ShowQuickJump));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem(_settingsService.Current.ShowBookmarkBar ? "隐藏书签栏 (Ctrl+Shift+B)" : "显示书签栏 (Ctrl+Shift+B)", ToggleBookmarkBar));
        menu.Items.Add(MakeMenuItem("为所有打开的标签页添加书签 (Ctrl+Shift+D)", BookmarkAllOpenTabs));
        menu.Items.Add(MakeMenuItem(_settingsService.Current.ShowNavigationPane ? "隐藏左侧导航栏" : "显示左侧导航栏", () => OnToggleNavPaneClick(this, new RoutedEventArgs())));
        menu.Items.Add(MakeMenuItem(_settingsService.Current.CatchExplorerWindows ? "关闭系统窗口自动接管" : "开启系统窗口自动接管（无注入）", () => OnToggleCatchExplorerClick(this, new RoutedEventArgs())));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("设置...", () => OnOpenSettingsClick(this, new RoutedEventArgs())));
        menu.Items.Add(MakeMenuItem("关闭窗口", Close));
        menu.Items.Add(MakeMenuItem("退出 PureClover（停止后台运行）", _app.ExitApplication));
        menu.IsOpen = true;
    }

    private void ToggleBookmarkBar()
    {
        _settingsService.Current.ShowBookmarkBar = !_settingsService.Current.ShowBookmarkBar;
        BookmarkBarBorder.Visibility = _settingsService.Current.ShowBookmarkBar ? Visibility.Visible : Visibility.Collapsed;
        _settingsService.Save();
    }

    private void OnTabBarMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_settingsService.Current.MouseWheelSwitchTabs) return;
        SwitchTabByOffset(e.Delta > 0 ? -1 : 1);
        e.Handled = true;
    }

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && e.OriginalSource is FrameworkElement fe && FindAncestor<Button>(fe) == null)
            OnMaximizeRestoreClick(sender, e);
    }

    /// <summary>
    /// 书签栏、功能区选项卡行的空白处与标题栏一样：拖动移动窗口，双击最大化/还原。
    /// 标签多时标题栏可拖动区域变小，这两行提供了大面积的替代拖动区。
    /// </summary>
    private void OnBlankChromeMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d &&
            (FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(d) != null || FindAncestor<TextBox>(d) != null))
            return;
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            OnMaximizeRestoreClick(sender, e);
            return;
        }
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void OnNewTabClick(object sender, RoutedEventArgs e) => CreateTab(GetDefaultNewTabPath());
    private void OnBackClick(object sender, RoutedEventArgs e) => _activeTab?.BrowserHost.GoBack();
    private void OnForwardClick(object sender, RoutedEventArgs e) => _activeTab?.BrowserHost.GoForward();
    private void OnUpClick(object sender, RoutedEventArgs e) => _activeTab?.BrowserHost.GoUp();
    private void OnRefreshClick(object sender, RoutedEventArgs e) => _activeTab?.BrowserHost.RefreshView();

    private void OnToggleNavPaneClick(object sender, RoutedEventArgs e) => TogglePane(PaneKind.Navigation);

    private void OnToggleCatchExplorerClick(object sender, RoutedEventArgs e)
    {
        _settingsService.Current.CatchExplorerWindows = !_settingsService.Current.CatchExplorerWindows;
        _settingsService.Save();
        _app.SyncSettingsAcrossWindows();
    }

    private void UpdatePrimaryTerminalButtonVisual()
    {
        var primary = TerminalService.GetPrimaryTerminal(_settingsService.Current);
        if (primary == null)
        {
            ImgPrimaryTerminal.Visibility = Visibility.Collapsed;
            TxtPrimaryTerminalGlyph.Visibility = Visibility.Visible;
            BtnTerminalPrimary.ToolTip = "在此处打开终端（尚未配置）";
            return;
        }

        BtnTerminalPrimary.ToolTip = $"在此处打开 {primary.Name}（点击右侧箭头可切换其他终端）";
        var icon = File.Exists(primary.ExecutablePath) ? _iconService.GetIconForPath(primary.ExecutablePath) : null;
        if (icon != null)
        {
            ImgPrimaryTerminal.Source = icon;
            ImgPrimaryTerminal.Visibility = Visibility.Visible;
            TxtPrimaryTerminalGlyph.Visibility = Visibility.Collapsed;
        }
        else
        {
            ImgPrimaryTerminal.Visibility = Visibility.Collapsed;
            TxtPrimaryTerminalGlyph.Visibility = Visibility.Visible;
        }
    }

    private void OnOpenPrimaryTerminalClick(object sender, RoutedEventArgs e)
    {
        if (_activeTab == null) return;
        var primary = TerminalService.GetPrimaryTerminal(_settingsService.Current);
        if (primary != null)
            LaunchTerminal(primary, ResolveToolTargetDir());
    }

    private void OnTerminalDropdownRightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ShowTerminalDropdownMenu();
    }

    private void OnOpenTerminalDropdownClick(object sender, RoutedEventArgs e)
    {
        ShowTerminalDropdownMenu();
    }

    private void ShowTerminalDropdownMenu()
    {
        if (_activeTab == null) return;
        var terms = TerminalService.GetEnabledTerminals(_settingsService.Current);
        var menu = new ContextMenu
        {
            PlacementTarget = TerminalSplitBorder,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        for (int i = 0; i < terms.Count; i++)
        {
            var profile = terms[i];
            bool isPrimary = i == 0;
            var mi = new MenuItem
            {
                Header = isPrimary ? $"{profile.Name}  (首选)" : profile.Name,
                FontWeight = isPrimary ? FontWeights.SemiBold : FontWeights.Normal
            };
            var icon = File.Exists(profile.ExecutablePath) ? _iconService.GetIconForPath(profile.ExecutablePath) : null;
            if (icon != null)
            {
                var menuImg = new Image { Source = icon, Width = 15, Height = 15 };
                RenderOptions.SetBitmapScalingMode(menuImg, BitmapScalingMode.HighQuality);
                mi.Icon = menuImg;
            }
            mi.Click += (_, _) => LaunchTerminal(profile, ResolveToolTargetDir());
            menu.Items.Add(mi);

            // 首选项与下方排队项之间用极细分割线区分
            if (isPrimary && terms.Count > 1)
                menu.Items.Add(new Separator());
        }

        menu.Items.Add(new Separator());

        // 快速切换首选项子菜单（选中即排到第一，其余自动向下排队）
        if (terms.Count > 1)
        {
            var setDefaultMenu = new MenuItem { Header = "切换默认首选终端" };
            foreach (var profile in terms)
            {
                var captured = profile;
                var smi = new MenuItem
                {
                    Header = captured.Name,
                    IsChecked = captured == terms[0]
                };
                smi.Click += (_, _) => PromoteTerminalToPrimary(captured);
                setDefaultMenu.Items.Add(smi);
            }
            menu.Items.Add(setDefaultMenu);
        }

        menu.Items.Add(MakeMenuItem("配置终端列表与顺序...", () => OpenSettingsDialog(initialTabIndex: 1)));
        menu.IsOpen = true;
    }

    private void PromoteTerminalToPrimary(TerminalProfile target)
    {
        var list = _settingsService.Current.Terminals;
        int idx = list.FindIndex(t => t.Id == target.Id);
        if (idx > 0)
        {
            var item = list[idx];
            list.RemoveAt(idx);
            list.Insert(0, item);
            item.Enabled = true;
            _settingsService.Save();
            _app.SyncSettingsAcrossWindows();
        }
    }

    private void LaunchTerminal(TerminalProfile profile, string path)
    {
        if (!TerminalService.Launch(profile, path, out string? err) && !string.IsNullOrEmpty(err))
        {
            MessageBox.Show(this, err, "打开终端失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenInSystemExplorer(string path)
    {
        try
        {
            _app.OpenInSystemExplorer(path);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            MessageBox.Show(this, ex.Message, "打开资源管理器失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e) => OpenSettingsDialog(initialTabIndex: 0);

    private void OpenSettingsDialog(int initialTabIndex)
    {
        var dlg = new SettingsWindow(_settingsService, _bookmarkService, initialTabIndex) { Owner = this };
        dlg.ShowDialog();
        if (dlg.SettingsSaved)
            _app.SyncSettingsAcrossWindows();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowStateChanged(object sender, EventArgs e)
    {
        // 最大化时没有可拖动的窗口边缘，标签贴顶（标签上方空白收起）；还原时留出 7px 拖动区
        TitleRow.Height = new GridLength(WindowState == WindowState.Maximized ? 30 : 34);
        ChromeSettings.CaptionHeight = TitleRow.Height.Value;
        if (WindowState == WindowState.Maximized)
        {
            RootBorder.Padding = GetMaximizedOverhang();
            RootBorder.BorderThickness = new Thickness(0);
            MaxRestoreBtn.ToolTip = "向下还原";
            MaxRestoreBtn.Content = "\uE923";
        }
        else
        {
            RootBorder.Padding = new Thickness(0);
            RootBorder.BorderThickness = new Thickness(1);
            MaxRestoreBtn.ToolTip = "最大化";
            MaxRestoreBtn.Content = "\uE922";
        }
        RebuildTabStrip();
    }

    /// <summary>
    /// 无边框窗口最大化时会按“调整边框 + 填充边框”超出屏幕，需要按当前显示器 DPI 内缩，
    /// 固定写 7px 在 125%/150% 缩放下会裁掉标签栏和状态栏边缘。
    /// </summary>
    private Thickness GetMaximizedOverhang()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        uint dpi = hwnd != IntPtr.Zero ? NativeMethods.GetDpiForWindow(hwnd) : 96;
        if (dpi == 0) dpi = 96;
        int padded = NativeMethods.GetSystemMetricsForDpi(NativeMethods.SM_CXPADDEDBORDER, dpi);
        double x = (NativeMethods.GetSystemMetricsForDpi(NativeMethods.SM_CXSIZEFRAME, dpi) + padded) * 96.0 / dpi;
        double y = (NativeMethods.GetSystemMetricsForDpi(NativeMethods.SM_CYSIZEFRAME, dpi) + padded) * 96.0 / dpi;
        return new Thickness(x, y, x, y);
    }

    private void OnWindowClosing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_settingsService.Current.ConfirmOnExitMultipleTabs && _tabs.Count > 1)
        {
            var res = MessageBox.Show(this, $"当前打开了 {_tabs.Count} 个标签页，确定要关闭此窗口吗？", "退出前提示", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }

        // 后台运行时关掉最后一个窗口：不销毁，隐藏待命。下次 Win+E 直接显示，不用重新创建窗口和文件视图，
        // 也就不会出现先在默认位置出现、再跳回上次位置的闪动
        if (!_app.IsExiting && _settingsService.Current.KeepRunningInBackground && _app.OpenWindows.Count == 1)
        {
            e.Cancel = true;
            _app.OnWindowClosing(this);
            Hide();
            PrepareForReuse();
            return;
        }

        _searchCts?.Cancel();
        _bookmarkService.BookmarksChanged -= OnGlobalBookmarksChanged;
        UninstallThreadMessageHook();

        _app.OnWindowClosing(this);

        foreach (var tab in _tabs)
            tab.BrowserHost.Dispose();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        // 标签条宽度在布局完成后才准确
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (ComputeNormalTabWidth() != _lastTabWidth) RebuildTabStrip();
        });
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    #endregion
}
