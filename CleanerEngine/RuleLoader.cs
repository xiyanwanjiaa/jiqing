using System.Text.Json;
using System.Text.Json.Serialization;

namespace CleanerEngine;

/// <summary>规则加载：优先 exe 同目录 rules.json（用户可审阅/修改），缺失时用内嵌副本。</summary>
public static class RuleLoader
{
    private static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static List<CleanRule> LoadEmbedded()
    {
        using var stream = typeof(RuleLoader).Assembly.GetManifestResourceStream("CleanerEngine.rules.json")
            ?? throw new InvalidOperationException("内嵌 rules.json 缺失");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    public static List<CleanRule> Load(string? externalPath, out string sourceUsed)
    {
        if (externalPath != null && File.Exists(externalPath))
        {
            sourceUsed = externalPath;
            return Parse(File.ReadAllText(externalPath));
        }
        sourceUsed = "embedded";
        return LoadEmbedded();
    }

    public static List<CleanRule> Parse(string json)
    {
        var rules = JsonSerializer.Deserialize<List<CleanRule>>(json, Opts) ?? new List<CleanRule>();
        Validate(rules);
        return rules;
    }

    /// <summary>
    /// 字段合法域校验（F9）：外部 rules.json 与内嵌规则同过一遍。以前只查 ID
    /// 重复——语法合法但数值离谱的文件（档位越界、负年龄、空 Id/Root、KeepNewest
    /// 为负）照样能加载，提权运行的程序等于在执行一份没验过的清单。现在任一
    /// 字段出合法域即抛 InvalidOperationException，宿主（WebState.Init）捕获后
    /// 回落内嵌规则并在启动日志留据。上限按现行 62 条的实际量级留足余量，
    /// 只拦明显损坏/被篡改的值，正常扩规则不受影响。
    /// </summary>
    public static void Validate(List<CleanRule> rules)
    {
        if (rules.Count == 0) throw new InvalidOperationException("规则集为空");
        if (rules.Count > 5000) throw new InvalidOperationException($"规则条数异常：{rules.Count}");
        var dup = rules.GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dup != null) throw new InvalidOperationException($"规则 ID 重复：{dup.Key}");
        foreach (var r in rules)
        {
            if (string.IsNullOrWhiteSpace(r.Id) || r.Id.Length > 128) throw Bad(r, "Id 为空或过长");
            if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 200) throw Bad(r, "Name 为空或过长");
            if (!Enum.IsDefined(r.Tier)) throw Bad(r, $"Tier 越界：{(int)r.Tier}");
            if (r.MinAgeHours < 0 || r.MinAgeHours > 24 * 366) throw Bad(r, $"MinAgeHours 越界：{r.MinAgeHours}");
            if (r.Group.Length > 200 || r.Description.Length > 4000 || r.Cost.Length > 4000 || r.Special.Length > 100)
                throw Bad(r, "文本字段过长");
            // 英文字段（v0.3.9.0）：允许为空（老文件回落中文），但给了就同样过长度域
            if (r.NameEn.Length > 200 || r.GroupEn.Length > 200 || r.DescriptionEn.Length > 4000 || r.CostEn.Length > 4000)
                throw Bad(r, "英文文本字段过长");
            if (r.Targets == null || r.SkipIfProcessRunning == null) throw Bad(r, "Targets/SkipIfProcessRunning 为 null");
            foreach (var proc in r.SkipIfProcessRunning)
                if (string.IsNullOrWhiteSpace(proc) || proc.Length > 260) throw Bad(r, "SkipIfProcessRunning 条目非法");
            foreach (var t in r.Targets)
            {
                if (string.IsNullOrWhiteSpace(t.Root) || t.Root.Length > 1024) throw Bad(r, "Target.Root 为空或过长");
                if (!Enum.IsDefined(t.Mode)) throw Bad(r, $"Target.Mode 越界：{(int)t.Mode}");
                if (t.Sub.Length > 1024 || t.FilePattern.Length > 260) throw Bad(r, "Target.Sub/FilePattern 过长");
                if (t.KeepNewest < 0 || t.KeepNewest > 1000) throw Bad(r, $"KeepNewest 越界：{t.KeepNewest}");
                if (t.KeepNewestDirs < 0 || t.KeepNewestDirs > 1000) throw Bad(r, $"KeepNewestDirs 越界：{t.KeepNewestDirs}");
                if (t.MinAgeHours is < 0 or > 24 * 366) throw Bad(r, $"Target.MinAgeHours 越界：{t.MinAgeHours}");
            }
        }
    }

    private static InvalidOperationException Bad(CleanRule r, string what)
        => new($"规则 {(string.IsNullOrWhiteSpace(r.Id) ? "(无 Id)" : r.Id)} 非法：{what}");
}
