using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace PureClover.Services;

/// <summary>
/// 系统托盘图标（直接调用 Shell_NotifyIcon，不引入 WinForms）。
/// 关闭所有窗口后进程留在托盘，Win+E 或单击图标时立即弹出窗口，省去冷启动。
/// </summary>
internal sealed class TrayIconService : IDisposable
{
    private const int WM_APP_TRAY = 0x8000 + 0x51;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_NULL = 0x0000;
    private const uint NIM_ADD = 0, NIM_DELETE = 2;
    private const uint NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4;
    private const uint MF_STRING = 0x0, MF_SEPARATOR = 0x800;
    private const uint TPM_RETURNCMD = 0x0100, TPM_RIGHTBUTTON = 0x0002;
    private const int CmdOpen = 1, CmdSettings = 2, CmdExit = 3;

    private readonly HwndSource _messageWindow;
    private readonly Action _onOpen;
    private readonly Action _onSettings;
    private readonly Action _onExit;
    private readonly uint _taskbarCreatedMsg;
    private IntPtr _icon;
    private bool _added;

    public TrayIconService(Action onOpen, Action onSettings, Action onExit)
    {
        _onOpen = onOpen;
        _onSettings = onSettings;
        _onExit = onExit;
        // 只用来接收托盘回调消息的隐藏窗口
        _messageWindow = new HwndSource(new HwndSourceParameters("PureClover.Tray") { Width = 0, Height = 0, WindowStyle = 0 });
        _messageWindow.AddHook(WndProc);
        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");

        ExtractIconEx(Environment.ProcessPath ?? string.Empty, 0, IntPtr.Zero, out _icon, 1);
        AddIcon();
    }

    private void AddIcon()
    {
        var data = NewData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        data.uCallbackMessage = WM_APP_TRAY;
        data.hIcon = _icon;
        data.szTip = "PureClover";
        _added = Shell_NotifyIcon(NIM_ADD, ref data);
    }

    private NOTIFYICONDATA NewData() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _messageWindow.Handle,
        uID = 1,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_APP_TRAY)
        {
            int mouseMsg = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == WM_LBUTTONUP) _onOpen();
            else if (mouseMsg == WM_RBUTTONUP) ShowMenu();
            handled = true;
        }
        else if (msg == _taskbarCreatedMsg)
        {
            // 资源管理器重启后任务栏重建，需要重新添加图标
            AddIcon();
        }
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        IntPtr menu = CreatePopupMenu();
        try
        {
            AppendMenu(menu, MF_STRING, CmdOpen, "打开 PureClover");
            AppendMenu(menu, MF_STRING, CmdSettings, "设置...");
            AppendMenu(menu, MF_SEPARATOR, 0, null);
            AppendMenu(menu, MF_STRING, CmdExit, "退出");
            GetCursorPos(out var pt);
            // 先把隐藏窗口设为前台，点击菜单外部时菜单才会正常消失（Win32 托盘菜单的固定写法）
            SetForegroundWindow(_messageWindow.Handle);
            int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, 0, _messageWindow.Handle, IntPtr.Zero);
            PostMessage(_messageWindow.Handle, WM_NULL, IntPtr.Zero, IntPtr.Zero);
            switch (cmd)
            {
                case CmdOpen: _onOpen(); break;
                case CmdSettings: _onSettings(); break;
                case CmdExit: _onExit(); break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_added)
        {
            var data = NewData();
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _added = false;
        }
        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
        _messageWindow.RemoveHook(WndProc);
        _messageWindow.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr phiconLarge, out IntPtr phiconSmall, uint nIcons);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, int uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
}
