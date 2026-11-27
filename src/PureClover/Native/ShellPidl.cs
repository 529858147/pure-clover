using System.Runtime.InteropServices;

namespace PureClover.Native;

/// <summary>
/// PIDL（Shell 命名空间中的位置标识）工具。面包屑、上一层、前进后退都按 PIDL 处理，
/// 才能和系统资源管理器一样区分“此电脑 › 下载”与“C: › 用户 › x › Downloads”。
/// 本类返回的 PIDL 都由调用方负责用 <see cref="Free"/> 释放。
/// </summary>
internal static class ShellPidl
{
    private static readonly Guid BHID_EnumItems = new("94F60519-2850-4924-AA5A-D15E84868039");
    private static readonly Guid IID_IEnumShellItems = new("70629033-E363-4A28-A567-0DB78006E6D7");
    private const uint SFGAO_FOLDER = 0x20000000;
    private const uint SFGAO_STREAM = 0x00400000;
    private const uint SFGAO_HIDDEN = 0x00080000;

    [DllImport("shell32.dll")]
    private static extern IntPtr ILClone(IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ILIsEqual(IntPtr pidl1, IntPtr pidl2);

    [DllImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ILRemoveLastID(IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern int SHGetIDListFromObject([MarshalAs(UnmanagedType.IUnknown)] object punk, out IntPtr ppidl);

    public static IntPtr Clone(IntPtr pidl) => pidl == IntPtr.Zero ? IntPtr.Zero : ILClone(pidl);

    public static void Free(IntPtr pidl)
    {
        if (pidl != IntPtr.Zero) ILFree(pidl);
    }

    public static bool AreEqual(IntPtr a, IntPtr b) => a != IntPtr.Zero && b != IntPtr.Zero && ILIsEqual(a, b);

    /// <summary>空 PIDL 即桌面（命名空间根）。</summary>
    public static bool IsDesktop(IntPtr pidl) => Marshal.ReadInt16(pidl) == 0;

    /// <summary>命名空间根（桌面）的 PIDL。</summary>
    public static IntPtr GetRoot(IntPtr pidl)
    {
        IntPtr root = Clone(pidl);
        while (!IsDesktop(root) && ILRemoveLastID(root)) { }
        return root;
    }

    public static string? GetDisplayName(IntPtr pidl, SIGDN kind = SIGDN.NORMALDISPLAY)
    {
        var iid = ShellGuids.IID_IShellItem;
        if (NativeMethods.SHCreateItemFromIDList(pidl, ref iid, out IShellItem item) != 0 || item == null) return null;
        try
        {
            return item.GetDisplayName(kind, out string name) == 0 && !string.IsNullOrEmpty(name) ? name : null;
        }
        finally
        {
            Marshal.ReleaseComObject(item);
        }
    }

    /// <summary>
    /// 从命名空间根到当前位置的各级（不含桌面，除非当前就是桌面），用于面包屑。
    /// </summary>
    public static List<(string Label, IntPtr Pidl)> GetAncestry(IntPtr pidl)
    {
        var chain = new List<(string, IntPtr)>();
        IntPtr cur = Clone(pidl);
        try
        {
            while (true)
            {
                bool isDesktop = IsDesktop(cur);
                if (!isDesktop || chain.Count == 0)
                    chain.Add((GetDisplayName(cur) ?? "?", Clone(cur)));
                if (isDesktop || !ILRemoveLastID(cur)) break;
            }
        }
        finally
        {
            Free(cur);
        }
        chain.Reverse();
        return chain;
    }

    /// <summary>
    /// 列出某位置下可浏览的子文件夹（不含压缩包等“既是文件又是文件夹”的项），用于面包屑分隔箭头的下拉。
    /// 按“显示隐藏的项目”全局设置决定是否包含隐藏文件夹。
    /// </summary>
    public static List<(string Label, IntPtr Pidl)> ListChildFolders(IntPtr parentPidl, bool includeHidden, int limit = 500)
    {
        var result = new List<(string, IntPtr)>();
        var iidItem = ShellGuids.IID_IShellItem;
        if (NativeMethods.SHCreateItemFromIDList(parentPidl, ref iidItem, out IShellItem parent) != 0 || parent == null)
            return result;
        try
        {
            var bhid = BHID_EnumItems;
            var iid = IID_IEnumShellItems;
            if (parent.BindToHandler(IntPtr.Zero, ref bhid, ref iid, out IntPtr pEnum) != 0 || pEnum == IntPtr.Zero)
                return result;
            var enumerator = (IEnumShellItems)Marshal.GetObjectForIUnknown(pEnum);
            Marshal.Release(pEnum);
            try
            {
                while (result.Count < limit && enumerator.Next(1, out IShellItem child, out uint fetched) == 0 && fetched == 1)
                {
                    try
                    {
                        if (child.GetAttributes(SFGAO_FOLDER | SFGAO_STREAM | SFGAO_HIDDEN, out uint attrs) != 0) continue;
                        if ((attrs & SFGAO_FOLDER) == 0 || (attrs & SFGAO_STREAM) != 0) continue;
                        if (!includeHidden && (attrs & SFGAO_HIDDEN) != 0) continue;
                        if (SHGetIDListFromObject(child, out IntPtr childPidl) != 0) continue;
                        child.GetDisplayName(SIGDN.NORMALDISPLAY, out string name);
                        result.Add((name ?? "?", childPidl));
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(child);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(parent);
        }
        return result;
    }
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("70629033-E363-4A28-A567-0DB78006E6D7")]
internal interface IEnumShellItems
{
    [PreserveSig] int Next(uint celt, out IShellItem rgelt, out uint pceltFetched);
    [PreserveSig] int Skip(uint celt);
    [PreserveSig] int Reset();
    [PreserveSig] int Clone(out IEnumShellItems ppenum);
}
