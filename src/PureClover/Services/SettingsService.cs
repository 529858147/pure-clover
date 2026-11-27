using System.IO;
using System.Text.Json;
using PureClover.Models;

namespace PureClover.Services;

internal sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        // 未定位过的窗口坐标为 NaN，默认序列化会抛异常导致整个设置写不进去
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private string? _lastWrittenJson;

    public string DataDirectory { get; }
    public string SettingsPath { get; }
    public AppSettings Current { get; private set; }

    public SettingsService()
    {
        DataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PureClover");
        Directory.CreateDirectory(DataDirectory);
        SettingsPath = Path.Combine(DataDirectory, "settings.json");
        Current = Load();
        MigrateLegacySession(Current);
        // 反序列化得到的字典区分大小写，路径统计需要忽略大小写
        Current.FolderVisits = new Dictionary<string, FolderVisit>(Current.FolderVisits, StringComparer.OrdinalIgnoreCase);
    }

    private static void MigrateLegacySession(AppSettings s)
    {
        if (s.LastSessionWindows.Count > 0 || s.LastSessionTabs.Count == 0) return;
        s.LastSessionWindows.Add(new SavedWindowEntry
        {
            Left = s.WindowLeft,
            Top = s.WindowTop,
            Width = s.WindowWidth,
            Height = s.WindowHeight,
            IsMaximized = s.IsMaximized,
            Tabs = s.LastSessionTabs,
            ActiveTabIndex = s.LastActiveTabIndex
        });
        s.LastSessionTabs = new List<SavedTabEntry>();
    }

    private AppSettings Load()
    {
        if (!File.Exists(SettingsPath))
            return new AppSettings();

        try
        {
            string json = File.ReadAllText(SettingsPath);
            return JsonSerializer.Deserialize<AppSettings>(json, JsonOpts) ?? new AppSettings();
        }
        catch (JsonException ex)
        {
            // 设置文件损坏时改用默认值；先把原文件留个备份，否则下一次保存就会把它覆盖掉（书签、工作区、会话全丢）
            string backup = SettingsPath + $".broken-{DateTime.Now:yyyyMMddHHmmss}";
            File.Copy(SettingsPath, backup, overwrite: true);
            LogService.Error($"设置文件无法解析，已备份为 {backup} 并使用默认设置", ex);
            return new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            string json = JsonSerializer.Serialize(Current, JsonOpts);
            // 定时自动保存会频繁调用，内容没变就不写盘
            if (json == _lastWrittenJson) return;
            File.WriteAllText(SettingsPath, json);
            _lastWrittenJson = json;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 写盘失败不打断操作（下次自动保存会重试），但要留下记录
            LogService.Error("保存设置失败", ex);
        }
    }
}
