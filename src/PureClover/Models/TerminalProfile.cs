namespace PureClover.Models;

public sealed class TerminalProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;

    /// <summary>
    /// 启动参数模板，支持 {dir} 占位符（会自动替换为当前目录路径）。
    /// 留空则直接以 WorkingDirectory = 当前目录 启动。
    /// </summary>
    public string Arguments { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public TerminalProfile Clone() => new()
    {
        Id = Id,
        Name = Name,
        ExecutablePath = ExecutablePath,
        Arguments = Arguments,
        Enabled = Enabled
    };
}
