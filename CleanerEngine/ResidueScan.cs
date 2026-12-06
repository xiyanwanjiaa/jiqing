using System.Text.RegularExpressions;

namespace CleanerEngine;

/// <summary>
/// 残留识别（v0.3.4）：规则引擎只能清已知路径，AppData/ProgramData 里的大头是
/// 「装在别的盘、C 盘留一份安装文件」和「软件卸载了、残留没人清」两类——
/// 本质是认亲：文件夹是谁家的、那家还在不在。本文件只做确定性匹配与测量，
/// 断案（这是什么、删了什么代价）归 AI＋经验库，动手归用户走既有流程。
///
/// 隐私红线：在装清单只活在本机内存里当场匹配——不进 AI 请求、不进导出
/// 报告、不落盘长期存。发给 AI 的只有没认上亲的文件夹自身的元数据。
/// </summary>
public sealed class InstalledAppInfo
{
    public string Name { get; set; } = "";
    /// <summary>认亲令牌（已规范化）：显示名、安装目录各段、卸载程序文件名与所在目录段、注册表键名。</summary>
    public HashSet<string> Tokens { get; } = new(StringComparer.Ordinal);
}

public enum ResidueKind
{
    /// <summary>有主：在装软件的数据，只报大户、不动。</summary>
    Owned,
    /// <summary>没主：疑似残留，进 AI 断案。</summary>
    Orphan,
    /// <summary>系统与公共组件：白名单，碰都不碰。</summary>
    SystemComponent
}

public sealed class ResidueFolderInfo
{
    public required string Path { get; init; }
    /// <summary>所在根的人话名：本地（Local）/漫游（Roaming）/LocalLow/ProgramData。</summary>
    public required string RootLabel { get; init; }
    public required string Name { get; init; }
    public long Size { get; init; }
    public int FileCount { get; init; }
    public ResidueKind Kind { get; init; }
    /// <summary>认亲命中的在装软件名（仅 Owned 时有值）。</summary>
    public string MatchedApp { get; init; } = "";
    /// <summary>命中的经验规则库条目 Id（供 AI 讲解拼条文）。</summary>
    public List<string> ExperienceIds { get; init; } = new();
}

/// <summary>认亲匹配的纯逻辑（离线可测）：令牌构建、文件夹分类。</summary>
public static class ResidueMatcher
{
    /// <summary>与 SpecialJudges.NormalizeName 同口径：小写＋只留字母数字与汉字。</summary>
    public static string NormalizeKey(string s)
        => Regex.Replace((s ?? "").ToLowerInvariant(), @"[^a-z0-9\u4e00-\u9fa5]+", "");

    /// <summary>
    /// 从一条卸载项构建认亲底册：显示名之外，安装目录与卸载程序路径的每一段
    /// 都是令牌——中文软件的数据文件夹常是英文厂商名（如 Tencent），靠显示名
    /// 永远认不上，必须靠路径段。
    /// </summary>
    public static InstalledAppInfo BuildApp(string displayName, string? installLocation, string? uninstallString, string? registryKeyName)
    {
        var app = new InstalledAppInfo { Name = displayName ?? "" };
        void AddToken(string? raw)
        {
            var k = NormalizeKey(raw ?? "");
            if (k.Length >= 2) app.Tokens.Add(k);
        }
        AddToken(displayName);
        AddToken(registryKeyName);
        void AddPathTokens(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            foreach (var seg in path.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg.EndsWith(':')) continue; // 盘符段
                AddToken(seg);
            }
        }
        AddPathTokens(installLocation);
        var exe = SpecialJudges.ExtractExePath(uninstallString ?? "");
        if (exe != null)
        {
            AddPathTokens(Path.GetDirectoryName(exe));
            AddToken(Path.GetFileNameWithoutExtension(exe));
        }
        return app;
    }

    /// <summary>系统与公共组件的顶层文件夹名（规范化后）：白名单，认亲之前先过。</summary>
    private static readonly HashSet<string> SystemNames = new(StringComparer.Ordinal)
    {
        "microsoft", "windows", "commonfiles", "packages", "programs",
        "windowsapps", "modulediagnostics", "internetexplorer", "packagecache",
    };

    /// <summary>
    /// 文件夹分类：先白名单，再认亲（令牌全等，或任一方包含另一方且两侧都
    /// ≥3 字——防 "qq" 这类 2 字令牌乱认亲），都不中就是疑似残留。
    /// </summary>
    public static (ResidueKind Kind, string MatchedApp) Classify(string folderName, IReadOnlyList<InstalledAppInfo> apps)
    {
        var key = NormalizeKey(folderName ?? "");
        if (key.Length == 0) return (ResidueKind.SystemComponent, "");
        if (SystemNames.Contains(key)) return (ResidueKind.SystemComponent, "");
        foreach (var app in apps)
        {
            foreach (var token in app.Tokens)
            {
                if (token == key) return (ResidueKind.Owned, app.Name);
                if (token.Length >= 3 && key.Length >= 3 && (key.Contains(token) || token.Contains(key)))
                    return (ResidueKind.Owned, app.Name);
            }
        }
        return (ResidueKind.Orphan, "");
    }
}

/// <summary>
/// 残留解锁的前置判定（v0.3.4.4）：手动解锁与 AI 讲解解锁并存——这是
/// 2026-12-06 用户裁决变更（原设计只有「AI 讲清了才解锁」一条路，用户
/// 拍板：不用 AI、自己确认风险也能解锁）。纯函数：返回 null 表示这批结果
/// 可以解锁，否则返回人话原因。真正的解锁标记在宿主 ResidueService，本
/// 函数只管「现在这批结果配不配解锁」；两种解锁的有效期与送清把关完全
/// 一致（本批、本次运行；送清时名单命中＋黑名单复检）。
/// </summary>
public static class ResidueUnlockPolicy
{
    public static string? ManualUnlockBlockReason(IReadOnlyList<ResidueFolderInfo> lastScan)
    {
        if (lastScan.Count == 0) return "先点「扫描残留」，扫出结果后才能解锁。";
        if (!lastScan.Any(r => r.Kind == ResidueKind.Orphan)) return "这次没有扫出疑似残留，不用解锁。";
        return null;
    }
}

/// <summary>
/// 残留扫描 IO：四个根的顶层文件夹逐个量大小（走 Scanner.CollectTreeFiles，
/// 黑名单与链接不跟随照常生效）并分类。只读，不写任何东西。
/// </summary>
public sealed class ResidueScanner
{
    public List<ResidueFolderInfo> Scan(IReadOnlyList<(string Label, string Path)> roots,
                                        IReadOnlyList<InstalledAppInfo> apps,
                                        CancellationToken ct = default,
                                        IProgress<string>? progress = null)
    {
        var result = new List<ResidueFolderInfo>();
        foreach (var (label, root) in roots)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(root); } catch { continue; }
            foreach (var dir in dirs)
            {
                ct.ThrowIfCancellationRequested();
                if (Scanner.IsReparse(dir)) continue;
                var name = Path.GetFileName(dir);
                progress?.Report($"正在认亲：{name}");
                var (kind, matched) = ResidueMatcher.Classify(name, apps);
                var (files, _) = Scanner.CollectTreeFiles(dir, ct);
                result.Add(new ResidueFolderInfo
                {
                    Path = dir,
                    RootLabel = label,
                    Name = name,
                    Size = files.Sum(f => f.Size),
                    FileCount = files.Count,
                    Kind = kind,
                    MatchedApp = matched,
                    ExperienceIds = ExperienceRules.Match(dir).Select(r => r.Id).ToList()
                });
            }
        }
        return result.OrderByDescending(r => r.Size).ToList();
    }
}
