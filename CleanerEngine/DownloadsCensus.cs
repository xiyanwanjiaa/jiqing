namespace CleanerEngine;

/// <summary>
/// 下载目录专项盘点的分组逻辑（v0.3.28.3，竞品吸收 A2）：把下载目录里的
/// 文件按「类型 × 年龄」分组统计，每组给总数、总大小与 Top 大文件；
/// 老安装包单独成一堆。纯逻辑、无 IO、永不产出任何可删除的东西——
/// 这一节只有报告口径（下载目录是用户文件区，红线：永不一键清理）。
///
/// 与 archives.forgotten（被遗忘的压缩包）的口径合并（同一文件不两处
/// 重复列）：压缩包/镜像的扩展名集合直接用 SpecialJudges 的
/// ForgottenArchiveExtensions 同一份名单；年龄分界的「半年」一档与它的
/// ForgottenArchiveMinAgeDays（180 天）对齐；本盘点内部再用
/// SpecialJudges.IsForgottenArchive 原样挑出「与被遗忘的压缩包同口径」
/// 的子集单独报数。分组按扩展名互斥归类，每个文件恰好进一组、只算
/// 一次；老安装包堆是「安装包 × 半年以上」那一组的明细展开，不是第二
/// 份清单——合计口径里同样只算一次。
/// </summary>
public enum DownloadFileKind { Documents, Images, Videos, Audio, Archives, Installers, Other }

/// <summary>年龄档：0 近 30 天 / 1 30 天到半年 / 2 半年以上（与被遗忘的压缩包 180 天口径对齐）。</summary>
public enum DownloadAgeBand { Recent, Months, HalfYear }

public sealed class DownloadsGroup
{
    public required DownloadFileKind Kind { get; init; }
    public required DownloadAgeBand Band { get; init; }
    public int Count { get; set; }
    public long Size { get; set; }
    /// <summary>本组最大的几个文件（按大小降序，上限 DownloadsCensus.TopPerGroup）。</summary>
    public List<FileNode> TopFiles { get; } = new();
}

public sealed class DownloadsCensusResult
{
    public int TotalFiles { get; set; }
    public long TotalSize { get; set; }
    /// <summary>非空分组，按类型定序（文档/图片/视频/音频/压缩包/安装包/其他）、组内按年龄定序。</summary>
    public List<DownloadsGroup> Groups { get; } = new();
    /// <summary>老安装包（安装包 × 半年以上）的完整合计——文件数与总大小，不受明细上限影响。</summary>
    public int OldInstallerCount { get; set; }
    public long OldInstallerSize { get; set; }
    /// <summary>老安装包明细（按大小降序，上限 DownloadsCensus.OldInstallerListCap）。</summary>
    public List<FileNode> OldInstallers { get; } = new();
    /// <summary>与 archives.forgotten 同口径（单个 ≥200 MB、≥180 天、压缩包/镜像后缀）
    /// 的文件在下载目录里的合计——供界面点明「与首页那项是同一批口径」。</summary>
    public int ForgottenCount { get; set; }
    public long ForgottenSize { get; set; }
}

public static class DownloadsCensus
{
    public const int TopPerGroup = 3;
    public const int OldInstallerListCap = 50;
    /// <summary>年龄分界（天）：30 天内 / 半年（180 天，与 ForgottenArchiveMinAgeDays 对齐）。</summary>
    public const double RecentDays = 30;
    public const double HalfYearDays = 180;

    private static readonly HashSet<string> DocumentExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".rtf",
        ".odt", ".ods", ".odp", ".csv", ".epub", ".mobi", ".azw3", ".chm", ".wps", ".et", ".dps"
    };
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".svg", ".ico", ".tif", ".tiff",
        ".heic", ".heif", ".psd"
    };
    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".avi", ".flv", ".wmv", ".webm", ".m4v", ".ts", ".rmvb",
        ".rm", ".mpg", ".mpeg", ".3gp"
    };
    private static readonly HashSet<string> AudioExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".wav", ".aac", ".ogg", ".m4a", ".wma", ".ape", ".opus"
    };
    /// <summary>安装包只认可执行安装载体；.iso/.img/.wim 是光盘镜像，与
    /// archives.forgotten 同口径归压缩包/镜像一类，不进安装包，避免同一个
    /// 镜像文件在两组里各出现一次。</summary>
    private static readonly HashSet<string> InstallerExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".appx", ".msixbundle", ".appxbundle"
    };

    /// <summary>按扩展名归类（互斥）：压缩包/镜像走 SpecialJudges 的被遗忘名单同一份集合。</summary>
    public static DownloadFileKind KindOf(string? extension)
    {
        if (string.IsNullOrEmpty(extension)) return DownloadFileKind.Other;
        if (InstallerExts.Contains(extension)) return DownloadFileKind.Installers;
        if (SpecialJudges.IsForgottenArchiveName("x" + extension)) return DownloadFileKind.Archives;
        if (DocumentExts.Contains(extension)) return DownloadFileKind.Documents;
        if (ImageExts.Contains(extension)) return DownloadFileKind.Images;
        if (VideoExts.Contains(extension)) return DownloadFileKind.Videos;
        if (AudioExts.Contains(extension)) return DownloadFileKind.Audio;
        return DownloadFileKind.Other;
    }

    /// <summary>年龄档判定：≤30 天新、30 天到 180 天之间、≥180 天算老（边界与
    /// IsForgottenArchive 的 ≥180 天一致）。未来时间（改过系统钟）按新文件算。</summary>
    public static DownloadAgeBand BandOf(DateTime lastWriteUtc, DateTime utcNow)
    {
        var age = (utcNow - lastWriteUtc).TotalDays;
        if (age >= HalfYearDays) return DownloadAgeBand.HalfYear;
        if (age > RecentDays) return DownloadAgeBand.Months;
        return DownloadAgeBand.Recent;
    }

    /// <summary>全量盘点：输入下载目录的全部文件（路径/大小/最后修改时间），
    /// 同路径重复项先去重（同一文件只算一次）。</summary>
    public static DownloadsCensusResult Build(IEnumerable<FileNode> files, DateTime utcNow)
    {
        var result = new DownloadsCensusResult();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byKey = new Dictionary<(DownloadFileKind, DownloadAgeBand), DownloadsGroup>();
        var oldInstallers = new List<FileNode>();
        foreach (var f in files)
        {
            if (!seen.Add(PathSafety.Normalize(f.FullPath))) continue;
            var kind = KindOf(f.Extension);
            var band = BandOf(f.LastWriteUtc, utcNow);
            var key = (kind, band);
            if (!byKey.TryGetValue(key, out var g))
            {
                g = new DownloadsGroup { Kind = kind, Band = band };
                byKey[key] = g;
            }
            g.Count++;
            g.Size += f.Size;
            g.TopFiles.Add(f);
            result.TotalFiles++;
            result.TotalSize += f.Size;
            if (kind == DownloadFileKind.Installers && band == DownloadAgeBand.HalfYear)
                oldInstallers.Add(f);
            if (SpecialJudges.IsForgottenArchive(f.Size, f.Name, f.LastWriteUtc, utcNow))
            {
                result.ForgottenCount++;
                result.ForgottenSize += f.Size;
            }
        }
        foreach (var g in byKey.Values)
        {
            g.TopFiles.Sort((a, b) => b.Size.CompareTo(a.Size));
            if (g.TopFiles.Count > TopPerGroup) g.TopFiles.RemoveRange(TopPerGroup, g.TopFiles.Count - TopPerGroup);
            result.Groups.Add(g);
        }
        result.Groups.Sort((a, b) =>
        {
            int c = a.Kind.CompareTo(b.Kind);
            return c != 0 ? c : a.Band.CompareTo(b.Band);
        });
        oldInstallers.Sort((a, b) => b.Size.CompareTo(a.Size));
        result.OldInstallerCount = oldInstallers.Count;
        result.OldInstallerSize = oldInstallers.Sum(f => f.Size);
        result.OldInstallers.AddRange(oldInstallers.Take(OldInstallerListCap));
        return result;
    }
}
