namespace CleanerEngine;

/// <summary>
/// 用户手动添加路径的「替代根目录」展开口径（v0.3.17.0，用户立项）：
/// 用户在规则详情里给某条规则填一个根目录（如把 QQ 数据挪到的
/// D:\Tencent Files），引擎扫描＝默认路径＋用户路径。语义钉死为「替代根」：
/// 规则目标的 Root＋Sub 前导字面段构成「锚」（数据根的默认位置），
/// 用户根替换这个锚，锚以下的相对模式（Remainder）在用户根下原样展开——
/// QQ 的 Sub 是「Tencent Files\*\Image\Group」：锚＝&lt;Documents&gt;\Tencent Files，
/// 余段「*\Image\Group」（* 段＝按账号文件夹展开）落到用户根下正好是
/// D:\Tencent Files\&lt;账号&gt;\Image\Group，用户只填一次根、全部账号覆盖。
/// 红线：只扩展「去哪找」——命中文件照旧过年龄门槛、黑名单、链接闸与
/// 根包含校验（扫描器以用户根为 root 复检），规则的清理模式与文件范围
/// 一概不放宽。本类只有纯函数，可离线测。
/// </summary>
public static class ExtraRoots
{
    /// <summary>
    /// 算 Sub 在替代根之下的余段：取 Sub 第一个含通配（* 或 ?）的段之前的
    /// 字面段为锚、余下全部为余段；Sub 全是字面段时，最后一段是被清的叶子
    /// 本身（如 "Temp"、"Cache"），锚只到 Root 为止、余段＝最后一段；
    /// Sub 为空 → 余段为空（用户根即目标本身）。
    /// </summary>
    public static string Remainder(string? sub)
    {
        if (string.IsNullOrWhiteSpace(sub)) return "";
        var segs = sub.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        int glob = Array.FindIndex(segs, s => s.Contains('*') || s.Contains('?'));
        if (glob >= 0) return string.Join("\\", segs.Skip(glob));
        return segs[^1];
    }

    /// <summary>一个替代根展开候选：Sub 模式＋「用户根即账号夹本身」标记
    /// （为真时命中文件的账号归属取用户根的文件夹名）。</summary>
    public readonly record struct ExpansionCandidate(string Sub, bool AccountSelf);

    /// <summary>
    /// 专清族的多层展开候选（v0.3.21.0）：聊天数据的根有好几种加法——
    /// 数据挪盘后，用户加进来的可能是外层根（里面并排放着 xwechat_files
    /// 与 WeChat Files 两代目录）、锚本层（xwechat_files / WeChat Files /
    /// Tencent Files 本身）、或某个账号夹本身。单走 Remainder 只认第二种，
    /// 微信一代/二代还共用一个根（挪盘根 D:\WeChat Files 下两代并存，专清四项
    /// 全零命中的根因即在此）。候选按序去重：
    /// ①余段（现行口径，用户根＝锚本层）；
    /// ②完整 Sub（锚字面段＋余段，用户根＝锚的父目录即外层根）；
    /// ③余段去掉打头通配段（用户根＝账号夹本身，账号归属取根文件夹名）。
    /// 候选只是多给几个「去哪找」，命中文件照旧过年龄门槛、黑名单、链接
    /// 闸与根包含校验（每对仍以用户根为 root 复检），文件范围一概不放宽；
    /// 多候选重叠命中由扫描器的路径去重收口。本函数只供专清族使用——
    /// 其余规则维持单余段的既有口径，一字不改。
    /// </summary>
    public static IReadOnlyList<ExpansionCandidate> ExpansionSubs(RuleTarget target)
    {
        var sub = target.Sub ?? "";
        var rem = Remainder(sub);
        var list = new List<ExpansionCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string s, bool self)
        {
            if (seen.Add(s)) list.Add(new ExpansionCandidate(s, self));
        }
        Add(rem, false);
        if (AnchorSegments(sub) >= 1) Add(sub, false);
        if (rem.Length > 0)
        {
            var segs = rem.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length > 0 && (segs[0].Contains('*') || segs[0].Contains('?')))
                Add(string.Join("\\", segs.Skip(1)), true);
        }
        return list;
    }

    /// <summary>锚段数（Root 之下被替代根替换掉的字面段数）：与 Remainder 同口径，供测试与说明。</summary>
    public static int AnchorSegments(string? sub)
    {
        if (string.IsNullOrWhiteSpace(sub)) return 0;
        var segs = sub.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        int glob = Array.FindIndex(segs, s => s.Contains('*') || s.Contains('?'));
        return glob >= 0 ? glob : segs.Length - 1;
    }

    /// <summary>
    /// 目标的「锚键」：Root＋锚段（第一个通配段之前的字面段，如 Tencent
    /// Files）。锚段数为 0（Sub 全字面或通配打头）时没有可共享的数据根，
    /// 返回 null——这类目标不参与根族共享，免得同 Root 的无关规则被误绑。
    /// </summary>
    public static string? AnchorKey(RuleTarget target)
    {
        int n = AnchorSegments(target.Sub);
        if (n <= 0) return null;
        var segs = target.Sub.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return target.Root + "|" + string.Join("\\", segs.Take(n));
    }

    /// <summary>QQ 数据根报告的 Special 集合：这些项无固定落点目标、靠
    /// 宿主专用 judge 量账号数据根（群文件报告、接收文件报告、消息备份
    /// 报告、聊天数据库总览）。它们与 Tencent Files 锚下的有目标规则同族：
    /// 替代根互享、呈现层准手工加根（v0.3.17.0 首立群文件报告一项，
    /// v0.3.18.0 专项大改推广为整组）。</summary>
    public static readonly string[] QqReportSpecials =
    {
        "qq-group-files-report",
        "qq-files-report",
        "qq-msgbackup-report",
        "qq-databases-report",
        // v0.3.21.0 结构补齐：NT 版四项仅报告＋经典版语音仅报告，同归
        // Tencent Files 锚族（候选目录都长在这个锚下）。
        "qq-nt-files-report",
        "qq-nt-voices-report",
        "qq-nt-emoji-report",
        "qq-nt-databases-report",
        "qq-audio-report",
    };

    /// <summary>微信数据根报告的 Special 集合（v0.3.21.0）：迁移数据与
    /// 备份两项无固定落点目标、靠宿主 judge 按多层链量账号数据根。它们
    /// 与 WeChat Files / xwechat_files 两锚下的有目标规则同族：替代根
    /// 互享（用户在专清页微信组加的根，这两项也要能看见）。</summary>
    public static readonly string[] WechatReportSpecials =
    {
        "wechat-migrate-report",
        "wechat-backup-report",
    };

    /// <summary>
    /// 「根族」（v0.3.17.1）：与给定规则共享同一锚键的全部规则 Id（含自身）。
    /// 同一应用的数据根被拆成多条规则时（如 QQ 的 Tencent Files 锚下有缓存、
    /// 聊天图片/视频、群图片/视频/文件、接收文件），用户给其中一条添加的
    /// 替代根应当全族生效——数据根是同一个，挪盘也是一起挪的。
    /// 无目标的报告项没有锚键：QQ 数据根报告（QqReportSpecials）的候选
    /// 目录本就长在 Tencent Files 锚下，按其 Special 归入锚段为
    /// 「Tencent Files」的族；微信报告（WechatReportSpecials）同理归入
    /// WeChat Files / xwechat_files 两锚的族。其余无锚规则自成一族
    /// （只有自己）。
    /// </summary>
    public static IReadOnlyList<string> FamilyOf(string ruleId, IReadOnlyList<CleanRule> rules)
    {
        var keysOf = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rules)
        {
            var keys = new List<string>();
            foreach (var t in r.Targets)
            {
                var k = AnchorKey(t);
                if (k != null && !keys.Contains(k, StringComparer.OrdinalIgnoreCase)) keys.Add(k);
            }
            keysOf[r.Id] = keys;
        }
        // 无目标的 QQ 数据根报告项没有自己的锚键：它们的候选目录本就长在
        // Tencent Files 锚下，按锚归入该族（与有目标的成员互见）。
        var tfKeys = keysOf.Values.SelectMany(v => v)
            .Where(k => string.Equals(k.Split('|').Last(), "Tencent Files", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var r in rules)
            if (keysOf[r.Id].Count == 0 && QqReportSpecials.Contains(r.Special))
                keysOf[r.Id] = tfKeys;
        // 微信报告项同理归族：锚取 WeChat Files 与 xwechat_files 两代
        // （微信规则横跨两代目录，少哪一代，它的根就少一半）。
        var wxKeys = keysOf.Values.SelectMany(v => v)
            .Where(k => string.Equals(k.Split('|').Last(), "WeChat Files", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(k.Split('|').Last(), "xwechat_files", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var r in rules)
            if (keysOf[r.Id].Count == 0 && WechatReportSpecials.Contains(r.Special))
                keysOf[r.Id] = wxKeys;
        var byKey = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rules)
            foreach (var k in keysOf[r.Id])
            {
                if (!byKey.TryGetValue(k, out var ids)) byKey[k] = ids = new List<string>();
                if (!ids.Contains(r.Id, StringComparer.OrdinalIgnoreCase)) ids.Add(r.Id);
            }
        var me = rules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
        if (me == null) return new List<string> { ruleId };
        var family = new List<string> { me.Id };
        foreach (var k in keysOf[me.Id])
            if (byKey.TryGetValue(k, out var ids))
                foreach (var id in ids)
                    if (!family.Contains(id, StringComparer.OrdinalIgnoreCase)) family.Add(id);
        return family;
    }
}
