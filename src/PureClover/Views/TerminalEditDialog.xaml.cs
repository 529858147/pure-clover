using System.IO;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using PureClover.Models;
using PureClover.Native;
using PureClover.Services;

namespace PureClover.Views;

public partial class TerminalEditDialog : Window
{
    public TerminalProfile ResultProfile { get; private set; }

    public TerminalEditDialog(string title, TerminalProfile? existing = null)
    {
        InitializeComponent();
        Title = title;
        ResultProfile = existing?.Clone() ?? new TerminalProfile();

        TxtName.Text = ResultProfile.Name;
        TxtPath.Text = ResultProfile.ExecutablePath;
        TxtArgs.Text = ResultProfile.Arguments;

        Loaded += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.SetDarkTitleBar(hwnd, ThemeService.IsDarkActive);
            TxtName.Focus();
            TxtName.SelectAll();
        };
    }

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择终端或工具可执行文件",
            Filter = "可执行文件 (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true)
        {
            TxtPath.Text = dlg.FileName;
            if (string.IsNullOrWhiteSpace(TxtName.Text))
                TxtName.Text = Path.GetFileNameWithoutExtension(dlg.FileName);
        }
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TxtName.Text))
        {
            MessageBox.Show(this, "请输入显示名称。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (string.IsNullOrWhiteSpace(TxtPath.Text))
        {
            MessageBox.Show(this, "请输入或选择可执行文件路径。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ResultProfile.Name = TxtName.Text.Trim();
        ResultProfile.ExecutablePath = TxtPath.Text.Trim();
        ResultProfile.Arguments = TxtArgs.Text.Trim();
        DialogResult = true;
    }
}
