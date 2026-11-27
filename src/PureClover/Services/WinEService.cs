using System.IO;
using Microsoft.Win32;

namespace PureClover.Services;

/// <summary>
/// 让 Win+E 打开 PureClover。
/// Win+E 实际调用的是 Shell 对象 {52205fd8-…}（此电脑 / 文件资源管理器）的 “opennewwindow” 动词，
/// 在当前用户的 HKCU\Software\Classes 下覆盖这个动词即可改为启动本程序：不需要管理员权限、不注入任何系统进程，
/// 关闭选项时删除覆盖项就恢复系统默认。PureClover 已在运行时，单实例服务会把请求转成当前窗口的新标签。
/// </summary>
internal static class WinEService
{
    private const string VerbKeyPath = @"Software\Classes\CLSID\{52205fd8-5dfb-447d-801a-d0b52f2e83e1}\shell\opennewwindow";
    private const string ClsidKeyPath = @"Software\Classes\CLSID\{52205fd8-5dfb-447d-801a-d0b52f2e83e1}";

    /// <summary>当前 Win+E 是否指向某个 PureClover（不一定是本次运行的这个 exe）。</summary>
    public static bool IsEnabled() => GetRegisteredExe() != null;

    private static string? GetRegisteredExe()
    {
        using var key = Registry.CurrentUser.OpenSubKey(VerbKeyPath + @"\command");
        if (key?.GetValue(null) is not string cmd) return null;
        string exe = cmd.Trim().Trim('"');
        return exe.EndsWith("PureClover.exe", StringComparison.OrdinalIgnoreCase) ? exe : null;
    }

    public static void Enable()
    {
        string exePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法获取 PureClover.exe 的路径");
        using var key = Registry.CurrentUser.CreateSubKey(VerbKeyPath + @"\command");
        key.SetValue(null, $"\"{exePath}\"");
        // 置空 DelegateExecute，系统才会改用上面的命令行，而不是内置的资源管理器委托
        key.SetValue("DelegateExecute", string.Empty);
    }

    public static void Disable()
    {
        if (!IsEnabled()) return; // 不是我们写的覆盖项，不动
        Registry.CurrentUser.DeleteSubKeyTree(VerbKeyPath, throwOnMissingSubKey: false);
        DeleteIfEmpty(ClsidKeyPath + @"\shell");
        DeleteIfEmpty(ClsidKeyPath);
    }

    /// <summary>
    /// 已启用时让 Win+E 指向正确的 exe：发布版启动即接管（从 Debug 换成安装版后无需重新勾选）；
    /// 调试版只在登记的 exe 已不存在时才接管，避免开发调试时把安装版的 Win+E 抢走。
    /// </summary>
    public static void SyncRegisteredExe()
    {
        string? registered = GetRegisteredExe();
        if (registered == null) return;
#if DEBUG
        if (!File.Exists(registered)) Enable();
#else
        if (!string.Equals(registered, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) Enable();
#endif
    }

    private static void DeleteIfEmpty(string path)
    {
        using (var key = Registry.CurrentUser.OpenSubKey(path))
        {
            if (key == null || key.SubKeyCount > 0 || key.ValueCount > 0) return;
        }
        Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false);
    }
}
