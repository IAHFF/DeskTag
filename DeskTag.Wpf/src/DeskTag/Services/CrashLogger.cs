using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using WpfApp = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;

namespace DeskTag.Services;

/// <summary>
/// 全局未捕获异常兜底与滚动崩溃日志服务：
/// 统一拦截 UI 线程、后台线程池与未观察 Task 异常，滚动写入 logs\crash.log 避免静默闪退。
/// </summary>
public static class CrashLogger
{
    private const long MaxLogBytes = 512 * 1024;
    private static readonly object SyncLock = new();
    private static int _dialogShowing;

    /// <summary>获取日志存放目录（便携模式落盘到程序目录，常规模式落盘到 %LocalAppData%\DeskTag\logs）。</summary>
    public static string GetLogDirectory()
    {
        string baseDir = DataStore.IsPortableMode()
            ? AppContext.BaseDirectory
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskTag");
        return Path.Combine(baseDir, "logs");
    }

    public static string GetCrashLogPath() => Path.Combine(GetLogDirectory(), "crash.log");

    /// <summary>挂载 WPF 全局异常钩子，防止未预期异常直接静默闪退。</summary>
    public static void Install(WpfApp app)
    {
        app.DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    /// <summary>手动记录一条异常诊断日志（适用于 async void 回调或后台容错场景）。</summary>
    public static string LogException(string source, Exception? ex)
    {
        string logPath = GetCrashLogPath();
        try
        {
            lock (SyncLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                RotateIfOversized(logPath);

                var sb = new StringBuilder();
                sb.AppendLine("============================================================");
                sb.AppendLine($"Time    : {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");
                sb.AppendLine($"Version : v{UpdateCheckService.GetCurrentVersionString()}");
                sb.AppendLine($"OS      : {Environment.OSVersion}");
                sb.AppendLine($"Source  : {source}");
                if (ex is not null)
                {
                    sb.AppendLine($"Type    : {ex.GetType().FullName}");
                    sb.AppendLine($"Message : {ex.Message}");
                    sb.AppendLine("StackTrace:");
                    sb.AppendLine(ex.ToString());
                }
                else
                {
                    sb.AppendLine("Exception: <null>");
                }
                sb.AppendLine();

                File.AppendAllText(logPath, sb.ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            // 日志落盘本身不可抛出二次异常
        }
        return logPath;
    }

    private static void RotateIfOversized(string logPath)
    {
        if (!File.Exists(logPath)) return;
        var info = new FileInfo(logPath);
        if (info.Length < MaxLogBytes) return;

        string prevPath = Path.Combine(Path.GetDirectoryName(logPath)!, "crash.prev.log");
        File.Move(logPath, prevPath, overwrite: true);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        string logPath = LogException("DispatcherUnhandledException", e.Exception);
        e.Handled = true;

        // 防止异常风暴连续弹出多个错误弹窗
        if (Interlocked.Exchange(ref _dialogShowing, 1) != 0) return;
        try
        {
            MessageBoxResult choice = WpfMessageBox.Show(
                $"DeskTag 遇到未预期异常，但已安全拦截并保留运行状态：\n\n{e.Exception.Message}\n\n详细日志已保存至：\n{logPath}\n\n是否立即打开日志目录查看？",
                "DeskTag 异常保护",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (choice == MessageBoxResult.Yes)
            {
                ShellIntegration.OpenInExplorer(logPath, selectItem: true);
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _dialogShowing, 0);
        }
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        LogException($"AppDomain.UnhandledException (Terminating={e.IsTerminating})", e.ExceptionObject as Exception);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogException("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }
}
