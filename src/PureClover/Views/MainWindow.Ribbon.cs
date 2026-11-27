using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using PureClover.Native;
using PureClover.Services;

namespace PureClover.Views;

/// <summary>
/// 复刻 Windows 10 资源管理器的 Ribbon（文件 / 主页 / 共享 / 查看）。
/// 默认折叠：点击选项卡弹出面板，执行命令后自动收起；双击选项卡或 Ctrl+F1 固定展开。
/// 所有命令都调用 Shell 原生动词或系统 API，行为与系统资源管理器一致。
/// </summary>
public partial class MainWindow
{
    private enum PaneKind { Navigation, Preview, Details }

    private enum RibbonCommand
    {
        PinToQuickAccess, Copy, Cut, Paste, PasteShortcut, CopyPath,
        Delete, DeletePermanently, Rename, NewFolder,
        Properties, Open, Edit,
        SelectAll, SelectNone, InvertSelection,
        Share, Zip, Print
    }

    private static readonly string[] RibbonTabNames = { "主页", "共享", "查看" };

    private string _ribbonTab = "主页";
    private long _ribbonPopupClosedAt;
    private readonly DispatcherTimer _ribbonRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private int _ribbonSelectionSnapshot = -1;

    private IntPtr OwnerHwnd => new WindowInteropHelper(this).Handle;

    private void InitializeRibbon()
    {
        RibbonTabsPanel.Children.Clear();
        RibbonTabsPanel.Children.Add(MakeRibbonFileButton());
        foreach (var name in RibbonTabNames)
            RibbonTabsPanel.Children.Add(MakeRibbonTabButton(name));

        // 固定展开时，选中项变化会影响按钮可用状态；没有选择变化事件，只能低频比较选中数量
        _ribbonRefreshTimer.Tick += (_, _) =>
        {
            int count = _activeTab?.BrowserHost.GetSelectedCount() ?? 0;
            if (count != _ribbonSelectionSnapshot) RefreshPinnedRibbon();
        };
        ApplyRibbonPinnedState();
    }

    #region 选项卡行

    private Button MakeRibbonFileButton()
    {
        var btn = new Button
        {
            Content = new TextBlock { Text = "文件", FontSize = 12, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center },
            Padding = new Thickness(14, 0, 14, 0),
            Height = 24,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Arrow,
            FocusVisualStyle = null,
            Template = BuildSolidButtonTemplate("RibbonFileBrush", "RibbonFileHoverBrush")
        };
        btn.Click += (_, _) => ShowFileMenu(btn);
        return btn;
    }

    private Button MakeRibbonTabButton(string name)
    {
        var text = new TextBlock { Text = name, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        text.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
        var btn = new Button
        {
            Content = text,
            Tag = name,
            Padding = new Thickness(12, 0, 12, 0),
            Height = 24,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Arrow,
            FocusVisualStyle = null,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Template = BuildRibbonButtonTemplate()
        };
        btn.Click += (_, _) => OnRibbonTabClick(name);
        btn.MouseDoubleClick += (_, e) =>
        {
            e.Handled = true;
            ToggleRibbonPinned();
        };
        return btn;
    }

    private void OnRibbonTabClick(string name)
    {
        bool sameTab = name == _ribbonTab;
        _ribbonTab = name;
        if (_settingsService.Current.RibbonExpanded)
        {
            RefreshPinnedRibbon();
            UpdateRibbonTabHighlight();
            return;
        }

        // StaysOpen=False 的弹出层在鼠标按下时就已关闭，紧接着的 Click 不应再把它打开（实现“再点一次收起”）
        if (sameTab && Environment.TickCount64 - _ribbonPopupClosedAt < 250)
            return;

        RibbonPopupHost.Width = RibbonTabRow.ActualWidth;
        RibbonPopupHost.Child = BuildRibbonPanel(name);
        RibbonPopup.IsOpen = true;
        UpdateRibbonTabHighlight();
    }

    private void OnRibbonPopupClosed(object? sender, EventArgs e)
    {
        _ribbonPopupClosedAt = Environment.TickCount64;
        RibbonPopupHost.Child = null;
        UpdateRibbonTabHighlight();
    }

    private void UpdateRibbonTabHighlight()
    {
        bool showActive = _settingsService.Current.RibbonExpanded || RibbonPopup.IsOpen;
        foreach (var child in RibbonTabsPanel.Children.OfType<Button>())
        {
            if (child.Tag is not string name) continue;
            bool active = showActive && name == _ribbonTab;
            child.BorderBrush = (Brush)FindResource("AccentBrush");
            child.BorderThickness = active ? new Thickness(0, 0, 0, 2) : new Thickness(0);
            if (child.Content is TextBlock tb) tb.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void OnRibbonPinClick(object sender, RoutedEventArgs e) => ToggleRibbonPinned();

    private void ToggleRibbonPinned()
    {
        _settingsService.Current.RibbonExpanded = !_settingsService.Current.RibbonExpanded;
        _settingsService.Save();
        RibbonPopup.IsOpen = false;
        ApplyRibbonPinnedState();
    }

    private void ApplyRibbonPinnedState()
    {
        bool pinned = _settingsService.Current.RibbonExpanded;
        RibbonInlineHost.Visibility = pinned ? Visibility.Visible : Visibility.Collapsed;
        RibbonInlineHost.Child = pinned ? BuildRibbonPanel(_ribbonTab) : null;
        BtnRibbonPin.Content = pinned ? "" : "";
        BtnRibbonPin.ToolTip = pinned ? "最小化功能区 (Ctrl+F1)" : "展开功能区 (Ctrl+F1)";
        if (pinned) _ribbonRefreshTimer.Start();
        else _ribbonRefreshTimer.Stop();
        UpdateRibbonTabHighlight();
    }

    /// <summary>固定展开时重建面板，让按钮可用状态、勾选状态跟随当前目录和选中项。</summary>
    private void RefreshPinnedRibbon()
    {
        if (!_settingsService.Current.RibbonExpanded || !IsLoaded) return;
        RibbonInlineHost.Child = BuildRibbonPanel(_ribbonTab);
    }

    private void ShowFileMenu(Button anchor)
    {
        RibbonPopup.IsOpen = false;
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        menu.Items.Add(MakeMenuItem("快速跳转... (Ctrl+P)", ShowQuickJump));
        menu.Items.Add(MakeMenuItem("打开新窗口 (Ctrl+N)", () => OpenNewIndependentWindow(_activeTab?.Path)));
        menu.Items.Add(MakeMenuItem("新建标签页 (Ctrl+T)", () => CreateTab(GetDefaultNewTabPath())));
        menu.Items.Add(BuildRecentlyClosedMenu());
        menu.Items.Add(BuildWorkspaceMenu());

        var terms = TerminalService.GetEnabledTerminals(_settingsService.Current);
        if (terms.Count > 0 && _activeTab != null)
        {
            var termMenu = new MenuItem { Header = "用终端 / 外部工具打开" };
            foreach (var term in terms)
            {
                var captured = term;
                var mi = MakeMenuItem(captured.Name, () => LaunchTerminal(captured, ResolveToolTargetDir()));
                var icon = File.Exists(captured.ExecutablePath) ? _iconService.GetIconForPath(captured.ExecutablePath) : null;
                if (icon != null) mi.Icon = new Image { Source = icon, Width = 16, Height = 16 };
                termMenu.Items.Add(mi);
            }
            menu.Items.Add(termMenu);
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("更改文件夹和搜索选项", OpenFolderOptions));
        menu.Items.Add(MakeMenuItem("PureClover 设置...", () => OpenSettingsDialog(initialTabIndex: 0)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("关闭", Close));
        menu.Items.Add(MakeMenuItem("退出 PureClover（停止后台运行）", _app.ExitApplication));
        menu.IsOpen = true;
    }

    #endregion

    #region 面板构建

    private FrameworkElement BuildRibbonPanel(string tab)
    {
        var host = _activeTab?.BrowserHost;
        _ribbonSelectionSnapshot = host?.GetSelectedCount() ?? 0;
        var groups = tab switch
        {
            "主页" => BuildHomeGroups(_ribbonSelectionSnapshot),
            "共享" => BuildShareGroups(_ribbonSelectionSnapshot),
            _ => BuildViewGroups()
        };
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 3, 4, 2) };
        foreach (var g in groups) panel.Children.Add(g);
        return panel;
    }

    private IEnumerable<FrameworkElement> BuildHomeGroups(int selected)
    {
        bool hasSel = selected > 0;
        bool canPaste = ClipboardHasFiles();

        yield return RibbonGroup("剪贴板",
            RibbonLarge("", "固定到快速访问", () => RunViewCommand(RibbonCommand.PinToQuickAccess)),
            RibbonLarge("", "复制", () => RunViewCommand(RibbonCommand.Copy), hasSel),
            RibbonLarge("", "粘贴", () => RunViewCommand(RibbonCommand.Paste), canPaste),
            SmallColumn(
                RibbonSmall("", "剪切", () => RunViewCommand(RibbonCommand.Cut), hasSel),
                RibbonSmall("", "复制路径 ▾", ShowCopyPathMenuAtMouse),
                RibbonSmall("", "粘贴快捷方式", () => RunViewCommand(RibbonCommand.PasteShortcut), canPaste)));

        Button? moveBtn = null, copyBtn = null;
        moveBtn = RibbonLarge("", "移动到 ▾", () => ShowTransferMenu(moveBtn!, move: true), hasSel);
        copyBtn = RibbonLarge("", "复制到 ▾", () => ShowTransferMenu(copyBtn!, move: false), hasSel);
        yield return RibbonGroup("组织",
            moveBtn,
            copyBtn,
            RibbonLarge("", "删除", () => RunViewCommand(RibbonCommand.Delete), hasSel),
            SmallColumn(
                RibbonSmall("", "重命名", () => RunViewCommand(RibbonCommand.Rename), hasSel),
                RibbonSmall("", "永久删除", () => RunViewCommand(RibbonCommand.DeletePermanently), hasSel)));

        Button? newItemBtn = null;
        newItemBtn = RibbonSmall("", "新建项目 ▾", () => ShowNewItemMenu(newItemBtn!));
        yield return RibbonGroup("新建",
            RibbonLarge("", "新建文件夹", () => RunViewCommand(RibbonCommand.NewFolder)),
            SmallColumn(newItemBtn));

        yield return RibbonGroup("打开",
            RibbonLarge("", "属性", () => RunViewCommand(RibbonCommand.Properties)),
            SmallColumn(
                RibbonSmall("", "打开", () => RunViewCommand(RibbonCommand.Open), hasSel),
                RibbonSmall("", "编辑", () => RunViewCommand(RibbonCommand.Edit), hasSel)));

        yield return RibbonGroup("选择",
            SmallColumn(
                RibbonSmall("", "全部选择", () => RunViewCommand(RibbonCommand.SelectAll)),
                RibbonSmall("", "全部取消", () => RunViewCommand(RibbonCommand.SelectNone), hasSel),
                RibbonSmall("", "反向选择", () => RunViewCommand(RibbonCommand.InvertSelection))));
    }

    private IEnumerable<FrameworkElement> BuildShareGroups(int selected)
    {
        bool hasSel = selected > 0;
        yield return RibbonGroup("发送",
            RibbonLarge("", "共享", () => RunViewCommand(RibbonCommand.Share), hasSel),
            RibbonLarge("", "压缩", () => RunViewCommand(RibbonCommand.Zip), hasSel),
            SmallColumn(
                RibbonSmall("", "打印", () => RunViewCommand(RibbonCommand.Print), hasSel),
                RibbonSmall("", "复制路径 ▾", ShowCopyPathMenuAtMouse)));
    }

    private IEnumerable<FrameworkElement> BuildViewGroups()
    {
        var s = _settingsService.Current;
        yield return RibbonGroup("窗格",
            RibbonLarge("\uE8A9", "双栏", ToggleSplit, isChecked: IsSplit),
            RibbonLarge("", "导航窗格", () => TogglePane(PaneKind.Navigation), isChecked: s.ShowNavigationPane),
            SmallColumn(
                RibbonSmall("", "预览窗格", () => TogglePane(PaneKind.Preview), isChecked: s.ShowPreviewPane),
                RibbonSmall("", "详细信息窗格", () => TogglePane(PaneKind.Details), isChecked: s.ShowDetailsPane)));

        var host = _activeTab?.BrowserHost;
        var (mode, size) = host?.GetViewModeAndIconSize() ?? (FOLDERVIEWMODE.FVM_DETAILS, 0);
        string current = DescribeLayout(mode, size);
        var layouts = new (string Label, FOLDERVIEWMODE Mode, int Size)[]
        {
            ("超大图标", FOLDERVIEWMODE.FVM_ICON, 256), ("大图标", FOLDERVIEWMODE.FVM_ICON, 96),
            ("中图标", FOLDERVIEWMODE.FVM_ICON, 48), ("小图标", FOLDERVIEWMODE.FVM_SMALLICON, 16),
            ("列表", FOLDERVIEWMODE.FVM_LIST, -1), ("详细信息", FOLDERVIEWMODE.FVM_DETAILS, -1),
            ("平铺", FOLDERVIEWMODE.FVM_TILE, -1), ("内容", FOLDERVIEWMODE.FVM_CONTENT, -1)
        };
        var layoutGrid = new UniformGrid { Rows = 3, Columns = 3, VerticalAlignment = VerticalAlignment.Top };
        foreach (var l in layouts)
        {
            var captured = l;
            layoutGrid.Children.Add(RibbonSmall(null, l.Label, () =>
            {
                _activeTab?.BrowserHost.SetViewMode(captured.Mode, captured.Size);
                RefreshPinnedRibbon();
            }, isChecked: l.Label == current, minWidth: 72));
        }
        yield return RibbonGroup("布局", layoutGrid);

        Button? sortBtn = null, groupBtn = null;
        sortBtn = RibbonLarge("", "排序方式 ▾", () => ShowSortMenu(sortBtn!));
        groupBtn = RibbonSmall("", "分组依据 ▾", () => ShowGroupMenu(groupBtn!));
        yield return RibbonGroup("当前视图", sortBtn, SmallColumn(groupBtn));

        yield return RibbonGroup("显示/隐藏",
            SmallColumn(
                RibbonCheck("项目复选框", ShellViewOptions.ItemCheckBoxes, v => ApplyShellViewOption(() => ShellViewOptions.ItemCheckBoxes = v)),
                RibbonCheck("文件扩展名", ShellViewOptions.ShowExtensions, v => ApplyShellViewOption(() => ShellViewOptions.ShowExtensions = v)),
                RibbonCheck("隐藏的项目", ShellViewOptions.ShowHiddenItems, v => ApplyShellViewOption(() => ShellViewOptions.ShowHiddenItems = v))),
            RibbonLarge("", "选项", OpenFolderOptions));
    }

    private static string DescribeLayout(FOLDERVIEWMODE mode, int size) => mode switch
    {
        FOLDERVIEWMODE.FVM_ICON when size >= 256 => "超大图标",
        FOLDERVIEWMODE.FVM_ICON when size >= 96 => "大图标",
        FOLDERVIEWMODE.FVM_ICON when size >= 48 => "中图标",
        FOLDERVIEWMODE.FVM_ICON or FOLDERVIEWMODE.FVM_SMALLICON => "小图标",
        FOLDERVIEWMODE.FVM_LIST => "列表",
        FOLDERVIEWMODE.FVM_DETAILS => "详细信息",
        FOLDERVIEWMODE.FVM_TILE => "平铺",
        FOLDERVIEWMODE.FVM_CONTENT => "内容",
        _ => string.Empty
    };

    private FrameworkElement RibbonGroup(string title, params FrameworkElement[] content)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        foreach (var c in content) row.Children.Add(c);

        var label = new TextBlock
        {
            Text = title,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0)
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "MutedText");

        var stack = new DockPanel { Margin = new Thickness(2, 0, 2, 0), MinHeight = 84 };
        DockPanel.SetDock(label, Dock.Bottom);
        stack.Children.Add(label);
        stack.Children.Add(row);

        var border = new Border { Child = stack, BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(2, 0, 4, 0) };
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrushLight");
        return border;
    }

    private static StackPanel SmallColumn(params FrameworkElement[] items)
    {
        var col = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(2, 0, 2, 0) };
        foreach (var i in items) col.Children.Add(i);
        return col;
    }

    private Button RibbonLarge(string glyph, string label, Action action, bool enabled = true, bool isChecked = false)
    {
        var glyphText = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 22,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 3)
        };
        glyphText.SetResourceReference(TextBlock.ForegroundProperty, "RibbonGlyphBrush");
        var labelText = new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 66
        };
        labelText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
        var content = new StackPanel { Orientation = Orientation.Vertical };
        content.Children.Add(glyphText);
        content.Children.Add(labelText);
        return MakeRibbonButton(content, action, enabled, isChecked, new Thickness(5, 0, 5, 2), minWidth: 52, height: 64,
            HorizontalAlignment.Center);
    }

    private Button RibbonSmall(string? glyph, string label, Action action, bool enabled = true, bool isChecked = false, double minWidth = 0)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        if (glyph != null)
        {
            var g = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            g.SetResourceReference(TextBlock.ForegroundProperty, "RibbonGlyphBrush");
            content.Children.Add(g);
        }
        var t = new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        t.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryText");
        content.Children.Add(t);
        return MakeRibbonButton(content, action, enabled, isChecked, new Thickness(5, 0, 8, 0), minWidth, height: 22,
            HorizontalAlignment.Left);
    }

    private Button MakeRibbonButton(object content, Action action, bool enabled, bool isChecked, Thickness padding, double minWidth, double height,
        HorizontalAlignment contentAlignment)
    {
        var btn = new Button
        {
            Content = content,
            Padding = padding,
            MinWidth = minWidth,
            Height = height,
            HorizontalContentAlignment = contentAlignment,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Arrow,
            FocusVisualStyle = null,
            IsEnabled = enabled,
            Opacity = enabled ? 1 : 0.4,
            Template = BuildRibbonButtonTemplate()
        };
        if (isChecked) btn.SetResourceReference(BackgroundProperty, "RibbonCheckedBrush");
        else btn.Background = Brushes.Transparent;
        btn.Click += (_, _) =>
        {
            // 折叠状态下执行命令后收起面板，焦点回到文件列表（重命名等命令依赖视图焦点）
            RibbonPopup.IsOpen = false;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, action);
        };
        return btn;
    }

    private CheckBox RibbonCheck(string label, bool isChecked, Action<bool> onChanged)
    {
        var cb = new CheckBox
        {
            Content = label,
            IsChecked = isChecked,
            FontSize = 12,
            Margin = new Thickness(6, 3, 8, 3),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        cb.SetResourceReference(ForegroundProperty, "PrimaryText");
        cb.Click += (_, _) => onChanged(cb.IsChecked == true);
        return cb;
    }

    /// <summary>背景、底边框随按钮属性变化（勾选态、选项卡下划线），悬停时高亮。</summary>
    private static ControlTemplate BuildRibbonButtonTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border), "Bd");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
        border.SetBinding(Border.BackgroundProperty, TemplateBinding("Background"));
        border.SetBinding(Border.BorderBrushProperty, TemplateBinding("BorderBrush"));
        border.SetBinding(Border.BorderThicknessProperty, TemplateBinding("BorderThickness"));
        border.SetBinding(Border.PaddingProperty, TemplateBinding("Padding"));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetBinding(ContentPresenter.HorizontalAlignmentProperty, TemplateBinding("HorizontalContentAlignment"));
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(cp);
        template.VisualTree = border;
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("HoverBackground"), "Bd"));
        template.Triggers.Add(hover);
        return template;
    }

    private static System.Windows.Data.Binding TemplateBinding(string property) =>
        new(property) { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent };

    private ControlTemplate BuildSolidButtonTemplate(string brushKey, string hoverKey)
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border), "Bd");
        border.SetResourceReference(Border.BackgroundProperty, brushKey);
        border.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(cp);
        template.VisualTree = border;
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension(hoverKey), "Bd"));
        template.Triggers.Add(hover);
        return template;
    }

    #endregion

    #region 命令执行

    private void RunViewCommand(RibbonCommand cmd)
    {
        var tab = _activeTab;
        if (tab == null) return;
        var host = tab.BrowserHost;
        host.FocusView();

        bool ok = true;
        string label = cmd.ToString();
        switch (cmd)
        {
            case RibbonCommand.PinToQuickAccess:
                label = "固定到快速访问";
                ok = host.GetSelectedCount() > 0
                    ? host.InvokeSelectionVerb("pintohome")
                    : ShellContextMenu.InvokeVerbOnPath(tab.Path, "pintohome", OwnerHwnd);
                break;
            case RibbonCommand.Copy: label = "复制"; ok = host.InvokeSelectionVerb("copy"); break;
            case RibbonCommand.Cut: label = "剪切"; ok = host.InvokeSelectionVerb("cut"); break;
            case RibbonCommand.Paste: label = "粘贴"; ok = host.InvokeBackgroundVerb("paste", OwnerHwnd); break;
            case RibbonCommand.PasteShortcut: label = "粘贴快捷方式"; ok = host.InvokeBackgroundVerb("pastelink", OwnerHwnd); break;
            case RibbonCommand.CopyPath:
                {
                    var paths = host.GetSelectedPaths(fileSystemOnly: false);
                    if (paths.Count == 0) paths.Add(tab.Path);
                    // 与系统“复制路径”一致：每个路径带引号，多项换行分隔
                    Clipboard.SetText(string.Join("\r\n", paths.Select(p => $"\"{p}\"")));
                    break;
                }
            case RibbonCommand.Delete: label = "删除"; ok = host.InvokeSelectionVerb("delete"); break;
            case RibbonCommand.DeletePermanently:
                ShellFileOperations.DeletePermanently(host.GetSelectedPaths(fileSystemOnly: true), OwnerHwnd);
                break;
            case RibbonCommand.Rename: label = "重命名"; ok = host.InvokeSelectionVerb("rename"); break;
            case RibbonCommand.NewFolder: label = "新建文件夹"; ok = host.InvokeBackgroundVerb("NewFolder", OwnerHwnd); break;
            case RibbonCommand.Properties:
                label = "属性";
                ok = host.GetSelectedCount() > 0
                    ? host.InvokeSelectionVerb("properties")
                    : host.InvokeBackgroundVerb("properties", OwnerHwnd);
                break;
            case RibbonCommand.Open: label = "打开"; ok = host.InvokeSelectionVerb("open"); break;
            case RibbonCommand.Edit: label = "编辑"; ok = host.InvokeSelectionVerb("edit"); break;
            case RibbonCommand.SelectAll: host.SelectAll(); break;
            case RibbonCommand.SelectNone: host.SelectNone(); break;
            case RibbonCommand.InvertSelection: host.InvertSelection(); break;
            case RibbonCommand.Share: label = "共享"; ok = host.InvokeSelectionVerb("Windows.ModernShare"); break;
            case RibbonCommand.Print: label = "打印"; ok = host.InvokeSelectionVerb("print"); break;
            case RibbonCommand.Zip: _ = ZipSelectionAsync(tab.Path, host.GetSelectedPaths(fileSystemOnly: true)); break;
        }

        if (!ok)
            MessageBox.Show(this, $"当前位置或选中的项目不支持“{label}”。", "PureClover", MessageBoxButton.OK, MessageBoxImage.Information);
        RefreshPinnedRibbon();
    }

    private void ShowNewItemMenu(Button anchor)
    {
        var host = _activeTab?.BrowserHost;
        if (host == null) return;
        // 折叠状态下按钮所在的弹出层此时已关闭，按钮不在可视树里，用鼠标位置（物理像素）定位原生菜单
        NativeMethods.GetCursorPos(out var pt);
        host.FocusView();
        if (!host.ShowNewItemMenu(OwnerHwnd, pt.X, pt.Y))
            MessageBox.Show(this, "当前位置不能新建项目。", "PureClover", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>“移动到 / 复制到”：书签栏目录 + 最近位置 + 选择位置…，与系统 Ribbon 的下拉一致。</summary>
    private void ShowTransferMenu(Button anchor, bool move)
    {
        var host = _activeTab?.BrowserHost;
        if (host == null) return;
        var sources = host.GetSelectedPaths(fileSystemOnly: true);
        if (sources.Count == 0) return;

        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        // 双栏时把另一栏放在第一位（类似 Total Commander 的 F5 / F6）
        if (OtherPaneTab is { } otherPane && Directory.Exists(otherPane.Path))
        {
            var mi = MakeMenuItem($"另一栏：{otherPane.Title}", () => TransferTo(sources, otherPane.Path, move));
            mi.ToolTip = otherPane.Path;
            mi.Icon = new Image { Source = otherPane.Icon, Width = 16, Height = 16 };
            menu.Items.Add(mi);
            menu.Items.Add(new Separator());
        }
        var targets = _bookmarkService.Store.BookmarkBar
            .Where(b => !b.IsFolder && Directory.Exists(b.Path))
            .Select(b => (b.Name, b.Path))
            .Concat(_settingsService.Current.AddressHistory.Where(Directory.Exists).Select(p => (System.IO.Path.GetFileName(p.TrimEnd('\\')) is { Length: > 0 } n ? n : p, p)))
            .DistinctBy(t => t.Item2, StringComparer.OrdinalIgnoreCase)
            .Take(14);
        foreach (var (name, path) in targets)
        {
            var mi = MakeMenuItem(name, () => TransferTo(sources, path, move));
            mi.ToolTip = path;
            mi.Icon = new Image { Source = _iconService.GetIconForPath(path), Width = 16, Height = 16 };
            menu.Items.Add(mi);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("选择位置...", () =>
        {
            var dlg = new OpenFolderDialog { Title = move ? "选择要移动到的位置" : "选择要复制到的位置" };
            if (dlg.ShowDialog(this) == true) TransferTo(sources, dlg.FolderName, move);
        }));
        menu.IsOpen = true;
    }

    private void TransferTo(List<string> sources, string targetDir, bool move)
    {
        if (move) ShellFileOperations.Move(sources, targetDir, OwnerHwnd);
        else ShellFileOperations.Copy(sources, targetDir, OwnerHwnd);
    }

    private void ShowSortMenu(Button anchor)
    {
        var host = _activeTab?.BrowserHost;
        if (host == null) return;
        var current = host.GetSortColumn();
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        foreach (var (label, key) in SortableColumns)
        {
            var mi = MakeMenuItem(label, () => host.SetSortColumn(key, current?.Direction ?? 1));
            mi.IsChecked = current?.Key.Matches(key) == true;
            menu.Items.Add(mi);
        }
        menu.Items.Add(new Separator());
        var sortKey = current?.Key ?? PropertyKeys.ItemNameDisplay;
        var asc = MakeMenuItem("递增", () => host.SetSortColumn(sortKey, 1));
        asc.IsChecked = (current?.Direction ?? 1) > 0;
        var desc = MakeMenuItem("递减", () => host.SetSortColumn(sortKey, -1));
        desc.IsChecked = (current?.Direction ?? 1) < 0;
        menu.Items.Add(asc);
        menu.Items.Add(desc);
        menu.IsOpen = true;
    }

    private void ShowGroupMenu(Button anchor)
    {
        var host = _activeTab?.BrowserHost;
        if (host == null) return;
        var current = host.GetGroupBy();
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        foreach (var (label, key) in SortableColumns.Append(("(无)", PropertyKeys.None)))
        {
            var mi = MakeMenuItem(label, () => host.SetGroupBy(key));
            mi.IsChecked = current?.Matches(key) == true || (current == null && key.Matches(PropertyKeys.None));
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    private static readonly (string Label, PROPERTYKEY Key)[] SortableColumns =
    {
        ("名称", PropertyKeys.ItemNameDisplay),
        ("修改日期", PropertyKeys.DateModified),
        ("类型", PropertyKeys.ItemTypeText),
        ("大小", PropertyKeys.Size)
    };

    private void TogglePane(PaneKind kind)
    {
        var s = _settingsService.Current;
        switch (kind)
        {
            case PaneKind.Navigation: s.ShowNavigationPane = !s.ShowNavigationPane; break;
            case PaneKind.Preview: s.ShowPreviewPane = !s.ShowPreviewPane; break;
            case PaneKind.Details:
                s.ShowDetailsPane = !s.ShowDetailsPane;
                // 系统资源管理器里预览窗格和详细信息窗格互斥
                if (s.ShowDetailsPane) s.ShowPreviewPane = false;
                break;
        }
        if (kind == PaneKind.Preview && s.ShowPreviewPane) s.ShowDetailsPane = false;
        _settingsService.Save();
        _app.SyncSettingsAcrossWindows();
    }

    private void ApplyPaneSettings()
    {
        var s = _settingsService.Current;
        foreach (var tab in _tabs)
            tab.BrowserHost.SetPanes(s.ShowNavigationPane, s.ShowPreviewPane, s.ShowDetailsPane);
    }

    private void ApplyShellViewOption(Action apply)
    {
        apply();
        // 全局显示选项改变后，所有窗口所有已打开的标签都要重新枚举
        foreach (var w in _app.OpenWindows)
            w.RefreshAllTabViews();
        RefreshPinnedRibbon();
    }

    internal void RefreshAllTabViews()
    {
        foreach (var tab in _tabs)
            tab.BrowserHost.RefreshView();
    }

    private static void OpenFolderOptions()
    {
        Process.Start(new ProcessStartInfo("rundll32.exe", "shell32.dll,Options_RunDLL 0") { UseShellExecute = false });
    }

    private bool ClipboardHasFiles()
    {
        try
        {
            return Clipboard.ContainsFileDropList() || Clipboard.ContainsData("Shell IDList Array");
        }
        catch (COMException)
        {
            // 剪贴板被其他程序占用时无法判断，保持“粘贴”可用，由 Shell 自己处理
            return true;
        }
    }

    /// <summary>“压缩”：与系统“发送到 → 压缩(zipped)文件夹”一致，在当前目录生成同名 zip。</summary>
    private async Task ZipSelectionAsync(string currentDir, List<string> sources)
    {
        if (sources.Count == 0 || !Directory.Exists(currentDir)) return;
        string baseName = sources.Count == 1
            ? System.IO.Path.GetFileNameWithoutExtension(sources[0].TrimEnd('\\'))
            : new DirectoryInfo(currentDir).Name;
        string zipPath = System.IO.Path.Combine(currentDir, baseName + ".zip");
        for (int i = 2; File.Exists(zipPath); i++)
            zipPath = System.IO.Path.Combine(currentDir, $"{baseName} ({i}).zip");

        try
        {
            await Task.Run(() =>
            {
                using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
                foreach (var src in sources)
                {
                    if (Directory.Exists(src))
                    {
                        string root = System.IO.Path.GetDirectoryName(src.TrimEnd('\\')) ?? src;
                        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
                            archive.CreateEntryFromFile(file, System.IO.Path.GetRelativePath(root, file).Replace('\\', '/'));
                    }
                    else if (File.Exists(src))
                    {
                        archive.CreateEntryFromFile(src, System.IO.Path.GetFileName(src));
                    }
                }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 不留下写了一半的压缩包
            if (File.Exists(zipPath)) File.Delete(zipPath);
            MessageBox.Show(this, $"压缩失败：{ex.Message}", "PureClover", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    #endregion
}
