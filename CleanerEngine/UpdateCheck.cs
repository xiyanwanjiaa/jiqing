using System.Xml;
using System.Xml.Linq;

namespace CleanerEngine;

/// <summary>
/// 更新提醒的纯逻辑（v0.3.8.2）：版本 tag 解析/分段比较、发布 feed 取 tag、
/// 「要不要提示」的合并判定。全部无副作用、不联网——联网取数在宿主 UpdateService，
/// 这里只管算，方便自测钉死。
/// 口径：tag 形如 v0.3.8.2（v 前缀可有可无），按段数字比较、缺段按 0；
/// 任何一段不是纯数字（预发布后缀、乱写、超长溢出）一律判「解析失败」，
/// 解析失败永远不提示——宁可漏报，绝不拿脏数据吓用户。
/// 取数口径（v0.3.8.5 改）：GitHub 的 API 子域名在用户机器上会被未登录限额/风控
/// 返回 403（真机日志实证，两次启动均失败），改走 github.com 网页域名的
/// releases.atom 发布 feed——同为官方域名、不吃 API 限额；feed 按时间倒序，
/// 第一条 entry 就是最新发布。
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

    /// <summary>从 releases.atom 里取「最新发布」的 tag：feed 按发布时间倒序，
    /// 只看第一条 entry——先认 entry 的 link（href 含 /releases/tag/&lt;tag&gt;），
    /// 次认 id（含该路径段、或末段即 tag），最后才在标题里找能过版本校验的词。
    /// XML 坏了、没有 entry、或认出的 tag 不是合法版本号，一律 null（不提示）。</summary>
    public static string? ExtractLatestTag(string? atom)
    {
        if (string.IsNullOrWhiteSpace(atom)) return null;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
            };
            using var sr = new StringReader(atom);
            using var xr = XmlReader.Create(sr, settings);
            var doc = XDocument.Load(xr);
            XNamespace ns = "http://www.w3.org/2005/Atom";
            var entry = doc.Root?.Elements(ns + "entry").FirstOrDefault();
            if (entry == null) return null;

            foreach (var link in entry.Elements(ns + "link"))
            {
                var tag = TagFromReleaseUrl(link.Attribute("href")?.Value);
                if (tag != null) return tag;
            }
            var idText = entry.Element(ns + "id")?.Value;
            var fromId = TagFromReleaseUrl(idText);
            if (fromId != null) return fromId;
            // id 的另一种真实形态：tag:github.com,2008:Repository/<仓库号>/<tag>，
            // 末段就是 tag 本人。末段必须含小数点才认——纯数字末段是仓库内
            // 编号一类，不是版本号（防把 id 编号误读成 tag 乱提示）。
            if (!string.IsNullOrWhiteSpace(idText))
            {
                var lastSeg = idText.Trim().TrimEnd('/').Split('/')[^1];
                if (lastSeg.Contains('.') && ParseVersion(lastSeg) != null) return lastSeg;
            }
            var title = entry.Element(ns + "title")?.Value;
            if (!string.IsNullOrWhiteSpace(title))
            {
                foreach (var token in title.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    if (ParseVersion(token) != null) return token.Trim();
            }
            return null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>从 …/releases/tag/&lt;tag&gt; 形态的 URL/id 里抠 tag 并过版本校验；
    /// 抠不出或 tag 不合法一律 null。tag 段之后允许跟 /、?、# 收尾。</summary>
    private static string? TagFromReleaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        const string marker = "/releases/tag/";
        int i = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        var rest = url[(i + marker.Length)..];
        int cut = rest.IndexOfAny(new[] { '/', '?', '#', ' ', '\t' });
        var tag = (cut >= 0 ? rest[..cut] : rest).Trim();
        return ParseVersion(tag) != null ? tag : null;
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
