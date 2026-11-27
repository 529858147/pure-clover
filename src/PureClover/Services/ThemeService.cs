using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using PureClover.Models;
using PureClover.Native;

namespace PureClover.Services;

internal static class ThemeService
{
    public static bool IsDarkActive { get; private set; }

    public static void ApplyTheme(AppThemeMode mode)
    {
        bool useDark = mode switch
        {
            AppThemeMode.Dark => true,
            AppThemeMode.Light => false,
            _ => IsWindowsDarkMode()
        };

        IsDarkActive = useDark;
        // 进程级深浅色：之后创建的资源管理器视图、导航树、右键菜单随之变色
        DarkModeInterop.SetProcessMode(useDark);
        string uriStr = useDark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml";
        var dict = new ResourceDictionary { Source = new Uri(uriStr, UriKind.Relative) };
        ApplySystemAccent(dict);

        var merged = Application.Current.Resources.MergedDictionaries;
        merged.Clear();
        merged.Add(dict);
    }

    /// <summary>
    /// 强调色跟随系统（设置 → 个性化 → 颜色），“文件”按钮、收藏星标、选中下划线等与系统窗口保持一致。
    /// 读不到时保留主题文件里的默认 Windows 蓝。
    /// </summary>
    private static void ApplySystemAccent(ResourceDictionary dict)
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
        if (key?.GetValue("AccentColorMenu") is not int abgr) return;

        // 注册表存的是 0xAABBGGRR
        byte r = (byte)(abgr & 0xFF), g = (byte)((abgr >> 8) & 0xFF), b = (byte)((abgr >> 16) & 0xFF);
        dict["AccentBrush"] = Frozen(Color.FromRgb(r, g, b));
        dict["AccentHoverBrush"] = Frozen(Color.FromRgb((byte)(r * 0.8), (byte)(g * 0.8), (byte)(b * 0.8)));
        dict["AccentSoftBrush"] = Frozen(Color.FromArgb(0x24, r, g, b));
        // 资源管理器 Ribbon 的“文件”按钮就是系统强调色（原版 Clover 里看到的深灰即来自这里）
        dict["RibbonFileBrush"] = Frozen(Color.FromRgb(r, g, b));
        dict["RibbonFileHoverBrush"] = Frozen(Color.FromRgb(Lighten(r), Lighten(g), Lighten(b)));
    }

    private static byte Lighten(byte v) => (byte)(v + (255 - v) * 0.18);

    private static SolidColorBrush Frozen(Color c)
    {
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        return brush;
    }

    private static bool IsWindowsDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int val)
                return val == 0;
        }
        catch { }
        return false;
    }
}
