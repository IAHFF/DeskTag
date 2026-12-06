using System.IO;
using System.IO.Pipes;
using System.Text;

namespace DeskTag.Services;

/// <summary>
/// 单实例防多开管理器：通过具名 Mutex 互斥 + NamedPipe 唤醒已有主窗口。
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Local\DeskTag_SingleInstance_Main";
    private const string PipeName = "DeskTag_SingleInstance_Pipe_v1";

    private readonly Mutex _mutex;
    private CancellationTokenSource? _cts;

    public bool IsPrimaryInstance { get; }

    public SingleInstanceGuard()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        IsPrimaryInstance = createdNew;
    }

    /// <summary>主实例调用：后台监听命名管道，收到激活请求时回调唤醒主窗口。</summary>
    public void StartListening(Action onActivateRequested)
    {
        if (!IsPrimaryInstance) return;
        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;

        Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(token);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    string? msg = await reader.ReadLineAsync(token);
                    if (string.Equals(msg, "ACTIVATE", StringComparison.Ordinal))
                    {
                        onActivateRequested();
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(200, token).ConfigureAwait(false);
                }
            }
        }, token);
    }

    /// <summary>次实例调用：向正在运行的主实例发送唤醒信号。</summary>
    public static void NotifyPrimaryInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(timeout: 800);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
            writer.WriteLine("ACTIVATE");
        }
        catch
        {
            // 主实例可能正在退出，忽略
        }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        if (IsPrimaryInstance)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }
        _mutex.Dispose();
    }
}
