using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PureClover.Services;

/// <summary>
/// PureClover 运行时直接在本进程里截获 Win+E（低级键盘钩子，回调在本进程执行，不向任何进程注入 DLL），
/// 省掉“系统再启动一个 PureClover.exe → 通过管道转交”的过程，按下即弹出窗口。
/// 程序未运行时仍由注册表覆盖（<see cref="WinEService"/>）负责启动。
/// </summary>
internal sealed class WinEKeyHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int VK_E = 0x45;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    // 未分配的虚拟键，用来“占用”这次 Win 键，避免松开 Win 时弹出开始菜单（与 AutoHotkey 的做法相同）
    private const byte VK_MASK = 0xE8;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint KEYEVENTF_KEYUP = 0x2;

    private readonly Action _onWinE;
    private readonly LowLevelKeyboardProc _proc; // 持有委托，防止被 GC 回收后钩子回调崩溃
    private IntPtr _hook;

    public WinEKeyHook(Action onWinE)
    {
        _onWinE = onWinE;
        _proc = HookProc;
        using var module = Process.GetCurrentProcess().MainModule;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(module?.ModuleName), 0);
        if (_hook == IntPtr.Zero)
            LogService.Info($"安装 Win+E 键盘钩子失败（错误码 {Marshal.GetLastWin32Error()}），Win+E 将改由注册表方式启动");
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN))
        {
            var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if (data.vkCode == VK_E && (data.flags & LLKHF_INJECTED) == 0 &&
                (IsDown(VK_LWIN) || IsDown(VK_RWIN)) &&
                !IsDown(VK_SHIFT) && !IsDown(VK_CONTROL) && !IsDown(VK_MENU))
            {
                keybd_event(VK_MASK, 0, 0, UIntPtr.Zero);
                keybd_event(VK_MASK, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
                // 钩子回调必须尽快返回（系统有超时限制），实际打开窗口由调用方投递到界面线程
                _onWinE();
                return (IntPtr)1; // 吞掉，系统资源管理器不会再响应这次 Win+E
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
