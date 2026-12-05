using System.IO;
using System.Text;

namespace CleanerApp;

/// <summary>
/// 启动诊断日志：阶段打点 + 崩溃落盘。
/// 首选 exe 同目录 startup-crash.log；同目录不可写时退到 %LOCALAPPDATA%\CDiskCleaner\startup-crash.log。
/// 所有写操作内部吞异常——日志本身绝不能成为新的崩溃源。
/// </summary>
public static class StartupLog
{
    private static readonly object Lock = new();
    private static string? _path;

    public static string LogPath
    {
        get
        {
            lock (Lock) { return _path ??= Resolve(); }
        }
    }

    private static string Resolve()
    {
        var primary = Path.Combine(AppContext.BaseDirectory, "startup-crash.log");
        if (CanWrite(primary)) return primary;
        var fallbackDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CDiskCleaner");
        try { Directory.CreateDirectory(fallbackDir); } catch { /* 退路尽力而为 */ }
        return Path.Combine(fallbackDir, "startup-crash.log");
    }

    private static bool CanWrite(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            return true;
        }
        catch { return false; }
    }

    /// <summary>记一行阶段打点（启动走到了哪一步）。</summary>
    public static void Stage(string message) => Append($"[阶段] {message}");

    /// <summary>记一个非致命异常（如外部规则加载失败已回落、到期清理失败）。</summary>
    public static void LogException(string context, Exception ex) =>
        Append($"[异常] {context}\r\n{ex}\r\n---");

    /// <summary>记一个致命崩溃并返回日志完整路径（供错误框展示）。</summary>
    public static string LogCrash(string phase, Exception ex)
    {
        Append($"[崩溃] 阶段：{phase}\r\n{ex}\r\n---");
        return LogPath;
    }

    private static void Append(string text)
    {
        try
        {
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {text}";
            lock (Lock)
            {
                File.AppendAllText(LogPath, line + "\r\n", Encoding.UTF8);
            }
        }
        catch { /* 日志失败静默：绝不连累主流程 */ }
    }
}
