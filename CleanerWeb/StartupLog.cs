using System.IO;
using System.Text;

namespace CleanerWeb;

/// <summary>
/// 启动诊断日志：阶段打点 + 崩溃落盘。
/// 文件名（v0.3.28.4 改名，用户亲点）：「极清日志-日期.log」——旧名
/// startup-crash.log 名不副实（正常运行的日志也带 crash 字样，用户看着
/// 以为软件崩了）。按启动当天日期一份，文件名可排序；同一天多次启动
/// 续写同一份（内含多段「=== 极清 x 启动 ===」分隔）。
/// 首选 exe 同目录；同目录不可写时退到 %LOCALAPPDATA%\CDiskCleaner\ 同名文件。
/// 旧的 startup-crash.log 不删不迁（用户文件不擅动），新版起只写新名。
/// 所有写操作内部吞异常——日志本身绝不能成为新的崩溃源。
/// </summary>
public static class StartupLog
{
    private static readonly object Lock = new();
    private static string? _path;

    /// <summary>日志文件名：极清日志-yyyy-MM-dd.log（日期取进程启动当天）。</summary>
    public static string FileName => $"极清日志-{DateTime.Now:yyyy-MM-dd}.log";

    public static string LogPath
    {
        get
        {
            lock (Lock) { return _path ??= Resolve(); }
        }
    }

    private static string Resolve()
    {
        var primary = Path.Combine(AppContext.BaseDirectory, FileName);
        if (CanWrite(primary)) return primary;
        var fallbackDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CDiskCleaner");
        try { Directory.CreateDirectory(fallbackDir); } catch { /* 退路尽力而为 */ }
        return Path.Combine(fallbackDir, FileName);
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

    /// <summary>记一条宿主侧的事实备注（如 CAM 清理后的服务校验结局）：
    /// 不是异常、不是阶段打点，但真机复盘时要能查到。</summary>
    public static void Note(string text) => Append(text);

    /// <summary>记一个非致命异常（如外部规则加载失败已回落、到期清理失败）。</summary>
    public static void LogException(string context, Exception ex) =>
        Append($"[异常] {context}\r\n{ex}\r\n---");

    /// <summary>记一条前端上报的异常（桥接 app.logError 落点）：前端故障从这份日志直接定位。</summary>
    public static void FrontendError(string text) => Append($"[前端异常] {text}\r\n---");

    /// <summary>切页面包屑（v0.3.7.3，桥接 app.stage 落点）：前端切页时原样传入
    /// 「[切页] 开始/完成 页名 耗时」整行；再冻死时日志停在哪一行就点名哪一页、
    /// 哪一侧（开始无完成＝渲染/桥接里冻住）。</summary>
    public static void PageSwitch(string text) => Append(text);

    /// <summary>
    /// 清理失败的英文异常原文落盘（v0.2.0.4）：界面与历史只呈现归类后的人话计数，
    /// 原文只进这份日志备查。每批最多记 200 条防日志爆量。
    /// </summary>
    public static void RawCleanErrors(IEnumerable<string> raws)
    {
        var list = raws.Take(200).ToList();
        if (list.Count == 0) return;
        Append($"[清理失败原文] 共 {list.Count} 条（界面只显示归类计数，原文在此）\r\n"
               + string.Join("\r\n", list) + "\r\n---");
    }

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
