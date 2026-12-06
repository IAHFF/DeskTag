using System.IO;
using System.IO.Pipes;
using System.Text;

namespace DeskTag.Services;

/// <summary>
/// Windows 右键多选文件聚合器：
/// Windows 资源管理器在多选文件点击右键菜单时会为每个文件分别启动一次进程。
/// 本类利用具名 Mutex + NamedPipe 在 220ms 窗口内将同时拉起的多个进程路径合并，
/// 仅弹出一个 QuickTagDialog 供用户一次性批量归档。
/// </summary>
public static class TagBatchCollector
{
    private const string MutexName = @"Local\DeskTag_ContextMenuBatch_Mutex_v1";
    private const string PipeName = "DeskTag_ContextMenuBatch_Pipe_v1";

    /// <summary>
    /// 若当前进程是首个拉起的聚合者，收集短时间窗口内所有转发来的路径并返回合并列表；
    /// 若当前进程是后续拉起的从属进程，则把路径转发给聚合者并返回 null（调用方直接退出）。
    /// </summary>
    public static List<string>? CollectOrForward(IReadOnlyList<string> initialPaths)
    {
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out bool isLeader);
        if (!isLeader)
        {
            ForwardToLeader(initialPaths);
            return null;
        }

        try
        {
            var collected = new List<string>(initialPaths);
            var seen = new HashSet<string>(initialPaths, StringComparer.OrdinalIgnoreCase);

            DateTime hardDeadline = DateTime.UtcNow.AddMilliseconds(900);
            DateTime idleDeadline = DateTime.UtcNow.AddMilliseconds(220);

            while (DateTime.UtcNow < idleDeadline && DateTime.UtcNow < hardDeadline)
            {
                int remainingMs = (int)Math.Max(20, Math.Min(
                    (idleDeadline - DateTime.UtcNow).TotalMilliseconds,
                    (hardDeadline - DateTime.UtcNow).TotalMilliseconds));

                using var cts = new CancellationTokenSource(remainingMs);
                try
                {
                    using var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    server.WaitForConnectionAsync(cts.Token).GetAwaiter().GetResult();
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    while (reader.ReadLine() is string line)
                    {
                        if (!string.IsNullOrWhiteSpace(line) && seen.Add(line))
                        {
                            collected.Add(line);
                        }
                    }
                    // 收到新文件后适当延长等待窗口，确保同一批多选文件全部收齐
                    idleDeadline = DateTime.UtcNow.AddMilliseconds(140);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    break;
                }
            }

            return collected;
        }
        finally
        {
            try { mutex.ReleaseMutex(); } catch { }
        }
    }

    private static void ForwardToLeader(IReadOnlyList<string> paths)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(timeout: 600);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
            foreach (string p in paths)
            {
                writer.WriteLine(p);
            }
        }
        catch
        {
            // 聚合窗口可能已关闭，忽略
        }
    }
}
