using System.IO;
using System.IO.Pipes;
using System.Text;

namespace PureClover.Services;

/// <summary>
/// 纯本地命名管道单实例服务（零网络端口，仅限本机当前会话）：
/// 再次启动 PureClover.exe 时唤醒已有窗口并在新标签中打开命令行传入的目录。
/// </summary>
internal sealed class SingleInstanceService : IDisposable
{
    private const string MutexName = "Local\\PureClover_SingleInstance_Mutex_v1";
    private const string PipeName = "PureClover_SingleInstance_Pipe_v1";

    private Mutex? _mutex;
    private CancellationTokenSource? _cts;

    public bool TryAcquirePrimaryInstance()
    {
        _mutex = new Mutex(true, MutexName, out bool createdNew);
        return createdNew;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);
    private const int ASFW_ANY = -1;

    public static void SendPathToPrimaryInstance(string? path)
    {
        // 本进程由 Win+E / 双击启动，持有前台权限；转交给已运行的实例，否则它无法把窗口带到前台，只会在任务栏闪烁
        AllowSetForegroundWindow(ASFW_ANY);
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(800);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
            writer.WriteLine(path ?? string.Empty);
        }
        catch
        {
            // 主实例可能正在退出，忽略
        }
    }

    public void StartListening(Action<string> onPathReceived)
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(token);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    string? line = await reader.ReadLineAsync(token);
                    onPathReceived(line ?? string.Empty);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(200, token);
                }
            }
        }, token);
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
    }
}
