using PureClover.Native;

namespace PureClover.Services;

/// <summary>
/// 无注入资源管理器窗口接管服务：
/// 通过 Windows 原生 Shell.Application COM 枚举已打开的 Explorer 窗口，
/// 发现新窗口时将其路径转交给 PureClover 新建标签并关闭原窗口，全程零 DLL 注入。
/// </summary>
internal sealed class ExplorerCatcherService : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan BypassWindow = TimeSpan.FromSeconds(8);

    private readonly HashSet<long> _knownHandles = new();
    private readonly Action<string> _onCatchPath;
    private readonly object _bypassLock = new();
    private readonly List<(string Path, DateTime Until)> _bypassPaths = new();
    private Thread? _worker;
    private volatile bool _enabled;
    private volatile bool _snapshotRequested;
    private volatile bool _disposed;

    /// <param name="onCatchPath">在后台线程回调，调用方负责切回 UI 线程。</param>
    public ExplorerCatcherService(Action<string> onCatchPath)
    {
        _onCatchPath = onCatchPath;
    }

    public bool IsEnabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            if (!value) return;
            _snapshotRequested = true;
            if (_worker == null)
            {
                // 枚举 Shell.Application 是跨进程 COM 调用，放在 UI 线程上轮询会让界面周期性卡顿
                _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "PureClover.ExplorerCatcher" };
                _worker.SetApartmentState(ApartmentState.STA);
                _worker.Start();
            }
        }
    }

    /// <summary>
    /// 用户主动要求“在系统资源管理器中打开”的路径，短时间内不接管，否则刚打开就会被收回成标签。
    /// </summary>
    public void BypassNextWindow(string path)
    {
        lock (_bypassLock)
            _bypassPaths.Add((path.TrimEnd('\\'), DateTime.UtcNow + BypassWindow));
    }

    private bool ConsumeBypass(string path)
    {
        string key = path.TrimEnd('\\');
        lock (_bypassLock)
        {
            _bypassPaths.RemoveAll(b => b.Until < DateTime.UtcNow);
            int idx = _bypassPaths.FindIndex(b => string.Equals(b.Path, key, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;
            _bypassPaths.RemoveAt(idx);
            return true;
        }
    }

    private void WorkerLoop()
    {
        while (!_disposed)
        {
            if (_enabled)
            {
                if (_snapshotRequested)
                {
                    _snapshotRequested = false;
                    SnapshotExistingWindows();
                }
                else
                {
                    Poll();
                }
            }
            Thread.Sleep(PollInterval);
        }
    }

    /// <summary>
    /// 记住开启吸附前已经打开的系统资源管理器窗口，避免把用户原本开着的窗口误关掉。
    /// </summary>
    private void SnapshotExistingWindows()
    {
        _knownHandles.Clear();
        foreach (var (hwnd, _) in EnumerateExplorerWindows())
            _knownHandles.Add(hwnd);
    }

    private void Poll()
    {
        var current = EnumerateExplorerWindows();
        var alive = new HashSet<long>();

        foreach (var (hwnd, path) in current)
        {
            alive.Add(hwnd);
            if (_knownHandles.Contains(hwnd)) continue;

            _knownHandles.Add(hwnd);
            if (!string.IsNullOrWhiteSpace(path) && !ConsumeBypass(path))
            {
                // 先隐藏再关闭，减少原生窗口闪一下的观感（无注入方案无法在窗口出现前拦截）
                NativeMethods.ShowWindow(new IntPtr(hwnd), NativeMethods.SW_HIDE);
                NativeMethods.PostMessage(new IntPtr(hwnd), NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                _onCatchPath(path);
            }
        }

        _knownHandles.IntersectWith(alive);
    }

    private static List<(long Hwnd, string Path)> EnumerateExplorerWindows()
    {
        var result = new List<(long, string)>();
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return result;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell == null) return result;

            dynamic windows = shell.Windows();
            int count = (int)windows.Count;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    dynamic? win = windows.Item(i);
                    if (win == null) continue;

                    string fullName = Convert.ToString(win.FullName) ?? string.Empty;
                    if (!fullName.EndsWith("explorer.exe", StringComparison.OrdinalIgnoreCase))
                        continue;

                    long hwnd = Convert.ToInt64(win.HWND);
                    string url = Convert.ToString(win.LocationURL) ?? string.Empty;
                    string path = string.Empty;

                    if (url.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                    {
                        try { path = new Uri(url).LocalPath; }
                        catch { path = Uri.UnescapeDataString(url[8..]).Replace('/', '\\'); }
                    }
                    else
                    {
                        // 虚拟目录（如“此电脑”）
                        try
                        {
                            string locName = Convert.ToString(win.LocationName) ?? string.Empty;
                            if (locName.Contains("此电脑") || locName.Contains("This PC"))
                                path = ShellGuids.ThisPcParsingName;
                            else if (locName.Contains("快速访问") || locName.Contains("Quick access", StringComparison.OrdinalIgnoreCase))
                                path = ShellGuids.QuickAccessParsingName;
                        }
                        catch { }
                    }

                    result.Add((hwnd, path));
                }
                catch { }
            }
        }
        catch { }
        return result;
    }

    public void Dispose()
    {
        _disposed = true;
        _enabled = false;
    }
}
