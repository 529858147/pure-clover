using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using PureClover.Native;
using PureClover.Services;

namespace PureClover.Views;

public partial class BookmarkEditDialog : Window
{
    public string BookmarkName => NameBox.Text.Trim();
    public string BookmarkPath => PathBox.Text.Trim();
    private readonly bool _isFolder;

    public BookmarkEditDialog(string title, string initialName, string initialPath, bool isFolder)
    {
        InitializeComponent();
        Title = title;
        _isFolder = isFolder;
        NameBox.Text = initialName;
        PathBox.Text = initialPath;

        if (_isFolder)
        {
            PathLabel.Visibility = Visibility.Collapsed;
            PathRow.Visibility = Visibility.Collapsed;
        }

        Loaded += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.SetDarkTitleBar(hwnd, ThemeService.IsDarkActive);
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择要添加到书签栏的文件夹",
            InitialDirectory = System.IO.Directory.Exists(PathBox.Text) ? PathBox.Text : string.Empty
        };
        if (dlg.ShowDialog(this) == true)
        {
            PathBox.Text = dlg.FolderName;
            if (string.IsNullOrWhiteSpace(NameBox.Text))
            {
                string folderName = System.IO.Path.GetFileName(dlg.FolderName.TrimEnd('\\'));
                NameBox.Text = string.IsNullOrEmpty(folderName) ? dlg.FolderName : folderName;
            }
        }
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NameBox.Text))
        {
            MessageBox.Show(this, "请输入书签名称。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!_isFolder && string.IsNullOrWhiteSpace(PathBox.Text))
        {
            MessageBox.Show(this, "请输入或选择目录路径。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        DialogResult = true;
    }
}
