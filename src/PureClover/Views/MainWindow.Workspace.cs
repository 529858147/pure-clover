using System.Windows;
using System.Windows.Controls;
using PureClover.Models;

namespace PureClover.Views;

/// <summary>
/// 工作区：把一组标签存成一个名字（例如“公司项目”），之后一键在新窗口打开、追加或替换当前窗口的标签。
/// </summary>
public partial class MainWindow
{
    private MenuItem BuildWorkspaceMenu()
    {
        var root = new MenuItem { Header = "工作区" };
        root.Items.Add(MakeMenuItem("将当前窗口的标签保存为工作区...", SaveCurrentAsWorkspace));

        var list = _settingsService.Current.Workspaces;
        if (list.Count > 0) root.Items.Add(new Separator());
        foreach (var ws in list)
        {
            var captured = ws;
            var item = new MenuItem { Header = $"{ws.Name}（{ws.Tabs.Count} 个标签）" };
            item.Items.Add(MakeMenuItem("在新窗口中打开", () => OpenWorkspaceInNewWindow(captured)));
            item.Items.Add(MakeMenuItem("添加到当前窗口", () => AppendWorkspace(captured)));
            item.Items.Add(MakeMenuItem("替换当前窗口的标签", () => ReplaceWithWorkspace(captured)));
            item.Items.Add(new Separator());
            item.Items.Add(MakeMenuItem("用当前窗口的标签更新", () => UpdateWorkspace(captured)));
            item.Items.Add(MakeMenuItem("删除", () => DeleteWorkspace(captured)));
            root.Items.Add(item);
        }
        return root;
    }

    private List<SavedTabEntry> SnapshotTabs() =>
        _tabs.Select(t => new SavedTabEntry { Path = t.SearchOriginPath ?? t.Path, IsPinned = t.IsPinned }).ToList();

    private void SaveCurrentAsWorkspace()
    {
        var dlg = new BookmarkEditDialog("保存为工作区", $"工作区 {DateTime.Now:MM-dd HH:mm}", string.Empty, isFolder: true) { Owner = this };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.BookmarkName)) return;

        var list = _settingsService.Current.Workspaces;
        var existing = list.FirstOrDefault(w => string.Equals(w.Name, dlg.BookmarkName, StringComparison.CurrentCultureIgnoreCase));
        if (existing != null)
        {
            var res = MessageBox.Show(this, $"工作区“{existing.Name}”已存在，是否用当前标签覆盖？", "工作区", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;
            existing.Tabs = SnapshotTabs();
        }
        else
        {
            list.Add(new Workspace { Name = dlg.BookmarkName.Trim(), Tabs = SnapshotTabs() });
        }
        _settingsService.Save();
    }

    private void OpenWorkspaceInNewWindow(Workspace ws)
    {
        if (ws.Tabs.Count == 0) return;
        var entry = new SavedWindowEntry
        {
            Left = Left + 28,
            Top = Top + 28,
            Width = ActualWidth,
            Height = ActualHeight,
            Tabs = ws.Tabs.Select(t => new SavedTabEntry { Path = t.Path, IsPinned = t.IsPinned }).ToList(),
            AlwaysOpenAllTabs = true
        };
        var win = _app.CreateNewWindow(null, entry);
        win.Show();
        win.Activate();
    }

    private void AppendWorkspace(Workspace ws)
    {
        bool first = true;
        foreach (var t in ws.Tabs)
        {
            CreateTab(t.Path, activate: first, isPinned: t.IsPinned);
            first = false;
        }
    }

    /// <summary>替换当前窗口的标签（固定标签保留）；被替换掉的标签进入“最近关闭”，可以找回。</summary>
    private void ReplaceWithWorkspace(Workspace ws)
    {
        if (ws.Tabs.Count == 0) return;
        var old = _tabs.Where(t => !t.IsPinned).ToList();
        AppendWorkspace(ws); // 先建新标签，避免关到最后一个时把窗口关掉
        foreach (var t in old)
            CloseTab(t);
    }

    private void UpdateWorkspace(Workspace ws)
    {
        ws.Tabs = SnapshotTabs();
        _settingsService.Save();
    }

    private void DeleteWorkspace(Workspace ws)
    {
        var res = MessageBox.Show(this, $"确定删除工作区“{ws.Name}”吗？（不会关闭已打开的标签）", "工作区", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (res != MessageBoxResult.Yes) return;
        _settingsService.Current.Workspaces.Remove(ws);
        _settingsService.Save();
    }
}
