using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace PureClover.Native;

internal sealed class NavigationCompletedEventArgs : EventArgs
{
    public string DisplayName { get; init; } = string.Empty;
    public string ParsingPath { get; init; } = string.Empty;
    public string FileSystemPath { get; init; } = string.Empty;
    public IntPtr Pidl { get; init; }
    public IntPtr ViewHostHandle { get; init; }
}

/// <summary>
/// 将 Windows 原生 IExplorerBrowser COM 控件托管为 WPF HwndHost，
/// 100% 保留原生右键菜单、缩略图、拖放、Shell 扩展与虚拟目录支持。
/// </summary>
internal sealed partial class ExplorerBrowserHost : HwndHost, IExplorerBrowserEvents, IOleServiceProvider, IExplorerPaneVisibility
{
    private IntPtr _hostHwnd;
    private IExplorerBrowser? _browser;
    private uint _eventsCookie;
    private string _initialPath;
    private bool _showNavigationPane;
    private bool _showPreviewPane;
    private bool _showDetailsPane;
    private FOLDERVIEWMODE _viewMode;
    private bool _disposed;
    private bool _focusViewAfterNavigation;

    // 前进/后退历史：与系统资源管理器的 travel log 一样按 PIDL 记录。
    // 只存路径字符串会丢掉“经由哪个命名空间到达”（此电脑\下载 与 C:\Users\x\Downloads 是两个位置），
    // 回退后面包屑和“上一层”都会变。
    private readonly List<HistoryEntry> _history = new();
    private int _historyIndex = -1;
    // 正在执行的前进/后退目标；导航完成时据此移动指针而不是新增记录
    private int? _pendingHistoryIndex;
    private IntPtr _currentPidl;

    private sealed class HistoryEntry
    {
        public IntPtr Pidl;
        public string Path = string.Empty;
        public string DisplayName = string.Empty;
    }

    public event EventHandler<NavigationCompletedEventArgs>? NavigationCompleted;
    public event EventHandler? NavigationFailed;

    public string CurrentPath { get; private set; } = string.Empty;
    public string CurrentDisplayName { get; private set; } = "此电脑";
    public IntPtr HostHandle => _hostHwnd;

    public bool CanGoBack => _historyIndex > 0;
    public bool CanGoForward => _historyIndex >= 0 && _historyIndex < _history.Count - 1;
    /// <summary>当前位置的 PIDL（本对象持有，调用方不得释放）；首次导航完成前为 Zero。</summary>
    public IntPtr CurrentPidl => _currentPidl;
    public bool CanGoUp => _currentPidl != IntPtr.Zero && !ShellPidl.IsDesktop(_currentPidl);

    // 由拖动分离 / 合并创建的标签：按原标签的 PIDL 打开，保留“此电脑 › 下载”这类命名空间位置（本对象持有）
    private IntPtr _initialPidl;

    public ExplorerBrowserHost(string initialPath, bool showNavigationPane, bool showPreviewPane, bool showDetailsPane,
        FOLDERVIEWMODE viewMode = FOLDERVIEWMODE.FVM_DETAILS, IntPtr initialPidl = default, HistorySnapshot? history = null)
    {
        _initialPidl = ShellPidl.Clone(initialPidl);
        _seedHistory = history;
        _initialPath = string.IsNullOrWhiteSpace(initialPath) ? ShellGuids.ThisPcParsingName : initialPath;
        _showNavigationPane = showNavigationPane;
        _showPreviewPane = showPreviewPane;
        _showDetailsPane = showDetailsPane;
        _viewMode = viewMode;
    }

    private bool AnyFrameVisible => _showNavigationPane || _showPreviewPane || _showDetailsPane;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _hostHwnd = NativeMethods.CreateWindowEx(
            0,
            "Static",
            string.Empty,
            NativeMethods.WS_CHILD | NativeMethods.WS_VISIBLE | NativeMethods.WS_CLIPCHILDREN | NativeMethods.WS_CLIPSIBLINGS,
            0, 0,
            Math.Max(1, (int)ActualWidth),
            Math.Max(1, (int)ActualHeight),
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        var browserType = Type.GetTypeFromCLSID(ShellGuids.CLSID_ExplorerBrowser);
        if (browserType != null && Activator.CreateInstance(browserType) is IExplorerBrowser browser)
        {
            _browser = browser;
            // 必须在 Initialize 之前挂站点，浏览器创建框架时才会询问窗格状态
            ((IObjectWithSite)browser).SetSite(this);
            var opts = EXPLORER_BROWSER_OPTIONS.EBO_ALWAYSNAVIGATE | EXPLORER_BROWSER_OPTIONS.EBO_NOBORDER;
            if (AnyFrameVisible)
                opts |= EXPLORER_BROWSER_OPTIONS.EBO_SHOWFRAMES;

            _browser.SetOptions(opts);
            _browser.Advise(this, out _eventsCookie);

            var rc = new NativeMethods.RECT(0, 0, Math.Max(100, (int)ActualWidth), Math.Max(100, (int)ActualHeight));
            var fs = new FOLDERSETTINGS
            {
                ViewMode = (uint)_viewMode,
                fFlags = (uint)(FOLDERFLAGS.FWF_AUTOARRANGE | FOLDERFLAGS.FWF_FULLROWSELECT | FOLDERFLAGS.FWF_NOHEADERINALLVIEWS)
            };
            _browser.Initialize(_hostHwnd, ref rc, ref fs);
            _browser.SetPropertyBag("PureClover");

            if (_seedHistory != null && _seedHistory.Entries.Count > 0)
            {
                ApplySeedHistory();
            }
            else if (_initialPidl != IntPtr.Zero)
            {
                NavigateToPidl(_initialPidl);
                ShellPidl.Free(_initialPidl);
                _initialPidl = IntPtr.Zero;
            }
            else
            {
                Navigate(_initialPath);
            }
        }

        return new HandleRef(this, _hostHwnd);
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        ResizeBrowser((int)Math.Ceiling(rcBoundingBox.Width), (int)Math.Ceiling(rcBoundingBox.Height));
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        var source = PresentationSource.FromVisual(this);
        double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
        ResizeBrowser((int)Math.Ceiling(sizeInfo.NewSize.Width * dpiX), (int)Math.Ceiling(sizeInfo.NewSize.Height * dpiY));
    }

    private void ResizeBrowser(int pixelWidth, int pixelHeight)
    {
        if (_browser == null || pixelWidth <= 0 || pixelHeight <= 0) return;
        IntPtr hdwp = IntPtr.Zero;
        var rc = new NativeMethods.RECT(0, 0, pixelWidth, pixelHeight);
        _browser.SetRect(ref hdwp, rc);
    }

    /// <summary>
    /// 导航到目标；focusView 为 true 时在导航完成后把键盘焦点交给文件列表
    /// （地址栏、书签等从 WPF 控件发起的导航需要，否则方向键/输入定位要再点一下列表才生效）。
    /// </summary>
    /// <param name="strict">
    /// true：路径无法解析时返回 false 交给调用方提示（地址栏手输、搜索）；
    /// false：回退到“此电脑”（恢复会话、书签指向的目录已被删除等场景）。
    /// </param>
    public bool Navigate(string path, bool focusView = false, bool strict = false)
    {
        if (_browser == null) return false;
        string target = NormalizeTargetPath(path);

        var iid = ShellGuids.IID_IShellItem;
        int hr = NativeMethods.SHCreateItemFromParsingName(target, IntPtr.Zero, ref iid, out IShellItem item);
        if (hr != 0 || item == null)
        {
            if (strict) return false;
            hr = NativeMethods.SHCreateItemFromParsingName(ShellGuids.ThisPcParsingName, IntPtr.Zero, ref iid, out item);
            if (hr != 0 || item == null) return false;
        }
        if (focusView) _focusViewAfterNavigation = true;

        try
        {
            return _browser.BrowseToObject(item, SBSP.SAMEBROWSER | SBSP.ABSOLUTE) == 0;
        }
        finally
        {
            Marshal.ReleaseComObject(item);
        }
    }

    private static string NormalizeTargetPath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ShellGuids.ThisPcParsingName;
        string trimmed = raw.Trim();
        if (IsSearchPath(trimmed)) return trimmed;

        // 兼容 file:/// URL（例如来自 Clover Bookmarks）
        if (trimmed.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var uri = new Uri(trimmed);
                trimmed = uri.LocalPath;
            }
            catch
            {
                trimmed = Uri.UnescapeDataString(trimmed[8..]).Replace('/', '\\');
            }
        }

        if (trimmed.Contains('%'))
            trimmed = Environment.ExpandEnvironmentVariables(trimmed);

        if (trimmed.Equals("此电脑", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("This PC", StringComparison.OrdinalIgnoreCase))
            return ShellGuids.ThisPcParsingName;

        if (trimmed.Equals("回收站", StringComparison.OrdinalIgnoreCase))
            return ShellGuids.RecycleBinParsingName;

        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            trimmed += "\\";

        return trimmed;
    }

    public void GoBack() => GoToHistoryIndex(_historyIndex - 1);

    public void GoForward() => GoToHistoryIndex(_historyIndex + 1);

    public void GoToHistoryIndex(int index)
    {
        if (_browser == null || index < 0 || index >= _history.Count || index == _historyIndex) return;
        _pendingHistoryIndex = index;
        if (_browser.BrowseToIDList(_history[index].Pidl, SBSP.SAMEBROWSER | SBSP.ABSOLUTE) != 0)
            _pendingHistoryIndex = null;
    }

    /// <summary>
    /// 上一层：按 Shell 命名空间的父级走，与系统资源管理器一致
    /// （从“此电脑 › 下载”向上回到“此电脑”，磁盘根目录回到“此电脑”，“此电脑”回到“桌面”）。
    /// </summary>
    public void GoUp()
    {
        if (_browser == null || !CanGoUp) return;
        _browser.BrowseToIDList(IntPtr.Zero, SBSP.PARENT | SBSP.SAMEBROWSER);
    }

    public bool NavigateToPidl(IntPtr pidl, bool focusView = false)
    {
        if (_browser == null || pidl == IntPtr.Zero) return false;
        if (focusView) _focusViewAfterNavigation = true;
        return _browser.BrowseToIDList(pidl, SBSP.SAMEBROWSER | SBSP.ABSOLUTE) == 0;
    }

    public void RefreshView()
    {
        if (_browser == null) return;
        var iid = ShellGuids.IID_IShellView;
        if (_browser.GetCurrentView(ref iid, out object viewObj) == 0 && viewObj is IShellView sv)
        {
            try { sv.Refresh(); }
            finally { Marshal.ReleaseComObject(sv); }
        }
    }

    public void SetViewMode(FOLDERVIEWMODE mode, int iconSize = -1)
    {
        _viewMode = mode;
        if (_browser == null) return;
        var iid = ShellGuids.IID_IFolderView2;
        if (_browser.GetCurrentView(ref iid, out object viewObj) == 0 && viewObj is IFolderView2 fv2)
        {
            try
            {
                if (iconSize > 0)
                    fv2.SetViewModeAndIconSize(mode, iconSize);
                else
                    fv2.SetCurrentViewMode((uint)mode);
            }
            finally { Marshal.ReleaseComObject(fv2); }
        }
    }

    /// <summary>
    /// 切换导航窗格 / 预览窗格 / 详细信息窗格。浏览器只在创建框架和导航时询问 IExplorerPaneVisibility，
    /// 所以改完选项后原地重新导航一次让新状态生效。
    /// </summary>
    public void SetPanes(bool navigation, bool preview, bool details)
    {
        if (_showNavigationPane == navigation && _showPreviewPane == preview && _showDetailsPane == details) return;
        _showNavigationPane = navigation;
        _showPreviewPane = preview;
        _showDetailsPane = details;
        if (_browser == null) return;

        _browser.GetOptions(out var opts);
        // 先关后开框架，促使浏览器重建框架并重新询问各窗格状态
        _browser.SetOptions(opts & ~EXPLORER_BROWSER_OPTIONS.EBO_SHOWFRAMES);
        if (AnyFrameVisible)
            _browser.SetOptions(opts | EXPLORER_BROWSER_OPTIONS.EBO_SHOWFRAMES);
        if (_currentPidl != IntPtr.Zero)
            NavigateToPidl(_currentPidl);
    }

    /// <summary>
    /// 获取当前选中的第一项完整路径（如果为空返回 null）。
    /// </summary>
    public string? GetSelectedFirstPath()
    {
        if (_browser == null) return null;
        var iid = ShellGuids.IID_IFolderView2;
        if (_browser.GetCurrentView(ref iid, out object viewObj) != 0 || viewObj is not IFolderView2 fv2)
            return null;

        try
        {
            if (fv2.GetSelection(false, out IShellItemArray arr) == 0 && arr != null)
            {
                try
                {
                    if (arr.GetCount(out uint count) == 0 && count > 0 && arr.GetItemAt(0, out IShellItem item) == 0 && item != null)
                    {
                        try
                        {
                            if (item.GetDisplayName(SIGDN.FILESYSPATH, out string fsPath) == 0 && !string.IsNullOrEmpty(fsPath))
                                return fsPath;
                            if (item.GetDisplayName(SIGDN.DESKTOPABSOLUTEPARSING, out string parsePath) == 0 && !string.IsNullOrEmpty(parsePath))
                                return parsePath;
                        }
                        finally { Marshal.ReleaseComObject(item); }
                    }
                }
                finally { Marshal.ReleaseComObject(arr); }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(fv2);
        }
        return null;
    }

    public int GetSelectedCount()
    {
        if (_browser == null) return 0;
        var iid = ShellGuids.IID_IFolderView;
        if (_browser.GetCurrentView(ref iid, out object viewObj) != 0 || viewObj is not IFolderView fv)
            return 0;
        try
        {
            return fv.ItemCount((uint)SVGIO.SVGIO_SELECTION, out int count) == 0 ? count : 0;
        }
        finally
        {
            Marshal.ReleaseComObject(fv);
        }
    }

    /// <summary>视图已存在则立即给焦点，否则（标签刚创建、首次导航未完成）在导航完成后再给。</summary>
    public void FocusViewWhenReady()
    {
        if (!FocusView())
            _focusViewAfterNavigation = true;
    }

    /// <summary>把键盘焦点交给当前文件列表视图；视图尚未创建时返回 false。</summary>
    public bool FocusView()
    {
        if (_browser == null) return false;
        var iid = ShellGuids.IID_IShellView;
        if (_browser.GetCurrentView(ref iid, out object viewObj) != 0 || viewObj is not IShellView sv)
            return false;
        try
        {
            sv.UIActivate(NativeMethods.SVUIA_ACTIVATE_FOCUS);
            if (sv.GetWindow(out IntPtr viewHwnd) == 0 && viewHwnd != IntPtr.Zero)
                NativeMethods.SetFocus(viewHwnd);
            return true;
        }
        finally
        {
            Marshal.ReleaseComObject(sv);
        }
    }

    /// <summary>
    /// 在当前视图的条目中按显示名查找可浏览的文件夹，返回其解析路径。
    /// 显示名与磁盘名不一定相同（“下载”“本地磁盘 (D:)”、库、隐藏扩展名的压缩包），不能直接拼接路径。
    /// </summary>
    public string? FindFolderPathByDisplayName(string displayName)
    {
        if (_browser == null || string.IsNullOrEmpty(displayName)) return null;
        var iid = ShellGuids.IID_IFolderView2;
        if (_browser.GetCurrentView(ref iid, out object viewObj) != 0 || viewObj is not IFolderView2 fv2)
            return null;
        try
        {
            if (fv2.ItemCount((uint)SVGIO.SVGIO_ALLVIEW, out int count) != 0) return null;
            var itemIid = ShellGuids.IID_IShellItem;
            for (int i = 0; i < count; i++)
            {
                if (fv2.GetItem(i, ref itemIid, out object itemObj) != 0 || itemObj is not IShellItem item)
                    continue;
                try
                {
                    if (item.GetDisplayName(SIGDN.NORMALDISPLAY, out string dn) != 0 ||
                        !string.Equals(dn, displayName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (item.GetAttributes(SFGAO_FOLDER, out uint attrs) != 0 || (attrs & SFGAO_FOLDER) == 0)
                        return null;
                    if (item.GetDisplayName(SIGDN.FILESYSPATH, out string fsPath) == 0 && !string.IsNullOrEmpty(fsPath))
                        return fsPath;
                    return item.GetDisplayName(SIGDN.DESKTOPABSOLUTEPARSING, out string pp) == 0 ? pp : null;
                }
                finally { Marshal.ReleaseComObject(item); }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(fv2);
        }
        return null;
    }

    private const uint SFGAO_FOLDER = 0x20000000;

    public bool IsDetailsView()
    {
        if (_browser == null) return false;
        var iid = ShellGuids.IID_IFolderView;
        if (_browser.GetCurrentView(ref iid, out object viewObj) != 0 || viewObj is not IFolderView fv)
            return false;
        try
        {
            return fv.GetCurrentViewMode(out uint mode) == 0 && mode == (uint)FOLDERVIEWMODE.FVM_DETAILS;
        }
        finally
        {
            Marshal.ReleaseComObject(fv);
        }
    }

    /// <summary>取 Shell 显示名（“本地磁盘 (D:)”“下载”“用户”），失败返回 null。</summary>
    public static string? GetShellDisplayName(string parsingPath)
    {
        var iid = ShellGuids.IID_IShellItem;
        if (NativeMethods.SHCreateItemFromParsingName(parsingPath, IntPtr.Zero, ref iid, out IShellItem item) != 0 || item == null)
            return null;
        try
        {
            return item.GetDisplayName(SIGDN.NORMALDISPLAY, out string dn) == 0 && !string.IsNullOrEmpty(dn) ? dn : null;
        }
        finally
        {
            Marshal.ReleaseComObject(item);
        }
    }

    public bool ContainsWindow(IntPtr hwnd)
    {
        return _hostHwnd != IntPtr.Zero && (hwnd == _hostHwnd || NativeMethods.IsChild(_hostHwnd, hwnd));
    }

    #region IExplorerBrowserEvents

    int IExplorerBrowserEvents.OnNavigationPending(IntPtr pidlFolder)
    {
        // 前进/后退发出后又发生了别的导航（例如被重定向或用户立即点了别处），不能再把它当成历史跳转
        if (_pendingHistoryIndex is int target && !ShellPidl.AreEqual(_history[target].Pidl, pidlFolder))
            _pendingHistoryIndex = null;
        return 0;
    }

    int IExplorerBrowserEvents.OnViewCreated(object psv) => 0;

    int IExplorerBrowserEvents.OnNavigationComplete(IntPtr pidlFolder)
    {
        string displayName = "此电脑";
        string parsingPath = ShellGuids.ThisPcParsingName;
        string fsPath = string.Empty;

        var iid = ShellGuids.IID_IShellItem;
        if (NativeMethods.SHCreateItemFromIDList(pidlFolder, ref iid, out IShellItem item) == 0 && item != null)
        {
            try
            {
                if (item.GetDisplayName(SIGDN.NORMALDISPLAY, out string dn) == 0 && !string.IsNullOrWhiteSpace(dn))
                    displayName = dn;
                if (item.GetDisplayName(SIGDN.DESKTOPABSOLUTEPARSING, out string pp) == 0 && !string.IsNullOrWhiteSpace(pp))
                    parsingPath = pp;
                if (item.GetDisplayName(SIGDN.FILESYSPATH, out string fp) == 0 && !string.IsNullOrWhiteSpace(fp))
                    fsPath = fp;
            }
            finally
            {
                Marshal.ReleaseComObject(item);
            }
        }

        string effectivePath = !string.IsNullOrEmpty(fsPath) ? fsPath : parsingPath;
        if (IsSearchPath(effectivePath) && displayName.StartsWith("search-ms:", StringComparison.OrdinalIgnoreCase))
            displayName = GetSearchDisplayName(effectivePath) ?? "搜索结果";
        CurrentDisplayName = displayName;
        CurrentPath = effectivePath;

        ShellPidl.Free(_currentPidl);
        _currentPidl = ShellPidl.Clone(pidlFolder);
        RecordHistory(pidlFolder, effectivePath, displayName);

        if (_focusViewAfterNavigation)
        {
            _focusViewAfterNavigation = false;
            // 视图窗口在本回调返回后才完成激活，推迟到消息队列空闲时再给焦点
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => FocusView());
        }

        NavigationCompleted?.Invoke(this, new NavigationCompletedEventArgs
        {
            ViewHostHandle = _hostHwnd,
            DisplayName = displayName,
            ParsingPath = parsingPath,
            FileSystemPath = fsPath,
            Pidl = pidlFolder
        });

        return 0;
    }

    int IExplorerBrowserEvents.OnNavigationFailed(IntPtr pidlFolder)
    {
        _pendingHistoryIndex = null;
        NavigationFailed?.Invoke(this, EventArgs.Empty);
        return 0;
    }

    #endregion

    private void RecordHistory(IntPtr pidl, string path, string displayName)
    {
        if (_pendingHistoryIndex is int target)
        {
            // 前进/后退到达：只移动指针
            _pendingHistoryIndex = null;
            _historyIndex = target;
            return;
        }
        if (_historyIndex >= 0 && ShellPidl.AreEqual(_history[_historyIndex].Pidl, pidl))
        {
            // 刷新、切换窗格等原地重新导航：不新增记录
            _history[_historyIndex].DisplayName = displayName;
            return;
        }

        for (int i = _history.Count - 1; i > _historyIndex; i--)
        {
            ShellPidl.Free(_history[i].Pidl);
            _history.RemoveAt(i);
        }
        var entry = new HistoryEntry { Pidl = ShellPidl.Clone(pidl), Path = path, DisplayName = displayName };
        // 边输入边搜索会连续产生搜索结果页，只保留最后一次，避免“后退”要按很多下
        if (_historyIndex >= 0 && IsSearchPath(path) && IsSearchPath(_history[_historyIndex].Path))
        {
            ShellPidl.Free(_history[_historyIndex].Pidl);
            _history[_historyIndex] = entry;
        }
        else
        {
            _history.Add(entry);
            _historyIndex = _history.Count - 1;
        }
    }

    #region 站点服务：窗格可见性

    int IOleServiceProvider.QueryService(ref Guid guidService, ref Guid riid, out IntPtr ppvObject)
    {
        if (guidService == ShellGuids.IID_IExplorerPaneVisibility && riid == ShellGuids.IID_IExplorerPaneVisibility)
        {
            ppvObject = Marshal.GetComInterfaceForObject(this, typeof(IExplorerPaneVisibility));
            return 0;
        }
        ppvObject = IntPtr.Zero;
        return unchecked((int)0x80004002); // E_NOINTERFACE
    }

    int IExplorerPaneVisibility.GetPaneState(ref Guid ep, out EXPLORERPANESTATE peps)
    {
        if (ep == ExplorerPaneIds.NavPane)
            peps = (_showNavigationPane ? EXPLORERPANESTATE.EPS_DEFAULT_ON : EXPLORERPANESTATE.EPS_DEFAULT_OFF) | EXPLORERPANESTATE.EPS_FORCE;
        else if (ep == ExplorerPaneIds.PreviewPane)
            peps = (_showPreviewPane ? EXPLORERPANESTATE.EPS_DEFAULT_ON : EXPLORERPANESTATE.EPS_DEFAULT_OFF) | EXPLORERPANESTATE.EPS_FORCE;
        else if (ep == ExplorerPaneIds.DetailsPane)
            peps = (_showDetailsPane ? EXPLORERPANESTATE.EPS_DEFAULT_ON : EXPLORERPANESTATE.EPS_DEFAULT_OFF) | EXPLORERPANESTATE.EPS_FORCE;
        else if (ep == ExplorerPaneIds.Commands || ep == ExplorerPaneIds.CommandsOrganize || ep == ExplorerPaneIds.CommandsView ||
                 ep == ExplorerPaneIds.QueryPane || ep == ExplorerPaneIds.AdvQueryPane)
            peps = EXPLORERPANESTATE.EPS_DEFAULT_OFF | EXPLORERPANESTATE.EPS_FORCE; // 去掉 Win7 风格命令条，工具栏由 PureClover 自己提供
        else
            peps = EXPLORERPANESTATE.EPS_DONTCARE;
        return 0;
    }

    #endregion

    #region 键盘加速键转发

    /// <summary>
    /// 资源管理器视图的 F2 重命名、Delete、Ctrl+C/X/V/Z/A 等加速键依赖宿主消息循环调用
    /// IInputObject.TranslateAcceleratorIO；WPF 不会把子窗口的按键交给 HwndHost.TranslateAcceleratorCore，
    /// 因此由窗口的线程消息钩子在消息出队时调用本方法。返回 true 表示已被视图处理、消息应丢弃。
    /// </summary>
    public bool TranslateAccelerator(IntPtr pMsg)
    {
        return _browser is IInputObject input && input.TranslateAcceleratorIO(pMsg) == 0;
    }

    #endregion

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        CleanupBrowser();
        if (_hostHwnd != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(_hostHwnd);
            _hostHwnd = IntPtr.Zero;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            CleanupBrowser();
            ShellPidl.Free(_initialPidl);
            _initialPidl = IntPtr.Zero;
            _seedHistory?.Dispose();
            _seedHistory = null;
        }
        base.Dispose(disposing);
    }

    private void CleanupBrowser()
    {
        foreach (var h in _history) ShellPidl.Free(h.Pidl);
        _history.Clear();
        _historyIndex = -1;
        ShellPidl.Free(_currentPidl);
        _currentPidl = IntPtr.Zero;

        if (_browser != null)
        {
            try
            {
                if (_eventsCookie != 0)
                {
                    _browser.Unadvise(_eventsCookie);
                    _eventsCookie = 0;
                }
                ((IObjectWithSite)_browser).SetSite(null);
                _browser.Destroy();
            }
            catch { /* 退出时忽略 COM 清理异常 */ }
            finally
            {
                Marshal.ReleaseComObject(_browser);
                _browser = null;
            }
        }
    }
}
