using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PureClover.Models;
using PureClover.Native;

namespace PureClover.Views;

/// <summary>
/// Chrome / Clover 式标签拖动：按下后由标签条捕获鼠标，被拖标签实时跟手，
/// 其他标签以动画让位；松手时被拖标签滑入目标位置再提交顺序。
/// 垂直拖离标签条超过阈值时分离成新窗口，并继续跟随鼠标移动直到松手。
/// </summary>
public partial class MainWindow
{
    private const double TabOverlap = 9;          // 相邻梯形标签的重叠宽度（与 BuildTrapezoidTabElement 的 -9 边距一致）
    private const double DetachDistance = 32;      // 垂直拖离标签条多远才分离
    private static readonly Duration ShiftDuration = new(TimeSpan.FromMilliseconds(160));
    private static readonly IEasingFunction ShiftEasing = new CubicEase { EasingMode = EasingMode.EaseOut };

    private TabItemViewModel? _pressTab;
    private Point _pressPoint;
    private bool _isTabDragging;
    private bool _endingTabDrag;

    // 拖动开始时的布局快照（同组标签：固定标签只在固定组内、普通标签只在普通组内移动）
    private int _dragIndex;
    private int _dragTargetIndex;
    private int _groupStart;
    private int _groupEnd;
    private double[] _slotLefts = Array.Empty<double>();
    private double[] _shiftTargets = Array.Empty<double>();

    private void InitializeTabDrag()
    {
        TabStripPanel.MouseMove += OnTabStripMouseMove;
        TabStripPanel.MouseLeftButtonUp += OnTabStripMouseUp;
        TabStripPanel.LostMouseCapture += OnTabStripLostCapture;
    }

    private void BeginTabPress(TabItemViewModel tab, MouseButtonEventArgs e)
    {
        if (_isTabDragging) return; // 上一次拖动的归位动画还没结束
        // 已是当前标签就不重建标签条，避免按下瞬间闪一下
        if (tab != _activeTab) ActivateTab(tab);
        _pressTab = tab;
        _pressPoint = e.GetPosition(TabStripPanel);
        // 捕获在不会被重建的标签条容器上，激活标签时重建子元素也不影响后续拖动
        TabStripPanel.CaptureMouse();
    }

    private void OnTabStripMouseMove(object sender, MouseEventArgs e)
    {
        if (_pressTab == null || !TabStripPanel.IsMouseCaptured) return;
        var pos = e.GetPosition(TabStripPanel);

        if (!_isTabDragging)
        {
            if (Math.Abs(pos.X - _pressPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(pos.Y - _pressPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            if (_tabs.Count == 1)
            {
                // 只有一个标签时，拖标签就是拖窗口（与 Chrome 一致），可以拖进别的窗口合并
                ResetTabPress();
                DragWindowWithMerge();
                return;
            }
            if (!StartTabDrag()) return;
        }

        bool outside = pos.Y < -DetachDistance || pos.Y > TabStripPanel.ActualHeight + DetachDistance;
        if (outside && _settingsService.Current.DetachTabOnDrag && _tabs.Count > 1)
        {
            DetachDraggedTab();
            return;
        }

        UpdateTabDrag(pos.X - _pressPoint.X);
    }

    private bool StartTabDrag()
    {
        var tab = _pressTab!;
        _dragIndex = _tabs.IndexOf(tab);
        if (_dragIndex < 0 || TabStripPanel.Children.Count != _tabs.Count) return false;
        // 按下时可能刚激活标签并重建了标签条，先完成布局再读取各标签位置
        TabStripPanel.UpdateLayout();

        int pinned = _tabs.Count(t => t.IsPinned);
        (_groupStart, _groupEnd) = tab.IsPinned ? (0, pinned - 1) : (pinned, _tabs.Count - 1);

        _slotLefts = new double[_tabs.Count];
        _shiftTargets = new double[_tabs.Count];
        for (int i = 0; i < _tabs.Count; i++)
        {
            var el = (FrameworkElement)TabStripPanel.Children[i];
            _slotLefts[i] = el.TranslatePoint(new Point(0, 0), TabStripPanel).X;
            el.RenderTransform = new TranslateTransform();
        }
        Panel.SetZIndex(TabStripPanel.Children[_dragIndex], 1000);
        _dragTargetIndex = _dragIndex;
        _isTabDragging = true;
        return true;
    }

    private void UpdateTabDrag(double dx)
    {
        var dragged = (FrameworkElement)TabStripPanel.Children[_dragIndex];
        double width = dragged.ActualWidth;
        double step = width - TabOverlap;

        // 只能在同组范围内移动
        double minDx = _slotLefts[_groupStart] - _slotLefts[_dragIndex];
        double maxDx = _slotLefts[_groupEnd] - _slotLefts[_dragIndex];
        dx = Math.Clamp(dx, minDx, maxDx);
        var tt = (TranslateTransform)dragged.RenderTransform;
        tt.BeginAnimation(TranslateTransform.XProperty, null);
        tt.X = dx;

        // 被拖标签中心越过邻居中线即交换位置
        double center = _slotLefts[_dragIndex] + dx + width / 2;
        int target = _dragIndex;
        for (int i = _groupStart; i <= _groupEnd; i++)
        {
            if (i == _dragIndex) continue;
            double mid = _slotLefts[i] + ((FrameworkElement)TabStripPanel.Children[i]).ActualWidth / 2;
            if (i < _dragIndex && center < mid) target = Math.Min(target, i);
            if (i > _dragIndex && center > mid) target = Math.Max(target, i);
        }
        _dragTargetIndex = target;

        for (int i = _groupStart; i <= _groupEnd; i++)
        {
            if (i == _dragIndex) continue;
            double shift = 0;
            if (_dragIndex < target && i > _dragIndex && i <= target) shift = -step;
            else if (target < _dragIndex && i >= target && i < _dragIndex) shift = step;
            if (shift == _shiftTargets[i]) continue;
            _shiftTargets[i] = shift;
            AnimateX((FrameworkElement)TabStripPanel.Children[i], shift);
        }
    }

    private void OnTabStripMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_pressTab == null) return;
        e.Handled = true;
        if (!_isTabDragging)
        {
            ResetTabPress();
            return;
        }

        // 被拖标签滑入目标槽位后再提交顺序并重建，重建前后位置一致，不会跳动
        var dragged = (FrameworkElement)TabStripPanel.Children[_dragIndex];
        var tab = _pressTab;
        int from = _dragIndex, to = _dragTargetIndex;
        AnimateX(dragged, _slotLefts[to] - _slotLefts[from], () =>
        {
            if (from != to && _tabs.Contains(tab))
            {
                _tabs.Remove(tab);
                _tabs.Insert(Math.Min(to, _tabs.Count), tab);
            }
            FinishTabDrag();
        });
        ResetTabPress();
    }

    private void OnTabStripLostCapture(object sender, MouseEventArgs e)
    {
        // 拖动中被系统夺走捕获（Alt+Tab、弹窗等）：放弃本次排序，全部滑回原位
        if (_endingTabDrag || _pressTab == null) return;
        if (_isTabDragging)
        {
            for (int i = 0; i < TabStripPanel.Children.Count; i++)
            {
                var el = (FrameworkElement)TabStripPanel.Children[i];
                if (i == _dragIndex) AnimateX(el, 0, FinishTabDrag);
                else AnimateX(el, 0);
            }
        }
        _pressTab = null;
    }

    private void ResetTabPress()
    {
        _endingTabDrag = true;
        if (TabStripPanel.IsMouseCaptured) TabStripPanel.ReleaseMouseCapture();
        _endingTabDrag = false;
        _pressTab = null;
    }

    private void FinishTabDrag()
    {
        _isTabDragging = false;
        RebuildTabStrip();
    }

    /// <summary>拖离标签条：在鼠标处打开新窗口承载该标签，并让新窗口继续跟随鼠标直到松手。</summary>
    private void DetachDraggedTab()
    {
        var tab = _pressTab!;
        string path = tab.Path;
        ResetTabPress();
        _isTabDragging = false;

        NativeMethods.GetCursorPos(out var screenPt);
        var source = PresentationSource.FromVisual(this);
        double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
        double dipX = screenPt.X / dpiX;
        double dipY = screenPt.Y / dpiY;

        // 关闭标签会释放它的 PIDL，先复制一份交给新窗口，保留原来的命名空间位置
        var history = tab.BrowserHost.ExportHistory();
        CloseTab(tab, recordHistory: false);
        // 让鼠标正好落在新窗口第一个标签上
        var win = OpenNewIndependentWindow(path, dipX - 90, Math.Max(0, dipY - 14), history);
        win.Dispatcher.BeginInvoke(win.DragWindowWithMerge, System.Windows.Threading.DispatcherPriority.Input);
    }

    #region 拖进其他窗口合并

    /// <summary>
    /// 跟随鼠标移动窗口（系统移动循环）。移动中经过其他 PureClover 窗口的标签栏时显示插入位置，
    /// 在那里松手且本窗口只有一个标签，就把该标签并入目标窗口并关闭本窗口。
    /// </summary>
    internal void DragWindowWithMerge()
    {
        if (Mouse.LeftButton != MouseButtonState.Pressed) return;
        LocationChanged += OnMergeDragMoved;
        try
        {
            DragMove(); // 阻塞直到松开鼠标
        }
        finally
        {
            LocationChanged -= OnMergeDragMoved;
            foreach (var w in _app.OpenWindows) w.HideMergeIndicator();
        }

        if (_tabs.Count != 1 || FindMergeTarget(out int index) is not MainWindow target) return;
        var tab = _tabs[0];
        target.AdoptTab(tab.Path, tab.BrowserHost.ExportHistory(), index);
        target.Activate();
        Close();
    }

    private void OnMergeDragMoved(object? sender, EventArgs e)
    {
        int index = -1;
        var target = _tabs.Count == 1 ? FindMergeTarget(out index) : null;
        foreach (var w in _app.OpenWindows)
        {
            if (w == target) w.ShowMergeIndicator(index);
            else w.HideMergeIndicator();
        }
    }

    /// <summary>鼠标当前所在的其他窗口的标签栏及插入位置；不在任何标签栏上时返回 null。</summary>
    private MainWindow? FindMergeTarget(out int index)
    {
        index = -1;
        if (!NativeMethods.GetCursorPos(out var pt)) return null;
        foreach (var w in _app.OpenWindows)
        {
            if (w == this || !w.IsVisible || w.WindowState == WindowState.Minimized) continue;
            if (w.HitTestTabStrip(new Point(pt.X, pt.Y), out index)) return w;
        }
        index = -1;
        return null;
    }

    /// <param name="screenPixel">屏幕物理像素坐标。</param>
    private bool HitTestTabStrip(Point screenPixel, out int index)
    {
        index = -1;
        if (PresentationSource.FromVisual(TabStripHost) == null) return false;
        var p = TabStripHost.PointFromScreen(screenPixel);
        // 上下各放宽一点，鼠标不必精确压在标签上
        if (p.X < 0 || p.X > TabStripHost.ActualWidth || p.Y < -12 || p.Y > TabStripHost.ActualHeight + 12) return false;

        int pinned = _tabs.Count(t => t.IsPinned);
        index = _tabs.Count;
        for (int i = 0; i < TabStripPanel.Children.Count; i++)
        {
            var el = (FrameworkElement)TabStripPanel.Children[i];
            double left = el.TranslatePoint(new Point(0, 0), TabStripHost).X;
            if (p.X < left + el.ActualWidth / 2)
            {
                index = i;
                break;
            }
        }
        index = Math.Max(index, pinned); // 并入的标签不进固定标签组
        return true;
    }

    private void ShowMergeIndicator(int index)
    {
        if (TabStripPanel.Children.Count == 0) return;
        double x;
        if (index < TabStripPanel.Children.Count)
        {
            var el = (FrameworkElement)TabStripPanel.Children[index];
            x = el.TranslatePoint(new Point(0, 0), TabStripHost).X + TabOverlap / 2;
        }
        else
        {
            var last = (FrameworkElement)TabStripPanel.Children[^1];
            x = last.TranslatePoint(new Point(last.ActualWidth, 0), TabStripHost).X - TabOverlap / 2;
        }
        Canvas.SetLeft(TabMergeIndicator, x - TabMergeIndicator.Width / 2);
        TabMergeIndicator.Visibility = Visibility.Visible;
    }

    private void HideMergeIndicator() => TabMergeIndicator.Visibility = Visibility.Collapsed;

    /// <summary>接收从其他窗口拖来的标签。</summary>
    private void AdoptTab(string path, HistorySnapshot? history, int index)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        CreateTab(path, activate: true, history: history, insertIndex: index);
    }

    #endregion

    private static void AnimateX(FrameworkElement el, double to, Action? completed = null)
    {
        if (el.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            el.RenderTransform = tt;
        }
        var anim = new DoubleAnimation(to, ShiftDuration) { EasingFunction = ShiftEasing };
        if (completed != null) anim.Completed += (_, _) => completed();
        tt.BeginAnimation(TranslateTransform.XProperty, anim);
    }
}
