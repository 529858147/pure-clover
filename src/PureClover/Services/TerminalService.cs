using System.Diagnostics;
using System.IO;
using PureClover.Models;

namespace PureClover.Services;

internal static class TerminalService
{
    /// <summary>
    /// 自动探测本机已安装的终端（PowerShell 7、Windows Terminal、Git Bash、Windows PowerShell、CMD）。
    /// </summary>
    public static List<TerminalProfile> DetectInstalledTerminals()
    {
        var list = new List<TerminalProfile>();

        // 1. PowerShell 7 (pwsh)
        string? pwsh = FindExecutable("pwsh.exe", new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7-preview", "pwsh.exe"),
        });
        if (!string.IsNullOrEmpty(pwsh))
        {
            list.Add(new TerminalProfile
            {
                Id = "pwsh",
                Name = "PowerShell 7",
                ExecutablePath = pwsh,
                Arguments = "-NoExit -WorkingDirectory \"{dir}\"",
                Enabled = true
            });
        }

        // 2. Windows Terminal (wt)
        string? wt = FindExecutable("wt.exe", new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe")
        });
        if (!string.IsNullOrEmpty(wt))
        {
            list.Add(new TerminalProfile
            {
                Id = "wt",
                Name = "Windows Terminal",
                ExecutablePath = wt,
                Arguments = "-d \"{dir}\"",
                Enabled = true
            });
        }

        // 3. Git Bash
        string? gitBash = FindGitBash();
        if (!string.IsNullOrEmpty(gitBash))
        {
            list.Add(new TerminalProfile
            {
                Id = "gitbash",
                Name = "Git Bash",
                ExecutablePath = gitBash,
                Arguments = "--cd=\"{dir}\"",
                Enabled = true
            });
        }

        // 4. Windows PowerShell 5.1
        string winPs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        list.Add(new TerminalProfile
        {
            Id = "powershell",
            Name = "Windows PowerShell",
            ExecutablePath = File.Exists(winPs) ? winPs : "powershell.exe",
            Arguments = string.Empty,
            Enabled = true
        });

        // 5. CMD
        string cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        list.Add(new TerminalProfile
        {
            Id = "cmd",
            Name = "命令提示符 (CMD)",
            ExecutablePath = File.Exists(cmd) ? cmd : "cmd.exe",
            Arguments = "/K cd /d \"{dir}\"",
            Enabled = true
        });

        return list;
    }

    public static void EnsureInitialized(AppSettings settings)
    {
        if (settings.Terminals == null || settings.Terminals.Count == 0)
        {
            settings.Terminals = DetectInstalledTerminals();
        }

        // 编辑器类外部工具：已有配置的老用户也补上；每个只自动加入一次，用户删掉后不再出现
        foreach (var tool in DetectEditors())
        {
            if (settings.OfferedToolIds.Contains(tool.Id)) continue;
            settings.OfferedToolIds.Add(tool.Id);
            if (settings.Terminals.All(t => !string.Equals(t.ExecutablePath, tool.ExecutablePath, StringComparison.OrdinalIgnoreCase)))
                settings.Terminals.Add(tool);
        }
    }

    /// <summary>
    /// 常用编辑器 / IDE（作为“外部工具”与终端放在同一个列表里，用当前目录或选中的文件夹打开）。
    /// </summary>
    private static IEnumerable<TerminalProfile> DetectEditors()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        string? code = FindExecutable("Code.exe", new[]
        {
            Path.Combine(local, "Programs", "Microsoft VS Code", "Code.exe"),
            Path.Combine(pf, "Microsoft VS Code", "Code.exe"),
            @"D:\soft\Microsoft VS Code\Code.exe"
        });
        if (code != null)
            yield return new TerminalProfile { Id = "vscode", Name = "VS Code", ExecutablePath = code, Arguments = "\"{dir}\"", Enabled = true };

        string? cursor = new[]
        {
            Path.Combine(local, "Programs", "cursor", "Cursor.exe"),
            @"D:\soft\cursor\Cursor.exe"
        }.FirstOrDefault(File.Exists);
        if (cursor != null)
            yield return new TerminalProfile { Id = "cursor", Name = "Cursor", ExecutablePath = cursor, Arguments = "\"{dir}\"", Enabled = true };

        // IntelliJ IDEA：取各安装根目录下版本号最新的一个
        string? idea = new[] { Path.Combine(pf, "JetBrains"), Path.Combine(local, "Programs"), @"D:\soft\JetBrains" }
            .Where(Directory.Exists)
            .SelectMany(root => Directory.EnumerateDirectories(root, "IntelliJ IDEA*"))
            .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
            .Select(d => Path.Combine(d, "bin", "idea64.exe"))
            .FirstOrDefault(File.Exists);
        if (idea != null)
            yield return new TerminalProfile { Id = "idea", Name = "IntelliJ IDEA", ExecutablePath = idea, Arguments = "\"{dir}\"", Enabled = true };
    }

    public static List<TerminalProfile> GetEnabledTerminals(AppSettings settings)
    {
        EnsureInitialized(settings);
        var enabled = settings.Terminals.Where(t => t.Enabled && !string.IsNullOrWhiteSpace(t.ExecutablePath)).ToList();
        return enabled.Count > 0 ? enabled : settings.Terminals.Take(1).ToList();
    }

    public static TerminalProfile? GetPrimaryTerminal(AppSettings settings)
    {
        return GetEnabledTerminals(settings).FirstOrDefault();
    }

    /// <summary>
    /// 在指定目录启动选中的终端（妥善处理磁盘根目录如 D:\ 在引号参数中反斜杠转义的 Windows 经典问题）。
    /// </summary>
    public static bool Launch(TerminalProfile profile, string rawDirectory, out string? errorMessage)
    {
        errorMessage = null;
        string workDir = Directory.Exists(rawDirectory)
            ? rawDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // 防止 "D:\" 末尾反斜杠在 Windows 参数解析时转义闭合引号 -> 对根盘符转成 "D:\."（各终端均原生识别为 D:\）
        string safeQuotedDir = workDir.EndsWith('\\') ? workDir + "." : workDir;
        if (profile.ExecutablePath.EndsWith("git-bash.exe", StringComparison.OrdinalIgnoreCase))
        {
            // Git Bash 使用正斜杠路径最稳妥
            safeQuotedDir = workDir.Replace('\\', '/');
        }

        string args = string.IsNullOrWhiteSpace(profile.Arguments)
            ? string.Empty
            : profile.Arguments.Replace("{dir}", safeQuotedDir, StringComparison.OrdinalIgnoreCase);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = profile.ExecutablePath,
                Arguments = args,
                WorkingDirectory = workDir,
                UseShellExecute = true
            };
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"无法启动 {profile.Name}：{ex.Message}";
            return false;
        }
    }

    private static string? FindGitBash()
    {
        var candidates = new List<string>();

        // 优先从 PATH 中的 git.exe 反推安装根目录（兼容自定义安装路径，如 D:\soft\Git）
        string? gitExe = FindInPath("git.exe");
        if (!string.IsNullOrEmpty(gitExe))
        {
            try
            {
                string? cmdDir = Path.GetDirectoryName(gitExe);
                string? gitRoot = cmdDir != null ? Path.GetDirectoryName(cmdDir) : null;
                if (!string.IsNullOrEmpty(gitRoot))
                    candidates.Add(Path.Combine(gitRoot, "git-bash.exe"));
            }
            catch { }
        }

        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "git-bash.exe"));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git", "git-bash.exe"));
        candidates.Add(@"D:\soft\Git\git-bash.exe");
        candidates.Add(@"D:\Program Files\Git\git-bash.exe");

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? FindExecutable(string fileName, IEnumerable<string> fallbackPaths)
    {
        string? inPath = FindInPath(fileName);
        if (!string.IsNullOrEmpty(inPath)) return inPath;
        return fallbackPaths.FirstOrDefault(File.Exists);
    }

    private static string? FindInPath(string fileName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;

        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string full = Path.Combine(dir, fileName);
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return null;
    }
}
