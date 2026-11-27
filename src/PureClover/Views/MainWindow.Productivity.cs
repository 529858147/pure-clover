using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PureClover.Models;
using PureClover.Native;

namespace PureClover.Views;

/// <summary>
/// 办公效率相关：Ctrl+P 快速跳转、常用目录统计、复制路径的多种格式、外部工具的目标目录。
/// </summary>
public partial class MainWindow
{
    private const int FolderVisitLimit = 400;

    #region 复制路径

    private enum CopyPathFormat { Plain, Quoted, ForwardSlash, NameOnly }

    /// <summary>选中项的路径；没有选中时为当前目录。</summary>
    private List<string> GetCopyTargets()
    {
        var tab = _activeTab;
        if (tab == null) return new List<string>();
        var paths = tab.BrowserHost.GetSelectedPaths(fileSystemOnly: false);
        if (paths.Count == 0) paths.Add(tab.SearchOriginPath ?? tab.Path);
        return paths;
    }

    private static void CopyPaths(List<string> paths, CopyPathFormat format)
    {
        if (paths.Count == 0) return;
        var lines = paths.Select(p => format switch
        {
            CopyPathFormat.Quoted => $"\"{p}\"",
            CopyPathFormat.ForwardSlash => p.Replace('\\', '/'),
            CopyPathFormat.NameOnly => Path.GetFileName(p.TrimEnd('\\')) is { Length: > 0 } name ? name : p,
            _ => p
        });
        Clipboard.SetText(string.Join("\r\n", lines));
    }

    private MenuItem BuildCopyPathMenu(string header, Func<List<string>> targets)
    {
        var root = new MenuItem { Header = header };
        AddCopyPathItems(root, targets);
        return root;
    }

    private void ShowCopyPathMenuAtMouse()
    {
        var targets = GetCopyTargets(); // 菜单弹出前取选中项，避免点菜单时选区已变
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        AddCopyPathItems(menu, () => targets);
        menu.IsOpen = true;
    }

    private static void AddCopyPathItems(ItemsControl target, Func<List<string>> targets)
    {
        target.Items.Add(MakeMenuItem("完整路径 (Ctrl+Shift+C)", () => CopyPaths(targets(), CopyPathFormat.Plain)));
        target.Items.Add(MakeMenuItem("带引号的路径", () => CopyPaths(targets(), CopyPathFormat.Quoted)));
        target.Items.Add(MakeMenuItem("正斜杠路径（D:/a/b）", () => CopyPaths(targets(), CopyPathFormat.ForwardSlash)));
        target.Items.Add(MakeMenuItem("仅名称", () => CopyPaths(targets(), CopyPathFormat.NameOnly)));
    }

    #endregion

    /// <summary>终端 / 外部工具的打开目录：选中了单个文件夹就用它（与“在终端中打开”右键一致），否则用当前目录。</summary>
    private string ResolveToolTargetDir()
    {
        var tab = _activeTab;
        if (tab == null) return string.Empty;
        var selected = tab.BrowserHost.GetSelectedPaths(fileSystemOnly: true);
        if (selected.Count == 1 && Directory.Exists(selected[0])) return selected[0];
        return tab.SearchOriginPath ?? tab.Path;
    }

    #region 常用目录统计

    private void RecordFolderVisit(string path)
    {
        if (!Path.IsPathRooted(path) || path.StartsWith("::", StringComparison.Ordinal)) return;
        var visits = _settingsService.Current.FolderVisits;
        if (!visits.TryGetValue(path, out var v))
        {
            if (visits.Count >= FolderVisitLimit)
            {
                // 淘汰得分最低的一批，避免统计无限增长
                foreach (var key in visits.OrderBy(kv => Frecency(kv.Value)).Take(50).Select(kv => kv.Key).ToList())
                    visits.Remove(key);
            }
            v = new FolderVisit();
            visits[path] = v;
        }
        v.Count++;
        v.LastUtc = DateTime.UtcNow;
    }

    /// <summary>常用度：访问次数按两周半衰期衰减，常去且最近去过的目录排在前面。</summary>
    private static double Frecency(FolderVisit v) =>
        v.Count * Math.Pow(0.5, (DateTime.UtcNow - v.LastUtc).TotalDays / 14);

    #endregion

    #region Ctrl+P 快速跳转

    private void ShowQuickJump()
    {
        var items = BuildQuickJumpItems();
        var dlg = new QuickJumpWindow(items, p => _iconService.GetIconForPath(p), OpenQuickJumpItem) { Owner = this };
        dlg.Show();
    }

    private List<QuickJumpItem> BuildQuickJumpItems()
    {
        var items = new List<QuickJumpItem>();

        // 所有窗口里已打开的标签：回车直接切过去
        foreach (var w in _app.OpenWindows.Where(w => w.IsVisible))
        {
            foreach (var t in w._tabs)
            {
                if (w == this && t == _activeTab) continue;
                items.Add(new QuickJumpItem
                {
                    Kind = "标签",
                    Name = t.Title,
                    Path = t.SearchOriginPath ?? t.Path,
                    Icon = t.Icon,
                    Tab = t,
                    OwnerWindow = w,
                    Bonus = 8
                });
            }
        }

        // 工作区：回车在新窗口打开，Ctrl+Enter 添加到当前窗口
        foreach (var ws in _settingsService.Current.Workspaces)
            items.Add(new QuickJumpItem { Kind = "工作区", Name = ws.Name, Path = $"{ws.Tabs.Count} 个标签", Workspace = ws, Bonus = 6 });

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddPath(string kind, string name, string path, double bonus)
        {
            if (string.IsNullOrWhiteSpace(path) || !seen.Add(path.TrimEnd('\\'))) return;
            items.Add(new QuickJumpItem { Kind = kind, Name = name, Path = path, Bonus = bonus });
        }

        foreach (var b in FlattenBookmarks(_bookmarkService.Store.BookmarkBar).Concat(FlattenBookmarks(_bookmarkService.Store.OtherBookmarks)))
            AddPath("书签", b.Name, b.Path, 5);

        foreach (var (path, visit) in _settingsService.Current.FolderVisits.OrderByDescending(kv => Frecency(kv.Value)).Select(kv => (kv.Key, kv.Value)))
            AddPath("常用", NameOf(path), path, Math.Min(25, Frecency(visit) * 3));

        foreach (var path in _settingsService.Current.AddressHistory)
            AddPath("最近", ExplorerBrowserHost.IsSearchPath(path) ? DescribeLocation(path) : NameOf(path), path, 1);

        return items;
    }

    private static IEnumerable<BookmarkItem> FlattenBookmarks(IEnumerable<BookmarkItem> list)
    {
        foreach (var b in list)
        {
            if (b.IsFolder)
            {
                foreach (var c in FlattenBookmarks(b.Children)) yield return c;
            }
            else yield return b;
        }
    }

    private static string NameOf(string path)
    {
        if (path.StartsWith("::", StringComparison.Ordinal) || path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            return ExplorerBrowserHost.GetShellDisplayName(path) ?? path;
        string name = Path.GetFileName(path.TrimEnd('\\'));
        return string.IsNullOrEmpty(name) ? (ExplorerBrowserHost.GetShellDisplayName(path) ?? path) : name;
    }

    private void OpenQuickJumpItem(QuickJumpItem item, QuickJumpOpenMode mode)
    {
        if (item.Tab != null && item.OwnerWindow != null && item.OwnerWindow._tabs.Contains(item.Tab))
        {
            item.OwnerWindow.BringToFront();
            item.OwnerWindow.ActivateTab(item.Tab);
            return;
        }
        if (item.Workspace != null)
        {
            if (mode == QuickJumpOpenMode.NewTab) AppendWorkspace(item.Workspace);
            else OpenWorkspaceInNewWindow(item.Workspace);
            return;
        }
        switch (mode)
        {
            case QuickJumpOpenMode.NewTab: CreateTab(item.Path, activate: true); break;
            case QuickJumpOpenMode.NewWindow: OpenNewIndependentWindow(item.Path); break;
            default: NavigateActiveTab(item.Path); break;
        }
    }

    #endregion
}
