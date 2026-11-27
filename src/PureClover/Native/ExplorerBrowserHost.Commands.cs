using System.Runtime.InteropServices;

namespace PureClover.Native;

/// <summary>
/// Ribbon（主页 / 共享 / 查看）与快捷键用到的视图操作。全部基于当前 IShellView / IFolderView2，
/// 视图尚未创建（标签首次导航未完成）时各方法安全地什么都不做。
/// </summary>
internal sealed partial class ExplorerBrowserHost
{
    private const uint SVGIO_BACKGROUND = 0x0;
    private const uint SVSI_DESELECT = 0x0;
    private const uint SVSI_SELECT = 0x1;
    private const uint SVSI_DESELECTOTHERS = 0x4;

    public const string SearchScheme = "search-ms:";

    public static bool IsSearchPath(string? path) =>
        path != null && path.StartsWith(SearchScheme, StringComparison.OrdinalIgnoreCase);

    /// <summary>从 search-ms URL 中取出 displayname 参数作为标签标题。</summary>
    public static string? GetSearchDisplayName(string searchUrl)
    {
        foreach (var part in searchUrl[SearchScheme.Length..].Split('&'))
        {
            if (part.StartsWith("displayname=", StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(part["displayname=".Length..]);
        }
        return null;
    }

    /// <summary>当前标签的浏览历史（路径 + 显示名），用于“最近浏览的位置”。</summary>
    public IReadOnlyList<(string Path, string DisplayName)> History =>
        _history.Select(h => (h.Path, h.DisplayName)).ToList();

    public int HistoryIndex => _historyIndex;

    private T? WithView<T>(Guid iid, Func<object, T> action)
    {
        if (_browser == null) return default;
        if (_browser.GetCurrentView(ref iid, out object viewObj) != 0 || viewObj == null) return default;
        try { return action(viewObj); }
        finally { Marshal.ReleaseComObject(viewObj); }
    }

    /// <summary>选中项的路径：文件系统项给磁盘路径，虚拟项（fileSystemOnly 为 false 时）给解析名。</summary>
    public List<string> GetSelectedPaths(bool fileSystemOnly)
    {
        return WithView(ShellGuids.IID_IFolderView2, obj =>
        {
            var result = new List<string>();
            if (obj is not IFolderView2 fv2 || fv2.GetSelection(false, out IShellItemArray arr) != 0 || arr == null)
                return result;
            try
            {
                if (arr.GetCount(out uint count) != 0) return result;
                for (uint i = 0; i < count; i++)
                {
                    if (arr.GetItemAt(i, out IShellItem item) != 0 || item == null) continue;
                    try
                    {
                        if (item.GetDisplayName(SIGDN.FILESYSPATH, out string fs) == 0 && !string.IsNullOrEmpty(fs))
                            result.Add(fs);
                        else if (!fileSystemOnly && item.GetDisplayName(SIGDN.DESKTOPABSOLUTEPARSING, out string pp) == 0)
                            result.Add(pp);
                    }
                    finally { Marshal.ReleaseComObject(item); }
                }
            }
            finally { Marshal.ReleaseComObject(arr); }
            return result;
        }) ?? new List<string>();
    }

    /// <summary>对选中项执行规范动词：cut / copy / delete / rename / properties / open / edit / print / pintohome …</summary>
    public bool InvokeSelectionVerb(string verb) =>
        WithView(ShellGuids.IID_IFolderView2, obj => obj is IFolderView2 fv2 && fv2.InvokeVerbOnSelection(verb) == 0);

    /// <summary>对当前文件夹背景执行动词：paste / pastelink / NewFolder / properties。</summary>
    public bool InvokeBackgroundVerb(string verb, IntPtr ownerHwnd) =>
        WithView(ShellGuids.IID_IShellView, obj =>
        {
            if (obj is not IShellView sv) return false;
            var iid = ShellContextMenu.IID_IContextMenu;
            if (sv.GetItemObject(SVGIO_BACKGROUND, ref iid, out object cm) != 0 || cm == null) return false;
            try { return ShellContextMenu.InvokeVerb(cm, verb, ownerHwnd); }
            finally { Marshal.ReleaseComObject(cm); }
        });

    public bool ShowNewItemMenu(IntPtr ownerHwnd, int screenX, int screenY) =>
        WithView(ShellGuids.IID_IShellView, obj =>
        {
            if (obj is not IShellView sv) return false;
            var iid = ShellContextMenu.IID_IContextMenu;
            if (sv.GetItemObject(SVGIO_BACKGROUND, ref iid, out object cm) != 0 || cm == null) return false;
            try { return ShellContextMenu.ShowNewItemSubmenu(cm, ownerHwnd, screenX, screenY); }
            finally { Marshal.ReleaseComObject(cm); }
        });

    public void SelectAll() => WithView(ShellGuids.IID_IFolderView2, obj =>
    {
        if (obj is IFolderView2 fv2 && fv2.ItemCount((uint)SVGIO.SVGIO_ALLVIEW, out int count) == 0)
            for (int i = 0; i < count; i++) fv2.SelectItem(i, SVSI_SELECT);
        return true;
    });

    public void SelectNone() => WithView(ShellGuids.IID_IShellView, obj =>
    {
        if (obj is IShellView sv) sv.SelectItem(IntPtr.Zero, SVSI_DESELECTOTHERS);
        return true;
    });

    public void InvertSelection() => WithView(ShellGuids.IID_IFolderView2, obj =>
    {
        if (obj is not IFolderView2 fv2 || fv2.ItemCount((uint)SVGIO.SVGIO_ALLVIEW, out int count) != 0) return false;
        var selected = new HashSet<int>();
        int start = 0;
        while (start < count && fv2.GetSelectedItem(start, out int idx) == 0 && idx >= start)
        {
            selected.Add(idx);
            start = idx + 1;
        }
        for (int i = 0; i < count; i++)
            fv2.SelectItem(i, selected.Contains(i) ? SVSI_DESELECT : SVSI_SELECT);
        return true;
    });

    public (FOLDERVIEWMODE Mode, int IconSize) GetViewModeAndIconSize() =>
        WithView(ShellGuids.IID_IFolderView2, obj =>
            obj is IFolderView2 fv2 && fv2.GetViewModeAndIconSize(out var mode, out int size) == 0
                ? (mode, size)
                : (_viewMode, 0));

    public (PROPERTYKEY Key, int Direction)? GetSortColumn() =>
        WithView<(PROPERTYKEY, int)?>(ShellGuids.IID_IFolderView2, obj =>
        {
            if (obj is not IFolderView2 fv2 || fv2.GetSortColumnCount(out int n) != 0 || n < 1) return null;
            int size = Marshal.SizeOf<SORTCOLUMN>();
            IntPtr buf = Marshal.AllocHGlobal(size * n);
            try
            {
                if (fv2.GetSortColumns(buf, n) != 0) return null;
                var col = Marshal.PtrToStructure<SORTCOLUMN>(buf);
                return (col.propkey, col.direction);
            }
            finally { Marshal.FreeHGlobal(buf); }
        });

    public void SetSortColumn(PROPERTYKEY key, int direction) => WithView(ShellGuids.IID_IFolderView2, obj =>
    {
        if (obj is not IFolderView2 fv2) return false;
        var col = new SORTCOLUMN { propkey = key, direction = direction };
        IntPtr buf = Marshal.AllocHGlobal(Marshal.SizeOf<SORTCOLUMN>());
        try
        {
            Marshal.StructureToPtr(col, buf, false);
            return fv2.SetSortColumns(buf, 1) == 0;
        }
        finally { Marshal.FreeHGlobal(buf); }
    });

    public PROPERTYKEY? GetGroupBy() =>
        WithView<PROPERTYKEY?>(ShellGuids.IID_IFolderView2, obj =>
            obj is IFolderView2 fv2 && fv2.GetGroupBy(out var key, out _) == 0 ? key : null);

    public void SetGroupBy(PROPERTYKEY key) => WithView(ShellGuids.IID_IFolderView2, obj =>
    {
        if (obj is IFolderView2 fv2) fv2.SetGroupBy(ref key, true);
        return true;
    });

    /// <summary>深色主题下给已创建的视图子窗口切换主题类。</summary>
    public void ApplyDarkMode(bool dark) => DarkModeInterop.ApplyToChildren(_hostHwnd, dark);
}
