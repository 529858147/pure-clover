using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PureClover.Models;

namespace PureClover.Views;

internal enum QuickJumpOpenMode { CurrentTab, NewTab, NewWindow }

internal sealed class QuickJumpItem : INotifyPropertyChanged
{
    private ImageSource? _icon;

    public string Kind { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    /// <summary>来源加权：已打开标签 > 书签 > 常用（按常用度）> 最近。</summary>
    public double Bonus { get; init; }
    public TabItemViewModel? Tab { get; init; }
    public MainWindow? OwnerWindow { get; init; }
    public Workspace? Workspace { get; init; }
    public double Score { get; set; }

    public ImageSource? Icon
    {
        get => _icon;
        set { _icon = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}

/// <summary>
/// Ctrl+P 快速跳转：在已打开标签、书签、常用目录、最近位置里按关键字筛选。
/// 用独立的无边框窗口而不是 Popup：文本框需要可靠地拿到键盘焦点，且列表要能覆盖在原生文件列表之上。
/// </summary>
public partial class QuickJumpWindow : Window
{
    private const int MaxResults = 14;

    private readonly List<QuickJumpItem> _all;
    private readonly Func<string, ImageSource?> _iconProvider;
    private readonly Action<QuickJumpItem, QuickJumpOpenMode> _open;
    private bool _closing;

    internal QuickJumpWindow(List<QuickJumpItem> items, Func<string, ImageSource?> iconProvider, Action<QuickJumpItem, QuickJumpOpenMode> open)
    {
        InitializeComponent();
        _all = items;
        _iconProvider = iconProvider;
        _open = open;
        Loaded += (_, _) =>
        {
            PositionOverOwner();
            Activate();
            QueryBox.Focus();
            Refresh();
        };
    }

    /// <summary>与 VS Code 的命令面板一样，水平居中、贴近窗口顶部。</summary>
    private void PositionOverOwner()
    {
        if (Owner == null) return;
        var source = PresentationSource.FromVisual(Owner);
        if (source?.CompositionTarget == null) return;
        var topCenterPx = Owner.PointToScreen(new Point(Owner.ActualWidth / 2, 64));
        var dip = source.CompositionTarget.TransformFromDevice.Transform(topCenterPx);
        Left = dip.X - Width / 2;
        Top = dip.Y;
    }

    private void OnQueryChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        Placeholder.Visibility = QueryBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Refresh();
    }

    private void Refresh()
    {
        string query = QueryBox.Text.Trim();
        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var results = new List<QuickJumpItem>();

        // 直接输入了一个存在的路径：放在第一位
        if (query.Length > 2 && (query.Contains('\\') || query.Contains(':')) && Directory.Exists(query))
            results.Add(new QuickJumpItem { Kind = "路径", Name = $"转到 {query}", Path = query });

        foreach (var item in _all)
        {
            double match = tokens.Length == 0 ? 0 : Match(tokens, item.Name, item.Path);
            if (match < 0) continue;
            item.Score = match + item.Bonus;
            results.Add(item);
        }

        var shown = results
            .OrderByDescending(r => r.Kind == "路径")
            .ThenByDescending(r => r.Score)
            .Where(IsReachable)
            .Take(MaxResults)
            .ToList();
        foreach (var r in shown)
            r.Icon ??= r.Workspace != null ? null : _iconProvider(r.Path);

        ResultList.ItemsSource = shown;
        ResultList.SelectedIndex = shown.Count > 0 ? 0 : -1;
    }

    /// <summary>
    /// 每个关键字都必须命中（名称前缀 > 名称包含 > 路径包含 > 名称按顺序包含各字符），否则不显示。
    /// </summary>
    private static double Match(string[] tokens, string name, string path)
    {
        double score = 0;
        foreach (var t in tokens)
        {
            if (name.StartsWith(t, StringComparison.OrdinalIgnoreCase)) score += 30;
            else if (name.Contains(t, StringComparison.OrdinalIgnoreCase)) score += 20;
            else if (path.Contains(t, StringComparison.OrdinalIgnoreCase)) score += 8;
            else if (IsSubsequence(t, name)) score += 4;
            else return -1;
        }
        return score;
    }

    private static bool IsSubsequence(string needle, string hay)
    {
        int i = 0;
        foreach (char c in hay)
        {
            if (i < needle.Length && char.ToUpperInvariant(c) == char.ToUpperInvariant(needle[i])) i++;
        }
        return i == needle.Length;
    }

    /// <summary>已删除的目录不再列出；网络路径不探测（可能很慢），标签和虚拟位置总是保留。</summary>
    private static bool IsReachable(QuickJumpItem item)
    {
        if (item.Tab != null || item.Workspace != null || !System.IO.Path.IsPathRooted(item.Path) || item.Path.StartsWith(@"\\", StringComparison.Ordinal))
            return true;
        return Directory.Exists(item.Path);
    }

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        int count = ResultList.Items.Count;
        switch (e.Key)
        {
            case Key.Down:
                if (count > 0) ResultList.SelectedIndex = (ResultList.SelectedIndex + 1) % count;
                ResultList.ScrollIntoView(ResultList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Up:
                if (count > 0) ResultList.SelectedIndex = (ResultList.SelectedIndex - 1 + count) % count;
                ResultList.ScrollIntoView(ResultList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter:
                if (ResultList.SelectedItem is QuickJumpItem item)
                    Commit(item, ModeFromModifiers());
                e.Handled = true;
                break;
            case Key.Escape:
                CloseOnce();
                e.Handled = true;
                break;
        }
    }

    private void OnResultClick(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is QuickJumpItem item)
            Commit(item, ModeFromModifiers());
    }

    private static QuickJumpOpenMode ModeFromModifiers()
    {
        var m = Keyboard.Modifiers;
        if (m.HasFlag(ModifierKeys.Shift)) return QuickJumpOpenMode.NewWindow;
        if (m.HasFlag(ModifierKeys.Control)) return QuickJumpOpenMode.NewTab;
        return QuickJumpOpenMode.CurrentTab;
    }

    private void Commit(QuickJumpItem item, QuickJumpOpenMode mode)
    {
        CloseOnce();
        _open(item, mode);
    }

    private void OnDeactivated(object? sender, EventArgs e) => CloseOnce();

    private void CloseOnce()
    {
        if (_closing) return;
        _closing = true;
        Close();
    }
}
