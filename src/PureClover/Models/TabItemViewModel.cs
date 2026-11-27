using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using PureClover.Native;

namespace PureClover.Models;

internal sealed class TabItemViewModel : INotifyPropertyChanged
{
    private string _title = "此电脑";
    private string _path = ShellGuids.ThisPcParsingName;
    private bool _isPinned;
    private bool _isSelected;
    private ImageSource? _icon;

    public Guid Id { get; } = Guid.NewGuid();
    public ExplorerBrowserHost BrowserHost { get; }

    public string Title
    {
        get => _title;
        set { if (_title != value) { _title = value; OnPropertyChanged(); } }
    }

    public string Path
    {
        get => _path;
        set { if (_path != value) { _path = value; OnPropertyChanged(); } }
    }

    public bool IsPinned
    {
        get => _isPinned;
        set { if (_isPinned != value) { _isPinned = value; OnPropertyChanged(); } }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
    }

    /// <summary>正在显示搜索结果时，发起搜索前所在的目录（清空搜索或保存会话时用它）。</summary>
    public string? SearchOriginPath { get; set; }

    /// <summary>本标签当前搜索的关键字（切换标签时还原到搜索框）。</summary>
    public string? SearchKeyword { get; set; }

    public ImageSource? Icon
    {
        get => _icon;
        set { _icon = value; OnPropertyChanged(); }
    }

    public TabItemViewModel(ExplorerBrowserHost host)
    {
        BrowserHost = host;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}
