namespace CleanerEngine;

/// <summary>风险档位：1 放心清 / 2 看清再清 / 3 只报告。</summary>
public enum Tier { One = 1, Two = 2, Three = 3 }

/// <summary>规则目标的枚举方式。</summary>
public enum TargetMode
{
    /// <summary>目标目录下全部文件（递归）。</summary>
    Tree,
    /// <summary>仅目标目录直属文件（不递归）。</summary>
    FilesOnly,
    /// <summary>目标目录直属子目录整体（每个子目录作为一个整体命中，如旧版本目录）。</summary>
    ChildDirs
}

/// <summary>一条扫描目标：根 + 相对子路径（可含 * 通配段）。</summary>
public sealed class RuleTarget
{
    public string Root { get; set; } = "";
    public string Sub { get; set; } = "";
    public TargetMode Mode { get; set; } = TargetMode.Tree;
    /// <summary>文件名通配，如 "*.pf"、"thumbcache_*.db"；为空表示全部。</summary>
    public string FilePattern { get; set; } = "";
    /// <summary>排除文件名通配（v0.3.18.0）：命中此通配的文件不收。给「整夹
    /// 直属文件全收」型落点兜底用——如 QQ 的 Image/Video 根直属落点以图片
    /// 视频为主，但万一混进 .db（聊天数据库本体），红线是任何 .db 都不许
    /// 进可清理清单，故这两处落点钉 ExcludeFilePattern="*.db"。</summary>
    public string ExcludeFilePattern { get; set; } = "";
    /// <summary>覆盖规则级年龄门槛（小时）；null 用规则级。</summary>
    public double? MinAgeHours { get; set; }
    /// <summary>每个目标目录保留最新 N 个文件不命中（日志类用）。</summary>
    public int KeepNewest { get; set; }
    /// <summary>ChildDirs 模式下保留最新 N 个子目录整体不命中（按子目录修改时间排序）。
    /// 厂商按构建号堆更新包的目录用（如 G HUB depots）：最新构建里有现行驱动/固件，
    /// 删光会伤离线重装，永远留最新 1 个，其余才进清理范围。</summary>
    public int KeepNewestDirs { get; set; }
}

/// <summary>一条清理规则（数据化，来自 rules.json）。</summary>
public sealed class CleanRule
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public Tier Tier { get; set; } = Tier.One;
    public bool DefaultChecked { get; set; }
    public bool NeedsAdmin { get; set; }
    public double MinAgeHours { get; set; }
    public List<string> SkipIfProcessRunning { get; set; } = new();
    public List<RuleTarget> Targets { get; set; } = new();
    /// <summary>特殊处理器标识：recyclebin / deliveryopt / shortcuts / uninstall-orphans / edge-versions / empty-dirs。</summary>
    public string Special { get; set; } = "";
    /// <summary>M1 类：永远单独确认。</summary>
    public bool SeparateConfirm { get; set; }
    /// <summary>不进隔离区（回收站、官方通道）。</summary>
    public bool NoQuarantine { get; set; }
    public string Description { get; set; } = "";
    /// <summary>规则来源标注（可追溯口径）：自有规则标「极清自研/实测」；
    /// 从外部对照采纳的必须标明出处（如「肥鱼清理 v1.5.1 对照采纳」、
    /// 自有规则补入外部路径的标「含…对照补入路径」）。前端不展示，
    /// 供数据、导出报告与关于口径追溯。</summary>
    public string Source { get; set; } = "";
    public string Cost { get; set; } = "";
    // 英文文案（v0.3.9.0 双语）：与中文一一对应；老 rules.json 没有这些字段时
    // 反序列化回落空串，呈现层据此回落中文（Loc.Pick 的回落口径），不许空白上屏。
    public string NameEn { get; set; } = "";
    public string GroupEn { get; set; } = "";
    public string DescriptionEn { get; set; } = "";
    public string CostEn { get; set; } = "";
}

/// <summary>扫描命中的一个文件。</summary>
public sealed class FileHit
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public DateTime LastWriteUtc { get; set; }
    /// <summary>账号归属（v0.3.18.0 按账号出数）：Sub 里第一个通配段实际
    /// 命中的目录名（如 QQ 的账号文件夹名）；无通配段或算不出时为空串。
    /// 纯展示维度——呈现层据此把命中按账号分开摆，不影响清理口径。</summary>
    public string Account { get; set; } = "";
}

/// <summary>跳过计数分类。</summary>
public sealed class SkipStats
{
    public int InUseOrDenied { get; set; }
    public int TooYoung { get; set; }
    public int ReparseSkipped { get; set; }
    public int Blacklisted { get; set; }
    public int OutOfRoot { get; set; }
    public void Merge(SkipStats o)
    {
        InUseOrDenied += o.InUseOrDenied; TooYoung += o.TooYoung;
        ReparseSkipped += o.ReparseSkipped; Blacklisted += o.Blacklisted; OutOfRoot += o.OutOfRoot;
    }
}

/// <summary>一个清理项的扫描结果。</summary>
public sealed class ItemScanResult
{
    public required CleanRule Rule { get; init; }
    public List<FileHit> Files { get; } = new();
    /// <summary>ChildDirs 模式下命中的整个目录（还原/隔离按目录处理时展开为文件）。</summary>
    public List<string> HitDirs { get; } = new();
    public SkipStats Skips { get; } = new();
    public List<string> Warnings { get; } = new();
    /// <summary>扫描时正在运行的守卫进程（v0.3.17.0 看删分离）：规则 SkipIfProcessRunning
    /// 命中的进程名。非空只表示「清理那一刻若仍在运行将跳过本项」——扫描与文件
    /// 清单不再被它拦截（用户口径：不应该是运行后才看得见）。清理侧在执行前
    /// 按此名单复查，仍在运行才真跳过。</summary>
    public List<string> RunningGuards { get; } = new();
    /// <summary>全部目标目录（默认路径＋用户添加路径）一个都不存在（v0.3.17.0）：
    /// 多半是用户把数据挪到了别的盘。呈现层据此在详情里明说「默认路径不存在，
    /// 可能已更改存储位置」，与「扫到 0 个文件」「进程跳过」区分开。特殊项
    /// （Special）不经扫描器，本标志恒 false。</summary>
    public bool NoTargetDirFound { get; set; }
    /// <summary>特殊项无法用文件衡量的说明（如传递优化大小由系统统计）。</summary>
    public string? Note { get; set; }
    /// <summary>三档只报告项的明细行（孤立卸载条目、空目录等）。</summary>
    public List<string> ReportLines { get; } = new();
    /// <summary>三档只报告项的实测大小（v0.3.7，纯展示口径）：Dell 快照、模拟器
    /// 数据这类「只报大小、不给入口」的项把量到的字节放这里——绝不进 Files，
    /// 因为 Files 的合计会被当成「可清理」总数展示，报告项一字节都不许混进去。</summary>
    public long ReportBytes { get; set; }
    /// <summary>被禁用（如更新进行中）的原因；非空时界面置灰。</summary>
    public string? DisabledReason { get; set; }
    public long TotalSize => Files.Sum(f => f.Size);
    public bool HasContent => Files.Count > 0 || HitDirs.Count > 0 || Note != null;
}

public sealed class ScanOutcome
{
    public List<ItemScanResult> Items { get; } = new();
    public List<string> Log { get; } = new();
    public TimeSpan Elapsed { get; set; }
}
