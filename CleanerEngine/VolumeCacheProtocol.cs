using System.Text;
using System.Text.Json;

namespace CleanerEngine;

/// <summary>
/// VolumeCache 处理器的进程隔离协议（v0.3.7）：主进程不再直接加载系统
/// COM 处理器——v0.3.6 的互操作签名错误曾让处理器在主进程里访问违规、
/// 整个程序被系统弹窗打死。改法是主进程以隐藏 CLI 模式拉起自身副本
/// （--volcache probe|purge 处理器名 卷根）逐个处理器执行，结果以一行
/// JSON 经标准输出回传；子进程崩溃、超时或输出不可解析，一律由主进程
/// 判为「该处理器不可用」并跳过。本类只管协议的拼装与解析（纯函数、
/// 离线可测）；子进程里的实际 COM 调用仍是 VolumeCacheCleaner，
/// 进程拉起与超时回收在宿主 VolumeCacheHost。
/// </summary>
public static class VolumeCacheProtocol
{
    public const string CliSwitch = "--volcache";
    public const string ModeProbe = "probe";
    public const string ModePurge = "purge";

    /// <summary>拼子进程参数串：开关＋模式＋处理器名＋卷根（处理器名带空格，统一过引号规则）。</summary>
    public static string BuildArguments(string mode, string handlerName, string volumeRoot)
        => $"{CliSwitch} {mode} {Quote(handlerName)} {Quote(volumeRoot)}";

    /// <summary>
    /// Windows 命令行参数引号规则：不含空格/制表/引号的原样返回；含则整体
    /// 加引号，内部引号前补一个反斜杠、引号前的反斜杠串翻倍，尾随反斜杠
    /// 串在收尾引号前翻倍（与 CRT/CommandLineToArgvW 的解析口径一致）。
    /// </summary>
    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
        var sb = new StringBuilder();
        sb.Append('"');
        int backslashes = 0;
        foreach (var ch in arg)
        {
            if (ch == '\\') { backslashes++; continue; }
            if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
                continue;
            }
            if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
            sb.Append(ch);
        }
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>子进程 probe 的结果行：问到大小（≥0）为 ok；处理器没报数（-1）为 ok=false。</summary>
    public static string FormatProbeResult(long spaceUsed)
        => spaceUsed >= 0
            ? JsonSerializer.Serialize(new { kind = "volcache", mode = ModeProbe, ok = true, spaceUsed })
            : JsonSerializer.Serialize(new { kind = "volcache", mode = ModeProbe, ok = false, note = "处理器未报出大小" });

    /// <summary>子进程 purge 的结果行：成功与否与人话原因原样回传。</summary>
    public static string FormatPurgeResult(bool ok, string note)
        => JsonSerializer.Serialize(new { kind = "volcache", mode = ModePurge, ok, note });

    /// <summary>
    /// 从子进程标准输出解析 probe 结果：找到结果行返回 true（spaceUsed 为
    /// 处理器报数；处理器自报失败时为 -1）；输出为空/全是杂音/对不上号
    /// （子进程崩溃的典型样子）返回 false，主进程一律按不可用处理。
    /// </summary>
    public static bool TryParseProbe(string? stdout, out long spaceUsed)
    {
        spaceUsed = -1;
        var doc = FindResult(stdout, ModeProbe);
        if (doc == null) return false;
        using (doc)
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var okEl) && okEl.GetBoolean()
                && root.TryGetProperty("spaceUsed", out var usedEl))
                spaceUsed = usedEl.GetInt64();
            return true;
        }
    }

    /// <summary>解析 purge 结果行：同上；解析不到返回 false（ok=false、note 为空，由主进程补人话）。</summary>
    public static bool TryParsePurge(string? stdout, out bool ok, out string note)
    {
        ok = false;
        note = "";
        var doc = FindResult(stdout, ModePurge);
        if (doc == null) return false;
        using (doc)
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var okEl)) ok = okEl.GetBoolean();
            if (root.TryGetProperty("note", out var noteEl) && noteEl.ValueKind == JsonValueKind.String)
                note = noteEl.GetString() ?? "";
            return true;
        }
    }

    /// <summary>在多行输出里从尾往前找第一行合法的结果行（子进程只打一行，容忍前后杂音）。</summary>
    private static JsonDocument? FindResult(string? stdout, string mode)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return null;
        var lines = stdout.Split('\n');
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line[0] != '{') continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch { continue; }
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("kind", out var kind) && kind.GetString() == "volcache"
                && root.TryGetProperty("mode", out var m) && m.GetString() == mode)
                return doc;
            doc.Dispose();
        }
        return null;
    }
}
