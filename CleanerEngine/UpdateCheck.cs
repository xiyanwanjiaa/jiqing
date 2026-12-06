using System.Text.Json;

namespace CleanerEngine;

/// <summary>
/// 更新提醒的纯逻辑（v0.3.8.2）：版本 tag 解析/分段比较、GitHub latest 响应取 tag、
/// 「要不要提示」的合并判定。全部无副作用、不联网——联网取数在宿主 UpdateService，
/// 这里只管算，方便自测钉死。
/// 口径：tag 形如 v0.3.8.2（v 前缀可有可无），按段数字比较、缺段按 0；
/// 任何一段不是纯数字（预发布后缀、乱写、超长溢出）一律判「解析失败」，
/// 解析失败永远不提示——宁可漏报，绝不拿脏数据吓用户。
/// </summary>
public static class UpdateCheck
{
    /// <summary>把 tag/版本串解析成数字段数组；非法返回 null。</summary>
    public static int[]? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        if (s.Length == 0) return null;
        var parts = s.Split('.');
        var nums = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            var seg = parts[i];
            if (seg.Length == 0) return null;
            // 段内必须纯数字：挡掉 "+1"/" 1"/"1-beta" 这类 TryParse 会放行或误判的形态
            foreach (var ch in seg)
                if (ch < '0' || ch > '9') return null;
            if (!int.TryParse(seg, out var n)) return null; // 纯数字还失败只剩溢出
            nums[i] = n;
        }
        return nums;
    }

    /// <summary>分段比较：逐段比数字，缺段按 0（0.3.8 与 0.3.8.0 相等）。</summary>
    public static int CompareVersions(int[] a, int[] b)
    {
        int n = Math.Max(a.Length, b.Length);
        for (int i = 0; i < n; i++)
        {
            int x = i < a.Length ? a[i] : 0;
            int y = i < b.Length ? b[i] : 0;
            if (x != y) return x < y ? -1 : 1;
        }
        return 0;
    }

    /// <summary>latest 是否比 current 新；任一侧解析失败一律 false（不提示）。</summary>
    public static bool IsNewer(string? latestTag, string? currentVersion)
    {
        var l = ParseVersion(latestTag);
        var c = ParseVersion(currentVersion);
        return l != null && c != null && CompareVersions(l, c) > 0;
    }

    /// <summary>从 GitHub releases/latest 的 JSON 响应里取 tag_name；
    /// JSON 坏了、没这个字段、或 tag 本身不是合法版本号，一律 null。</summary>
    public static string? ExtractLatestTag(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("tag_name", out var t) || t.ValueKind != JsonValueKind.String) return null;
            var tag = t.GetString();
            return ParseVersion(tag) != null ? tag : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>合并判定：线上有更新、且用户没关掉过这个版本，才提示。
    /// 关掉的判定按解析后的版本号比（关的时候写的是带 v 的 tag、设置里存的没 v 也认）。</summary>
    public static bool ShouldPrompt(string? latestTag, string? currentVersion, string? dismissedTag)
    {
        if (!IsNewer(latestTag, currentVersion)) return false;
        var l = ParseVersion(latestTag)!;
        var d = ParseVersion(dismissedTag);
        return d == null || CompareVersions(l, d) != 0;
    }
}
