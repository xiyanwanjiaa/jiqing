using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// 替代根的「根族」共享层（v0.3.17.1）：同一数据根被拆成多条规则时
/// （QQ 的 Tencent Files 锚下有缓存、聊天图片/视频、群图片/视频/文件、
/// 接收文件等），用户给任意一条添加的替代根全族生效——数据根是同一个，
/// 挪盘也是一起挪的。族的划分由引擎 ExtraRoots.FamilyOf 按锚键算，本类
/// 只管三件事：读时取全族并集（存量只给一条加过的根也立即全族可见）、
/// 写时（添加/删除）传播到全族每个成员的存储清单、呈现时下发并集。
/// 存储格式不变（仍是 RuleExtraRoots 按规则 Id 存），升级不丢。
/// </summary>
public static class ExtraRootSharing
{
    /// <summary>给定规则的根族成员 Id（含自身，自身在首位）。</summary>
    public static IReadOnlyList<string> FamilyIds(string ruleId)
    {
        var fam = ExtraRoots.FamilyOf(ruleId, WebState.Rules);
        var ordered = new List<string> { ruleId };
        foreach (var id in fam)
            if (!ordered.Contains(id, StringComparer.OrdinalIgnoreCase)) ordered.Add(id);
        return ordered;
    }

    /// <summary>全族已存替代根的并集（按 RootKey 去重，自身规则的在前）。</summary>
    public static List<string> UnionRoots(string ruleId)
    {
        var union = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in FamilyIds(ruleId))
            if (WebState.Settings.RuleExtraRoots.TryGetValue(id, out var list))
                foreach (var root in list)
                    if (seen.Add(WebState.RootKey(root))) union.Add(root);
        return union;
    }
}
