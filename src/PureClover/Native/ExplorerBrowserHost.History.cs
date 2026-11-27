namespace PureClover.Native;

/// <summary>
/// 一个标签的前进/后退历史快照（PIDL 由本对象持有）。用于拖动分离、合并到其他窗口、复制标签页、
/// 重新打开关闭的标签时把历史一并带过去。交给新标签后所有权随之转移，未被使用时调用 Dispose 释放。
/// </summary>
internal sealed class HistorySnapshot : IDisposable
{
    public List<(IntPtr Pidl, string Path, string DisplayName)> Entries { get; } = new();
    public int Index { get; set; }

    /// <summary>把条目交给接收方，之后本对象不再负责释放。</summary>
    public List<(IntPtr Pidl, string Path, string DisplayName)> TakeEntries()
    {
        var taken = new List<(IntPtr, string, string)>(Entries);
        Entries.Clear();
        return taken;
    }

    public void Dispose()
    {
        foreach (var e in Entries) ShellPidl.Free(e.Pidl);
        Entries.Clear();
    }
}

internal sealed partial class ExplorerBrowserHost
{
    private HistorySnapshot? _seedHistory;

    /// <summary>导出当前历史（复制 PIDL，调用方负责 Dispose 或交给新标签）。尚未导航过时返回 null。</summary>
    public HistorySnapshot? ExportHistory()
    {
        if (_history.Count == 0) return null;
        var snap = new HistorySnapshot { Index = _historyIndex };
        foreach (var h in _history)
            snap.Entries.Add((ShellPidl.Clone(h.Pidl), h.Path, h.DisplayName));
        return snap;
    }

    /// <summary>首次创建浏览器时套用带过来的历史，并导航到其中的当前位置（不新增历史记录）。</summary>
    private void ApplySeedHistory()
    {
        var seed = _seedHistory!;
        _seedHistory = null;
        int index = Math.Clamp(seed.Index, 0, seed.Entries.Count - 1);
        foreach (var (pidl, path, name) in seed.TakeEntries())
            _history.Add(new HistoryEntry { Pidl = pidl, Path = path, DisplayName = name });
        seed.Dispose();
        _historyIndex = -1;
        GoToHistoryIndex(index);
    }
}
