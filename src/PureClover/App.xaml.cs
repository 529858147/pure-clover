using System.Windows;
using System.Windows.Threading;
using PureClover.Models;
using PureClover.Services;
using PureClover.Views;

namespace PureClover;

public partial class App : Application
{
    private SingleInstanceService? _singleInstance;
    private ExplorerCatcherService? _catcherService;
    private TrayIconService? _tray;
    private WinEKeyHook? _winEHook;
    private readonly List<MainWindow> _openWindows = new();
    private readonly DispatcherTimer _autoSaveTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private bool _isExiting;
    internal bool IsExiting => _isExiting;

    internal SettingsService SettingsService { get; private set; } = null!;
    internal IconService IconService { get; private set; } = null!;
    internal BookmarkService BookmarkService { get; private set; } = null!;

    internal IReadOnlyList<MainWindow> OpenWindows => _openWindows;

    internal static string AppVersion =>
        typeof(App).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "?";

    #region 最近关闭的标签（所有窗口共用）

    private const int ClosedTabLimit = 25;

    internal sealed class ClosedTabRecord
    {
        public string Path { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public DateTime ClosedUtc { get; init; }
        public Native.HistorySnapshot? History { get; set; } // 仅本次运行内有
    }

    private readonly List<ClosedTabRecord> _closedTabs = new();
    internal IReadOnlyList<ClosedTabRecord> ClosedTabs => _closedTabs;

    internal void RecordClosedTab(string path, string title, Native.HistorySnapshot? history)
    {
        _closedTabs.Insert(0, new ClosedTabRecord { Path = path, Title = title, ClosedUtc = DateTime.UtcNow, History = history });
        while (_closedTabs.Count > ClosedTabLimit)
        {
            _closedTabs[^1].History?.Dispose();
            _closedTabs.RemoveAt(_closedTabs.Count - 1);
        }
        PersistClosedTabs();
    }

    /// <summary>取出一条记录（连同浏览历史的所有权）用于重新打开。</summary>
    internal ClosedTabRecord? TakeClosedTab(int index)
    {
        if (index < 0 || index >= _closedTabs.Count) return null;
        var rec = _closedTabs[index];
        _closedTabs.RemoveAt(index);
        PersistClosedTabs();
        return rec;
    }

    private void PersistClosedTabs()
    {
        SettingsService.Current.RecentlyClosedTabs = _closedTabs
            .Select(r => new ClosedTabEntry { Path = r.Path, Title = r.Title, ClosedUtc = r.ClosedUtc })
            .ToList();
    }

    #endregion

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string? initialArgPath = e.Args.Length > 0 ? e.Args[0] : null;
        _singleInstance = new SingleInstanceService();

        if (!_singleInstance.TryAcquirePrimaryInstance())
        {
            SingleInstanceService.SendPathToPrimaryInstance(initialArgPath);
            Shutdown();
            return;
        }

        LogService.PruneOldLogs();
        LogService.Info($"启动 PureClover {AppVersion}（{Environment.ProcessPath}），Windows {Environment.OSVersion.Version}");

        DispatcherUnhandledException += (_, args) =>
        {
            LogService.Error("界面线程未处理的异常", args.Exception);
            MessageBox.Show($"PureClover 遇到未预期的错误：{args.Exception.Message}\n\n详细信息已记录到：\n{LogService.TodayLogPath}",
                "PureClover", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };
        // 后台线程的异常无法恢复（进程即将退出），至少把原因记下来
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogService.Error("后台线程未处理的异常（进程即将退出）", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogService.Error("未观察的后台任务异常", args.Exception);
            args.SetObserved();
        };

        SettingsService = new SettingsService();
        // 旧版只看注册表；以注册表为准迁移一次用户意愿
        if (WinEService.IsEnabled()) SettingsService.Current.TakeOverWinE = true;
        if (SettingsService.Current.TakeOverWinE && !WinEService.IsEnabled())
        {
            WinEService.Enable();
            LogService.Info("Win+E 注册表覆盖项丢失（可能被其他软件删除），已自动恢复");
        }
        WinEService.SyncRegisteredExe();
        StartupService.SyncRegisteredExe();
        IconService = new IconService();
        BookmarkService = new BookmarkService(SettingsService.DataDirectory, IconService);

        ThemeService.ApplyTheme(SettingsService.Current.ThemeMode);
        _closedTabs.AddRange(SettingsService.Current.RecentlyClosedTabs
            .Select(e => new ClosedTabRecord { Path = e.Path, Title = e.Title, ClosedUtc = e.ClosedUtc }));

        _catcherService = new ExplorerCatcherService(path =>
        {
            Dispatcher.BeginInvoke(() => RouteExternalPathToWindow(path));
        });
        _catcherService.IsEnabled = SettingsService.Current.CatchExplorerWindows;

        ApplyTraySetting();
        ApplyWinEHook();
        RestoreSession(initialArgPath);

        _singleInstance.StartListening(path =>
        {
            Dispatcher.BeginInvoke(() => RouteExternalPathToWindow(path));
        });

        _autoSaveTimer.Tick += (_, _) => SaveSession(_openWindows);
        _autoSaveTimer.Start();
    }

    /// <summary>
    /// 启动时恢复上次的所有窗口。带路径启动时只开这一个路径（沿用主窗口的位置尺寸）；
    /// 关闭了“恢复上次标签”时只恢复主窗口的位置和固定标签。
    /// </summary>
    private void RestoreSession(string? initialArgPath)
    {
        var saved = SettingsService.Current.LastSessionWindows;
        if (!string.IsNullOrWhiteSpace(initialArgPath) || saved.Count == 0 || !SettingsService.Current.RestoreLastTabs)
        {
            CreateNewWindow(initialArgPath, saved.FirstOrDefault()).Show();
            return;
        }
        foreach (var entry in saved)
            CreateNewWindow(null, entry).Show();
    }

    internal MainWindow CreateNewWindow(string? initialPath = null, SavedWindowEntry? restore = null, double? left = null, double? top = null,
        Native.HistorySnapshot? history = null)
    {
        var win = new MainWindow(this, SettingsService, BookmarkService, IconService, initialPath, restore, history);
        if (left.HasValue && top.HasValue)
        {
            win.WindowStartupLocation = WindowStartupLocation.Manual;
            win.Left = left.Value;
            win.Top = top.Value;
        }
        _openWindows.Add(win);
        win.Closed += (_, _) => _openWindows.Remove(win);
        return win;
    }

    /// <summary>
    /// 窗口关闭前保存会话：还有别的窗口时不保存被关的这个（用户主动关掉的），
    /// 它是最后一个窗口时连同它一起保存，下次启动或从托盘重新打开时恢复。
    /// </summary>
    internal void OnWindowClosing(MainWindow closing)
    {
        if (_isExiting) return;
        var remaining = _openWindows.Where(w => w != closing).ToList();
        SaveSession(remaining.Count > 0 ? remaining : new List<MainWindow> { closing });
    }

    private void SaveSession(IReadOnlyCollection<MainWindow> windows)
    {
        if (windows.Count == 0) return; // 托盘状态下没有窗口：保留最后一次保存的会话
        SettingsService.Current.LastSessionWindows = windows.Select(w => w.CaptureSession()).ToList();
        SettingsService.Save();
    }

    internal void SyncSettingsAcrossWindows()
    {
        ThemeService.ApplyTheme(SettingsService.Current.ThemeMode);
        if (_catcherService != null)
            _catcherService.IsEnabled = SettingsService.Current.CatchExplorerWindows;
        ApplyTraySetting();
        ApplyWinEHook();

        foreach (var w in _openWindows.ToList())
            w.ApplyLiveSettings();
    }

    private void ApplyWinEHook()
    {
        bool want = SettingsService.Current.TakeOverWinE;
        if (want && _winEHook == null)
            _winEHook = new WinEKeyHook(() => Dispatcher.BeginInvoke(() => RouteExternalPathToWindow(string.Empty)));
        else if (!want && _winEHook != null)
        {
            _winEHook.Dispose();
            _winEHook = null;
        }
    }

    private void ApplyTraySetting()
    {
        bool keep = SettingsService.Current.KeepRunningInBackground;
        ShutdownMode = keep ? ShutdownMode.OnExplicitShutdown : ShutdownMode.OnLastWindowClose;
        // 后台运行不依赖托盘图标：没有图标时用 Win+E、开始菜单再次启动 PureClover 唤出窗口，用菜单里的“退出 PureClover”结束
        bool showIcon = keep && SettingsService.Current.ShowTrayIcon;
        if (showIcon && _tray == null)
        {
            _tray = new TrayIconService(() => ShowOrCreateWindow(), () => ShowOrCreateWindow().OpenSettingsFromTray(), ExitApplication);
        }
        else if (!showIcon && _tray != null)
        {
            _tray.Dispose();
            _tray = null;
        }
    }

    /// <summary>托盘单击 / Win+E 且当前没有窗口：恢复上次会话的主窗口。</summary>
    private MainWindow ShowOrCreateWindow()
    {
        var existing = _openWindows.LastOrDefault();
        if (existing != null)
        {
            existing.BringToFront();
            return existing;
        }
        var win = CreateNewWindow(null, SettingsService.Current.LastSessionWindows.FirstOrDefault());
        win.Show();
        win.Activate();
        return win;
    }

    /// <summary>完全退出（包括后台运行）：保存会话后结束进程。</summary>
    internal void ExitApplication()
    {
        SaveSession(_openWindows);
        _isExiting = true;
        Shutdown();
    }

    private void RouteExternalPathToWindow(string path)
    {
        // 优先已显示的窗口；都关掉了时用后台隐藏待命的那个窗口（见 MainWindow.OnWindowClosing），直接显示即可，无需重新创建
        var target = _openWindows.FirstOrDefault(w => w.IsActive)
                     ?? _openWindows.LastOrDefault(w => w.IsVisible)
                     ?? _openWindows.LastOrDefault();
        if (target != null)
        {
            target.HandleExternalOpenRequest(path);
        }
        else if (string.IsNullOrWhiteSpace(path))
        {
            // 托盘常驻时按 Win+E：恢复上次的标签，而不是只开一个空白标签
            ShowOrCreateWindow();
        }
        else
        {
            var win = CreateNewWindow(path, SettingsService.Current.LastSessionWindows.FirstOrDefault());
            win.Show();
            win.Activate();
        }
    }

    internal void OpenInSystemExplorer(string path)
    {
        string target = string.IsNullOrWhiteSpace(path) ? Native.ShellGuids.ThisPcParsingName : path;
        _catcherService?.BypassNextWindow(target);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        LogService.Info("退出 PureClover");
        _autoSaveTimer.Stop();
        _tray?.Dispose();
        _winEHook?.Dispose();
        _catcherService?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
