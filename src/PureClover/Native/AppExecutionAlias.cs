using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PureClover.Native;

/// <summary>
/// 应用商店应用的“执行别名”（如 %LOCALAPPDATA%\Microsoft\WindowsApps\wt.exe）是一个 0 字节的重解析点，
/// 直接取它的图标只能拿到通用的 exe 图标。这里读出别名指向的应用 ID（AUMID），
/// 再按“开始”菜单里该应用的条目（shell:AppsFolder\AUMID）取真正的应用图标。
/// </summary>
internal static class AppExecutionAlias
{
    private const uint IO_REPARSE_TAG_APPEXECLINK = 0x8000001B;
    private const uint FSCTL_GET_REPARSE_POINT = 0x000900A8;
    private const uint FILE_SHARE_ALL = 0x7;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

    /// <summary>是执行别名时返回应用 ID，否则返回 null。</summary>
    public static string? TryGetAumid(string path)
    {
        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        FileAttributes attrs;
        try
        {
            attrs = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if ((attrs & FileAttributes.ReparsePoint) == 0) return null;

        IntPtr h = CreateFile(path, 0, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (h == new IntPtr(-1)) return null;
        try
        {
            var buf = new byte[16 * 1024];
            if (!DeviceIoControl(h, FSCTL_GET_REPARSE_POINT, IntPtr.Zero, 0, buf, buf.Length, out int len, IntPtr.Zero) || len < 16)
                return null;
            if (BitConverter.ToUInt32(buf, 0) != IO_REPARSE_TAG_APPEXECLINK) return null;
            // 数据：标签(4) + 长度(2) + 保留(2) + 版本(4)，之后是以 \0 分隔的 UTF-16 字符串：包名、AUMID、目标 exe …
            var parts = Encoding.Unicode.GetString(buf, 12, len - 12).Split('\0');
            return parts.Length > 1 && parts[1].Contains('!') ? parts[1] : null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>应用 ID 对应的“开始”菜单条目的 PIDL（调用方用 ShellPidl.Free 释放），失败返回 Zero。</summary>
    public static IntPtr GetAppsFolderPidl(string aumid) =>
        SHParseDisplayName(@"shell:AppsFolder\" + aumid, IntPtr.Zero, out IntPtr pidl, 0, out _) == 0 ? pidl : IntPtr.Zero;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, IntPtr lpInBuffer, int nInBufferSize,
        byte[] lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);
}
