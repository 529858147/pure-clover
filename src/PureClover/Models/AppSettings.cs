namespace PureClover.Models;

public enum AppThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2
}

public enum BookmarkOpenMode
{
    CurrentTab = 0,        // 在当前标签页打开（与原版 Clover 一致）
    NewTab = 1,            // 在新标签页打开并切换过去
    NewBackgroundTab = 2   // 在新标签页后台打开，停留在当前标签
}

/// <summary>会话中的一个窗口：位置尺寸与标签列表。</summary>
public sealed class SavedWindowEntry
{
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
    public double Width { get; set; } = 1220;
    public double Height { get; set; } = 780;
    public bool IsMaximized { get; set; }
    public List<SavedTabEntry> Tabs { get; set; } = new();
    public int ActiveTabIndex { get; set; }
    // 双栏时左右两栏各显示哪个标签（-1 表示未分屏）
    public int SplitLeftIndex { get; set; } = -1;
    public int SplitRightIndex { get; set; } = -1;

    /// <summary>为 true 时无视“启动时恢复上次标签”设置，总是打开全部标签（打开工作区用，不保存）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AlwaysOpenAllTabs { get; set; }
}

/// <summary>访问统计，用于快速跳转按“常用 + 最近”排序。</summary>
public sealed class FolderVisit
{
    public int Count { get; set; }
    public DateTime LastUtc { get; set; }
}

/// <summary>最近关闭的标签（重启后仍可从列表里找回，浏览历史只在本次运行内保留）。</summary>
public sealed class ClosedTabEntry
{
    public string Path { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public DateTime ClosedUtc { get; set; }
}

/// <summary>工作区：一组命名的标签，可一键打开。</summary>
public sealed class Workspace
{
    public string Name { get; set; } = string.Empty;
    public List<SavedTabEntry> Tabs { get; set; } = new();
}

public sealed class SavedTabEntry
{
    public string Path { get; set; } = string.Empty;
    public bool IsPinned { get; set; }
}

public sealed class AppSettings
{
    // 窗口位置与基础显示
    public double WindowLeft { get; set; } = double.NaN;
    public double WindowTop { get; set; } = double.NaN;
    public double WindowWidth { get; set; } = 1220;
    public double WindowHeight { get; set; } = 780;
    public bool IsMaximized { get; set; }
    public bool ShowBookmarkBar { get; set; } = true;
    public bool ShowNavigationPane { get; set; } = true;
    public bool ShowPreviewPane { get; set; }
    public bool ShowDetailsPane { get; set; }
    public bool RibbonExpanded { get; set; }                     // Ribbon 是否固定展开（默认与系统一致为折叠）
    public List<string> AddressHistory { get; set; } = new();     // 地址栏下拉历史（最近在前）
    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.Light;
    public string DefaultNewTabPath { get; set; } = string.Empty; // 空表示“此电脑”
    public uint DefaultViewMode { get; set; } = 4; // FVM_DETAILS

    // 完整复刻原 Clover [常规设置] 全部实用选项（彻底移除“开启新闻推荐”）
    public bool ConfirmOnExitMultipleTabs { get; set; } = false; // 退出前提示(关闭标签页)
    public bool MiddleClickOpensNewTab { get; set; } = true;     // 鼠标滚轮点选文件夹时新建标签页
    public bool DoubleClickToNavigateUp { get; set; } = true;    // 双击文件夹空白处跳到上层目录
    public bool DoubleClickToCloseTab { get; set; } = false;     // 双击标签标题时关闭当前标签页
    public bool MouseWheelSwitchTabs { get; set; } = true;       // 在标签栏上使用鼠标滚轮来切换标签页
    public bool DetachTabOnDrag { get; set; } = true;            // 拖动标签时分离新标签窗口
    public bool RestoreLastTabs { get; set; } = true;            // 启动时打开上次关闭前的标签列表

    // 书签打开方式：单击按此设置；Ctrl+单击 / 中键按“相反”方式；Shift+单击在新窗口
    public BookmarkOpenMode BookmarkOpenMode { get; set; } = BookmarkOpenMode.CurrentTab;
    public bool BookmarkReuseExistingTab { get; set; }           // 目标目录已在某个标签打开时直接切过去

    // 扩展纯净增强
    public bool CatchExplorerWindows { get; set; } = false;      // 无注入自动接管系统新开的文件夹窗口
    public bool RunAtStartup { get; set; } = false;
    // 旧版只保存主窗口的会话（LastSessionTabs + Window*），启动时迁移到 LastSessionWindows 后不再使用
    public List<SavedTabEntry> LastSessionTabs { get; set; } = new();
    public int LastActiveTabIndex { get; set; } = 0;

    // 所有窗口的会话（第一个为主窗口），每 30 秒及关闭窗口时保存，异常退出也不会全部丢失
    public List<SavedWindowEntry> LastSessionWindows { get; set; } = new();
    public bool KeepRunningInBackground { get; set; } = true;    // 关闭所有窗口后继续在后台运行：Win+E 秒开、自动接管不中断
    public bool ShowTrayIcon { get; set; }
    // 用户是否选择让 Win+E 打开 PureClover。注册表覆盖项可能被其他软件（如卸载 Clover）删掉，启动时据此自动补回
    public bool TakeOverWinE { get; set; }                       // 后台运行时是否在系统托盘显示图标（默认不显示）
    public List<ClosedTabEntry> RecentlyClosedTabs { get; set; } = new();
    public List<Workspace> Workspaces { get; set; } = new();          // 关闭所有窗口后留在托盘，Win+E 秒开
    public Dictionary<string, FolderVisit> FolderVisits { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> OfferedToolIds { get; set; } = new();    // 已自动加入过的外部工具，用户删掉后不再重复加入

    // 可配置多终端列表（排在第一位的已启用项为首选项，其余项在下拉列表中排队）
    public List<TerminalProfile> Terminals { get; set; } = new();
}
