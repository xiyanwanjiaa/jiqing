namespace CleanerEngine;

/// <summary>
/// AI 经验规则库（v0.3.4 首版）：人维护的条文清单，随版本更新。每条写明
/// 落点特征（路径段/子串）、判定条件、删的代价、档位与给 AI 的条文。
/// 进库口径与清理规则候选管道并轨：实测 → 候选 → 双源互证 → 进库，单源不破例。
///
/// 用途只有两个：残留识别时给疑似残留附上对应条文、AI 提问时把命中条文
/// 拼进提示词——让 AI 照条文断案，而不是对着文件夹名自由发挥。条文只影响
/// AI 的说法，不改变任何清理判定（判定永远归规则引擎与用户）。
/// </summary>
public sealed class ExperienceRule
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    /// <summary>落点特征一：路径中任一段与之全等（不分大小写）的段名。</summary>
    public string[] SegmentKeys { get; init; } = Array.Empty<string>();
    /// <summary>落点特征二：规范化路径中包含的子串（不分大小写）。</summary>
    public string[] SubstringKeys { get; init; } = Array.Empty<string>();
    /// <summary>判定条件：什么样的形态算命中这类问题。</summary>
    public string Condition { get; init; } = "";
    /// <summary>删的代价（人话）。</summary>
    public string Cost { get; init; } = "";
    public Tier Tier { get; init; } = Tier.Two;
    /// <summary>给 AI 的条文：AI 讲解命中项时必须照此口径说。</summary>
    public string Advice { get; init; } = "";
}

public static class ExperienceRules
{
    public static readonly IReadOnlyList<ExperienceRule> All = new[]
    {
        new ExperienceRule
        {
            Id = "exp.vendor-update-residue",
            Title = "厂商更新残留",
            SegmentKeys = new[] { "update", "updates", "updater" },
            SubstringKeys = new[] { "update_download", "depots", "tupdates", "旧版本" },
            Condition = "同一软件的更新安装包多版本堆积，或更新装完后旧安装包没被软件自己清掉。",
            Cost = "删掉的只是已装完版本的安装包；最新一份可能正被更新进程使用。",
            Tier = Tier.Two,
            Advice = "经验库条文（厂商更新残留）：这类目录里堆的是软件更新用过的安装包。同名安装包有多个版本时，保留最新 1 个（更新进程可能正在用它），其余旧版本可以清；删了不影响软件日常使用，需要时软件会重新下载。"
        },
        new ExperienceRule
        {
            Id = "exp.shader-cost",
            Title = "着色器缓存代价",
            SegmentKeys = new[] { "dxcache", "glcache", "gpucache", "shadercache", "d3dscache", "vkcache", "dxccache", "nv_cache", "grshadercache" },
            SubstringKeys = new[] { "shader" },
            Condition = "显卡着色器编译缓存（游戏/图形软件运行时生成）。",
            Cost = "删了不丢数据，但下次打开游戏或软件要重新编译着色器，开头会卡顿一阵。",
            Tier = Tier.Two,
            Advice = "经验库条文（着色器缓存）：删它不丢任何数据，但下次打开游戏或软件要重新编译着色器，开头会卡十几秒、个别游戏更久；如果用户拿不准，建议只删旧的（比如 30 天前的），最近在用的留着——这是比全清更稳的中间档。"
        },
        new ExperienceRule
        {
            Id = "exp.installer-cache",
            Title = "安装包缓存代价",
            SegmentKeys = new[] { "installer", "installers", "downloader" },
            SubstringKeys = new[] { "package cache", "depots" },
            Condition = "软件安装、修复、卸载时要用的安装包缓存（如 Visual Studio 的 Package Cache、G HUB 的 depots）。",
            Cost = "删了不影响日常使用，但以后修复或卸载这个软件时可能要重新下载安装包；离线环境下手动装驱动/刷固件会找不到文件。",
            Tier = Tier.Two,
            Advice = "经验库条文（安装包缓存）：这是软件安装、修复、卸载时要用的安装包缓存。删了不影响日常使用，但以后修复或卸载这个软件时可能要重新下载安装包；按版本成套存放的（depots 这类），保留最新一个版本目录，其余旧版本可以清。"
        },
    };

    /// <summary>按路径命中经验条文（残留识别与单项提问共用）。</summary>
    public static List<ExperienceRule> Match(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return new List<ExperienceRule>();
        var norm = path.Replace('/', '\\');
        var segs = norm.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var lower = norm.ToLowerInvariant();
        var hits = new List<ExperienceRule>();
        foreach (var r in All)
        {
            bool hit = r.SegmentKeys.Any(k => segs.Any(s => s.Equals(k, StringComparison.OrdinalIgnoreCase)))
                       || r.SubstringKeys.Any(k => lower.Contains(k, StringComparison.OrdinalIgnoreCase));
            if (hit) hits.Add(r);
        }
        return hits;
    }

    /// <summary>按清理规则命中经验条文：拿规则 Id/名称/说明/全部目标路径拼成
    /// haystack 再匹配（无目标路径的 Special 规则靠名称与说明命中，如 versions.old）。</summary>
    public static List<ExperienceRule> MatchForRule(CleanRule rule)
    {
        var hay = new List<string> { rule.Id, rule.Name, rule.Description };
        foreach (var t in rule.Targets) { hay.Add(t.Root); hay.Add(t.Sub); }
        var hits = new List<ExperienceRule>();
        foreach (var h in hay) hits.AddRange(Match(h));
        return hits.DistinctBy(r => r.Id).ToList();
    }

    /// <summary>把命中条文拼成提示词附文（无命中返回空串）。</summary>
    public static string AdviceText(IReadOnlyList<ExperienceRule> matched)
        => matched.Count == 0 ? "" : string.Join("\n", matched.Select(r => r.Advice));
}
