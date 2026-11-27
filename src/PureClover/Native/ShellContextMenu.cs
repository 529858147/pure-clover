using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;

namespace PureClover.Native;

/// <summary>
/// 通过 Shell 原生 IContextMenu 执行规范动词（paste / NewFolder / properties / pintohome …）
/// 或弹出“新建”子菜单，行为与系统资源管理器的右键菜单、Ribbon 完全一致（含第三方 ShellNew 项）。
/// </summary>
internal static class ShellContextMenu
{
    public static readonly Guid IID_IContextMenu = new("000214E4-0000-0000-C000-000000000046");
    private static readonly Guid BHID_SFUIObject = new("3981E225-F559-11D3-8E3A-00C04F6837D5");

    private const uint CMF_NORMAL = 0x0;
    private const uint CMIC_MASK_UNICODE = 0x00004000;
    private const uint CMIC_MASK_PTINVOKE = 0x20000000;
    private const uint IdCmdFirst = 1;
    private const uint IdCmdLast = 0x7FFF;
    private const int SW_SHOWNORMAL = 1;

    private const int WM_INITMENUPOPUP = 0x0117;
    private const int WM_DRAWITEM = 0x002B;
    private const int WM_MEASUREITEM = 0x002C;
    private const int WM_MENUCHAR = 0x0120;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint MF_BYPOSITION = 0x0400;

    /// <summary>在 IContextMenu 对象上执行规范动词。menuObject 由调用方负责释放。</summary>
    public static bool InvokeVerb(object menuObject, string verb, IntPtr ownerHwnd)
    {
        if (menuObject is not IContextMenu cm) return false;
        IntPtr hmenu = CreatePopupMenu();
        IntPtr verbA = IntPtr.Zero, verbW = IntPtr.Zero;
        try
        {
            // 必须先 QueryContextMenu，扩展才会初始化自己能处理的动词
            if (cm.QueryContextMenu(hmenu, 0, IdCmdFirst, IdCmdLast, CMF_NORMAL) < 0) return false;
            verbA = Marshal.StringToHGlobalAnsi(verb);
            verbW = Marshal.StringToHGlobalUni(verb);
            var ici = new CMINVOKECOMMANDINFOEX
            {
                cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                fMask = CMIC_MASK_UNICODE,
                hwnd = ownerHwnd,
                lpVerb = verbA,
                lpVerbW = verbW,
                nShow = SW_SHOWNORMAL
            };
            return cm.InvokeCommand(ref ici) == 0;
        }
        finally
        {
            if (verbA != IntPtr.Zero) Marshal.FreeHGlobal(verbA);
            if (verbW != IntPtr.Zero) Marshal.FreeHGlobal(verbW);
            DestroyMenu(hmenu);
        }
    }

    /// <summary>对某个路径（文件夹本身）执行动词，例如“固定到快速访问”“属性”。</summary>
    public static bool InvokeVerbOnPath(string parsingPath, string verb, IntPtr ownerHwnd)
    {
        var iidItem = ShellGuids.IID_IShellItem;
        if (NativeMethods.SHCreateItemFromParsingName(parsingPath, IntPtr.Zero, ref iidItem, out IShellItem item) != 0 || item == null)
            return false;
        try
        {
            var bhid = BHID_SFUIObject;
            var iid = IID_IContextMenu;
            if (item.BindToHandler(IntPtr.Zero, ref bhid, ref iid, out IntPtr pcm) != 0 || pcm == IntPtr.Zero)
                return false;
            object cmObj = Marshal.GetObjectForIUnknown(pcm);
            Marshal.Release(pcm);
            try { return InvokeVerb(cmObj, verb, ownerHwnd); }
            finally { Marshal.ReleaseComObject(cmObj); }
        }
        finally
        {
            Marshal.ReleaseComObject(item);
        }
    }

    /// <summary>
    /// 只弹出背景菜单里的“新建”子菜单（对应 Ribbon 的“新建项目”）。
    /// 子菜单内容由扩展在 WM_INITMENUPOPUP 时才填充，需要把菜单消息转发给 IContextMenu3。
    /// </summary>
    public static bool ShowNewItemSubmenu(object menuObject, IntPtr ownerHwnd, int screenX, int screenY)
    {
        if (menuObject is not IContextMenu cm) return false;
        var cm3 = menuObject as IContextMenu3;
        IntPtr hmenu = CreatePopupMenu();
        var source = HwndSource.FromHwnd(ownerHwnd);
        HwndSourceHook? hook = null;
        try
        {
            if (cm.QueryContextMenu(hmenu, 0, IdCmdFirst, IdCmdLast, CMF_NORMAL) < 0) return false;
            IntPtr sub = FindSubmenu(hmenu, "新建", "New");
            if (sub == IntPtr.Zero) return false;

            if (cm3 != null && source != null)
            {
                hook = (IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                {
                    if (msg is WM_INITMENUPOPUP or WM_DRAWITEM or WM_MEASUREITEM or WM_MENUCHAR &&
                        cm3.HandleMenuMsg2((uint)msg, wParam, lParam, out IntPtr result) == 0)
                    {
                        handled = true;
                        return result;
                    }
                    return IntPtr.Zero;
                };
                source.AddHook(hook);
            }

            int cmd = TrackPopupMenuEx(sub, TPM_RETURNCMD, screenX, screenY, ownerHwnd, IntPtr.Zero);
            if (cmd <= 0) return false;

            var ici = new CMINVOKECOMMANDINFOEX
            {
                cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                fMask = CMIC_MASK_UNICODE | CMIC_MASK_PTINVOKE,
                hwnd = ownerHwnd,
                lpVerb = (IntPtr)(cmd - (int)IdCmdFirst),
                lpVerbW = (IntPtr)(cmd - (int)IdCmdFirst),
                nShow = SW_SHOWNORMAL,
                ptInvoke = new NativeMethods.POINT { X = screenX, Y = screenY }
            };
            return cm.InvokeCommand(ref ici) == 0;
        }
        finally
        {
            if (hook != null) source?.RemoveHook(hook);
            DestroyMenu(hmenu);
        }
    }

    private static IntPtr FindSubmenu(IntPtr hmenu, params string[] prefixes)
    {
        int count = GetMenuItemCount(hmenu);
        var sb = new StringBuilder(256);
        for (int i = 0; i < count; i++)
        {
            IntPtr sub = GetSubMenu(hmenu, i);
            if (sub == IntPtr.Zero) continue;
            sb.Clear();
            GetMenuString(hmenu, (uint)i, sb, sb.Capacity, MF_BYPOSITION);
            string text = sb.ToString().Replace("&", string.Empty);
            if (prefixes.Any(p => text.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                return sub;
        }
        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern int GetMenuItemCount(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern IntPtr GetSubMenu(IntPtr hMenu, int nPos);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMenuString(IntPtr hMenu, uint uIDItem, StringBuilder lpString, int cchMax, uint flags);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);
}
