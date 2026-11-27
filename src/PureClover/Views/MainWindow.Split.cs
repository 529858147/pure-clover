using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PureClover.Models;

namespace PureClover.Views;

/// <summary>
/// 双栏：同一窗口左右各显示一个标签，便于对照和在两个目录间拖放、复制、移动。
/// 两栏都是普通标签；点击哪一栏，地址栏、功能区、搜索就作用于哪一栏（顶部细条标出当前栏）。
/// 原生文件视图只在网格里改行列位置，不会被移出可视树，切换不会重建浏览器。
/// </summary>
public partial class MainWindow
{
    // [0] 左栏，[1] 右栏；未分屏时都为 null
    private readonly TabItemViewModel?[] _paneTabs = new TabItemViewModel?[2];
    private TabItemViewModel? _previousActiveTab;
    // 退出双栏时记住两栏宽度比例，下次分屏沿用
    private GridLength _leftPaneWidth = new(1, GridUnitType.Star);
    private GridLength _rightPaneWidth = new(1, GridUnitType.Star);

    private bool IsSplit => _paneTabs[0] != null && _paneTabs[1] != null;

    private bool IsPaneTab(TabItemViewModel tab) => IsSplit && (_paneTabs[0] == tab || _paneTabs[1] == tab);

    private TabItemViewModel? OtherPaneTab => !IsSplit ? null : _paneTabs[0] == _activeTab ? _paneTabs[1] : _paneTabs[0];

    /// <summary>按当前单栏 / 双栏状态摆放各标签的原生视图。</summary>
    private void LayoutPanes()
    {
        bool split = IsSplit;
        if (!split && RightPaneColumn.Width.Value > 0)
        {
            _leftPaneWidth = LeftPaneColumn.Width;
            _rightPaneWidth = RightPaneColumn.Width;
        }
        PaneIndicatorRow.Height = new GridLength(split ? 2 : 0);
        SplitterColumn.Width = new GridLength(split ? 5 : 0);
        RightPaneColumn.Width = split ? _rightPaneWidth : new GridLength(0);
        LeftPaneColumn.Width = split ? _leftPaneWidth : new GridLength(1, GridUnitType.Star);
        PaneSplitter.Visibility = split ? Visibility.Visible : Visibility.Collapsed;

        foreach (var t in _tabs)
        {
            var host = t.BrowserHost;
            bool visible;
            int column = 0, span = 3;
            if (!split)
            {
                visible = t == _activeTab;
            }
            else if (t == _paneTabs[0])
            {
                visible = true;
                span = 1;
            }
            else if (t == _paneTabs[1])
            {
                visible = true;
                column = 2;
                span = 1;
            }
            else
            {
                visible = false;
            }

            // 原生浏览器在首次显示时才放进可视树创建
            if (visible && !BrowserContainer.Children.Contains(host))
            {
                Grid.SetRow(host, 1);
                BrowserContainer.Children.Add(host);
            }
            Grid.SetColumn(host, column);
            Grid.SetColumnSpan(host, span);
            host.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdatePaneIndicators();
    }

    private void UpdatePaneIndicators()
    {
        var active = (Brush)FindResource("AccentBrush");
        var inactive = (Brush)FindResource("BorderBrushLight");
        LeftPaneIndicator.Fill = IsSplit && _activeTab == _paneTabs[0] ? active : inactive;
        RightPaneIndicator.Fill = IsSplit && _activeTab == _paneTabs[1] ? active : inactive;
    }

    /// <summary>在另一栏里点击时切换当前操作栏（不改变两栏显示的内容）。</summary>
    private void FocusPane(TabItemViewModel tab)
    {
        if (tab == _activeTab) return;
        _previousActiveTab = _activeTab;
        _activeTab = tab;
        foreach (var t in _tabs) t.IsSelected = t == tab;
        UpdatePaneIndicators();
        Dispatcher.BeginInvoke(() =>
        {
            RebuildTabStrip();
            SyncActiveTabChrome();
            RefreshPinnedRibbon();
        });
    }

    /// <summary>
    /// Ctrl+\：开启双栏时右栏放上一次使用的标签；只有一个标签时复制当前目录开一个新标签放到右栏。
    /// 再按一次退出双栏，保留当前操作栏的标签。
    /// </summary>
    private void ToggleSplit()
    {
        if (IsSplit)
        {
            ExitSplit();
            return;
        }
        var current = _activeTab;
        if (current == null) return;
        var other = _previousActiveTab != null && _previousActiveTab != current && _tabs.Contains(_previousActiveTab)
            ? _previousActiveTab
            : _tabs.FirstOrDefault(t => t != current);
        other ??= CreateTab(current.SearchOriginPath ?? current.Path, activate: false, history: current.BrowserHost.ExportHistory());
        EnterSplit(current, other);
    }

    /// <summary>标签右键“在另一栏中打开”：未分屏时与当前标签组成双栏，已分屏时替换不在操作的那一栏。</summary>
    private void OpenInSplit(TabItemViewModel tab)
    {
        if (_activeTab == null || tab == _activeTab) return;
        if (!IsSplit)
        {
            EnterSplit(_activeTab, tab);
            return;
        }
        _paneTabs[_paneTabs[0] == _activeTab ? 1 : 0] = tab;
        LayoutPanes();
        RebuildTabStrip();
    }

    private void EnterSplit(TabItemViewModel left, TabItemViewModel right)
    {
        _paneTabs[0] = left;
        _paneTabs[1] = right;
        LayoutPanes();
        RebuildTabStrip();
        RefreshPinnedRibbon();
    }

    private void ExitSplit()
    {
        _paneTabs[0] = _paneTabs[1] = null;
        LayoutPanes();
        RebuildTabStrip();
        RefreshPinnedRibbon();
    }
}
