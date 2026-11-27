using System.IO;
using System.Text;

namespace PureClover.Services;

/// <summary>
/// 本地错误日志：%LOCALAPPDATA%\PureClover\logs\pureclover-yyyyMMdd.log，保留 14 天。
/// 只写本机文件，不联网。出问题时把当天的日志发给开发者即可定位原因。
/// </summary>
internal static class LogService
{
    private const int KeepDays = 14;
    private static readonly object Gate = new();

    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PureClover", "logs");

    public static string TodayLogPath => Path.Combine(LogDirectory, $"pureclover-{DateTime.Now:yyyyMMdd}.log");

    public static void Info(string message) => Write("INFO", message);

    public static void Error(string context, Exception ex) => Write("ERROR", $"{context}{Environment.NewLine}{ex}");

    private static void Write(string level, string text)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                File.AppendAllText(TodayLogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {text}{Environment.NewLine}", Encoding.UTF8);
            }
            catch (IOException)
            {
                // 日志写不进去（磁盘满、文件被占用）不能反过来影响程序运行
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    public static void PruneOldLogs()
    {
        if (!Directory.Exists(LogDirectory)) return;
        var cutoff = DateTime.Now.AddDays(-KeepDays);
        foreach (var file in Directory.EnumerateFiles(LogDirectory, "pureclover-*.log"))
        {
            try
            {
                if (File.GetLastWriteTime(file) < cutoff) File.Delete(file);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
