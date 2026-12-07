using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// 一键反馈宿主服务（v0.3.11.0 合入）。
///
/// 链路：用户在「关于」页点反馈 → 本类组装将发送的全部内容 → 前端原样
/// 预览 → 用户亲手点发送 → POST 给中继 Worker → Worker 持钥转发成
/// xiyanwanjiaa/jiqing 的一条 GitHub Issue。用户不需要 GitHub 账号、
/// 不打开浏览器。
///
/// 隐私红线落法（与公开口径一致，README 隐私表同步加行）：
/// - 只有用户亲手点「发送」才发得出：本类没有任何自动/定时调用点，
///   预览（Preview）只组装不联网；
/// - 发送内容与预览逐字一致：Preview 与 SendAsync 共用 BuildPayload，
///   组装过程不写日志、不改状态，两次组装之间唯一可变的是日志尾部
///   （只追加，漂移至多几行当次运行日志）；
/// - 只发元数据：版本号、系统版本、扫描/清理的汇总数字、诊断日志尾部；
///   扫描摘要只含规则名与大小，不含任何文件路径；日志尾部与路径类文本
///   先过本机用户名脱敏（与一键询问 AI 的脱敏口径一致）；
/// - 失败不静默：超时/连不上/中继或 GitHub 拒收都回人话 error 给前端
///   展示并可重试，原文只落诊断日志；本体功能零影响。
///
/// Bridge.DispatchAsync 已接两行：
/// "feedback.preview" => FeedbackService.Preview(PS(p, "note")),
/// "feedback.send" => await FeedbackService.SendAsync(PS(p, "note")),
/// </summary>
public static class FeedbackService
{
    /// <summary>中继 Worker 地址（2026-12-07 部署于用户自己的 Cloudflare
    /// 账号，jiqing-feedback.1210614916.workers.dev）。这只是网址、不是
    /// 密钥：真正的 GitHub 令牌只存在 Worker 的 Secret 里，永不进客户端。</summary>
    private const string RelayUrl = "https://jiqing-feedback.1210614916.workers.dev/feedback";

    /// <summary>与 Worker 端 APP_MARKER 对齐，改一处必须两处同改。
    /// 这不是密钥（开源即公开），只是挡掉随手乱打中继地址的扫描器。</summary>
    private const string AppMarker = "jiqing-feedback-v1";

    private const int NoteMaxChars = 500; // 用户自填一句话上限（前端同步限）
    private const int LogTailMaxChars = 6000; // 日志尾部截取上限
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public sealed record SendResult(bool Ok, string IssueUrl, string Error);

    // ---------------- 内容组装（预览与发送共用） ----------------

    /// <summary>组装一次反馈的全部内容。note 为用户自填的一句话（可空）。</summary>
    private static (string Title, string Body) BuildPayload(string note)
    {
        note = (note ?? "").Trim();
        if (note.Length > NoteMaxChars) note = note[..NoteMaxChars];

        var version = Program.AppVersion;
        var os = $"{RuntimeInformation.OSDescription}（{RuntimeInformation.OSArchitecture}）";
        var scan = ScanSummary();
        var report = ReportSummary();
        var logTail = LogTail();

        var title = note.Length > 0
            ? $"{FirstLine(note, 40)}"
            : $"v{version}";

        var sb = new StringBuilder();
        sb.AppendLine($"- 极清版本：v{version}");
        sb.AppendLine($"- Windows：{os}");
        sb.AppendLine();
        sb.AppendLine("## 用户的话");
        sb.AppendLine(note.Length > 0 ? note : "（未填写）");
        sb.AppendLine();
        sb.AppendLine("## 最近一次扫描摘要");
        sb.AppendLine(scan);
        sb.AppendLine();
        sb.AppendLine("## 最近一次清理报告摘要");
        sb.AppendLine(report);
        sb.AppendLine();
        sb.AppendLine("## 诊断日志（尾部）");
        sb.AppendLine("```");
        sb.AppendLine(logTail);
        sb.AppendLine("```");
        return (title, sb.ToString().TrimEnd());
    }

    /// <summary>扫描摘要：只有规则名、文件数与大小汇总，绝不带文件路径。</summary>
    private static string ScanSummary()
    {
        var scan = WebState.LastScan;
        if (scan == null || scan.Count == 0)
            return Loc.T("（本会话还没有扫描过）", "(No scan yet in this session)");
        var withContent = scan.Where(i => i.HasContent).ToList();
        long total = withContent.Sum(i => i.TotalSize);
        var sb = new StringBuilder();
        sb.AppendLine(Loc.T(
            $"共 {withContent.Count} 项有内容，可清理合计约 {FmtBytes(total)}。最大的几项：",
            $"{withContent.Count} item(s) with content, about {FmtBytes(total)} cleanable in total. Largest items:"));
        foreach (var item in withContent.OrderByDescending(i => i.TotalSize).Take(5))
            sb.AppendLine($"- {item.Rule.Name}：{FmtBytes(item.TotalSize)}（{item.Files.Count} 个文件）");
        return sb.ToString().TrimEnd();
    }

    /// <summary>清理报告摘要：只取上次报告的汇总数字与人话跳过行，不带失败原文。</summary>
    private static string ReportSummary()
    {
        var r = WebState.LastReport;
        if (r == null) return Loc.T("（本会话还没有清理过）", "(No cleanup yet in this session)");
        var sb = new StringBuilder();
        sb.AppendLine(Loc.T(
            $"时间：{r.TimeUtc.ToLocalTime():yyyy-MM-dd HH:mm}；处理 {r.ProcessedFiles} 个文件，跳过 {r.SkippedFiles} 个。",
            $"Time: {r.TimeUtc.ToLocalTime():yyyy-MM-dd HH:mm}; {r.ProcessedFiles} file(s) processed, {r.SkippedFiles} skipped."));
        if (r.MeasuredFreedBytes is { } freed)
            sb.AppendLine(Loc.T($"实测释放约 {FmtBytes(freed)}。", $"About {FmtBytes(freed)} actually freed."));
        foreach (var line in r.SkipSummaryLines()) sb.AppendLine(line);
        return sb.ToString().TrimEnd();
    }

    /// <summary>诊断日志尾部：从 StartupLog 文件末尾截取，读不到就明说读不到，不编造。</summary>
    private static string LogTail()
    {
        try
        {
            var path = StartupLog.LogPath;
            if (!File.Exists(path)) return Loc.T("（诊断日志文件不存在）", "(Diagnostic log file not found)");
            string text;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
                text = sr.ReadToEnd();
            if (text.Length > LogTailMaxChars) text = text[^LogTailMaxChars..];
            return Redact(text).Trim();
        }
        catch (Exception ex)
        {
            StartupLog.LogException("反馈组装读日志尾部失败", ex);
            return Loc.T("（诊断日志读取失败）", "(Failed to read the diagnostic log)");
        }
    }

    /// <summary>本机用户名脱敏：用户目录路径与用户名替换掉再出门，
    /// 与一键询问 AI 导出时的脱敏口径一致（那次真机验收用户认可）。</summary>
    private static string Redact(string text)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0) text = text.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        var user = Environment.UserName;
        if (user.Length >= 2) text = text.Replace(user, "<用户>", StringComparison.OrdinalIgnoreCase);
        return text;
    }

    private static string FirstLine(string s, int max)
    {
        var line = s.Split('\n')[0].Trim();
        return line.Length > max ? line[..max] + "…" : line;
    }

    private static string FmtBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{bytes} B" : $"{v:0.##} {units[u]}";
    }

    // ---------------- 预览与发送 ----------------

    /// <summary>预览：只组装、不联网。前端把 title/body 原样展示给用户看全。</summary>
    public static object Preview(string note)
    {
        var (title, body) = BuildPayload(note);
        return new { title, body, version = Program.AppVersion };
    }

    /// <summary>
    /// 发送：单次尝试、20 秒超时，失败回人话并可由前端重试（重试会重新
    /// 组装，内容与最新一次预览一致）。成功回 Issue 地址，前端展示并可
    /// 点开（走 app.openUrl：白名单按仓库前缀放行，issues 页地址天然在内）。
    /// </summary>
    public static async Task<SendResult> SendAsync(string note)
    {
        var (title, body) = BuildPayload(note);
        try
        {
            var payload = new { app = AppMarker, version = Program.AppVersion, title, body };
            using var req = new HttpRequestMessage(HttpMethod.Post, RelayUrl);
            req.Headers.UserAgent.ParseAdd($"Jiqing/{Program.AppVersion}");
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req);
            var text = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                StartupLog.Note($"[一键反馈] 中继返回 HTTP {(int)resp.StatusCode}：{Truncate(text, 300)}");
                return new SendResult(false, "", RelayErrorText(text, (int)resp.StatusCode));
            }
            using var doc = JsonDocument.Parse(text);
            var url = doc.RootElement.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
            StartupLog.Note($"[一键反馈] 发送成功：{url}");
            return new SendResult(true, url, "");
        }
        catch (TaskCanceledException)
        {
            return new SendResult(false, "", Loc.T("发送超时了（20 秒没回应），网络可能不通畅，稍后重试。", "Sending timed out (no reply in 20 seconds) — the network may be unstable; try again later."));
        }
        catch (HttpRequestException)
        {
            return new SendResult(false, "", Loc.T("连不上反馈服务，检查一下网络再重试。", "Cannot reach the feedback service — check your network and try again."));
        }
        catch (Exception ex)
        {
            StartupLog.LogException("一键反馈发送失败", ex);
            return new SendResult(false, "", Loc.T("发送出了问题，已记进诊断日志，可以重试。", "Sending ran into a problem; it was written to the diagnostic log — you can try again."));
        }
    }

    /// <summary>中继的 error 字段是人话才透传，否则按状态码给通用人话。</summary>
    private static string RelayErrorText(string body, int status)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var e) && e.GetString() is { Length: > 0 } msg)
                return msg;
        }
        catch { /* 不是 JSON 就走通用文案 */ }
        return status == 429
            ? Loc.T("发送太频繁了，过一会儿再试。", "You are sending too often — wait a while and try again.")
            : Loc.T($"反馈没发出去（服务返回 {status}），稍后重试。", $"The feedback was not sent (service returned {status}) — try again later.");
    }

    private static string Truncate(string s, int max) => s.Length > max ? s[..max] + "…" : s;
}
