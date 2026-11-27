using System.Runtime.InteropServices;

namespace PureClover.Native;

/// <summary>
/// 文件复制 / 移动 / 删除走 SHFileOperation：Vista 起内部即 IFileOperation，
/// 自带系统进度窗口、重名冲突对话框和撤销记录，与资源管理器拖放的行为一致。
/// </summary>
internal static class ShellFileOperations
{
    private const uint FO_MOVE = 0x0001;
    private const uint FO_COPY = 0x0002;
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMMKDIR = 0x0200;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    public static void Copy(IEnumerable<string> sources, string targetDir, IntPtr owner) =>
        Run(FO_COPY, sources, targetDir, FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR, owner);

    public static void Move(IEnumerable<string> sources, string targetDir, IntPtr owner) =>
        Run(FO_MOVE, sources, targetDir, FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR, owner);

    /// <summary>永久删除（不进回收站），系统会弹出确认框。</summary>
    public static void DeletePermanently(IEnumerable<string> sources, IntPtr owner) =>
        Run(FO_DELETE, sources, null, FOF_WANTNUKEWARNING, owner);

    private static void Run(uint func, IEnumerable<string> sources, string? targetDir, ushort flags, IntPtr owner)
    {
        var list = sources.ToList();
        if (list.Count == 0) return;
        var op = new SHFILEOPSTRUCT
        {
            hwnd = owner,
            wFunc = func,
            // 多个路径以 \0 分隔、整体以双 \0 结尾（封送会再补一个 \0）
            pFrom = string.Join('\0', list) + '\0',
            pTo = targetDir == null ? null : targetDir + '\0',
            fFlags = flags
        };
        // 用户取消或冲突对话框里选择跳过都会返回非 0，系统已经给过提示，这里不再重复弹框
        SHFileOperation(ref op);
    }
}

/// <summary>资源管理器全局显示选项（与系统“查看”选项卡里的复选框是同一份设置）。</summary>
internal static class ShellViewOptions
{
    private const uint SSF_SHOWALLOBJECTS = 0x00000001;
    private const uint SSF_SHOWEXTENSIONS = 0x00000002;
    private const uint SSF_AUTOCHECKSELECT = 0x00800000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SHELLSTATE
    {
        public uint Flags1; // bit0 fShowAllObjects, bit1 fShowExtensions …
        public uint dwWin95Unused;
        public uint uWin95Unused;
        public int lParamSort;
        public int iSortDirection;
        public uint version;
        public uint uNotUsed;
        public uint Flags2; // bit3 fAutoCheckSelect …
    }

    [DllImport("shell32.dll")]
    private static extern void SHGetSetSettings(ref SHELLSTATE lpss, uint dwMask, [MarshalAs(UnmanagedType.Bool)] bool bSet);

    public static bool ShowHiddenItems
    {
        get => (Read(SSF_SHOWALLOBJECTS).Flags1 & 0x1) != 0;
        set
        {
            var ss = Read(SSF_SHOWALLOBJECTS);
            ss.Flags1 = value ? ss.Flags1 | 0x1u : ss.Flags1 & ~0x1u;
            SHGetSetSettings(ref ss, SSF_SHOWALLOBJECTS, true);
        }
    }

    public static bool ShowExtensions
    {
        get => (Read(SSF_SHOWEXTENSIONS).Flags1 & 0x2) != 0;
        set
        {
            var ss = Read(SSF_SHOWEXTENSIONS);
            ss.Flags1 = value ? ss.Flags1 | 0x2u : ss.Flags1 & ~0x2u;
            SHGetSetSettings(ref ss, SSF_SHOWEXTENSIONS, true);
        }
    }

    public static bool ItemCheckBoxes
    {
        get => (Read(SSF_AUTOCHECKSELECT).Flags2 & 0x8) != 0;
        set
        {
            var ss = Read(SSF_AUTOCHECKSELECT);
            ss.Flags2 = value ? ss.Flags2 | 0x8u : ss.Flags2 & ~0x8u;
            SHGetSetSettings(ref ss, SSF_AUTOCHECKSELECT, true);
        }
    }

    private static SHELLSTATE Read(uint mask)
    {
        var ss = new SHELLSTATE();
        SHGetSetSettings(ref ss, mask, false);
        return ss;
    }
}

/// <summary>
/// 让托管的资源管理器视图跟随深色主题。依赖 uxtheme 未公开的序号导出（Win10 1903 / 18362 起稳定存在），
/// 系统版本更低时直接不启用，文件列表保持浅色。
/// </summary>
internal static class DarkModeInterop
{
    private const int MinBuild = 18362;

    [DllImport("uxtheme.dll", EntryPoint = "#135")]
    private static extern int SetPreferredAppMode(int mode); // 0 默认，2 强制深色，3 强制浅色

    [DllImport("uxtheme.dll", EntryPoint = "#136")]
    private static extern void FlushMenuThemes();

    [DllImport("uxtheme.dll", EntryPoint = "#133")]
    private static extern bool AllowDarkModeForWindow(IntPtr hwnd, bool allow);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? pszSubAppName, string? pszSubIdList);

    private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hwndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const uint WM_THEMECHANGED = 0x031A;

    public static bool IsSupported => Environment.OSVersion.Version.Build >= MinBuild;

    /// <summary>进程级：之后创建的系统控件（视图、导航树、右键菜单、滚动条）按深/浅色绘制。</summary>
    public static void SetProcessMode(bool dark)
    {
        if (!IsSupported) return;
        SetPreferredAppMode(dark ? 2 : 3);
        FlushMenuThemes();
    }

    /// <summary>窗口级：对已创建的视图子窗口切换主题类，让已打开的标签也跟着变色。</summary>
    public static void ApplyToChildren(IntPtr parent, bool dark)
    {
        if (!IsSupported || parent == IntPtr.Zero) return;
        EnumChildWindows(parent, (hwnd, _) =>
        {
            AllowDarkModeForWindow(hwnd, dark);
            string cls = NativeMethods.GetWindowClassName(hwnd);
            if (cls == "DirectUIHWND")
                SetWindowTheme(hwnd, dark ? "DarkMode_ItemsView" : "ItemsView", null);
            else if (cls is "SysTreeView32" or "SysHeader32" or "ScrollBar" or "SysListView32")
                SetWindowTheme(hwnd, dark ? "DarkMode_Explorer" : "Explorer", null);
            SendMessage(hwnd, WM_THEMECHANGED, IntPtr.Zero, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
    }
}
