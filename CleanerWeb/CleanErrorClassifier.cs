namespace CleanerWeb;

/// <summary>
/// 清理失败原因归类（v0.2.0.4）：引擎的逐文件错误是原始字符串（「{路径}: {异常消息}」，
/// 异常消息多为英文系统原文），直接摆进报告就是满屏红字英文。呈现层在这里把它们归成
/// 四类——占用中（Locked）/ 无权限（Denied）/ 已不存在（Missing）/ 其他（Other）：
/// 前三类是「跳过」不是「失败」，报告只给人话计数；Other 也只给人话摘要＋计数，
/// 英文原文一律只落诊断日志（StartupLog.RawCleanErrors），界面上不出现。
/// 引擎本身零改动：归类只消费它已有的错误字符串，靠消息特征匹配（中英文都覆盖）。
/// </summary>
public enum CleanSkipKind { Locked, Denied, Missing, Other }

public static class CleanErrorClassifier
{
    public static CleanSkipKind Classify(string raw)
    {
        var s = raw ?? "";
        // 已不存在：引擎自有文案「不存在」＋英文系统原文
        if (s.Contains("不存在") || s.Contains("Could not find", StringComparison.OrdinalIgnoreCase)
            || s.Contains("cannot find", StringComparison.OrdinalIgnoreCase)
            || s.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            || s.Contains("no longer exists", StringComparison.OrdinalIgnoreCase))
            return CleanSkipKind.Missing;
        // 占用中：文件被其他进程/系统锁住（thumbcache 被 Explorer 占用是典型）
        if (s.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
            || s.Contains("cannot access the file", StringComparison.OrdinalIgnoreCase)
            || s.Contains("The process cannot access", StringComparison.OrdinalIgnoreCase)
            || s.Contains("正由另一进程使用") || s.Contains("被占用"))
            return CleanSkipKind.Locked;
        // 无权限
        if (s.Contains("is denied", StringComparison.OrdinalIgnoreCase)
            || s.Contains("UnauthorizedAccess", StringComparison.OrdinalIgnoreCase)
            || s.Contains("拒绝访问") || s.Contains("权限不足") || s.Contains("需要管理员权限"))
            return CleanSkipKind.Denied;
        return CleanSkipKind.Other;
    }

    /// <summary>把一批原始错误归成一行人话摘要（供删除等场景复用）；全是前三类时不带「失败」字样。</summary>
    public static string Summarize(IReadOnlyCollection<string> raws)
    {
        int locked = 0, denied = 0, missing = 0, other = 0;
        foreach (var r in raws)
            switch (Classify(r))
            {
                case CleanSkipKind.Locked: locked++; break;
                case CleanSkipKind.Denied: denied++; break;
                case CleanSkipKind.Missing: missing++; break;
                default: other++; break;
            }
        var parts = new List<string>();
        if (locked > 0) parts.Add(Loc.T($"{locked} 个被占用已跳过", $"{locked} skipped (in use)"));
        if (denied > 0) parts.Add(Loc.T($"{denied} 个没有权限", $"{denied} without permission"));
        if (missing > 0) parts.Add(Loc.T($"{missing} 个已不存在", $"{missing} already gone"));
        if (other > 0) parts.Add(Loc.T($"{other} 个其他原因（详情见诊断日志）", $"{other} for other reasons (see the diagnostic log)"));
        return string.Join(Loc.T("；", "; "), parts);
    }
}
