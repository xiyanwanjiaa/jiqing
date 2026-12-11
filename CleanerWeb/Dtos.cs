namespace CleanerWeb;

// ---------- 扫描卡片（首页） ----------

public sealed class FileSampleDto
{
    public string Path { get; set; } = "";
    public string SizeText { get; set; } = "";
    /// <summary>扩展名（带点小写）与通用图标大类（v0.2.6）：明细文件行据此懒取 Windows 真图标，取不到回落 Icon 符号。</summary>
    public string Ext { get; set; } = "";
    public string Icon { get; set; } = "other";
}

/// <summary>按账号出数的一行（v0.3.18.0）：命中文件按 FileHit.Account 聚合，
/// 只有存在账号归属时才非空；前端在卡面行与详情里把各账号的大小分开摆。
/// v0.3.29.0 账号可勾选：四模式规则（ShaderCache.IsShaderRule）的账号行
/// 另带 Age30* 与 Buckets——按该账号自己的文件子集算的「仅删 30 天前」
/// 量与月份桶，前端据此精确算「选中账号 × 当前模式」的交集大小，
/// 不许拿整行比例估算。非四模式规则这三字段为空/零（账号量即 Bytes）。</summary>
public sealed class AccountDto
{
    public string Name { get; set; } = "";
    public long Bytes { get; set; }
    public int Count { get; set; }
    public string SizeText { get; set; } = "";
    /// <summary>该账号子集里「仅删 30 天前」的量（仅四模式规则有值）。</summary>
    public long Age30Bytes { get; set; }
    public int Age30Count { get; set; }
    /// <summary>该账号子集的月份桶（仅四模式规则有值，口径同 ShaderDto.Buckets）。</summary>
    public List<ShaderBucketDto> Buckets { get; set; } = new();
}

public sealed class RowDto
{
    public string RuleId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public int Tier { get; set; }
    public string BadgeText { get; set; } = "";
    public string SizeText { get; set; } = "";
    public long TotalSize { get; set; }
    public string CountText { get; set; } = "";
    public int FileCount { get; set; }
    public bool CanCheck { get; set; }
    public bool Checked { get; set; }
    public bool HasContent { get; set; }
    /// <summary>因对应程序正在运行被整项跳过（v0.2.0.4 独立状态）：跳过≠干净，前端单独成态呈现。</summary>
    public bool Skipped { get; set; }
    /// <summary>跳过态文案，如「已跳过 · QQ 正在运行」。</summary>
    public string? SkipText { get; set; }
    public string? Note { get; set; }
    public string? DisabledReason { get; set; }
    public string Desc { get; set; } = "";
    public string Cost { get; set; } = "";
    public bool NeedsAdmin { get; set; }
    public bool SeparateConfirm { get; set; }
    /// <summary>单独确认弹窗的补充说明（v0.3.5.1）：仅「异常膨胀的日志文件」有命中时
    /// 给出——按隔离区剩余容量逐个文件算清哪些进隔离区、哪些直接删除不可恢复，
    /// 与清理执行的分流共用引擎同一判定，不许两处口径漂移。</summary>
    public string? ConfirmNote { get; set; }
    public bool NoQuarantine { get; set; }
    public List<string> Warnings { get; set; } = new();
    public List<string> ReportLines { get; set; } = new();
    /// <summary>默认路径不存在（v0.3.17.0）：本规则全部目标目录（含用户添加
    /// 路径）一个都不存在——详情里明说「默认路径不存在，可能已更改存储
    /// 位置」，与「没有文件清单」区分开。</summary>
    public bool PathsMissing { get; set; }
    /// <summary>用户给本规则添加的替代根目录清单（v0.3.17.0），详情里可看可删。</summary>
    public List<string> ExtraRoots { get; set; } = new();
    /// <summary>本规则是否开放手动添加路径（v0.3.17.0）：普通规则与群文件
    /// 报告项开放；其余 Special 处理器自带落点逻辑，填了不生效，故不开放。</summary>
    public bool CanAddPath { get; set; }
    /// <summary>按账号聚合的命中量（v0.3.18.0），字节降序；无账号归属时为空。</summary>
    public List<AccountDto> Accounts { get; set; } = new();
    public List<FileSampleDto> Files { get; set; } = new();
    /// <summary>日期三模式数据（v0.3.9.0 为着色器立，v0.3.10.0 起含 QQ 群文件）：
    /// 仅 ShaderCache.RuleIds 名单内的规则有值，其余为 null。
    /// 前端据此渲染模式切换与月份勾选，并按当前模式算展示大小；清理执行时
    /// 前端把模式回传 clean.execute，宿主用引擎同一判定（ShaderCache.Filter）裁剪。</summary>
    public ShaderDto? Shader { get; set; }
}

/// <summary>着色器缓存的按月分桶（v0.3.9.0）：月份键 yyyy-MM 按本地时间归桶，
/// 与引擎 ShaderCache.Bucketize 同口径；Age30* 是默认模式（仅删 30 天前）的子集量。</summary>
public sealed class ShaderBucketDto
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public int Count { get; set; }
    public long Bytes { get; set; }
    public string SizeText { get; set; } = "";
}

public sealed class ShaderDto
{
    public List<ShaderBucketDto> Buckets { get; set; } = new();
    public long Age30Bytes { get; set; }
    public int Age30Count { get; set; }
    public long TotalBytes { get; set; }
    public int TotalCount { get; set; }
    /// <summary>用户上次选定的清理模式（v0.3.18.0 持久化）：all/age30/months；
    /// 从未选过时为空串，前端回落默认（仅删 30 天前）。</summary>
    public string SavedMode { get; set; } = "";
    /// <summary>「按月清理」模式下上次勾选的月份键（yyyy-MM）。</summary>
    public List<string> SavedMonths { get; set; } = new();
}

/// <summary>
/// 专清页三区卡片（v0.3.19.0）：QQ 可清卡、仅报告卡、微信卡分开下发，
/// 前端按区分区渲染——报告卡与可清卡视觉分开，免得用户把「只报大小」
/// 的聊天数据库误当成能勾的清理项。卡片本身仍是 CardDto，与首页同构。
/// </summary>
public sealed class ChatCardsDto
{
    public List<CardDto> QqCards { get; set; } = new();
    public List<CardDto> ReportCards { get; set; } = new();
    public List<CardDto> WechatCards { get; set; } = new();
}

public sealed class CardDto
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public string Desc { get; set; } = "";
    public string Icon { get; set; } = "folder";
    /// <summary>应用品牌键（v0.2.2）：非空时前端向 app.icons 懒取本机已装程序的真图标，
    /// 取不到再用品牌色字母块兜底；Icon 仍是对位语义图标（提取与品牌块都不可用时的最终兜底）。</summary>
    public string AppKey { get; set; } = "";
    public int WorstTier { get; set; }
    public string BadgeText { get; set; } = "";
    public string SizeText { get; set; } = "";
    public long TotalSize { get; set; }
    public int FileCount { get; set; }
    public bool Visible { get; set; }
    /// <summary>折叠进「已干净」组：零字节且无说明/禁用/报告行（有 Note 的如传递优化不折叠）。
    /// 含被跳过成员的卡永不折叠——跳过≠干净（v0.2.0.4）。</summary>
    public bool FoldClean { get; set; }
    /// <summary>卡内是否有被跳过的成员（v0.2.0.4）。</summary>
    public bool HasSkipped { get; set; }
    /// <summary>整卡无内容且成员全被跳过时，大字区显示的跳过文案。</summary>
    public string? SkipText { get; set; }
    /// <summary>卡内各行按账号聚合后的汇总（v0.3.18.0），字节降序；
    /// 专项卡在卡面把「哪个账号占了多少」直接摆出来。</summary>
    public List<AccountDto> Accounts { get; set; } = new();
    public List<RowDto> Rows { get; set; } = new();
}

// ---------- 应用品牌图标（app.icons） ----------

public sealed class AppIconDto
{
    public string Key { get; set; } = "";
    /// <summary>data:image/png;base64,…；本机没装/提取失败为 null，前端静默用品牌块兜底。</summary>
    public string? Data { get; set; }
}

// ---------- 文件真图标（file.icons，v0.2.6） ----------

public sealed class FileIconDto
{
    /// <summary>前端生成的请求键（按扩展名 e:.dll / 按路径 p:C:\…\x.exe），原样回带。</summary>
    public string Key { get; set; } = "";
    /// <summary>data:image/png;base64,…；取不到为 null，前端保留通用符号兜底。</summary>
    public string? Data { get; set; }
}

// ---------- 空间分析 ----------

public sealed class DirDto
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public double Pct { get; set; }
    public string SizeText { get; set; } = "";
    public long TotalSize { get; set; }
    public string AllocText { get; set; } = "";
    public long TotalAllocated { get; set; }
    public int FileCount { get; set; }
    public int DirCount { get; set; }
    public string CountText { get; set; } = "";
    public string TimeText { get; set; } = "";
    public long TimeVal { get; set; }
    public string Attrs { get; set; } = "";
    public bool HasChildren { get; set; }
    public string Icon { get; set; } = "folder";
    /// <summary>直属最大 exe 的完整路径（v0.2.6）：非空时前端向 folder.icons 懒取它的
    /// 真图标，与文件夹图形组合显示（文件夹打底＋程序图标角标）；直属无 exe 时为 null。</summary>
    public string? RepExePath { get; set; }
}

public sealed class FileDto
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string SizeText { get; set; } = "";
    public long Size { get; set; }
    public string AllocText { get; set; } = "";
    public long Allocated { get; set; }
    public string TimeText { get; set; } = "";
    public long TimeVal { get; set; }
    public string Ext { get; set; } = "";
    public string Icon { get; set; } = "other";
    /// <summary>占所在目录总大小的百分比（v0.2.6）：只在目录树直属文件行里有意义
    /// （v0.2.8 起文件行与子目录行同列直展、同一分母，可对平账）；大文件榜行恒为 0、前端不用。</summary>
    public double Pct { get; set; }
    /// <summary>文件类型人话名（v0.2.6）：如 动态链接库/压缩文件/可执行文件，
    /// 前端缀在文件名后，让人一眼知道这是什么文件。</summary>
    public string TypeName { get; set; } = "";
}

public sealed class ExtDto
{
    public string Ext { get; set; } = "";
    /// <summary>过滤用的原始扩展名（v0.2.0.4）：Ext 是显示名（无扩展名显示「(无)」），
    /// ExtKey 才是真值（无扩展名为空串），前端按 ExtKey 发送过滤参数。</summary>
    public string ExtKey { get; set; } = "";
    public string TypeName { get; set; } = "";
    public int Count { get; set; }
    public string SizeText { get; set; } = "";
    public long Size { get; set; }
    public string PercentText { get; set; } = "";
    public double Percent { get; set; }
    public string Color { get; set; } = "#888888";
}

// ---------- 系统空间（v0.2.3） ----------

public sealed class PageFileEntryDto
{
    public string Drive { get; set; } = "";
    /// <summary>managed 系统托管 / custom 自定义 / none 这个盘没放页面文件。</summary>
    public string Mode { get; set; } = "none";
    public long InitialMB { get; set; }
    public long MaxMB { get; set; }
    /// <summary>pagefile.sys 当前实际大小（字节）；读不到为 0。</summary>
    public long FileSize { get; set; }
    public string FileSizeText { get; set; } = "";
}

public sealed class SysStateDto
{
    public bool IsAdmin { get; set; }
    public string TotalRamText { get; set; } = "";
    public List<PageFileEntryDto> Entries { get; set; } = new();
    /// <summary>本机固定盘盘符列表（"C:" 形态），改设置时的可选盘。</summary>
    public List<string> Drives { get; set; } = new();
    public bool HibernateEnabled { get; set; }
    /// <summary>快速启动（HiberbootEnabled）：随休眠开关联动，关休眠它也关。</summary>
    public bool FastStartup { get; set; }
    public long HiberfilBytes { get; set; }
    public string HiberfilText { get; set; } = "";
}

public sealed class DismAnalyzeDto
{
    /// <summary>是否从 DISM 输出里读到了至少一项数字；false 时前端展示原始输出。</summary>
    public bool HasResult { get; set; }
    public string ActualSizeText { get; set; } = "";
    public string SharedText { get; set; } = "";
    public string BackupText { get; set; } = "";
    public string CacheText { get; set; } = "";
    /// <summary>可回收的程序包数；DISM 输出里读不到时为 null（不编造）。</summary>
    public int? ReclaimablePackages { get; set; }
    public bool CleanupRecommended { get; set; }
    /// <summary>DISM 原始输出末尾（解析不全时给用户看原文）。</summary>
    public string RawTail { get; set; } = "";
}

public sealed class ShadowCopyDto
{
    public string Id { get; set; } = "";
    /// <summary>创建时间显示文本（本地时间，由引擎 FormatShadowTime 生成）。</summary>
    public string TimeText { get; set; } = "";
}

/// <summary>一个卷的卷影存储（v0.3.8，B3 SVI 总账）：逐卷拆账，前端按卷展示。</summary>
public sealed class ShadowVolumeDto
{
    /// <summary>盘符（"C:"）；映射不出盘符时为「其他卷」。</summary>
    public string Drive { get; set; } = "";
    public long UsedBytes { get; set; }
    public string UsedText { get; set; } = "";
    /// <summary>上限字节；Unbounded 时为 0。</summary>
    public long MaxBytes { get; set; }
    public string MaxText { get; set; } = "";
    public bool Unbounded { get; set; }
}

public sealed class ShadowStateDto
{
    /// <summary>WMI 读到了数据；false = 读取失败（服务不可用/权限不足），前端显示失败态、不猜数。</summary>
    public bool Available { get; set; }
    /// <summary>系统保护是否开启：存在卷影存储或还原点即视为开启。</summary>
    public bool ProtectionOn { get; set; }
    public bool IsAdmin { get; set; }
    /// <summary>卷影存储已用（全部卷汇总）；读不到为 0 且 UsedText 为空。</summary>
    public long UsedBytes { get; set; }
    public string UsedText { get; set; } = "";
    /// <summary>卷影存储上限；未设上限时 MaxText 为「未设上限」。</summary>
    public long MaxBytes { get; set; }
    public string MaxText { get; set; } = "";
    public string ErrorText { get; set; } = "";
    /// <summary>还原点清单，新→旧。</summary>
    public List<ShadowCopyDto> Copies { get; set; } = new();
    /// <summary>按卷拆开的卷影存储（v0.3.8，B3）；读不到映射时为空，前端回落汇总行。</summary>
    public List<ShadowVolumeDto> Volumes { get; set; } = new();
}

/// <summary>
/// CapabilityAccessManager.db-wal 膨胀专项体检的状态（v0.3.7）：判定全在
/// 引擎 CamLogic（阈值/修复构建/分流/路径校验），这里只承载读到的数。
/// </summary>
public sealed class CamStateDto
{
    /// <summary>文件大小读到了；false = 读不到（受系统保护是常态），前端显示失败态、不猜数。</summary>
    public bool Available { get; set; }
    public bool IsAdmin { get; set; }
    /// <summary>.db-wal 的实测字节；读不到为 0 且 WalText 为空。</summary>
    public long WalBytes { get; set; }
    public string WalText { get; set; } = "";
    /// <summary>Windows 构建显示文本，如「构建 26100.8737」；读不到为空。</summary>
    public string BuildText { get; set; } = "";
    /// <summary>构建是否已含官方修复；null = 构建不在已知表内，说不清（文案另行提醒）。</summary>
    public bool? Fixed { get; set; }
    /// <summary>分流结论：below（正常）/ needsUpdate（先打补丁）/ ready（可专项清理）。</summary>
    public string Disposition { get; set; } = "below";
    public string ErrorText { get; set; } = "";
}

/// <summary>系统改动类操作的统一回执（页面文件/休眠/DISM 清理共用）。</summary>
public sealed class OpResultDto
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
}

// ---------- 空间对比（v0.2.5） ----------

public sealed class CompareEntryDto
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string OldText { get; set; } = "";
    public string NewText { get; set; } = "";
    /// <summary>带符号的变化量文本，如 +1.23 GB / −456.10 MB。</summary>
    public string DeltaText { get; set; } = "";
    public long Delta { get; set; }
    /// <summary>grew 涨了 / shrank 缩了 / added 新增（文件口径为新上榜） / removed 消失了。</summary>
    public string Kind { get; set; } = "";
}

public sealed class CompareDto
{
    /// <summary>本次分析的快照是否存成功（失败时整块对比区不出现，不拖累分析）。</summary>
    public bool HasCurrent { get; set; }
    /// <summary>有没有上一份可对比的快照；false 且 HasCurrent 为 true ＝ 第一次存，下次起可对比。</summary>
    public bool HasPrev { get; set; }
    public string OldTimeText { get; set; } = "";
    public string NewTimeText { get; set; } = "";
    /// <summary>两次扫描路线不同时的人话注记；相同为空串。</summary>
    public string RouteNote { get; set; } = "";
    /// <summary>有变化的目录/文件总数（列表本身截断到前 40 条，计数是全量）。</summary>
    public int DirTotal { get; set; }
    public int FileTotal { get; set; }
    public List<CompareEntryDto> Dirs { get; set; } = new();
    public List<CompareEntryDto> Files { get; set; } = new();
}

/// <summary>残留分布一行（v0.3.6）：某目录下已删文件的数量与已知大小合计。</summary>
public sealed class ResidueDirDto
{
    public string Path { get; set; } = "";
    public int FileCount { get; set; }
    public string SizeText { get; set; } = "";
}

/// <summary>
/// 残留全景数据（v0.3.6）：整盘 MFT 路线才有 HasData；其余路线整节不出现。
/// 纯只读统计——这个 DTO 里没有任何可执行动作的字段，界面也不提供入口。
/// </summary>
public sealed class ResidueDto
{
    public bool HasData { get; set; }
    public int TotalEntries { get; set; }
    public int FileCount { get; set; }
    public int DirCount { get; set; }
    /// <summary>已知大小合计的格式化文本（未知大小的文件不在内，单独报数）。</summary>
    public string KnownSizeText { get; set; } = "";
    public int UnknownSizeCount { get; set; }
    public List<ResidueDirDto> Dirs { get; set; } = new();
}

// ---------- 空间对账单（v0.3.8，B1） ----------

public sealed class LedgerLineDto
{
    /// <summary>dir/otherDirs/svi/hiberfil/pagefile/swapfile/rootOther/deletedRef。</summary>
    public string Kind { get; set; } = "";
    public string Label { get; set; } = "";
    public long Bytes { get; set; }
    public string SizeText { get; set; } = "";
    public string What { get; set; } = "";
    public string Verdict { get; set; } = "";
    public bool IsReference { get; set; }
}

/// <summary>
/// 空间对账单：组装在引擎 LedgerLogic，这里只承载数字与文案。HasData=false
/// 表示没有分析结果可对账，前端整节不出现。差额结论只在读到盘容量时给。
/// </summary>
public sealed class LedgerDto
{
    public bool HasData { get; set; }
    public bool HasCapacity { get; set; }
    public string DriveText { get; set; } = "";
    public string CapacityText { get; set; } = "";
    public string UsedText { get; set; } = "";
    public string FreeText { get; set; } = "";
    public string ExplainedText { get; set; } = "";
    public string DiffText { get; set; } = "";
    /// <summary>balanced 对得上 / minor 差额不大 / large 差额偏大 / unknown 没读到容量。</summary>
    public string DiffVerdict { get; set; } = "unknown";
    public string DiffNote { get; set; } = "";
    public List<LedgerLineDto> Lines { get; set; } = new();
}

// ---------- 回涨榜（v0.3.8，B2） ----------

public sealed class RegrowthItemDto
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string DeltaText { get; set; } = "";
    public long Delta { get; set; }
    /// <summary>原因键（hibernate/update/shadow/chat/cache/recording/transit/other）。</summary>
    public string Cause { get; set; } = "";
    public string CauseLabel { get; set; } = "";
    public string Advice { get; set; } = "";
}

public sealed class RegrowthDto
{
    /// <summary>有基线快照可比才为 true；false 时前端整节不出现（首次分析）。</summary>
    public bool HasData { get; set; }
    /// <summary>基线口径：与上次分析对比 / 上次清理之后。</summary>
    public string BaselineText { get; set; } = "";
    public string OldTimeText { get; set; } = "";
    public string NewTimeText { get; set; } = "";
    public string TotalGrewText { get; set; } = "";
    /// <summary>基线区间内有过清理时，当时释放量的文本；没有为空。</summary>
    public string FreedText { get; set; } = "";
    /// <summary>口径提示（F15，v0.3.8.1）：两份快照统计口径不同时给一句「仅供参考」；同口径为空。</summary>
    public string Note { get; set; } = "";
    public bool HibernateRestored { get; set; }
    public List<RegrowthItemDto> Items { get; set; } = new();
}

// ---------- 下载文件夹盘点（v0.3.28.3，竞品吸收 A2） ----------

/// <summary>盘点里的一个文件（只承载展示字段，没有任何可执行动作的字段）。</summary>
public sealed class DownloadsFileDto
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>扩展名（带点、小写；前端按它向宿主 file.icons 懒取系统图标）。</summary>
    public string Ext { get; set; } = "";
    /// <summary>占位图标大类（NodeOps.FileIconKind）：真图标没取到时前端保留这个符号，不出破图。</summary>
    public string Icon { get; set; } = "";
    public long Size { get; set; }
    public string SizeText { get; set; } = "";
    public string DateText { get; set; } = "";
}

/// <summary>一组（类型 × 年龄）：总数、总大小与 Top 大文件。</summary>
public sealed class DownloadsGroupDto
{
    /// <summary>documents/images/videos/audio/archives/installers/other。</summary>
    public string Kind { get; set; } = "";
    public string KindLabel { get; set; } = "";
    /// <summary>recent/months/halfYear。</summary>
    public string Band { get; set; } = "";
    public string BandLabel { get; set; } = "";
    public int Count { get; set; }
    public long Size { get; set; }
    public string SizeText { get; set; } = "";
    public List<DownloadsFileDto> TopFiles { get; set; } = new();
}

/// <summary>
/// 下载文件夹盘点数据：分组统计在引擎 DownloadsCensus，这里只承载数字与
/// 文案。HasData=false 表示下载目录读不到/是空的，前端整节不出现。
/// 纯只读盘点——这个 DTO 里没有任何删除/清理动作字段，界面也不给入口；
/// 要处理仍走既有用户文件区流程（问 AI 讲解→按次解锁→极.后悔箱）。
/// </summary>
public sealed class DownloadsDto
{
    public bool HasData { get; set; }
    /// <summary>下载目录的实际路径（按系统已知文件夹登记，用户挪过盘也跟得上）。</summary>
    public string Path { get; set; } = "";
    /// <summary>数据来源：tree＝复用本次分析结果；walk＝单独遍历下载文件夹（同一套遍历通道）。</summary>
    public string Source { get; set; } = "";
    public int TotalFiles { get; set; }
    public string TotalSizeText { get; set; } = "";
    public List<DownloadsGroupDto> Groups { get; set; } = new();
    /// <summary>老安装包（安装包 × 半年以上）明细，是分组里那一组的展开，不是第二份清单。</summary>
    public int OldInstallerCount { get; set; }
    public string OldInstallerSizeText { get; set; } = "";
    public List<DownloadsFileDto> OldInstallers { get; set; } = new();
    /// <summary>与首页「被遗忘的压缩包」同口径（单个 ≥200 MB、≥180 天）的文件在本目录的合计。</summary>
    public int ForgottenCount { get; set; }
    public string ForgottenSizeText { get; set; } = "";
}

// ---------- 删不掉会诊（v0.3.8，B4） ----------

public sealed class ClinicDto
{
    public string Path { get; set; } = "";
    /// <summary>notFound/notLocked/app/explorer/service/owner/unknown。</summary>
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    public string Explanation { get; set; } = "";
    public List<string> Steps { get; set; } = new();
    public bool CanTryQuarantine { get; set; }
    /// <summary>查到的占用进程名（去重，最多 5 个），前端列出来给用户看。</summary>
    public List<string> Lockers { get; set; } = new();
}

/// <summary>浏览器 File System 无名占用的身份卡（v0.3.16.0）：全部文案由
/// 宿主按当前语言现拼（与 AnalysisSession.BrowserIdentityLines 同口径），
/// 前端只渲染、不判断。注意：没有、也永远不会有删除相关的字段/动作。</summary>
public sealed class BrowserIdentityDto
{
    public bool Found { get; set; }
    public string Browser { get; set; } = "";
    public string Profile { get; set; } = "";
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public string SizeText { get; set; } = "";
    public string LastWriteText { get; set; } = "";
    public string FormatText { get; set; } = "";
    public string? ZipFirstEntry { get; set; }
    public List<string> Origins { get; set; } = new();
    public string FileSystemTotalText { get; set; } = "";
    public string Cause { get; set; } = "";
    public string Guidance { get; set; } = "";
}

public sealed class TreemapItemDto
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public long Size { get; set; }
    public string SizeText { get; set; } = "";
    public double Pct { get; set; }
    public string Color { get; set; } = "#a9a9a9";
    public bool IsDir { get; set; }
    public bool IsAggregate { get; set; }
    public bool Selected { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }
}
