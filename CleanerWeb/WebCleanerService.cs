using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using CleanerEngine;
using Microsoft.Win32;

namespace CleanerWeb;

public static class WebCleanerService
{
    /// <summary>
    /// 隔离区操作互斥（A9，v0.3.23.0）：清理前淘汰（EnforceQuarantineCap）
    /// 与隔离区页的还原/彻底删除共用一把——旧版三者无互斥，还原正往回
    /// 搬的批次能被淘汰/彻底删除从脚下抽走。信号量不可重入：持锁者不许
    /// 在锁内再调会取同一把锁的方法（EnforceQuarantineCap 只删批次、
    /// 不回调桥接层，满足此约束）。
    /// </summary>
    public static readonly SemaphoreSlim QuarantineOpsMutex = new(1, 1);

    /// <summary>专清整批分流预判结果（A8）：直删与否＋判定三量，供执行
    /// 与过锁预判同口径复用。</summary>
    public sealed record BatchForecast(bool DirectDelete, long BatchBytes, long CapBytes, long UsedBytes);

    /// <summary>
    /// 专清整批分流的唯一预判点：整批字节（可隔离项合计）vs 隔离区可用
    /// 额（上限 − 当前存量），核心判定在引擎 DecideBatchDisposal。
    /// CleanAsync 执行与 Bridge 的 A3 过锁预判都只许调这里——预判说直
    /// 删、执行就直删，不许两处各算各的漂移。非专清恒 false。
    /// </summary>
    public static BatchForecast ForecastChatBatch(List<ItemScanResult> selected, bool chatScope)
    {
        long capBytes = (long)(WebState.Settings.QuarantineCapGB * 1024d * 1024 * 1024);
        long batchBytes = selected.Where(s => !s.Rule.NoQuarantine && s.Rule.Tier != Tier.Three).Sum(s => s.TotalSize);
        long usedBytes = WebState.Quarantine.TotalQuarantinedBytes();
        bool direct = chatScope
            && SpecialJudges.DecideBatchDisposal(batchBytes, capBytes, usedBytes) == SpecialJudges.BatchDisposal.DirectDelete;
        return new BatchForecast(direct, batchBytes, capBytes, usedBytes);
    }

    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static void RelaunchAsAdmin()
    {
        var exe = Environment.ProcessPath!;
        // 带 /elevated 让新进程知道自己是提权重启拉起的（Program 据此置 LaunchedElevated、
        // 前端给「已以管理员身份启动」提示）；v0.2.0.4 前没传这个参数，提示从未触发过。
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas", Arguments = "/elevated" });
    }

    // ---------------- 扫描 ----------------

    /// <summary>
    /// 首页全量扫描（v0.3.19.0 起真切割）：规则集在扫描层就排除 QQ/微信
    /// 专清族——不扫、不计数、不进 LastScan，首页可清理总量天然不含它们，
    /// 不是呈现层藏卡片。专清族只由 ChatScanAsync 在专清页里扫。
    /// </summary>
    public static async Task<List<ItemScanResult>> ScanAllAsync(CancellationToken ct, IProgress<string>? progress = null)
        => await ScanSetAsync(chat: false, ct, progress);

    /// <summary>
    /// QQ/微信专清页的单独扫描（v0.3.19.0）：只扫专清族 15 条，结果只落
    /// LastChatScan、只在专清页呈现；历史里单记一笔，标明来自专清页。
    /// </summary>
    public static async Task<List<ItemScanResult>> ChatScanAsync(CancellationToken ct, IProgress<string>? progress = null)
        => await ScanSetAsync(chat: true, ct, progress);

    /// <summary>按族过滤的扫描核心：全量与专清共用同一口径（根族并集下发、
    /// ScanOneItem 分发、运行守卫计数、历史落账），只差收哪一族与账面措辞。
    /// 进度带真实百分比（v0.3.19.1）：口径＝扫描单元完成度——每条规则的
    /// 每个目标算一个单元（Special 报告项整体算一个），分母开扫前已知、
    /// 零额外遍历；80 万文件量级不预数文件总数（那等于把整棵树白走一
    /// 遍）。单元内靠引擎 tick 的已发现文件数让数字保持流动。首页与专清
    /// 共用本核心，百分比口径天然一致。
    /// v0.3.24.0 提速：①规则级并行（并行度＝逻辑核数，用户口径「效率
    /// 拉满」不封顶）——每条规则独立 Scanner、结果按原序回填，进度改由
    /// ScanProgressAggregator 把各规则的增量汇总成同一口径的全局百分比；
    /// ②MFT 卷索引：每卷在本次扫描内只读一次 $MFT（ScanIndexCache）；
    /// ③收尾写一行阶段日志（范围/文件总数/耗时/路线），是提速验收的
    /// 计量基础。v0.3.25.0 改混合路线：遍历先行、单目标越阈值（文件数
    /// 或耗时，阈值在引擎 Scanner）才升级建索引——.24 真机实测首页
    /// 237 项仅 2,753 个文件却因两卷整卷建索引耗 24.9 s，成本全在建
    /// 表、与目标大小无关；小目标自此全程遍历不惊动索引，大目标（专
    /// 清账号目录）自动升级、速度不回退，升级事件逐条写明细日志。
    /// v0.3.26.0 修：升级阈值的计数改整棵目标树累计——.25 的检查打点
    /// 挂在单个目录节点上，群图片那种「数千个小子目录」的树永不达阈、
    /// 整树硬遍历（真机专清 140.9 s 对 .24 的 32.2 s），累计口径下走
    /// 几秒即升级（判定在引擎 Scanner 的 TargetBudget）。</summary>
    private static async Task<List<ItemScanResult>> ScanSetAsync(bool chat, CancellationToken ct, IProgress<string>? progress = null)
    {
        return await Task.Run(() =>
        {
            // 根族共享（v0.3.17.1）：按全族并集下发——只给一条 QQ 规则
            // 加过的替代根，同锚的其余规则扫描时同样生效。替代根只是
            // 叠加：引擎 ScanTarget 恒先扫规则自带的默认目标对，零替代根
            // 时默认位置（C 盘文档目录）照常命中（自测第 27 节钉死）。
            var extraRoots = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in WebState.Rules)
            {
                var union = ExtraRootSharing.UnionRoots(r.Id);
                if (union.Count > 0) extraRoots[r.Id] = union;
            }
            var running = Scanner.CurrentProcessNames();
            var setRules = WebState.Rules.Where(r => ChatDataFamily.IsFamily(r.Id) == chat).ToList();
            int totalUnits = setRules.Sum(r => Math.Max(1, r.Targets.Count));
            var indexCache = new ScanIndexCache();
            var agg = new ScanProgressAggregator(progress, totalUnits);
            var scanners = new Scanner?[setRules.Count];
            var resultsArr = new ItemScanResult?[setRules.Count];
            var sw = Stopwatch.StartNew();
            Parallel.ForEach(
                Enumerable.Range(0, setRules.Count),
                new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = ct },
                i =>
                {
                    var rawRule = setRules[i];
                    int ruleUnits = Math.Max(1, rawRule.Targets.Count);
                    var units = new ScanUnitProgress(agg, ruleUnits, rawRule.Name);
                    // PathSafety 每规则一份：并行下不共享可变状态（8.3 展开
                    // 等内部缓存是否线程安全不赌），构造开销可忽略。
                    var scanner = new Scanner(new PathSafety(), runningProcesses: running, extraRoots: extraRoots, tick: units.Tick, indexProvider: indexCache);
                    scanners[i] = scanner;
                    var item = ScanOneItem(rawRule, scanner, ct, progress, units);
                    resultsArr[i] = item;
                    units.Complete(item.Files.Count);
                });
            sw.Stop();
            var results = resultsArr.Select(r => r!).ToList();
            // 扫描耗时入日志（v0.3.24.0 新增）：范围、文件总数、耗时、
            // 实际走的路线（哪卷 MFT、哪卷遍历），真机前后对比的计量基础。
            var idxVols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var travVols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in scanners)
            {
                if (s == null) continue;
                idxVols.UnionWith(s.IndexVolumesUsed);
                travVols.UnionWith(s.TraversalVolumesUsed);
            }
            string route;
            if (idxVols.Count > 0 && travVols.Count > 0)
                route = $"MFT（{string.Join("、", idxVols.OrderBy(v => v))}）＋遍历（{string.Join("、", travVols.OrderBy(v => v))}）";
            else if (idxVols.Count > 0)
                route = $"MFT（{string.Join("、", idxVols.OrderBy(v => v))}）";
            else route = "遍历";
            long totalFiles = results.Sum(r => (long)r.Files.Count);
            // 混合路线升级明细（v0.3.25.0；v0.3.26.0 起触发值是整棵
            // 目标树的累计口径）：哪个目标的遍历越线改走 MFT，逐条
            // 留底——真机判读「为什么这卷建了索引」有据可查；汇总行
            // 带升级目标数，与 .24 的耗时行同行可比。
            var escalations = scanners.Where(s => s != null).SelectMany(s => s!.Escalations).ToList();
            foreach (var e in escalations)
                StartupLog.Stage($"[扫描] 目标升级 MFT：规则 {e.RuleId} 目录 {e.Dir}（本目标累计枚举 {e.Visited:N0} 个文件、累计 {e.ElapsedMs} ms 达阈值）");
            StartupLog.Stage($"[扫描] {(chat ? "专清" : "首页")}扫描完成：{results.Count} 项，文件 {totalFiles:N0} 个，耗时 {sw.ElapsedMilliseconds} ms，路线 {route}"
                             + (escalations.Count > 0 ? $"，升级 MFT 目标 {escalations.Count} 个" : ""));
            // 计数口径（v0.2.0.4 立、v0.3.17.0 改）：看删分离后扫描不再跳过任何
            // 项——对应程序正在运行的项单独计数，口径是「清理时若仍在运行将
            // 跳过」，不再是旧的「扫描时已被跳过」（卡面口径在 CardCatalog 对齐）。
            int guardedCount = results.Count(r => CardCatalog.IsProcessSkipped(r, out _));
            WebState.History.Append(new HistoryStore.Record
            {
                TimeUtc = DateTime.UtcNow,
                Kind = "scan",
                Summary = (chat ? "QQ/微信专清扫描完成：" : "扫描完成：")
                          + $"{results.Count} 项，可清理 {Format.Bytes(results.Where(r => r.Rule.Tier != Tier.Three).Sum(r => r.TotalSize))}"
                          + (guardedCount > 0 ? $"；{guardedCount} 项对应程序正在运行，清理时将跳过" : ""),
                Bytes = results.Where(r => r.Rule.Tier != Tier.Three).Sum(r => r.TotalSize)
            });
            return results;
        }, ct);
    }

    /// <summary>
    /// 扫单条规则（v0.3.18.0 从 ScanAllAsync 抽出，全量扫描与单项重扫共用
    /// 同一口径：年龄覆盖、Special 分发、失败兜底、wu.download 后处理都在
    /// 这里，不许两处各写一份漂移）。
    /// </summary>
    /// <summary>并行扫描的进度聚合（v0.3.24.0）：各规则的 tick 只报增量，
    /// 聚合器累加成全局——百分比仍是 v0.3.19.1 的单元完成度口径（已完成
    /// 单元＋在飞规则的单元内分数）/总单元，文件数仍是实测累计。锁只护
    /// 两个计数器，Report 在锁外调，不拖慢扫描线程。</summary>
    private sealed class ScanProgressAggregator
    {
        private readonly IProgress<string>? _progress;
        private readonly int _totalUnits;
        private readonly object _lock = new();
        private double _unitsDone;
        private long _filesFound;

        public ScanProgressAggregator(IProgress<string>? progress, int totalUnits)
        {
            _progress = progress; _totalUnits = totalUnits;
        }

        public void Report(string ruleName, double addUnits, long addFiles)
        {
            if (_progress == null || _totalUnits <= 0) return;
            double pct; long files;
            lock (_lock)
            {
                _unitsDone += addUnits;
                _filesFound += addFiles;
                pct = Math.Clamp(_unitsDone / _totalUnits * 100.0, 0, 100);
                files = _filesFound;
            }
            _progress.Report($"正在扫描：{ruleName} · {pct:F0}% · 已发现 {files:N0} 个文件");
        }
    }

    /// <summary>单条规则的进度增量记账（v0.3.24.0 并行版）：把引擎 tick 的
    /// 本规则累计值（已完成目标数、已发现文件数）换算成增量喂聚合器；
    /// Complete 在规则收尾时把单元分数补满、文件数对齐到结果实数——与
    /// v0.3.19.1 顺序版「下一条规则的基数用结果 Files.Count」同口径
    /// （tick 的是 KeepNewest 裁剪前的已发现数，完成时一次校正）。</summary>
    private sealed class ScanUnitProgress
    {
        private readonly ScanProgressAggregator _agg;
        private readonly int _ruleUnits;
        private readonly string _ruleName;
        private double _lastFrac;
        private long _lastFiles;

        public ScanUnitProgress(ScanProgressAggregator agg, int ruleUnits, string ruleName)
        {
            _agg = agg; _ruleUnits = ruleUnits; _ruleName = ruleName;
        }

        public void Start() => _agg.Report(_ruleName, 0, 0);

        public void Tick(int targetsDone, int targetsTotal, long filesFound)
        {
            double frac = targetsTotal > 0 ? Math.Clamp((double)targetsDone / targetsTotal, 0, 1) : 1;
            double addUnits = (frac - _lastFrac) * _ruleUnits;
            long addFiles = filesFound - _lastFiles;
            _lastFrac = frac; _lastFiles = filesFound;
            if (addUnits != 0 || addFiles != 0) _agg.Report(_ruleName, addUnits, addFiles);
        }

        public void Complete(int finalFiles)
        {
            double addUnits = (1 - _lastFrac) * _ruleUnits;
            long addFiles = finalFiles - _lastFiles;
            _lastFrac = 1; _lastFiles = finalFiles;
            _agg.Report(_ruleName, addUnits, addFiles);
        }
    }

    /// <summary>MFT 卷索引缓存（v0.3.24.0 建、v0.3.25.0 实现 IScanIndexProvider）：
    /// 一次扫描操作内每卷只建一次（Lazy 保证并行下也只读一次 $MFT），
    /// 建失败缓存 null、本轮该卷全程遍历；下一轮扫描是新缓存、重新
    /// 尝试——瞬时失败不留永久标记。混合路线分工：Get＝建/取（只有
    /// 遍历升级时才调，整卷读 $MFT 的成本只为大目标付）；Peek＝只取
    /// 已建好的（没建返回 null、绝不触发建——首页小目标全程不惊动它）。</summary>
    private sealed class ScanIndexCache : IScanIndexProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<VolumeIndex?>> _byVolume
            = new(StringComparer.OrdinalIgnoreCase);

        public VolumeIndex? Get(string volumeRoot, CancellationToken ct)
            => _byVolume.GetOrAdd(volumeRoot, root => new Lazy<VolumeIndex?>(() => VolumeIndex.TryBuild(root, ct))).Value;

        public VolumeIndex? Peek(string volumeRoot)
        {
            if (!_byVolume.TryGetValue(volumeRoot, out var lz) || !lz.IsValueCreated) return null;
            try { return lz.Value; } catch { return null; }
        }
    }

    private static ItemScanResult ScanOneItem(CleanRule rawRule, Scanner scanner, CancellationToken ct,
                                              IProgress<string>? progress = null, ScanUnitProgress? units = null)
    {
        var rule = WebState.WithAgeOverrides(rawRule);
        if (units != null) units.Start();
        else progress?.Report($"正在扫描：{rule.Name}");
        ItemScanResult item;
        try
        {
            item = rule.Special switch
            {
                        "recyclebin" => ScanRecycleBin(rule),
                        "deliveryopt" => ScanDeliveryOpt(rule),
                        "volumecache" => ScanVolumeCache(rule),
                        "shortcuts" => ScanShortcuts(rule),
                        "uninstall-orphans" => ScanUninstallOrphans(rule, out _),
                        "app-versions" => ScanAppVersions(rule, scanner),
                        "empty-dirs" => ScanEmptyDirs(rule),
                        "big-logs" => ScanBigLogs(rule, ct),
                        "big-dumps" => ScanBigDumps(rule, ct),
                        "dell-saremediation" => ScanDellSaRemediation(rule, ct),
                        "emulator-data" => ScanEmulatorData(rule, ct),
                        "mobilesync-backup" => ScanMobileSyncBackup(rule, ct),
                        "ollama-models" => ScanOllamaModels(rule, ct),
                        "jianying-drafts" => ScanJianyingDrafts(rule, ct),
                        "wps-cloud-files" => ScanWpsCloudFiles(rule, ct),
                        "steam-gamerecordings" => ScanSteamGameRecordings(rule, ct),
                        "gamebar-captures" => ScanGameBarCaptures(rule, ct),
                        "amd-relive" => ScanAmdRelive(rule, ct),
                        "bandicam-output" => ScanBandicamOutput(rule, ct),
                        "lol-replays" => ScanLolReplays(rule, ct),
                        "lol-highlights" => ScanLolHighlights(rule, ct),
                        "big-videos" => ScanBigVideos(rule, ct),
                        "ai-model-storage" => ScanAiModelStorage(rule, ct),
                        "qianwen-report" => ScanQianwenReport(rule, ct),
                        "bcut-report" => ScanBcutReport(rule, ct),
                        "huya-report" => ScanHuyaReport(rule, ct),
                        "foxit-addon-report" => ScanFoxitAddonReport(rule, ct),
                        "nvidia-applogs-report" => ScanNvidiaAppLogs(rule, ct),
                        "crashreportclient-report" => ScanCrashReportClient(rule, ct),
                        "wegame-recordings-report" => ScanWeGameRecordings(rule, ct),
                        "wechat-radium-report" => ScanWechatRadium(rule, ct),
                        "wsl-vhdx-report" => ScanWslVhdx(rule, ct),
                        "docker-vhdx-report" => ScanDockerVhdx(rule, ct),
                        "packagecache-report" => ScanPackageCacheReport(rule, ct),
                        "discord-clips-report" => ScanDiscordClips(rule, ct),
                        "eventlogs-report" => ScanEventLogs(rule, ct),
                        "patchcache-report" => ScanPatchCacheReport(rule, ct),
                        "officectr-report" => ScanOfficeCtrReport(rule, ct),
                        "widgets-report" => ScanWidgetsReport(rule, ct),
                        "ngen-report" => ScanNgenReport(rule, ct),
                        "spotify-store-report" => ScanSpotifyStoreReport(rule, ct),
                        "kimi-updater-report" => ScanKimiUpdaterReport(rule, ct),
                        "doubao-cache-report" => ScanDoubaoCacheReport(rule, ct),
                        "doubao-hotfix-report" => ScanDoubaoHotfixReport(rule, ct),
                        "codex-cache-report" => ScanCodexCacheReport(rule, ct),
                        "wemeet-recordings-report" => ScanWemeetRecordingsReport(rule, ct),
                        "java-installcache-report" => ScanJavaInstallCacheReport(rule, ct),
                        "diagtrack-report" => ScanDiagTrackReport(rule, ct),
                        "uso-logs-report" => ScanUsoLogsReport(rule, ct),
                        "capabilityaccess-wal-report" => ScanCapabilityAccessWalReport(rule, ct),
                        "pointintime-restore-report" => ScanPointInTimeRestoreReport(rule, ct),
                        "office-filecache-report" => ScanOfficeFileCacheReport(rule, ct),
                        "sunlogin-logs-report" => ScanSunloginLogsReport(rule, ct),
                        "iqiyi-report" => ScanIqiyiReport(rule, ct),
                        "jetbrains-logs-report" => ScanJetBrainsLogsReport(rule, ct),
                        "browsermetrics-report" => ScanBrowserMetricsReport(rule, ct),
                        "chrome-ondemandmodel-report" => ScanChromeOnDemandModelReport(rule, ct),
                        "edge-ondemandmodel-report" => ScanEdgeOnDemandModelReport(rule, ct),
                        "kuwo-report" => ScanKuwoReport(rule, ct),
                        "yuanbao-report" => ScanYuanbaoReport(rule, ct),
                        "qq-group-files-report" => ScanQQGroupFilesReport(rule, ct),
                        "qq-files-report" => ScanQQFilesReport(rule, ct),
                        "qq-msgbackup-report" => ScanQQMsgBackupReport(rule, ct),
                        "qq-databases-report" => ScanQQDatabasesReport(rule, ct),
                        "qq-nt-files-report" => ScanQQNtFilesReport(rule, ct),
                        "qq-nt-voices-report" => ScanQQNtVoicesReport(rule, ct),
                        "qq-nt-emoji-report" => ScanQQNtEmojiReport(rule, ct),
                        "qq-nt-databases-report" => ScanQQNtDatabasesReport(rule, ct),
                        "qq-audio-report" => ScanQQAudioReport(rule, ct),
                        "wechat-migrate-report" => ScanWechatMigrateReport(rule, ct),
                        "wechat-backup-report" => ScanWechatBackupReport(rule, ct),
                        "codex-runtime-report" => ScanCodexRuntimeReport(rule, ct),
                        "lightroom-previews-report" => ScanLightroomPreviewsReport(rule, ct),
                        "windows-sandbox-report" => ScanWindowsSandboxReport(rule, ct),
                        "offline-videos" => ScanOfflineVideos(rule, ct),
                        "stale-downloads" => ScanStaleDownloads(rule, ct),
                        "forgotten-archives" => ScanForgottenArchives(rule, ct),
                        "project-artifacts" => ScanProjectArtifacts(rule, ct),
                        _ => scanner.ScanRule(rule, ct)
                    };
                }
                catch (Exception ex)
                {
                    item = new ItemScanResult { Rule = rule };
                    item.Warnings.Add(HumanError.Wrap(Loc.T("扫描失败", "Scan failed"), ex));
                }
                if (rule.Id == "wu.download")
                {
                    var procs = Scanner.CurrentProcessNames();
                    if (procs.Contains("TiWorker") || procs.Contains("MoUsoCoreWorker"))
                    {
                        item.DisabledReason = Loc.T("Windows Update 正在工作（系统更新组件运行中），本项已禁用，待更新空闲后可再扫",
                            "Windows Update is working (update components are running); this item is disabled — scan again when the update is idle");
                        item.Files.Clear();
                    }
                }
                return item;
    }

    /// <summary>
    /// 单项重扫（v0.3.18.0）：只扫给定规则（呈现层在给 QQ 数据根报告组
    /// 添加/删除替代根后调它，免得用户为了一条路径重扫全盘）。扫描器构造
    /// 与全量同口径（全族替代根并集），结果由调用方并回 LastScan。
    /// 不写扫描历史（那是全量扫描的账）。
    /// </summary>
    public static async Task<List<ItemScanResult>> RescanRulesAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            var safety = new PathSafety();
            var extraRoots = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in WebState.Rules)
            {
                var union = ExtraRootSharing.UnionRoots(r.Id);
                if (union.Count > 0) extraRoots[r.Id] = union;
            }
            // 单项重扫同样接 MFT 卷索引（v0.3.24.0；v0.3.25.0 同走混合
            // 路线）：加/删数据根后的自动重扫正是专清大树场景，不许只有
            // 全量扫描吃到提速；小目标则同样遍历先行、不白建索引。
            var indexCache = new ScanIndexCache();
            var scanner = new Scanner(safety, runningProcesses: Scanner.CurrentProcessNames(), extraRoots: extraRoots,
                                      indexProvider: indexCache);
            var wanted = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
            var results = new List<ItemScanResult>();
            foreach (var rawRule in WebState.Rules)
            {
                ct.ThrowIfCancellationRequested();
                if (wanted.Contains(rawRule.Id)) results.Add(ScanOneItem(rawRule, scanner, ct));
            }
            return results;
        }, ct);
    }

    /// <summary>系统盘回收站根目录。</summary>
    private static string RecycleBinRoot()
        => Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "$Recycle.Bin");

    /// <summary>
    /// 回收站物理测量：$Recycle.Bin 下全部文件的字节与计数。desktop.ini 是
    /// 资源管理器自己的配置文件、系统会重建，不计入——清扫后「归零复核」
    /// 也用同一口径，不然永远剩一个 ini 显示没清干净。
    /// </summary>
    private static (long Bytes, int Count) MeasureRecycleBin(string root)
    {
        long size = 0; int count = 0;
        try
        {
            if (Directory.Exists(root))
                foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    if (Path.GetFileName(f).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                    try { size += new FileInfo(f).Length; count++; } catch { }
                }
        }
        catch { }
        return (size, count);
    }

    private static ItemScanResult ScanRecycleBin(CleanRule rule)
    {
        var item = new ItemScanResult { Rule = rule };
        var root = RecycleBinRoot();
        var (size, count) = MeasureRecycleBin(root);
        if (count > 0 && size == 0) item.Warnings.Add(Loc.T("回收站目录无权限读取，大小可能不准", "No permission to read the Recycle Bin folder — its size may be inaccurate"));
        if (count > 0)
        {
            item.Note = Loc.T($"共 {count} 个文件（清空走系统接口，不进极.后悔箱）", $"{count} file(s) in total (emptied via the system API, bypassing the Ji Regret Box)");
            // 用一个虚拟命中承载大小显示（不参与隔离）
            item.Files.Add(new FileHit { Path = root, Size = size, LastWriteUtc = DateTime.UtcNow });
        }
        return item;
    }

    /// <summary>
    /// 回收站直清（v0.3.4）：逐个 SID 目录把内容删净——$R/$I 本体与一切残留
    /// 文件、子目录自底向上删；SID 目录本身与 desktop.ini 保留（系统结构，
    /// 删了也会重建）。这是回收站元数据损坏时微软社区的标准修法：系统接口
    /// 只认登记项，孤儿 $R（索引丢失、资源管理器看不见）只能这样清。
    /// 逐个文件吞异常（占用/权限的留给复核计数如实报告），返回扫掉的字节数。
    /// </summary>
    private static long SweepRecycleBin(string root)
    {
        long swept = 0;
        if (!Directory.Exists(root)) return 0;
        var victims = new List<string>();
        try { victims.AddRange(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)); } catch { }
        foreach (var f in victims)
        {
            if (Path.GetFileName(f).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                long len = new FileInfo(f).Length;
                File.SetAttributes(f, FileAttributes.Normal);
                File.Delete(f);
                if (!File.Exists(f)) swept += len;
            }
            catch { }
        }
        // 空子目录自底向上收掉（SID 目录本身保留）
        try
        {
            foreach (var d in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                         .OrderByDescending(x => x.Length))
            {
                try { if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
            }
        }
        catch { }
        return swept;
    }

    /// <summary>
    /// 整盘原始记录读取（与空间分析 AnalyzeAsync 同一路线口径）：NTFS＋已提权
    /// 直读 MFT，失败/未提权/非 NTFS 走目录遍历降级。不新写遍历逻辑。
    /// </summary>
    private static (List<RawEntry> Raw, string RouteNote) ReadDriveEntries(string driveRoot, CancellationToken ct)
    {
        // 与 AnalyzeAsync 同口径（v0.3.7.7）：格式读不到不许炸整项扫描，
        // 按未知格式走遍历降级；MFT 读取带取消令牌，取消不许伪装成失败。
        string fs = "";
        try { fs = new DriveInfo(driveRoot).DriveFormat; }
        catch (Exception ex) { StartupLog.LogException($"[设备] 全盘兜底扫描读不到 {driveRoot} 的分区格式，按未知格式走目录遍历", ex); }
        if (string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase) && IsElevated())
        {
            try
            {
                var stats = new MftScanStats();
                var raw = NtfsMftVolumeReader.ReadDrive(driveRoot, stats, ct);
                return (raw, Loc.T("直读 NTFS MFT", "direct NTFS MFT read"));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                return (DirectoryWalker.Walk(driveRoot, GetClusterSize(driveRoot), ct),
                    Loc.T($"目录遍历（MFT 读取失败：{HumanError.Sanitize(ex.Message, "已改走目录遍历")}）", $"folder walk (MFT read failed: {HumanError.Sanitize(ex.Message, "fell back to folder walk")})"));
            }
        }
        return (DirectoryWalker.Walk(driveRoot, GetClusterSize(driveRoot), ct),
            fs == ""
                ? Loc.T("目录遍历（读不到该盘的分区格式，设备可能未就绪）", "folder walk (the drive's file system could not be read — the device may not be ready)")
                : string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase)
                    ? Loc.T("目录遍历（MFT 需管理员权限，当前未提权，个别受保护目录可能扫不到）", "folder walk (MFT reads need administrator rights — not elevated, so some protected folders may be missed)")
                    : Loc.T($"目录遍历（分区格式 {fs}，非 NTFS）", $"folder walk (file system {fs}, not NTFS)"));
    }

    /// <summary>
    /// 异常膨胀的日志文件（v0.3.5.1）：系统盘全盘按大小兜底——失控日志没有
    /// 固定目录，按路径的规则网不住，只能借全盘记录（MFT/遍历）按名+大小筛。
    /// 判定全在引擎（SpecialJudges.SelectOversizedLogs，含黑名单）；这里只做
    /// IO 侧复核：MFT 原始记录的属性串不含 reparse 标记，命中文件逐个用
    /// Scanner.IsReparse 复查，链接文件不跟随、不收。
    /// </summary>
    private static ItemScanResult ScanBigLogs(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var driveRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var (raw, routeNote) = ReadDriveEntries(driveRoot, ct);
        var (hits, blacklisted) = SpecialJudges.SelectOversizedLogs(raw);
        int reparse = 0;
        foreach (var h in hits)
        {
            if (Scanner.IsReparse(h.FullPath)) { reparse++; continue; }
            item.Files.Add(new FileHit { Path = h.FullPath, Size = h.Size, LastWriteUtc = h.LastWriteUtc });
        }
        item.Skips.Blacklisted += blacklisted;
        item.Skips.ReparseSkipped += reparse;
        item.Warnings.Add(Loc.T($"扫描路线：{routeNote}；范围为系统盘全盘，只收单个 ≥ 1 GB 的日志文件", $"Scan route: {routeNote}; covers the whole system drive, single log files ≥ 1 GB only"));
        if (item.Files.Count > 0)
            item.Note = Loc.T("清理时按大小分流：装得进极.后悔箱的进极.后悔箱，装不下的直接删除、不可恢复（单独确认里会逐个列明）。", "Cleanup splits by size: files that fit go to Ji Regret Box; files that do not are deleted directly and cannot be recovered (each is listed in the separate confirmation).");
        return item;
    }

    /// <summary>
    /// 异常膨胀的转储文件（v0.3.7，膨胀日志的姊妹项）：同样借全盘记录按
    /// 名+大小兜底，边界由引擎 SelectOversizedDumps 先行排除——系统转储
    /// 位置（MEMORY.DMP/Minidump/LiveKernelReports，sys.dumps 管）与通用
    /// 崩溃目录（CrashDumps 与 WER 树，app.crash 管）不重复收，只兜底散落
    /// 在其他位置的 ≥512 MB .dmp。命中复核口径与 ScanBigLogs 一致。
    /// </summary>
    private static ItemScanResult ScanBigDumps(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var driveRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var (raw, routeNote) = ReadDriveEntries(driveRoot, ct);
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var systemFiles = new[] { Path.Combine(winDir, "MEMORY.DMP") };
        var systemDirs = new[]
        {
            Path.Combine(winDir, "Minidump"),
            Path.Combine(winDir, "LiveKernelReports"),
            Path.Combine(localApp, "CrashDumps"),
            Path.Combine(programData, @"Microsoft\Windows\WER"),
            Path.Combine(localApp, @"Microsoft\Windows\WER"),
        };
        var (hits, blacklisted, systemExcluded) = SpecialJudges.SelectOversizedDumps(raw, systemFiles, systemDirs);
        int reparse = 0;
        foreach (var h in hits)
        {
            if (Scanner.IsReparse(h.FullPath)) { reparse++; continue; }
            item.Files.Add(new FileHit { Path = h.FullPath, Size = h.Size, LastWriteUtc = h.LastWriteUtc });
        }
        item.Skips.Blacklisted += blacklisted;
        item.Skips.ReparseSkipped += reparse;
        item.Warnings.Add(Loc.T($"扫描路线：{routeNote}；范围为系统盘全盘，只收单个 ≥ 512 MB 的 .dmp 转储；系统转储与通用崩溃目录已排除（{systemExcluded} 个归「内存转储文件」「崩溃与错误报告」两项管）", $"Scan route: {routeNote}; covers the whole system drive, single .dmp files ≥ 512 MB only; system dumps and common crash folders are excluded ({systemExcluded} belong to the Memory dumps / Crash reports items)"));
        if (item.Files.Count > 0)
            item.Note = Loc.T("清理时按大小分流：装得进极.后悔箱的进极.后悔箱，装不下的直接删除、不可恢复（单独确认里会逐个列明）。", "Cleanup splits by size: files that fit go to Ji Regret Box; files that do not are deleted directly and cannot be recovered (each is listed in the separate confirmation).");
        return item;
    }

    /// <summary>量一个目录树的实际字节（遍历口径，跳过无权限与链接，不跟随）。</summary>
    private static long MeasureDirBytes(string dir, CancellationToken ct)
    {
        var root = Path.GetPathRoot(dir) ?? @"C:\";
        return DirectoryWalker.Walk(dir, GetClusterSize(root), ct)
            .Where(e => !e.IsDir).Sum(e => e.Size);
    }

    /// <summary>
    /// Dell SARemediation 只报告（v0.3.7，三档）：量 %ProgramData%\Dell 下
    /// SARemediation 本体与 SARemediation_old_* 变体的大小，进 ReportBytes
    /// 纯展示口径——不给 Files、不给删除入口，处置指路官方关法（关掉
    /// SupportAssist 的「系统修复」后它自己清）。
    /// </summary>
    private static ItemScanResult ScanDellSaRemediation(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var dellDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Dell");
        if (!Directory.Exists(dellDir)) return item;
        long total = 0;
        List<string> subs;
        try { subs = Directory.EnumerateDirectories(dellDir).ToList(); }
        catch { return item; }
        foreach (var sub in subs)
        {
            if (!SpecialJudges.IsSaRemediationDirName(Path.GetFileName(sub))) continue;
            long bytes = MeasureDirBytes(sub, ct);
            if (bytes <= 0) continue;
            total += bytes;
            item.ReportLines.Add($"{sub}｜{Format.Bytes(bytes)}");
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("这是戴尔 SupportAssist「系统修复」的快照（和系统还原点一个性质）。极清只报大小、不提供删除：打开 Dell SupportAssist → 设置 → 关掉「系统修复」，它会自己把快照清掉。", "These are Dell SupportAssist System Repair snapshots (same nature as restore points). JiQing only reports the size: open Dell SupportAssist → Settings → turn off System Repair and it clears the snapshots itself.");
        }
        return item;
    }

    /// <summary>
    /// 安卓模拟器数据只报告（v0.3.7，三档）：候选来自固定数据目录与注册表
    /// 卸载条目的安装位置，收敛判定在引擎 SelectEmulatorDataDirs（vms 优先、
    /// 去重、防父子重复计）。量的全是虚拟磁盘镜像这类命根子数据——只进
    /// ReportBytes 展示，永远不给删除入口。
    /// </summary>
    private static ItemScanResult ScanEmulatorData(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new List<SpecialJudges.EmulatorCandidate>
        {
            new() { Label = "雷电模拟器", DataDir = @"C:\LDPlayer\LDPlayer9", PreferVmsSubdir = true },
            new() { Label = "雷电模拟器", DataDir = @"C:\LDPlayer\LDPlayer4.0", PreferVmsSubdir = true },
            new() { Label = "MuMu 模拟器", DataDir = Path.Combine(pf, @"Netease\MuMuPlayer-12.0"), PreferVmsSubdir = true },
            new() { Label = "MuMu 模拟器", DataDir = Path.Combine(pf, @"Netease\MuMu Player 12"), PreferVmsSubdir = true },
            new() { Label = "夜神模拟器", DataDir = Path.Combine(localApp, "Nox"), PreferVmsSubdir = false },
            new() { Label = "蓝叠模拟器（BlueStacks）", DataDir = Path.Combine(programData, "BlueStacks_nxt"), PreferVmsSubdir = false },
            new() { Label = "蓝叠模拟器（BlueStacks）", DataDir = Path.Combine(programData, "BlueStacks"), PreferVmsSubdir = false },
        };
        // 注册表卸载条目补非默认安装位置（只读注册表，与残留识别同一口径）
        foreach (var e in ReadUninstallEntries())
        {
            string? label = null;
            bool preferVms = false;
            if (e.DisplayName.Contains("雷电") || e.DisplayName.Contains("LDPlayer", StringComparison.OrdinalIgnoreCase))
            { label = "雷电模拟器"; preferVms = true; }
            else if (e.DisplayName.Contains("MuMu", StringComparison.OrdinalIgnoreCase))
            { label = "MuMu 模拟器"; preferVms = true; }
            else if (e.DisplayName.Contains("BlueStacks", StringComparison.OrdinalIgnoreCase) || e.DisplayName.Contains("蓝叠"))
            { label = "蓝叠模拟器（BlueStacks）"; preferVms = false; }
            if (label == null) continue;
            var dir = e.InstallLocation;
            if (string.IsNullOrWhiteSpace(dir))
            {
                var exe = SpecialJudges.ExtractExePath(e.UninstallString);
                dir = exe != null ? Path.GetDirectoryName(exe) ?? "" : "";
            }
            if (!string.IsNullOrWhiteSpace(dir))
                candidates.Add(new SpecialJudges.EmulatorCandidate { Label = label, DataDir = dir.Trim().Trim('"'), PreferVmsSubdir = preferVms });
        }
        var picked = SpecialJudges.SelectEmulatorDataDirs(candidates, p => Directory.Exists(p));
        long total = 0;
        foreach (var (label, dir) in picked)
        {
            long bytes = MeasureDirBytes(dir, ct);
            if (bytes <= 0) continue;
            total += bytes;
            bool isVms = dir.EndsWith(@"\vms", StringComparison.OrdinalIgnoreCase);
            item.ReportLines.Add($"{label}：{dir}｜{Format.Bytes(bytes)}（{(isVms ? "模拟器实例数据" : "数据/安装目录")}，删了等于删掉整个模拟器）");
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("这些是模拟器的命根子数据（虚拟磁盘镜像），极清只报大小、不提供删除入口。想腾空间：在模拟器里删掉不用的多开实例，或用模拟器自带的磁盘清理/迁移功能，也可以正规卸载不用的模拟器。", "These are the emulators' core data (virtual disk images). JiQing only reports the size. To free space: delete unused instances inside the emulator, use its built-in disk cleanup/migration, or uninstall emulators you no longer use.");
        }
        return item;
    }

    /// <summary>
    /// iPhone/iPad 备份只报告（v0.3.7.9，三档）：量旧版 iTunes
    /// （%AppData%\Apple Computer\MobileSync\Backup）与商店版
    /// （%USERPROFILE%\Apple\MobileSync\Backup）两处备份目录，收敛判定
    /// 在引擎 SelectReportDirs。备份是用户数据本体——只进 ReportBytes
    /// 展示，永远不给删除入口，处置指路 iTunes/Apple Devices 内删。
    /// </summary>
    private static ItemScanResult ScanMobileSyncBackup(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<(string Label, string Dir)>
        {
            ("旧版 iTunes 备份目录", Path.Combine(appData, @"Apple Computer\MobileSync\Backup")),
            ("商店版 iTunes/Apple Devices 备份目录", Path.Combine(userProfile, @"Apple\MobileSync\Backup")),
        };
        var picked = SpecialJudges.SelectReportDirs(candidates, p => Directory.Exists(p));
        long total = 0;
        foreach (var (label, dir) in picked)
        {
            long bytes = MeasureDirBytes(dir, ct);
            if (bytes <= 0) continue;
            total += bytes;
            item.ReportLines.Add($"{label}：{dir}｜{Format.Bytes(bytes)}");
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("这些是 iPhone/iPad 的整机备份，极清只报大小、不提供删除入口。想清旧备份：打开 iTunes 或 Apple Devices，在备份列表里删（能看清每份是哪台设备、什么时候的）。", "These are full iPhone/iPad device backups. JiQing only reports the size. To remove old backups: open iTunes or Apple Devices and delete them from the backup list (you can see which device and when).");
        }
        return item;
    }

    /// <summary>
    /// Ollama 本地模型只报告（v0.3.7.9，三档）：路径先读 OLLAMA_MODELS
    /// 环境变量、缺省回落 %USERPROFILE%\.ollama\models，解析口径在引擎
    /// ResolveOllamaModelsDir。模型是用户资产——只进 ReportBytes 展示，
    /// 永远不给删除入口，处置指路 ollama rm / 改 OLLAMA_MODELS 迁移。
    /// </summary>
    private static ItemScanResult ScanOllamaModels(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var envVal = Environment.GetEnvironmentVariable("OLLAMA_MODELS");
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dir = SpecialJudges.ResolveOllamaModelsDir(envVal, userProfile);
        if (dir.Length == 0 || !Directory.Exists(dir)) return item;
        long bytes = MeasureDirBytes(dir, ct);
        if (bytes <= 0) return item;
        item.ReportBytes = bytes;
        item.ReportLines.Add($"模型目录：{dir}｜{Format.Bytes(bytes)}{(string.IsNullOrWhiteSpace(envVal) ? "（默认位置）" : "（按你设的 OLLAMA_MODELS）")}");
        item.Note = Loc.T("这些是你下载到本地的大模型，极清只报大小、不提供删除入口。想删某个模型用 ollama rm <模型名>；想挪到别的盘，设环境变量 OLLAMA_MODELS 指向新位置再重启 Ollama。", "These are large models you downloaded locally. JiQing only reports the size. Remove a model with ollama rm <model name>; to move them to another drive, set the OLLAMA_MODELS environment variable to the new location and restart Ollama.");
        return item;
    }

    // ---------------- v0.3.8.5：AI 模型存储 / 离线视频定位 / 下载残件 / 项目产物 ----------------

    /// <summary>
    /// 其他 AI 模型存储只报告（v0.3.8.5，三档）：候选由引擎 AiModelDirCandidates
    /// 按各家默认落点＋环境变量合成（Jan 的数据目录由宿主从它自己的
    /// settings.json 读出），收敛与计量走 ScanReportDirs 通道。模型权重是
    /// 用户资产——只进 ReportBytes，永远不给删除入口。v0.3.14.0 补
    /// ComfyUI：候选由 ComfyUiModelDirCandidates 按卸载登记的安装位置
    /// ＋用户目录约定克隆位合成后并入同一通道。
    /// </summary>
    private static ItemScanResult ScanAiModelStorage(CleanRule rule, CancellationToken ct)
    {
        var candidates = SpecialJudges.AiModelDirCandidates(
            Environment.GetEnvironmentVariable("HF_HUB_CACHE"),
            Environment.GetEnvironmentVariable("HF_HOME"),
            Environment.GetEnvironmentVariable("MODELSCOPE_CACHE"),
            Environment.GetEnvironmentVariable("TORCH_HOME"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ReadJanDataDir());
        // ComfyUI（v0.3.14.0 补）：没有统一安装位置，候选从注册表卸载
        // 登记的安装位置＋用户目录约定克隆位来，合成在引擎纯函数里。
        var comfyLocations = new List<string>();
        foreach (var e in ReadUninstallEntries())
        {
            if (!e.DisplayName.Contains("ComfyUI", StringComparison.OrdinalIgnoreCase)) continue;
            var dir = e.InstallLocation;
            if (string.IsNullOrWhiteSpace(dir))
            {
                var exe = SpecialJudges.ExtractExePath(e.UninstallString);
                dir = exe != null ? Path.GetDirectoryName(exe) ?? "" : "";
            }
            if (!string.IsNullOrWhiteSpace(dir)) comfyLocations.Add(dir.Trim().Trim('"'));
        }
        candidates.AddRange(SpecialJudges.ComfyUiModelDirCandidates(comfyLocations,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        return ScanReportDirs(rule, candidates,
            Loc.T("这些是本地 AI 工具下载的模型权重（Hugging Face / LM Studio / GPT4All / Jan / ComfyUI / ModelScope / Whisper / PyTorch Hub），是你的资产、不是缓存——极清只报大小、不给删除入口。要清请在对应工具里删模型，或自行删除对应目录；Ollama 的模型另有单独一条。", "These are model weights downloaded by local AI tools (Hugging Face / LM Studio / GPT4All / Jan / ComfyUI / ModelScope / Whisper / PyTorch Hub) — your assets, not cache. JiQing only reports sizes. Delete models inside the tool itself, or remove the folders yourself; Ollama models have their own separate item."), ct);
    }

    // ---------------- v0.3.14.0：单源情报仅报告转正批（三档） ----------------
    // 本批 8 条路径情报均为单源——双源互证门槛是给「能删」的规则定的，
    // 仅报告才转正。全部只进 ReportBytes 展示口径：不给 Files、永不给
    // 删除入口；清理执行对三档整项跳过，是数据层之外的第二重保险。

    /// <summary>千问缓存与更新包只报告：候选由引擎 QianwenReportCandidates
    /// 合成（更新器目录＋tongyi 下点名的缓存子目录），Dawn* 子目录由宿主
    /// 枚举 tongyi 根下实际出现的再补。tongyi 根目录混登录态与对话数据，
    /// 永不进候选。</summary>
    private static ItemScanResult ScanQianwenReport(CleanRule rule, CancellationToken ct)
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = SpecialJudges.QianwenReportCandidates(roaming, local);
        var tongyi = Path.Combine(roaming, "tongyi");
        if (Directory.Exists(tongyi))
        {
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(tongyi))
                    if (SpecialJudges.IsDawnCacheDirName(Path.GetFileName(sub)))
                        candidates.Add(("千问 Dawn 缓存", sub));
            }
            catch { }
        }
        return ScanReportDirs(rule, candidates,
            Loc.T("千问（通义）的更新安装包与浏览器内核缓存。这批路径目前只有单方实测来源，极清只报大小、不提供删除入口；同一根目录里的登录状态和对话数据不在计量范围内。要清缓存请在千问自己的设置里操作。", "Qianwen's updater packages and browser-kernel caches. These paths rest on a single field report so far — JiQing only reports sizes and offers no delete entry; your sign-in state and chat data under the same root are never measured. Clear the cache from Qianwen's own settings."), ct);
    }

    /// <summary>必剪缓存只报告：%AppData%\BCUT\Cache 单目录。%LocalAppData%\
    /// BCUT 是配置与本地工程（同源实测明确标的禁区），不在候选里。</summary>
    private static ItemScanResult ScanBcutReport(CleanRule rule, CancellationToken ct)
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var candidates = new List<(string Label, string Dir)>
        {
            ("必剪缓存目录", Path.Combine(roaming, @"BCUT\Cache")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("必剪 PC 版的缓存（路径为单方实测，极清只报大小、不提供删除入口）。注意：%LocalAppData%\\BCUT 是必剪的配置与本地工程，千万别当缓存删；要清请在必剪设置里操作。", "The Bcut PC app's cache (single field report — JiQing only reports the size and offers no delete entry). Note: %LocalAppData%\\BCUT holds Bcut's settings and local projects — never treat it as cache. Clear it from Bcut's settings."), ct);
    }

    /// <summary>虎牙残留只报告：枚举 %LocalAppData% 下 huya 开头的目录
    /// （单人实测的卸载残留形态），判定在引擎 IsHuyaDirName。</summary>
    private static ItemScanResult ScanHuyaReport(CleanRule rule, CancellationToken ct)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<(string Label, string Dir)>();
        if (Directory.Exists(local))
        {
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(local))
                    if (SpecialJudges.IsHuyaDirName(Path.GetFileName(sub)))
                        candidates.Add(("虎牙直播数据目录", sub));
            }
            catch { }
        }
        return ScanReportDirs(rule, candidates,
            Loc.T("虎牙直播 PC 端的数据目录（来源为单人实测，极清只报大小、不提供删除入口）。虎牙还装着时这是它在用的数据；确认已卸载再考虑处理，或到「残留识别」里看归属。", "The Huya PC app's data folders (single field report — JiQing only reports sizes and offers no delete entry). While Huya is installed this is its live data; if you have uninstalled it, see Residue Detection for ownership before doing anything."), ct);
    }

    /// <summary>Foxit 插件安装残留只报告：Addon\Foxit PDF Editor\Install
    /// 单目录（winapp2 单源）。</summary>
    private static ItemScanResult ScanFoxitAddonReport(CleanRule rule, CancellationToken ct)
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var candidates = new List<(string Label, string Dir)>
        {
            ("Foxit 插件安装残留目录", Path.Combine(roaming, @"Foxit Software\Addon\Foxit PDF Editor\Install")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("Foxit 插件/组件安装时解压留下的安装文件，装完就没用了（路径来自 winapp2 单源，极清只报大小、不提供删除入口）。", "Installer files unpacked while Foxit add-ons and components were installed — useless once installation finished (path from winapp2 alone; JiQing only reports the size and offers no delete entry)."), ct);
    }

    /// <summary>NVIDIA App 日志与 CEF 缓存只报告：CefCache 整目录＋程序
    /// 根部的 *.log* 文件（winapp2 FileKey 口径：根部一层，不递归）。</summary>
    private static ItemScanResult ScanNvidiaAppLogs(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"NVIDIA Corporation\NVIDIA App");
        long total = 0;
        var cef = Path.Combine(root, "CefCache");
        if (Directory.Exists(cef))
        {
            long b = MeasureDirBytes(cef, ct);
            if (b > 0) { total += b; item.ReportLines.Add($"CEF 缓存：{cef}｜{Format.Bytes(b)}"); }
        }
        if (Directory.Exists(root))
        {
            long logBytes = 0; int logCount = 0;
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, "*.log*"))
                {
                    try { logBytes += new FileInfo(f).Length; logCount++; } catch { }
                }
            }
            catch { }
            if (logBytes > 0)
            {
                total += logBytes;
                item.ReportLines.Add($"日志文件：{root} 根部 *.log* 共 {logCount} 个｜{Format.Bytes(logBytes)}");
            }
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("NVIDIA App 本体的日志与内嵌浏览器缓存（路径来自 winapp2 单源，极清只报大小、不提供删除入口）。驱动更新包残留另有专条。", "The NVIDIA App's own logs and embedded-browser cache (paths from winapp2 alone; JiQing only reports sizes and offers no delete entry). Driver update packages have their own item.");
        }
        return item;
    }

    /// <summary>CrashReportClient 崩溃日志只报告：%LocalAppData%\
    /// CrashReportClient\Saved\Logs 单目录（winapp2 单源）。</summary>
    private static ItemScanResult ScanCrashReportClient(CleanRule rule, CancellationToken ct)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<(string Label, string Dir)>
        {
            ("CrashReportClient 日志目录", Path.Combine(local, @"CrashReportClient\Saved\Logs")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("虚幻引擎通用崩溃报告组件的日志（路径来自 winapp2 单源，极清只报大小、不提供删除入口）。", "Logs of Unreal Engine's shared crash-reporting component (path from winapp2 alone; JiQing only reports the size and offers no delete entry)."), ct);
    }

    /// <summary>WeGame 录制目录只报告：传闻默认落点 D:\GameVideos 单目录
    /// （单来源转述）。录像是用户成果——只报大小，处置指路 WeGame 设置。</summary>
    private static ItemScanResult ScanWeGameRecordings(CleanRule rule, CancellationToken ct)
    {
        var candidates = new List<(string Label, string Dir)>
        {
            ("WeGame 录制目录", @"D:\GameVideos"),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("WeGame 游戏录制的默认落点（单来源转述）。录像是你的成果，极清只报大小、不提供删除入口——要清请到 WeGame 的录制设置里删，或自己打开文件夹挑。", "WeGame's reported default recordings folder (single second-hand source). Recordings are your own work — JiQing only reports the size and offers no delete entry. Clear them from WeGame's recording settings, or open the folder and pick through it yourself."), ct);
    }

    /// <summary>微信 radium 只报告：枚举 %USERPROFILE%\xwechat_files 下
    /// 各账号目录的 radium 子目录（与现行微信规则同一根口径）。子目录
    /// 结构待真机核对，只量 radium 本层整体。</summary>
    private static ItemScanResult ScanWechatRadium(CleanRule rule, CancellationToken ct)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = Path.Combine(profile, "xwechat_files");
        var candidates = new List<(string Label, string Dir)>();
        if (Directory.Exists(root))
        {
            try
            {
                foreach (var acc in Directory.EnumerateDirectories(root))
                {
                    var radium = Path.Combine(acc, "radium");
                    if (Directory.Exists(radium))
                        candidates.Add(($"微信小程序运行时（{Path.GetFileName(acc)}）", radium));
                }
            }
            catch { }
        }
        return ScanReportDirs(rule, candidates,
            Loc.T("微信小程序运行时 radium 的缓存（小程序运行缓存、网页档案与代码缓存）。子目录结构尚待真机核对，极清只报大小、不提供删除入口；聊天记录不在这里。", "The WeChat mini-program runtime (radium) caches — runtime caches, web profiles and code caches. The subfolder layout still awaits a real-machine check, so JiQing only reports sizes and offers no delete entry; your chat history is not in here."), ct);
    }

    // ---------------- v0.3.15.0：大体量仅报告四件 + Discord Clips ----------------
    // 与历批仅报告规则同一红线：只进 ReportLines/ReportBytes 展示，
    // 永远不给 Files、永远没有删除入口；清理执行对三档整项跳过。

    /// <summary>WSL 发行版虚拟磁盘只报告：枚举 %LocalAppData%\Packages
    /// 各包 LocalState 下的 ext4.vhdx 文件本体计量（不是目录）。磁盘里
    /// 就是整个发行版的文件系统，删了等于删掉发行版——只报大小，
    /// 处置指路官方瘦身法（optimize-vhd / wsl --manage 稀疏）。</summary>
    private static ItemScanResult ScanWslVhdx(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var packages = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        long total = 0;
        if (Directory.Exists(packages))
        {
            List<string> pkgDirs;
            try { pkgDirs = Directory.EnumerateDirectories(packages).ToList(); }
            catch { pkgDirs = new List<string>(); }
            foreach (var pkg in pkgDirs)
            {
                ct.ThrowIfCancellationRequested();
                var vhdx = Path.Combine(pkg, @"LocalState\ext4.vhdx");
                long bytes = 0;
                try { if (File.Exists(vhdx)) bytes = new FileInfo(vhdx).Length; } catch { }
                if (bytes <= 0) continue;
                total += bytes;
                item.ReportLines.Add($"WSL 发行版磁盘（{Path.GetFileName(pkg)}）：{vhdx}｜{Format.Bytes(bytes)}");
            }
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("这些是 WSL 发行版的整个文件系统，极清只报大小、不提供删除入口——删了等于删掉整个发行版。想瘦身：先在终端里跑 wsl --shutdown，再用系统自带的 optimize-vhd 压缩磁盘文件，或用 wsl --manage 把磁盘设成稀疏模式。", "These are the entire file systems of your WSL distros. JiQing only reports sizes and offers no delete entry — deleting one deletes the whole distro. To slim them down: run wsl --shutdown first, then compact the disk file with the built-in optimize-vhd, or set the disk to sparse mode with wsl --manage.");
        }
        return item;
    }

    /// <summary>Docker 虚拟磁盘只报告：新版 wsl\disk\docker_data.vhdx
    /// 与旧版 wsl\data\ext4.vhdx 两处固定落点，文件本体计量。全部镜像、
    /// 容器与卷都在这块盘里——只报大小，处置指路 Docker 内 prune 与
    /// Docker Desktop 自带回收。</summary>
    private static ItemScanResult ScanDockerVhdx(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<(string Label, string File)>
        {
            ("Docker 虚拟磁盘（新版）", Path.Combine(local, @"Docker\wsl\disk\docker_data.vhdx")),
            ("Docker 虚拟磁盘（旧版）", Path.Combine(local, @"Docker\wsl\data\ext4.vhdx")),
        };
        long total = 0;
        foreach (var (label, file) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            long bytes = 0;
            try { if (File.Exists(file)) bytes = new FileInfo(file).Length; } catch { }
            if (bytes <= 0) continue;
            total += bytes;
            item.ReportLines.Add($"{label}：{file}｜{Format.Bytes(bytes)}");
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("这是 Docker 的全部镜像、容器与卷所在的一块虚拟磁盘，极清只报大小、不提供删除入口——删了等于清空整个 Docker。想回收：先在 Docker 里删掉不用的镜像与容器（docker system prune），再用 Docker Desktop 自带的磁盘回收功能。", "This is the single virtual disk holding all your Docker images, containers and volumes. JiQing only reports its size and offers no delete entry — deleting it wipes your whole Docker. To reclaim space: remove unused images and containers inside Docker first (docker system prune), then use Docker Desktop's own disk reclaim.");
        }
        return item;
    }

    /// <summary>安装包缓存 Package Cache 只报告：%ProgramData%\
    /// Package Cache 整根计量。删了会让相关软件修复/改装/卸载找不到
    /// 安装源——只报大小，不给删除入口（drivers.residue 收的是
    /// %ProgramData%\Intel 下的子目录，与本根不是同一处）。</summary>
    private static ItemScanResult ScanPackageCacheReport(CleanRule rule, CancellationToken ct)
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var candidates = new List<(string Label, string Dir)>
        {
            ("安装包缓存目录", Path.Combine(programData, "Package Cache")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("很多软件安装时在这里留了一份安装包。它看着像垃圾，但删了之后那些软件修复、改装或卸载时会找不到安装源——极清只报大小、不提供删除入口。想腾空间，先正规卸载不用的软件，这里的对应缓存会跟着清掉一部分。", "Many installers keep a copy of their package here. It looks like junk, but once deleted those programs can no longer find their installer source when repaired, modified or uninstalled. JiQing only reports the size and offers no delete entry. Uninstall programs you no longer use properly, and their entries here go away with them."), ct);
    }

    // v0.3.29.0：Visual Studio 安装包缓存（dev.vs.packages）升二档可删，
    // 走普通 Targets 通道，原仅报告扫描方法与 Special 同批退役——删后
    // VS 照常用、修复/改装重新下载，需管理员权限靠 NeedsAdmin 机制
    // （清理侧无权限整项跳过并计无权限跳过）。

    /// <summary>Codex 运行时只报告（v0.3.29.0，三档）：
    /// %USERPROFILE%\.cache\codex-runtimes 与 %LocalAppData%\OpenAI\Codex
    /// 整根计量。里面是 Git/Node/Python 等工具链本体、不是普通缓存，
    /// 只报大小；与 app.codex.cache、dev.codex.cache.report（网页缓存与
    /// 日志）不重叠。</summary>
    private static ItemScanResult ScanCodexRuntimeReport(CleanRule rule, CancellationToken ct)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<(string Label, string Dir)>();
        if (profile.Length > 0)
            candidates.Add((Loc.T("Codex 运行时目录（.cache）", "Codex runtime folder (.cache)"), Path.Combine(profile, @".cache\codex-runtimes")));
        if (local.Length > 0)
            candidates.Add((Loc.T("Codex 运行时目录（OpenAI）", "Codex runtime folder (OpenAI)"), Path.Combine(local, @"OpenAI\Codex")));
        return ScanReportDirs(rule, candidates,
            Loc.T("这是 Codex 下载到本机的运行时工具链（Git、Node、Python 等一整套工具本体），不是普通缓存。极清只报大小、不提供删除入口——删了下次要用时要整套重新下载。Codex 的网页缓存与日志在另外两条缓存条目里，与这里不重叠。", "This is the runtime toolchain Codex downloaded locally (a full set of tools such as Git, Node and Python), not ordinary cache. JiQing only reports the size and offers no delete entry — deleting it means downloading the whole set again next time it is needed. Codex's web cache and logs live in the two separate cache items and do not overlap with this."), ct);
    }

    /// <summary>Lightroom 预览缓存只报告（v0.3.29.0，三档）：枚举
    /// 「图片」文件夹（SpecialFolder.MyPictures，跟随库重定向）下
    /// Lightroom 子目录里的 *Previews.lrdata 目录计量（直属一层＋再
    /// 下一层，防目录建在子文件夹里）。*Smart Previews.lrdata 是离线
    /// 编辑副本、绝不统计；同目录的 .lrcat 目录文件更不碰。链接目录
    /// 不跟随。只统计默认位置，目录迁走的扫不到——文案如实说明。</summary>
    private static ItemScanResult ScanLightroomPreviewsReport(CleanRule rule, CancellationToken ct)
    {
        var candidates = new List<(string Label, string Dir)>();
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (pictures.Length > 0)
        {
            var lightroom = Path.Combine(pictures, "Lightroom");
            void Collect(string parent)
            {
                List<string> subs;
                try { subs = Directory.EnumerateDirectories(parent).ToList(); } catch { return; }
                foreach (var sub in subs)
                {
                    var name = Path.GetFileName(sub);
                    if (!name.EndsWith("Previews.lrdata", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.EndsWith("Smart Previews.lrdata", StringComparison.OrdinalIgnoreCase)) continue;
                    if (Scanner.IsReparse(sub)) continue;
                    candidates.Add((Loc.T($"Lightroom 预览缓存（{name}）", $"Lightroom preview cache ({name})"), sub));
                }
            }
            if (Directory.Exists(lightroom) && !Scanner.IsReparse(lightroom))
            {
                Collect(lightroom);
                List<string> level1;
                try { level1 = Directory.EnumerateDirectories(lightroom).ToList(); } catch { level1 = new List<string>(); }
                foreach (var sub in level1)
                {
                    if (Scanner.IsReparse(sub)) continue;
                    if (Path.GetFileName(sub).EndsWith(".lrdata", StringComparison.OrdinalIgnoreCase)) continue;
                    Collect(sub);
                }
            }
        }
        return ScanReportDirs(rule, candidates,
            Loc.T("这是 Lightroom 的预览缓存，和照片目录放在一起，旁边就是装着全部编辑的目录文件——极清只报大小、不提供删除入口。想清：在 Lightroom 里用「图库 → 预览 → 放弃 1:1 预览」，或在目录设置里调预览的保留策略、把目录挪到别的盘。只统计「图片」文件夹下的默认位置，目录迁走的扫不到；目录文件与智能预览不在统计内。", "This is Lightroom's preview cache, sitting next to your photo catalog and the catalog file holding all your edits — JiQing only reports the size and offers no delete entry. To clear it: use Library → Previews → Discard 1:1 Previews inside Lightroom, or adjust preview retention in Catalog Settings, or move the catalog to another drive. Only the default location under Pictures is counted; a moved catalog is not found, and the catalog file and Smart Previews are never counted."), ct);
    }

    /// <summary>Windows 沙盒容器层只报告（v0.3.29.0，三档）：
    /// %ProgramData%\Microsoft\Windows\Containers 整根计量。微软警告
    /// 不可手删——绝不给删除入口，只报大小并指路关沙盒功能/DISM 回收。</summary>
    private static ItemScanResult ScanWindowsSandboxReport(CleanRule rule, CancellationToken ct)
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var candidates = new List<(string Label, string Dir)>
        {
            (Loc.T("Windows 沙盒容器层目录", "Windows Sandbox container layers folder"), Path.Combine(programData, @"Microsoft\Windows\Containers")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("这是 Windows 沙盒、Defender Application Guard 与 Windows 容器共用的容器层。微软明确警告不要手工删这里，删了沙盒等功能可能停摆、系统不稳——极清只报大小、绝不提供删除入口。想回收：在「Windows 功能」里取消勾选 Windows 沙盒，关掉功能后它会自己回收；或用 DISM 组件清理（DISM /Online /Cleanup-Image /StartComponentCleanup）。", "These are container layers shared by Windows Sandbox, Defender Application Guard and Windows containers. Microsoft explicitly warns against deleting this by hand — Sandbox can break and the system can destabilize. JiQing only reports the size and never offers a delete entry. To reclaim it: uncheck Windows Sandbox in Windows Features and it cleans itself up once the feature is off, or run DISM component cleanup (DISM /Online /Cleanup-Image /StartComponentCleanup)."), ct);
    }

    /// <summary>Discord Clips 只报告：默认落点为「视频」文件夹下的
    /// Clips（SpecialFolder 跟随用户对视频库的重定向，与 Game Bar
    /// 候选同法）。位置可在 Discord 设置里改，改过即扫不到；录像是
    /// 用户成果——只报大小。</summary>
    private static ItemScanResult ScanDiscordClips(CleanRule rule, CancellationToken ct)
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        var candidates = new List<(string Label, string Dir)>();
        if (videos.Length > 0)
            candidates.Add(("Discord Clips 录像目录", Path.Combine(videos, "Clips")));
        return ScanReportDirs(rule, candidates,
            Loc.T("这些是 Discord 的 Clips 功能录下的游戏片段（默认位置；你若在 Discord 设置里改过保存位置，这里就扫不到）。录像是你的成果，极清只报大小、不提供删除入口——要清请在 Discord 里删，或自己打开这个文件夹挑。", "These are game clips recorded by Discord's Clips feature (default location; if you changed the save location in Discord's settings, nothing shows up here). Recordings are your own work — JiQing only reports the size and offers no delete entry. Clear them inside Discord, or open the folder and pick through it yourself."), ct);
    }

    /// <summary>QQ 群文件/文档仅报告（v0.3.17.0 群内容拆三挡）：GroupFiles 可能是
    /// 别人传的唯一副本，只量只报——逐目录走引擎 CollectTreeFiles（黑名单与
    /// 链接不跟随照旧），ReportBytes 汇总、ReportLines 给逐目录明细＋按月
    /// 分布（ShaderCache.Bucketize 同口径，报告形态的「按月」）。候选目录：
    /// 默认 Documents\Tencent Files 下各账号＋用户给本规则添加的替代根下
    /// 各账号（根下直放的 GroupFiles 也算，防用户直接填到账号层）。</summary>
    private static ItemScanResult ScanQQGroupFilesReport(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var candidates = new List<(string Label, string Dir)>();
        void AddRoot(string dataRoot, string origin)
        {
            if (string.IsNullOrWhiteSpace(dataRoot) || !Directory.Exists(dataRoot)) return;
            candidates.Add((origin, Path.Combine(dataRoot, "GroupFiles")));
            List<string> accounts;
            try { accounts = Directory.EnumerateDirectories(dataRoot).ToList(); } catch { return; }
            foreach (var acc in accounts)
                candidates.Add((Loc.T($"{origin} · 账号 {Path.GetFileName(acc)}", $"{origin} - account {Path.GetFileName(acc)}"),
                                Path.Combine(acc, "GroupFiles")));
        }
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (docs.Length > 0) AddRoot(Path.Combine(docs, "Tencent Files"), Loc.T("默认位置", "Default location"));
        foreach (var ex in ExtraRootSharing.UnionRoots(rule.Id)) AddRoot(ex, Loc.T("你添加的位置", "Your added location"));
        var allFiles = new List<FileHit>();
        foreach (var (label, d) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(d)) continue;
            var (files, _) = Scanner.CollectTreeFiles(d, ct);
            if (files.Count == 0) continue;
            long bytes = files.Sum(f => f.Size);
            item.ReportLines.Add($"{label}：{d}｜{files.Count} 个文件｜{Format.Bytes(bytes)}");
            allFiles.AddRange(files);
        }
        if (allFiles.Count > 0)
        {
            item.ReportBytes = allFiles.Sum(f => f.Size);
            foreach (var b in ShaderCache.Bucketize(allFiles))
                item.ReportLines.Add(Loc.T($"按月分布：{b.Key} · {b.Count} 个文件 · {Format.Bytes(b.Bytes)}",
                    $"By month: {b.Key} - {b.Count} file(s) - {Format.Bytes(b.Bytes)}"));
            item.Note = Loc.T("群文件/文档可能是别人传的唯一副本，极清只报大小、不提供删除入口。想清时打开目录自己挑，或回群里重新下载。", "Group files/documents may be the only local copy — JiQing only reports the size and offers no delete entry. Open the folder and pick by hand, or download again from the group.");
        }
        return item;
    }

    // ---------------- v0.3.18.0 QQ 专项大改：数据根报告三兄弟 ----------------
    // 共同口径：候选数据根＝默认 Documents\Tencent Files＋全族替代根并集
    // （去重）；账号＝数据根直属子目录（跳过链接）；根自身直属的目标也量
    // （防用户把替代根直接填到账号层）。三项都只量只报、永不进 Files。

    /// <summary>QQ 数据根候选（来源标签, 数据根），按完整路径去重。</summary>
    private static List<(string Origin, string DataRoot)> QqDataRoots(CleanRule rule)
    {
        var roots = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string root, string origin)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
            string full;
            try { full = Path.GetFullPath(root); } catch { return; }
            if (seen.Add(full)) roots.Add((origin, full));
        }
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (docs.Length > 0) Add(Path.Combine(docs, "Tencent Files"), Loc.T("默认位置", "Default location"));
        foreach (var ex in ExtraRootSharing.UnionRoots(rule.Id)) Add(ex, Loc.T("你添加的位置", "Your added location"));
        return roots;
    }

    /// <summary>一个数据根下的账号候选：(账号名, 账号目录)。含根自身一项
    /// （账号名为空串＝用户把根填到了账号层，目标直属在根下）。</summary>
    private static List<(string Account, string Dir)> QqAccountDirs(string dataRoot)
    {
        var list = new List<(string, string)> { ("", dataRoot) };
        try
        {
            foreach (var d in Directory.EnumerateDirectories(dataRoot))
            {
                try { if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue; } catch { continue; }
                list.Add((Path.GetFileName(d), d));
            }
        }
        catch { }
        return list;
    }

    /// <summary>QQ 接收文件仅报告（v0.3.18.0 由二档可删改三档）：FileRecv
    /// 可能是别人传的唯一副本，只量只报——逐账号 CollectTreeFiles，
    /// ReportBytes 汇总、ReportLines 给逐账号行＋最大的 10 个文件。</summary>
    private static ItemScanResult ScanQQFilesReport(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var measured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allFiles = new List<FileHit>();
        foreach (var (origin, root) in QqDataRoots(rule))
        foreach (var (account, accDir) in QqAccountDirs(root))
        {
            ct.ThrowIfCancellationRequested();
            var dir = Path.Combine(accDir, "FileRecv");
            if (!Directory.Exists(dir) || !measured.Add(Path.GetFullPath(dir))) continue;
            var (files, _) = Scanner.CollectTreeFiles(dir, ct);
            if (files.Count == 0) continue;
            long bytes = files.Sum(f => f.Size);
            var who = account.Length > 0 ? Loc.T($"账号 {account}", $"account {account}") : Loc.T("数据根直属", "data root itself");
            item.ReportLines.Add($"{origin} · {who}：{dir}｜{files.Count} 个文件｜{Format.Bytes(bytes)}");
            allFiles.AddRange(files);
        }
        if (allFiles.Count > 0)
        {
            item.ReportBytes = allFiles.Sum(f => f.Size);
            foreach (var f in allFiles.OrderByDescending(f => f.Size).Take(10))
                item.ReportLines.Add(Loc.T($"大文件：{f.Path}｜{Format.Bytes(f.Size)}", $"Large file: {f.Path} | {Format.Bytes(f.Size)}"));
            item.Note = Loc.T("接收文件可能是别人传的唯一副本，极清只报大小、不提供删除入口。想清时打开目录自己挑，或让对方重发。", "Received files may be the only local copy — JiQing only reports the size and offers no delete entry. Open the folder and pick by hand, or ask the sender to resend.");
        }
        return item;
    }

    /// <summary>QQ 消息备份仅报告（v0.3.18.0 新立）：MsgBackup 是聊天记录的
    /// 备份数据，只量只报——逐账号给文件数、字节与备份份数（直属子目录数）。</summary>
    private static ItemScanResult ScanQQMsgBackupReport(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var measured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var (origin, root) in QqDataRoots(rule))
        foreach (var (account, accDir) in QqAccountDirs(root))
        {
            ct.ThrowIfCancellationRequested();
            var dir = Path.Combine(accDir, "MsgBackup");
            if (!Directory.Exists(dir) || !measured.Add(Path.GetFullPath(dir))) continue;
            var (files, _) = Scanner.CollectTreeFiles(dir, ct);
            if (files.Count == 0) continue;
            long bytes = files.Sum(f => f.Size);
            total += bytes;
            int batches = 0;
            try { batches = Directory.EnumerateDirectories(dir).Count(); } catch { }
            var who = account.Length > 0 ? Loc.T($"账号 {account}", $"account {account}") : Loc.T("数据根直属", "data root itself");
            var batchText = batches > 0 ? Loc.T($"｜约 {batches} 份备份", $" | about {batches} backup set(s)") : "";
            item.ReportLines.Add($"{origin} · {who}：{dir}｜{files.Count} 个文件｜{Format.Bytes(bytes)}{batchText}");
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("消息备份是聊天记录的备份数据，删了就没了——极清只报大小、不提供删除入口。真要处理请在 QQ 里操作。", "Message backups are backup data for your chat history — once deleted they are gone. JiQing only reports the size and offers no delete entry; handle them inside QQ if needed.");
        }
        return item;
    }

    /// <summary>QQ 聊天数据库总览仅报告（v0.3.18.0 新立，红线项）：只量各
    /// 账号根**直属**的 *.db（非递归——子目录里的 .db 不归本项；链接文件
    /// 跳过）。这里刻意不走 CollectTreeFiles：文件名黑名单会把 Msg3.0.db
    /// 这类本体挡在收集之外，而本项的职责正是把它们量出来摆给用户看。
    /// 只量只报，量到的字节只进 ReportBytes/ReportLines，永不进 Files。</summary>
    private static ItemScanResult ScanQQDatabasesReport(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var (origin, root) in QqDataRoots(rule))
        foreach (var (account, accDir) in QqAccountDirs(root))
        {
            ct.ThrowIfCancellationRequested();
            if (!seenDirs.Add(Path.GetFullPath(accDir))) continue;
            // 根自身一项＝用户把替代根直接填到了账号层：账号名取文件夹名
            var accName = account.Length > 0 ? account : Path.GetFileName(accDir);
            var dbs = new List<(string Name, long Size)>();
            try
            {
                foreach (var f in Directory.EnumerateFiles(accDir, "*.db"))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var fi = new FileInfo(f);
                        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        dbs.Add((fi.Name, fi.Length));
                    }
                    catch { }
                }
            }
            catch { }
            foreach (var (name, size) in dbs.OrderByDescending(d => d.Size))
            {
                total += size;
                item.ReportLines.Add(Loc.T($"{origin} · 账号 {accName} · {name}｜{Format.Bytes(size)}",
                    $"{origin} - account {accName} - {name} | {Format.Bytes(size)}"));
            }
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("这些 .db 是聊天记录本体，删了聊天记录就没了——极清只报大小、永不提供删除入口。想瘦身请用 QQ 自带的「设置 → 存储空间管理」，或先导出备份再处理。", "These .db files are your chat history itself — deleting them destroys it. JiQing only reports the size and never offers a delete entry. To slim down, use QQ's built-in Settings - Storage management, or export a backup first.");
        }
        return item;
    }

    // ---------------- v0.3.21.0 结构补齐：QQ NT 仅报告四项＋经典语音 ----------------
    // 共同口径与 QQ 报告三兄弟一致：候选数据根＝默认 Documents\Tencent
    // Files＋全族替代根并集，账号＝数据根直属子目录；只量只报、永不进
    // Files。NT 落点据 2026-12-08 公开实测调研（四源互证）：NT 数据长在
    // 经典账号夹内的 nt_qq 里，不换根、不换账号形态。

    /// <summary>QQ 账号子目录仅报告的共同量法：逐账号量 accDir 下的
    /// subPath 整树，ReportLines 逐账号一行、ReportBytes 汇总。
    /// extraDirs 是不挂账号的附加候选（按数据根给，如 NT 全局表情目录
    /// 长在数据根下而非账号里），签名为 (来源标签, 数据根) → 候选列表。</summary>
    private static ItemScanResult ScanQqAccountSubdirReport(
        CleanRule rule, CancellationToken ct, string subPath, string note,
        Func<(string Origin, string Root), IEnumerable<(string Label, string Dir)>>? extraDirs = null)
    {
        var item = new ItemScanResult { Rule = rule };
        var measured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        void Measure(string label, string dir)
        {
            if (!Directory.Exists(dir) || !measured.Add(Path.GetFullPath(dir))) return;
            var (files, _) = Scanner.CollectTreeFiles(dir, ct);
            if (files.Count == 0) return;
            long bytes = files.Sum(f => f.Size);
            total += bytes;
            item.ReportLines.Add($"{label}：{dir}｜{files.Count} 个文件｜{Format.Bytes(bytes)}");
        }
        foreach (var (origin, root) in QqDataRoots(rule))
        {
            foreach (var (account, accDir) in QqAccountDirs(root))
            {
                ct.ThrowIfCancellationRequested();
                var who = account.Length > 0 ? Loc.T($"账号 {account}", $"account {account}") : Loc.T("数据根直属", "data root itself");
                Measure($"{origin} · {who}", Path.Combine(accDir, subPath));
            }
            if (extraDirs != null)
                foreach (var (label, dir) in extraDirs((origin, root)))
                    Measure(label, dir);
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = note;
        }
        return item;
    }

    /// <summary>QQ NT 聊天文件仅报告（v0.3.21.0 新立）：nt_data\File 是
    /// 聊天内文件的本地缓存，可能是唯一副本，只量只报。</summary>
    private static ItemScanResult ScanQQNtFilesReport(CleanRule rule, CancellationToken ct)
        => ScanQqAccountSubdirReport(rule, ct, @"nt_qq\nt_data\File",
            Loc.T("NT 版聊天里收发的文件的本地缓存，可能是别人传的唯一副本——极清只报大小、不提供删除入口。想清时打开目录自己挑，或让对方重发。", "The locally cached files sent and received in chats on the new QQ - they may be the only copy someone sent you. JiQing only reports the size and offers no delete entry; open the folder and pick by hand, or ask the sender to resend."));

    /// <summary>QQ NT 语音仅报告（v0.3.21.0 新立）：nt_data\Ptt 按月分夹
    /// 的 .amr，是聊天内容本体，只量只报。</summary>
    private static ItemScanResult ScanQQNtVoicesReport(CleanRule rule, CancellationToken ct)
        => ScanQqAccountSubdirReport(rule, ct, @"nt_qq\nt_data\Ptt",
            Loc.T("NT 版的语音消息是聊天内容本体——极清只报大小、不提供删除入口。", "Voice messages on the new QQ are chat content itself - JiQing only reports the size and offers no delete entry."));

    /// <summary>QQ 经典语音仅报告（v0.3.21.0 新立）：账号根直属 Audio
    /// 文件夹，与 NT 语音同口径，只量只报。</summary>
    private static ItemScanResult ScanQQAudioReport(CleanRule rule, CancellationToken ct)
        => ScanQqAccountSubdirReport(rule, ct, "Audio",
            Loc.T("经典版的语音消息是聊天内容本体——极清只报大小、不提供删除入口。", "Voice messages on classic QQ are chat content itself - JiQing only reports the size and offers no delete entry."));

    /// <summary>QQ NT 表情仅报告（v0.3.21.0 新立）：nt_data\Emoji 里混着
    /// 用户自己的自定义/漫游表情（personal_emoji），引擎没有「同夹排除
    /// 子夹」的口子——按不误删红线整项只报不删；数据根下全局共用的
    /// 系统表情资源（nt_qq\global\nt_data\Emoji）一并量进来。</summary>
    private static ItemScanResult ScanQQNtEmojiReport(CleanRule rule, CancellationToken ct)
        => ScanQqAccountSubdirReport(rule, ct, @"nt_qq\nt_data\Emoji",
            Loc.T("NT 版的表情里混着你自己的自定义/漫游表情，从目录上分不干净——为防误删，极清整项只报大小、不提供删除入口。", "The new QQ's emoji mix your own custom/roaming emoji in with the cache, and the two cannot be separated cleanly by folder - so to rule out accidental deletion JiQing only reports the size and offers no delete entry."),
            extraDirs: pair => new[]
            {
                (pair.Origin + Loc.T(" · 全局", " - global"),
                 Path.Combine(pair.Root, @"nt_qq\global\nt_data\Emoji")),
            });

    /// <summary>QQ NT 聊天数据库仅报告（v0.3.21.0 新立，红线项）：只量
    /// 各账号 nt_qq\nt_db 里直属的 *.db（非递归），口径与经典版数据库
    /// 总览一致——直读 FileInfo 把本体量出来摆给用户看，只进
    /// ReportBytes/ReportLines，永不进 Files。</summary>
    private static ItemScanResult ScanQQNtDatabasesReport(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var (origin, root) in QqDataRoots(rule))
        foreach (var (account, accDir) in QqAccountDirs(root))
        {
            ct.ThrowIfCancellationRequested();
            var dbDir = Path.Combine(accDir, @"nt_qq\nt_db");
            if (!Directory.Exists(dbDir) || !seenDirs.Add(Path.GetFullPath(dbDir))) continue;
            var accName = account.Length > 0 ? account : Path.GetFileName(accDir);
            var dbs = new List<(string Name, long Size)>();
            try
            {
                foreach (var f in Directory.EnumerateFiles(dbDir, "*.db"))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var fi = new FileInfo(f);
                        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        dbs.Add((fi.Name, fi.Length));
                    }
                    catch { }
                }
            }
            catch { }
            foreach (var (name, size) in dbs.OrderByDescending(d => d.Size))
            {
                total += size;
                item.ReportLines.Add(Loc.T($"{origin} · 账号 {accName} · {name}｜{Format.Bytes(size)}",
                    $"{origin} - account {accName} - {name} | {Format.Bytes(size)}"));
            }
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("这些 .db 是 NT 版的聊天记录本体，删了聊天记录就没了——极清只报大小、永不提供删除入口。想瘦身请用 QQ 自带的「设置 → 存储空间管理」，或先导出备份再处理。", "These .db files are the new QQ's chat history itself - deleting them destroys it. JiQing only reports the size and never offers a delete entry. To slim down, use QQ's built-in Settings - Storage management, or export a backup first.");
        }
        return item;
    }

    // ---------------- v0.3.21.0 结构补齐：微信多层根探测＋迁移/备份仅报告 ----------------
    // 用户真机形态（2026-12-08 实测）：数据挪盘后加的根（如 D:\WeChat Files）
    // 与真实落点之间隔着 xwechat_files\<账号> 或 WeChat Files\<账号>
    // 一层——基目录可能是外层根、两代层、或账号夹本身，judge 侧逐层
    // 探测收敛到账号夹，不许再拼死路径。

    /// <summary>微信报告项的候选基目录（来源标签, 基目录）：默认两代层
    /// （%USERPROFILE%\xwechat_files 与 文档\WeChat Files）＋全族替代根
    /// 并集，按完整路径去重。</summary>
    private static List<(string Origin, string Base)> WechatBases(CleanRule rule)
    {
        var list = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string b, string origin)
        {
            if (string.IsNullOrWhiteSpace(b) || !Directory.Exists(b)) return;
            string full;
            try { full = Path.GetFullPath(b); } catch { return; }
            if (seen.Add(full)) list.Add((origin, full));
        }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0) Add(Path.Combine(profile, "xwechat_files"), Loc.T("默认位置", "Default location"));
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (docs.Length > 0) Add(Path.Combine(docs, "WeChat Files"), Loc.T("默认位置", "Default location"));
        foreach (var ex in ExtraRootSharing.UnionRoots(rule.Id)) Add(ex, Loc.T("你添加的位置", "Your added location"));
        return list;
    }

    /// <summary>从候选基目录探测微信账号夹（来源标签, 账号目录）：账号夹
    /// 的特征是直属 msg（4.x）或 FileStorage（经典版）。基目录本身是
    /// 账号夹、是层（直属子目录有账号夹）、或外层根（xwechat_files /
    /// WeChat Files 子目录再下一层是账号夹）三种形态都收敛；链接目录
    /// 跳过，按完整路径去重。</summary>
    private static List<(string Origin, string AccountDir)> WechatAccountDirs(CleanRule rule)
    {
        var list = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static bool IsAccount(string d) => Directory.Exists(Path.Combine(d, "msg")) || Directory.Exists(Path.Combine(d, "FileStorage"));
        static bool IsLink(string d)
        {
            try { return (File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0; } catch { return true; }
        }
        static List<string> SubDirs(string d)
        {
            try { return Directory.EnumerateDirectories(d).ToList(); } catch { return new List<string>(); }
        }
        void Add(string origin, string dir)
        {
            string full;
            try { full = Path.GetFullPath(dir); } catch { return; }
            if (seen.Add(full)) list.Add((origin, full));
        }
        foreach (var (origin, b) in WechatBases(rule))
        {
            if (IsAccount(b)) { Add(origin, b); continue; }
            foreach (var s in SubDirs(b))
            {
                if (IsLink(s)) continue;
                if (IsAccount(s)) { Add(origin, s); continue; }
                var name = Path.GetFileName(s);
                if (name.Equals("xwechat_files", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("WeChat Files", StringComparison.OrdinalIgnoreCase))
                    foreach (var t in SubDirs(s))
                    {
                        if (IsLink(t)) continue;
                        if (IsAccount(t)) Add(origin, t);
                    }
            }
        }
        return list;
    }

    /// <summary>微信迁移数据仅报告（v0.3.21.0 新立，用户真机实测立项）：
    /// msg\migrate 是从手机迁过来的聊天文件副本，可能是唯一副本——
    /// 逐账号量整树，只报大小、不提供删除入口。</summary>
    private static ItemScanResult ScanWechatMigrateReport(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        long total = 0;
        foreach (var (origin, accDir) in WechatAccountDirs(rule))
        {
            ct.ThrowIfCancellationRequested();
            var dir = Path.Combine(accDir, @"msg\migrate");
            if (!Directory.Exists(dir)) continue;
            var (files, _) = Scanner.CollectTreeFiles(dir, ct);
            if (files.Count == 0) continue;
            long bytes = files.Sum(f => f.Size);
            total += bytes;
            item.ReportLines.Add($"{origin} · 账号 {Path.GetFileName(accDir)}：{dir}｜{files.Count} 个文件｜{Format.Bytes(bytes)}");
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("迁移数据是从手机搬过来的聊天文件副本，可能是唯一副本——极清只报大小、不提供删除入口。想清时打开目录自己挑。", "Migrated data is the copy of chat files carried over from your phone and may be the only copy - JiQing only reports the size and offers no delete entry. Open the folder and pick by hand if you want it gone.");
        }
        return item;
    }

    /// <summary>微信备份仅报告（v0.3.21.0 新立，用户真机实测立项）：
    /// Backup 长在 xwechat_files 层下（与账号夹平级），候选按基目录的
    /// 三种形态拼：基目录是层→直属 Backup、是外层根→xwechat_files\
    /// Backup、是账号夹→父级 Backup；存在性把关＋完整路径去重，只量
    /// 只报。</summary>
    private static ItemScanResult ScanWechatBackupReport(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var measured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        void Measure(string origin, string dir)
        {
            if (!Directory.Exists(dir) || !measured.Add(Path.GetFullPath(dir))) return;
            var (files, _) = Scanner.CollectTreeFiles(dir, ct);
            if (files.Count == 0) return;
            long bytes = files.Sum(f => f.Size);
            total += bytes;
            item.ReportLines.Add($"{origin}：{dir}｜{files.Count} 个文件｜{Format.Bytes(bytes)}");
        }
        foreach (var (origin, b) in WechatBases(rule))
        {
            ct.ThrowIfCancellationRequested();
            Measure(origin, Path.Combine(b, "Backup"));
            Measure(origin, Path.Combine(b, "xwechat_files", "Backup"));
            var parent = Path.GetDirectoryName(b);
            if (!string.IsNullOrEmpty(parent)) Measure(origin, Path.Combine(parent, "Backup"));
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("备份是聊天记录的备份数据，删了就没了——极清只报大小、不提供删除入口。真要处理请在微信里操作。", "Backups are backup data for your chat history - once deleted they are gone. JiQing only reports the size and offers no delete entry; handle them inside WeChat if needed.");
        }
        return item;
    }

    // ---------------- v0.3.16.0 仅报告批（21 个 Special） ----------------
    // 共同口径：只量、只报（ReportBytes），不给删除入口；候选落点与分级
    // 出处见各规则 Source 与候选报告 r2–r6。简单固定目录走 ScanReportDirs，
    // 按文件计量/枚举型的单独写。

    /// <summary>事件日志只报告：winevt\Logs 下 .evtx 文件总量（文件可达
    /// 数百个，汇成一行报，不逐个列）。</summary>
    private static ItemScanResult ScanEventLogs(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\winevt\Logs");
        long total = 0; int count = 0;
        try
        {
            if (Directory.Exists(dir))
                foreach (var f in Directory.EnumerateFiles(dir, "*.evtx"))
                {
                    ct.ThrowIfCancellationRequested();
                    try { total += new FileInfo(f).Length; count++; } catch { }
                }
        }
        catch { }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.ReportLines.Add(Loc.T($"事件日志：{dir}（{count} 个日志文件）｜{Format.Bytes(total)}", $"Event logs: {dir} ({count} log files) | {Format.Bytes(total)}"));
            item.Note = Loc.T("事件日志是排障的时间线，极清只报大小、不提供删除入口。真要清，先打开「事件查看器」把需要的日志导出留档，再在事件查看器里清除。", "Event logs are your troubleshooting timeline — JiQing only reports the size and offers no delete entry. If you really want them gone, export what you need from Event Viewer first, then clear them there.");
        }
        return item;
    }

    private static ItemScanResult ScanPatchCacheReport(CleanRule rule, CancellationToken ct)
    {
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var candidates = new List<(string Label, string Dir)> { ("$PatchCache$ 基线缓存", Path.Combine(win, @"Installer\$PatchCache$")) };
        return ScanReportDirs(rule, candidates,
            Loc.T("它和「安装包缓存 Package Cache」是一家人：看着像垃圾，删了之后已装补丁将无法卸载或修复——极清只报大小、不提供删除入口。", "Same family as the Package Cache: it looks like junk, but deleting it means installed patches can no longer be uninstalled or repaired. JiQing only reports the size and offers no delete entry."), ct);
    }

    private static ItemScanResult ScanOfficeCtrReport(CleanRule rule, CancellationToken ct)
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var candidates = new List<(string Label, string Dir)> { ("Office ClickToRun 安装源", Path.Combine(programData, @"Microsoft\ClickToRun")) };
        return ScanReportDirs(rule, candidates,
            Loc.T("Office 的本地安装与修复源，和「安装包缓存」是一家人：删了不影响现在用的 Office，但日后修复、改装或卸载时会找不到源——极清只报大小、不提供删除入口。", "Office's local install and repair source — same family as the Package Cache: deleting it does not affect the Office you use now, but repairing, modifying or uninstalling later loses its source. JiQing only reports the size and offers no delete entry."), ct);
    }

    private static ItemScanResult ScanWidgetsReport(CleanRule rule, CancellationToken ct)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var state = Path.Combine(local, @"Packages\MicrosoftWindows.Client.WebExperience_cw5n1h2txyewy\LocalState");
        var candidates = new List<(string Label, string Dir)>
        {
            ("小组件缓存", Path.Combine(state, "Cache")),
            ("小组件网页数据", Path.Combine(state, "EBWebView")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("小组件面板的缓存与内嵌网页数据。LocalState 整根还混着登录状态与配置，极清只量这两处、只报大小、不提供删除入口。", "The Widgets panel's cache and embedded-web data. The LocalState root also holds sign-in state and settings, so JiQing measures only these two spots, reports the size, and offers no delete entry."), ct);
    }

    private static ItemScanResult ScanNgenReport(CleanRule rule, CancellationToken ct)
    {
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var candidates = new List<(string Label, string Dir)>
        {
            (".NET 程序集缓存", Path.Combine(win, @"Microsoft.NET\assembly")),
            ("NGEN 本地映像（32 位）", Path.Combine(win, @"assembly\NativeImages_v4.0.30319_32")),
            ("NGEN 本地映像（64 位）", Path.Combine(win, @"assembly\NativeImages_v4.0.30319_64")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("这类缓存的正经清法是走 ngen 工具重新生成，手工删文件会触发全量重编译、程序首启变慢——极清只报大小、不提供删除入口。", "The proper way to trim this cache is the ngen tool; deleting files by hand triggers a full recompile and slow first launches. JiQing only reports the size and offers no delete entry."), ct);
    }

    private static ItemScanResult ScanSpotifyStoreReport(CleanRule rule, CancellationToken ct)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<(string Label, string Dir)> { ("Spotify 商店版缓存", Path.Combine(local, @"Packages\SpotifyAB.SpotifyMusic_zpdnekdrzrea0\LocalCache\Spotify\Data")) };
        return ScanReportDirs(rule, candidates,
            Loc.T("微软商店版 Spotify 的流式缓存（官网版在另一条规则里）。这条路径目前只有社区单源情报、量级没实测，极清先只报大小、不提供删除入口。", "The Microsoft Store build of Spotify's streaming cache (the official build is a different item). This path rests on a single community source with no measured size so far, so JiQing only reports the size and offers no delete entry."), ct);
    }

    private static ItemScanResult ScanKimiUpdaterReport(CleanRule rule, CancellationToken ct)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<(string Label, string Dir)> { ("Kimi 更新包目录", Path.Combine(local, "kimi-desktop-updater")) };
        return ScanReportDirs(rule, candidates,
            Loc.T("Kimi 下载好留下的更新安装包，和豆包、千问的更新包残留是同一家人。目前只有单方实测来源，极清先只报大小、不提供删除入口。Kimi 的本地工作数据不在这里、永不统计。", "Update packages Kimi downloaded and left behind — the same leftover family as Doubao's and Qianwen's. Single field source so far, so JiQing only reports the size and offers no delete entry. Kimi's local work data is not here and is never counted."), ct);
    }

    private static ItemScanResult ScanDoubaoCacheReport(CleanRule rule, CancellationToken ct)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var ud = Path.Combine(local, @"Doubao\User Data");
        var candidates = new List<(string Label, string Dir)>
        {
            ("豆包主缓存 Cache", Path.Combine(ud, "Cache")),
            ("豆包主缓存 Code Cache", Path.Combine(ud, "Code Cache")),
            ("豆包主缓存 GPUCache", Path.Combine(ud, "GPUCache")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("子目录集目前是按 Electron 同构推断、未经逐项核实，极清先只报大小、不提供删除入口。对话与设置在 %AppData%\\Doubao，永不统计。", "The subfolder set is inferred from the Electron layout and not yet verified item by item, so JiQing only reports the size and offers no delete entry. Chats and settings live in %AppData%\\Doubao and are never counted."), ct);
    }

    private static ItemScanResult ScanDoubaoHotfixReport(CleanRule rule, CancellationToken ct)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<(string Label, string Dir)> { ("豆包热更新包", Path.Combine(local, @"Doubao\User Data\hot_fix")) };
        return ScanReportDirs(rule, candidates,
            Loc.T("哪个版本正在用，从路径上分不出来——删错可能让豆包回滚或重新下载。极清只报大小、不提供删除入口。", "Which version is currently in use cannot be told from the path — deleting the wrong one can roll Doubao back or force a re-download. JiQing only reports the size and offers no delete entry."), ct);
    }

    private static ItemScanResult ScanCodexCacheReport(CleanRule rule, CancellationToken ct)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var root = Path.Combine(appData, "Codex");
        var candidates = new List<(string Label, string Dir)>
        {
            ("Codex 缓存 Cache", Path.Combine(root, "Cache")),
            ("Codex 缓存 Code Cache", Path.Combine(root, "Code Cache")),
            ("Codex 缓存 GPUCache", Path.Combine(root, "GPUCache")),
            ("Codex 缓存 DawnCache", Path.Combine(root, "DawnCache")),
            ("Codex 缓存 DawnGraphiteCache", Path.Combine(root, "DawnGraphiteCache")),
            ("Codex 缓存 DawnWebGPUCache", Path.Combine(root, "DawnWebGPUCache")),
            ("Codex 缓存 Shared Dictionary", Path.Combine(root, @"Shared Dictionary\cache")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("Codex 桌面端（非商店版落点）的缓存；商店版另有一档专条，两边不重叠。本条路径为厂商自列单源，极清先只报大小、不提供删除入口。", "The Codex desktop app's cache (non-Store location); the Store build has its own tier-one item and the two do not overlap. This path is a single vendor-listed source, so JiQing only reports the size and offers no delete entry."), ct);
    }

    private static ItemScanResult ScanWemeetRecordingsReport(CleanRule rule, CancellationToken ct)
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var candidates = new List<(string Label, string Dir)>
        {
            ("腾讯会议录制（Tencent Meeting）", Path.Combine(docs, "Tencent Meeting")),
            ("腾讯会议录制（WeMeet）", Path.Combine(docs, "WeMeet")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("录制是你的会议成果（默认位置；开会时改过保存位置的话这里只统计默认目录）。极清只报大小、不提供删除入口——要清请在腾讯会议里删，或自己打开文件夹挑。", "Recordings are your own work (default locations; if you picked another location during a meeting, only the defaults are counted). JiQing only reports the size and offers no delete entry — clear them inside Tencent Meeting, or open the folders and pick through them yourself."), ct);
    }

    private static ItemScanResult ScanJavaInstallCacheReport(CleanRule rule, CancellationToken ct)
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var candidates = new List<(string Label, string Dir)> { ("Java 安装缓存", Path.Combine(programData, @"Oracle\Java\installcache")) };
        return ScanReportDirs(rule, candidates,
            Loc.T("和「安装包缓存」是一家人：看着像缓存、删了可能丢修复/卸载的源。路径为 winapp2 单源、量级待样本，极清先只报大小、不提供删除入口。", "Same family as the Package Cache: it looks like cache, but deleting it can cost you repair/uninstall sources. Single winapp2 source with no measured size yet — JiQing only reports the size and offers no delete entry."), ct);
    }

    private static ItemScanResult ScanDiagTrackReport(CleanRule rule, CancellationToken ct)
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var candidates = new List<(string Label, string Dir)>
        {
            ("DiagTrack ETL 日志", Path.Combine(programData, @"Microsoft\Diagnosis\ETLLogs")),
            ("诊断日志 CSP", Path.Combine(programData, @"Microsoft\DiagnosticLogCSP")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("内容是纯日志、系统可再生，但落点与体量目前只有 winapp2 单源情报，极清先只报大小、不提供删除入口，攒真机样本后再议。", "Plain logs the system regenerates, but the locations and typical sizes rest on a single winapp2 source so far — JiQing only reports the size and offers no delete entry until real-machine samples arrive."), ct);
    }

    private static ItemScanResult ScanUsoLogsReport(CleanRule rule, CancellationToken ct)
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var candidates = new List<(string Label, string Dir)> { ("USO 更新日志", Path.Combine(programData, @"USOShared\Logs")) };
        return ScanReportDirs(rule, candidates,
            Loc.T("Windows 更新编排服务的 ETL 日志：纯日志，但只有 winapp2 单源情报，极清先只报大小、不提供删除入口，攒真机样本后再议。", "ETL logs of the Windows Update Orchestrator: plain logs, but a single winapp2 source so far — JiQing only reports the size and offers no delete entry until real-machine samples arrive."), ct);
    }

    /// <summary>
    /// CapabilityAccessManager.db-wal 异常膨胀报告（v0.3.26.0，自学轮
    /// r15 候选、用户点「入」）：Win11 的权限记录数据库 WAL 文件被一个
    /// bug 撑大（正常约 1.6 MB，实测异常 70～513 GB）。与系统空间页的
    /// CAM 专项体检（v0.3.7）同源同口径：阈值直接用引擎
    /// CamLogic.WalReportThresholdBytes（≥1 GB 才报），路径拼装只用
    /// CamLogic 的目录/文件名常量；未达阈值或读不到（目录受系统保护、
    /// 非管理员读失败）一律安静无命中——扫描侧只负责「报出来＋指路」，
    /// 含不含修复的处置分流与安全清理都在系统空间页的 CAM 专项里，
    /// 本项永不给删除入口、更不许建议用户直接删这个文件。
    /// </summary>
    private static ItemScanResult ScanCapabilityAccessWalReport(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var wal = Path.Combine(programData, CamLogic.DirFromProgramData, CamLogic.WalFileName);
        long bytes = 0;
        try { var fi = new FileInfo(wal); if (fi.Exists) bytes = fi.Length; } catch { bytes = 0; }
        if (bytes < CamLogic.WalReportThresholdBytes) return item;
        item.ReportBytes = bytes;
        item.ReportLines.Add($"{Loc.T("权限记录日志（.db-wal）", "Permission-record log (.db-wal)")}：{wal}｜{Format.Bytes(bytes)}");
        item.Note = Loc.T("这是 Windows 11 一个已知 bug 撑大的应用权限记录日志：正常只有约 1.6 MB，异常能涨到几百 GB。正解是装 KB5095093 更新（2026 年 7 月已全量推送）——构建还没含修复的，装上更新并重启，系统会自己清掉它。不要直接删这个文件：它是在线数据库的写前日志，活删会损坏权限数据库。想立刻处理，去左侧「系统空间」页的「权限记录日志专项（CAM）」：那边会先看你这台的构建含没含修复，再决定能不能安全清理。",
            "This is the app permission-record log ballooned by a known Windows 11 bug: normally about 1.6 MB, it can grow to hundreds of GB. The proper fix is the KB5095093 update (fully rolled out in July 2026) — on a build without the fix, installing the update and restarting lets the system clear it itself. Do not delete this file directly: it is the write-ahead log of a live database, and deleting it live can corrupt the permission database. To deal with it right away, use the permission-log special check (CAM) on the System space page — it first checks whether your build carries the fix, then decides whether a safe cleanup is possible.");
        return item;
    }

    /// <summary>
    /// Win11 时点还原（Point-in-time restore）占用报告（v0.3.28.0，自学轮
    /// r21 候选、用户 2026-12-09 批准入列）：24H2 起非托管家用/专业版、
    /// 系统盘 ≥200 GB 默认开启的新恢复功能，还原点以卷影副本形式躺在
    /// System Volume Information 里，与经典系统还原点共用卷影存储——
    /// 没法按文件拆、更不能直接删。判定收敛在引擎 PitrLogic.ShouldReport
    /// （构建 ≥26100＋系统盘 ≥200 GB＋系统卷卷影已用 ≥1 GB），读数三路：
    /// 构建号读注册表 CurrentBuildNumber、系统盘容量走 DriveInfo、卷影
    /// 已用走系统空间页同源的 WMI 口径（SystemSpace.ShadowUsedBytesForDrive）。
    /// 任一读不到或条件不满足一律安静无命中。本项永不给删除入口：只报
    /// 卷影已用（时点还原与还原点共用，拆不开）＋按 2% 估的上限口径，
    /// 指路「设置 → 系统 → 恢复」里看占用、调 Max usage 滑杆。
    /// </summary>
    private static ItemScanResult ScanPointInTimeRestoreReport(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        int build = 0;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            build = int.TryParse(key?.GetValue("CurrentBuildNumber") as string, out var b) ? b : 0;
        }
        catch { build = 0; }
        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        long driveBytes = 0;
        try { var di = new DriveInfo(sysRoot); if (di.IsReady) driveBytes = di.TotalSize; } catch { driveBytes = 0; }
        long shadowUsed = SystemSpace.ShadowUsedBytesForDrive(sysRoot) ?? 0;
        if (!PitrLogic.ShouldReport(build, driveBytes, shadowUsed)) return item;
        item.ReportBytes = shadowUsed;
        item.ReportLines.Add($"{Loc.T("系统卷卷影存储已用", "Shadow storage used on the system volume")}：{sysRoot}｜{Format.Bytes(shadowUsed)}");
        var cap = PitrLogic.EstimatedCapBytes(driveBytes);
        item.Note = Loc.T($"这是 Windows 11 的「时点还原」占的地方：它和系统还原点共用同一套卷影存储（在 System Volume Information 里），上面这个数是整套卷影存储的已用、拆不开哪一份是时点还原的。时点还原的上限默认是系统盘的 2%（这台约 {Format.Bytes(cap)}，最少 2 GB、最多 50 GB）——上限不是占用，实际只按快照变化量占，还原点保留 72 小时会自己过期。它是恢复用的安全网，不是垃圾，极清不给删除入口。想看它占了多少、或者把上限调低：打开「设置 → 系统 → 恢复 → Point-in-time restore」，在那里看占用、拉 Max usage 滑杆调低上限，改完即时生效；各卷卷影的明细账在左侧「系统空间」页也能看。",
            $"This is space held by Windows 11's Point-in-time restore: it shares the same shadow storage as classic restore points (inside System Volume Information), so the figure above is the whole shadow storage in use — the point-in-time share cannot be split out. Its cap defaults to 2% of the system drive (about {Format.Bytes(cap)} on this machine; 2 GB floor, 50 GB ceiling) — the cap is not the usage; only snapshot deltas actually occupy space, and points expire on their own after 72 hours. It is a recovery safety net, not junk, so JiQing offers no delete entry. To see its usage or lower the cap: open Settings → System → Recovery → Point-in-time restore and move the Max usage slider — changes apply immediately. Per-volume shadow figures are also on the System space page.");
        return item;
    }

    private static ItemScanResult ScanOfficeFileCacheReport(CleanRule rule, CancellationToken ct)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<(string Label, string Dir)> { ("Office 文档上传缓存", Path.Combine(local, @"Microsoft\Office\16.0\OfficeFileCache")) };
        return ScanReportDirs(rule, candidates,
            Loc.T("里面混着还没同步到 OneDrive/SharePoint 的文档版本，误删可能丢掉未同步的修改——极清只报大小、不提供删除入口，更不要手工去删。", "It can hold document versions not yet synced to OneDrive/SharePoint — deleting by hand could lose unsynced edits. JiQing only reports the size and offers no delete entry; do not delete it manually either."), ct);
    }

    private static ItemScanResult ScanSunloginLogsReport(CleanRule rule, CancellationToken ct)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new List<(string Label, string Dir)>
        {
            ("向日葵日志（SunloginClient）", Path.Combine(appData, @"Oray\SunloginClient\log")),
            ("向日葵日志（AweSun）", Path.Combine(appData, @"Oray\AweSun\log")),
            ("向日葵日志（安装目录）", Path.Combine(programFiles, @"Oray\SunLogin\SunloginClient\log")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("向日葵的连接/文件传输/操作日志，含连接记录。路径情报扎实但只有取证向单源，极清先只报大小、不提供删除入口，观察体量后再议。", "Sunlogin's connection, file-transfer and operation logs — they contain connection records. The paths are solid but from a single forensics source, so JiQing only reports the size and offers no delete entry for now."), ct);
    }

    private static ItemScanResult ScanIqiyiReport(CleanRule rule, CancellationToken ct)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<(string Label, string Dir)>
        {
            ("爱奇艺目录（iQIYI）", Path.Combine(local, "iQIYI")),
            ("爱奇艺目录（Qiyi）", Path.Combine(local, "Qiyi")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("单源情报说这两根下有 Cache/temp 子目录，子结构未经互证，极清先整根只报大小、不提供删除入口，真机核到子结构再拆细。离线下载的 .qsv 在别处（归离线视频口径），本条不统计。", "A single source mentions Cache/temp subfolders under these roots but the layout is unverified, so JiQing reports the roots' total size only and offers no delete entry until a real machine confirms the structure. Offline .qsv downloads live elsewhere (the offline-videos item) and are not counted."), ct);
    }

    private static ItemScanResult ScanJetBrainsLogsReport(CleanRule rule, CancellationToken ct)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = Path.Combine(local, "JetBrains");
        var candidates = new List<(string Label, string Dir)>();
        try
        {
            if (Directory.Exists(root))
                foreach (var ide in Directory.EnumerateDirectories(root))
                    candidates.Add(($"JetBrains 日志（{Path.GetFileName(ide)}）", Path.Combine(ide, "log")));
        }
        catch { }
        return ScanReportDirs(rule, candidates,
            Loc.T("现行规则只收了各 IDE 的 caches 子目录，log 还没收。本轮未复核一手文档，极清先只报大小、不提供删除入口，核实后再议并入。", "The current rule covers only each IDE's caches subfolders, not log. The primary doc was not re-verified this round — JiQing only reports the size and offers no delete entry until then."), ct);
    }

    /// <summary>BrowserMetrics 只报告：Chrome/Edge 的 User Data\BrowserMetrics
    /// 下 .pma 文件按浏览器汇成一行。</summary>
    private static ItemScanResult ScanBrowserMetricsReport(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var spots = new (string Label, string Dir)[]
        {
            ("Chrome", Path.Combine(local, @"Google\Chrome\User Data\BrowserMetrics")),
            ("Edge", Path.Combine(local, @"Microsoft\Edge\User Data\BrowserMetrics")),
        };
        long grand = 0;
        foreach (var (label, dir) in spots)
        {
            long total = 0;
            try
            {
                if (Directory.Exists(dir))
                    foreach (var f in Directory.EnumerateFiles(dir, "*.pma"))
                    {
                        ct.ThrowIfCancellationRequested();
                        try { total += new FileInfo(f).Length; } catch { }
                    }
            }
            catch { }
            if (total > 0)
            {
                grand += total;
                item.ReportLines.Add(Loc.T($"{label} 指标文件：{dir}｜{Format.Bytes(total)}", $"{label} metrics files: {dir} | {Format.Bytes(total)}"));
            }
        }
        if (grand > 0)
        {
            item.ReportBytes = grand;
            item.Note = Loc.T("浏览器自己的指标遥测文件。来源为 winapp2 单源、体量分布不明，极清先只报大小、不提供删除入口，攒样本后可随浏览器缓存家族再议。", "The browsers' own metrics telemetry files. Single winapp2 source and unknown size distribution — JiQing only reports the size and offers no delete entry until samples arrive.");
        }
        return item;
    }

    /// <summary>Chrome 端侧 AI 模型只报告：User Data 根目录的 OptGuideOnDeviceModel
    /// （Gemini Nano，实测约 4 GB）。删了会静默重下，永不给删除入口，
    /// 只报大小＋指路 Chrome 设置里的 On-device AI 开关（自学轮 r23 触线候选）。</summary>
    private static ItemScanResult ScanChromeOnDemandModelReport(CleanRule rule, CancellationToken ct)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<(string Label, string Dir)> { ("Chrome 端侧 AI 模型", Path.Combine(local, @"Google\Chrome\User Data\OptGuideOnDeviceModel")) };
        return ScanReportDirs(rule, candidates,
            Loc.T("端侧 AI 模型是浏览器功能组件、不是缓存：删了下次启动 Chrome 会静默重新下载。极清只报大小、不提供删除入口——开关在 Chrome 设置 → 系统 → On-device AI。", "The on-device AI model is a browser feature component, not cache: delete it and Chrome silently downloads it again on the next start. JiQing only reports the size and offers no delete entry — the switch is in Chrome Settings → System → On-device AI."), ct);
    }

    /// <summary>Edge 端侧 AI 模型只报告：User Data 根目录的 EdgeLLMOnDeviceModel
    /// （实测约 2.4 GB）。删了会重下，永不给删除入口，只报大小＋指路
    /// Edge 设置（edge://settings/ai）里的 On-device AI 开关，关后 Edge 自删模型。</summary>
    private static ItemScanResult ScanEdgeOnDemandModelReport(CleanRule rule, CancellationToken ct)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<(string Label, string Dir)> { ("Edge 端侧 AI 模型", Path.Combine(local, @"Microsoft\Edge\User Data\EdgeLLMOnDeviceModel")) };
        return ScanReportDirs(rule, candidates,
            Loc.T("端侧 AI 模型是浏览器功能组件、不是缓存：删了下次启动 Edge 会重新下载。极清只报大小、不提供删除入口——开关在 Edge 设置 → Copilot and AI → On-device AI，关后 Edge 会自己删掉模型。", "The on-device AI model is a browser feature component, not cache: delete it and Edge downloads it again on the next start. JiQing only reports the size and offers no delete entry — the switch is in Edge Settings → Copilot and AI → On-device AI, and Edge deletes the model itself once it is off."), ct);
    }

    private static ItemScanResult ScanKuwoReport(CleanRule rule, CancellationToken ct)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<(string Label, string Dir)>
        {
            ("酷我缓存（LocalAppData 说）", Path.Combine(local, @"Kuwo\KuwoMusic\Cache")),
            ("酷我缓存（用户目录说）", Path.Combine(profile, @"KwMusic\Cache")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("落点有两说，两处都量、报总量，哪台机器上哪处真实存在，真机样本说了算。%AppData%\\Kuwo\\KuwoMusic 里有歌单文件，绝不在此列。极清只报大小、不提供删除入口。", "Two reported locations — both are measured and totaled; real-machine samples will tell which one actually exists. %AppData%\\Kuwo\\KuwoMusic holds playlist files and is never included. JiQing only reports the size and offers no delete entry."), ct);
    }

    private static ItemScanResult ScanYuanbaoReport(CleanRule rule, CancellationToken ct)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<(string Label, string Dir)>
        {
            ("元宝目录（Tencent 说）", Path.Combine(appData, @"Tencent\Yuanbao")),
            ("元宝目录（包名说）", Path.Combine(local, "com.tencent.yuanbao")),
        };
        return ScanReportDirs(rule, candidates,
            Loc.T("落点有两说，两根都量、报总量，真机核实根目录归属后再议。极清只报大小、不提供删除入口。", "Two reported roots — both are measured and totaled until a real machine settles which root is real. JiQing only reports the size and offers no delete entry."), ct);
    }

    /// <summary>Jan 的数据目录：读它自己的 settings.json 里的 data_folder
    /// （用户可在 Jan 里改）；读不到/没设返回 null，引擎回落默认位置。</summary>
    private static string? ReadJanDataDir()
    {
        try
        {
            var settings = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Jan", "settings.json");
            if (!File.Exists(settings)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(settings));
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("data_folder", out var df)
                && df.ValueKind == JsonValueKind.String)
            {
                var v = df.GetString();
                return string.IsNullOrWhiteSpace(v) ? null : v;
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// 离线下载视频定位只报告（v0.3.8.5，三档）：三大客户端的下载目录是
    /// 用户自选的，读它们自己的下载记录反推——腾讯 QLDownload.xml、优酷
    /// data.json、爱奇艺 PPSDownLoad.db，解析全在引擎 OfflineCatalog
    /// （只读、失败关闭）。定位结果照样过硬黑名单复核：命中（如优酷
    /// OfflineCache）按红线拦截不报，绝不绕过；目录不存在/是链接/是盘符
    /// 根一律不报。命中的只量大小进 ReportBytes，永不给删除入口。
    /// </summary>
    private static ItemScanResult ScanOfflineVideos(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var found = new List<(string App, string Root)>();
        void Collect(string app, string? root)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            if (found.Any(f => string.Equals(f.Root, root, StringComparison.OrdinalIgnoreCase))) return;
            found.Add((app, root));
        }
        var tencentXml = Path.Combine(roaming, "Tencent", "QQLive", "xml", "0", "QLDownload.xml");
        if (File.Exists(tencentXml))
            Collect("腾讯视频", OfflineCatalog.TencentDownloadRoot(ReadFileCapped(tencentXml, 8 * 1024 * 1024)));
        var youkuJson = Path.Combine(roaming, "youku-app-arm", "data.json");
        if (File.Exists(youkuJson))
            Collect("优酷", OfflineCatalog.YoukuDownloadRoot(ReadFileCapped(youkuJson, 8 * 1024 * 1024)));
        var iqiyiDb = Path.Combine(roaming, "IQIYI Video", "LStyle", "PPSDownLoad.db");
        if (File.Exists(iqiyiDb))
            Collect("爱奇艺", OfflineCatalog.IqiyiDownloadRoot(ReadFileCapped(iqiyiDb, 64 * 1024 * 1024)));

        long total = 0;
        foreach (var (app, root) in found)
        {
            ct.ThrowIfCancellationRequested();
            if (PathSafety.IsBlacklisted(root, out var reason))
            {
                item.Warnings.Add(Loc.T($"已拦截：{app}定位到的目录命中硬保护（{reason}），按红线不报：{root}", $"Blocked: the folder located for {app} hits the hard-protection list ({reason}) and is not reported, per the red line: {root}"));
                continue;
            }
            if (!Directory.Exists(root)) continue;
            if (Scanner.IsReparse(root) || Scanner.ChainContainsReparse(root)) continue;
            var driveRoot = Path.GetPathRoot(root);
            if (driveRoot != null && string.Equals(driveRoot.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) continue;
            long bytes = MeasureDirBytes(root, ct);
            if (bytes <= 0) continue;
            total += bytes;
            item.ReportLines.Add($"{app}下载目录：{root}｜{Format.Bytes(bytes)}");
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("这些是你在客户端里下载好的视频本体（不是缓存），极清按各客户端自己的下载记录定位到实际目录、只报大小，永不提供删除入口。想清：到对应客户端的「下载」里删，或自行处理上面这些目录；不想再占 C 盘，就在客户端设置里把下载位置改到别的盘。", "These are actual videos you downloaded in the apps (not cache). JiQing locates the real folders from each app's own download records and only reports sizes — never a delete button. To clear: delete them in the app's Downloads, or handle the folders above yourself; to stop them using drive C, change the download location in the app settings.");
        }
        return item;
    }

    /// <summary>按上限读小文件（下载记录类）：超限/读失败一律 null，调用方放弃该家。</summary>
    private static byte[]? ReadFileCapped(string path, long cap)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= 0 || fi.Length > cap) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            return ms.ToArray();
        }
        catch { return null; }
    }

    /// <summary>
    /// Downloads 未完成残件只报告（v0.3.8.5，三档）：下载目录（含三层内
    /// 子文件夹）里躺了 ≥7 天的 .crdownload/.partial/.part/.download/.tmp，
    /// 选择逻辑在引擎 SelectStalePartials（名字＋年龄＋黑名单＋去重）。
    /// 下载目录是用户文件区、永不一键清理——本项只出清单，Files 恒空。
    /// </summary>
    private static ItemScanResult ScanStaleDownloads(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var downloads = ResolveDownloadsDir();
        if (downloads.Length == 0 || !Directory.Exists(downloads)) return item;
        var entries = new List<RawEntry>();
        CollectStaleEntries(downloads, 1, entries, ct);
        var (hits, blacklisted) = SpecialJudges.SelectStalePartials(entries, DateTime.UtcNow);
        long total = 0;
        foreach (var hit in hits)
        {
            total += hit.Size;
            item.ReportLines.Add($"{hit.FullPath}｜{Format.Bytes(hit.Size)}（最后修改 {hit.LastWriteUtc.ToLocalTime():yyyy-MM-dd}）");
        }
        if (blacklisted > 0)
            item.Warnings.Add(Loc.T($"有 {blacklisted} 个残件命中硬保护名单，已按红线跳过不报。", $"{blacklisted} partial file(s) hit the hard-protection list and were skipped, per the red line."));
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("这些是下载了一半就中断、又躺了至少 7 天的未完成残件（浏览器/下载器的半成品文件）。极清只报清单、不给删除入口——下载目录是你的地盘，删不删你自己定；还在下的千万别动，动了就得重下。", "These are unfinished downloads that stopped halfway and have sat there for at least 7 days. JiQing only lists them — your Downloads folder is your territory, deleting is your call. Do not touch anything still downloading; you would have to start over.");
        }
        return item;
    }

    /// <summary>
    /// 被遗忘的压缩包只报告（v0.3.9.0，三档）：只在系统盘上找单个
    /// ≥200 MB、最后修改 ≥180 天前的压缩包/镜像文件（.zip/.rar/.7z/
    /// .tar/.gz/.tgz/.bz2/.xz/.iso/.img/.wim）。v0.3.9.1 修正：v0.3.9.0
    /// 遍历所有固定盘，多盘机器把其他盘的大压缩包也报了出来（真机报到
    /// 800+ GB）且拖慢扫描——极清是 C 盘工具，范围收回系统盘，引擎侧
    /// 再按系统盘根复核一道。只扫用户活动区——程序区（Program Files、
    /// Windows、ProgramData）与任何 AppData 路径段一律排除，选择逻辑在
    /// 引擎 SelectForgottenArchives。Files 恒空、零删除入口（与
    /// downloads.stale / videos.oversized 同属按类型兜底家族）。
    /// </summary>
    private static ItemScanResult ScanForgottenArchives(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var programDirs = new List<string>();
        foreach (var sf in new[]
        {
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.CommonApplicationData,
        })
        {
            var p = Environment.GetFolderPath(sf);
            if (p.Length > 0) programDirs.Add(p);
        }

        var driveRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var (entries, _) = ReadDriveEntries(driveRoot, ct);
        var (hits, blacklisted, programArea) = SpecialJudges.SelectForgottenArchives(entries, DateTime.UtcNow, programDirs, driveRoot);
        long total = 0;
        foreach (var hit in hits)
        {
            total += hit.Size;
            item.ReportLines.Add(Loc.T(
                $"{hit.FullPath}｜{Format.Bytes(hit.Size)}（最后修改 {hit.LastWriteUtc.ToLocalTime():yyyy-MM-dd}）",
                $"{hit.FullPath} | {Format.Bytes(hit.Size)} (last modified {hit.LastWriteUtc.ToLocalTime():yyyy-MM-dd})"));
        }
        item.Skips.Blacklisted += blacklisted;
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T(
                "这些是单个 ≥200 MB、且至少半年没动过的压缩包或镜像文件，多半是下完就忘了的安装包、备份或整包下载。极清只报清单、不给删除入口——里面装的什么只有你知道，确认不要了请到资源管理器里自行处理。",
                "These are archive or image files of at least 200 MB each that have not been touched for at least six months — usually installers, backups or bulk downloads forgotten after downloading. JiQing only lists them and never offers a delete button — only you know what is inside; remove them in File Explorer if you are sure.");
        }
        if (programArea > 0)
            item.Warnings.Add(Loc.T($"有 {programArea} 个大压缩包位于程序区（Program Files / Windows / ProgramData 等），已按口径排除不报。",
                $"{programArea} large archive(s) sit in program areas (Program Files / Windows / ProgramData) and were excluded by design."));
        return item;
    }

    private static void CollectStaleEntries(string dir, int depth, List<RawEntry> entries, CancellationToken ct)
    {
        if (entries.Count > 20000) return;
        ct.ThrowIfCancellationRequested();
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir); } catch { return; }
        foreach (var f in files)
        {
            if (entries.Count > 20000) return;
            try
            {
                var fi = new FileInfo(f);
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                entries.Add(new RawEntry { FullPath = f, Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc });
            }
            catch { }
        }
        if (depth >= 3) return;
        IEnumerable<string> subs;
        try { subs = Directory.EnumerateDirectories(dir); } catch { return; }
        foreach (var sub in subs)
        {
            if (Scanner.IsReparse(sub)) continue;
            CollectStaleEntries(sub, depth + 1, entries, ct);
        }
    }

    /// <summary>下载目录定位：先查资源管理器的已知文件夹登记（用户可能把
    /// 下载挪到别的盘），读不到回落 %USERPROFILE%\Downloads。空间分析的
    /// 下载盘点节（AnalysisSession.BuildDownloads）共用同一口径，故 internal。</summary>
    internal static string ResolveDownloadsDir()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            if (key?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") is string v && !string.IsNullOrWhiteSpace(v))
            {
                var expanded = Environment.ExpandEnvironmentVariables(v);
                if (Directory.Exists(expanded)) return expanded;
            }
        }
        catch { }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return profile.Length > 0 ? Path.Combine(profile, "Downloads") : "";
    }

    /// <summary>
    /// 项目构建产物只报告（v0.3.8.5，三档）：用户目录四层内按项目标记认
    /// 产物目录（映射在引擎 ProjectArtifacts），再过 git 闸门——产物自身
    /// 是仓库的不报、在仓库里且有文件被 git 跟踪的不报、git 核实不了
    /// （没装 git/超时/报错）的保守不报，全在引擎 JudgeGate 收口。命中的
    /// 只量大小，永远不给删除入口。
    /// </summary>
    private static ItemScanResult ScanProjectArtifacts(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length == 0 || !Directory.Exists(profile)) return item;

        var candidates = new List<(string ProjectDir, string ArtifactDir)>();
        CollectProjectCandidates(profile, 0, candidates, ct);

        int skipTracked = 0, skipOwnGit = 0, skipUnverified = 0;
        bool? gitAvailable = null;
        var repoCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var (projectDir, artifactDir) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            bool ownGit = Directory.Exists(Path.Combine(artifactDir, ".git")) || File.Exists(Path.Combine(artifactDir, ".git"));
            var repoRoot = FindRepoRoot(projectDir, profile, repoCache);
            bool probeOk = false;
            int tracked = 0;
            if (!ownGit && repoRoot != null && gitAvailable != false)
            {
                var (ok, count, gitMissing) = GitTrackedCount(repoRoot, artifactDir);
                if (gitMissing) gitAvailable = false;
                else { gitAvailable = true; probeOk = ok; tracked = count; }
            }
            switch (ProjectArtifacts.JudgeGate(ownGit, repoRoot != null, probeOk, tracked))
            {
                case ProjectArtifacts.GateVerdict.SkipTracked: skipTracked++; continue;
                case ProjectArtifacts.GateVerdict.SkipOwnGitRepo: skipOwnGit++; continue;
                case ProjectArtifacts.GateVerdict.SkipUnverified: skipUnverified++; continue;
            }
            long bytes = MeasureDirBytes(artifactDir, ct);
            if (bytes <= 0) continue;
            total += bytes;
            item.ReportLines.Add($"{artifactDir}（项目 {projectDir}）｜{Format.Bytes(bytes)}");
        }
        if (skipTracked + skipOwnGit + skipUnverified > 0)
            item.Warnings.Add(Loc.T($"已按 git 闸门跳过 {skipTracked + skipOwnGit + skipUnverified} 个产物目录（被 git 跟踪 {skipTracked} 个、自身是仓库 {skipOwnGit} 个、无法核实 {skipUnverified} 个）——拿不准的一律不报。", $"Skipped {skipTracked + skipOwnGit + skipUnverified} artifact folder(s) at the git gate ({skipTracked} tracked by git, {skipOwnGit} repos themselves, {skipUnverified} unverifiable) — anything uncertain is never reported."));
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("这些是源码项目里的构建产物（node_modules、target、build 等），删了能重新装依赖/重新编译——但仍是你的工程现场，极清只报大小、不给删除入口。要清请在项目里自行删除，或用包管理器/构建工具自带的清理命令。", "These are build artifacts in source projects (node_modules, target, build, ...). Deleting them is recoverable by reinstalling dependencies / rebuilding — but they are still your work site, so JiQing only reports sizes. Delete them in the project yourself, or use the package manager / build tool cleanup commands.");
        }
        return item;
    }

    /// <summary>找项目候选：逐层看顶层文件名/子目录名认项目根。AppData、
    /// 点目录、产物目录本身一律不进（防把缓存区当项目、防遍历爆炸）；
    /// 链接目录不跟随；候选总数封顶 300。</summary>
    private static void CollectProjectCandidates(string dir, int depth, List<(string ProjectDir, string ArtifactDir)> candidates, CancellationToken ct)
    {
        if (candidates.Count >= 300) return;
        ct.ThrowIfCancellationRequested();
        string[] fileNames, subNames;
        try
        {
            fileNames = Directory.EnumerateFiles(dir).Select(p => Path.GetFileName(p)!).ToArray();
            subNames = Directory.EnumerateDirectories(dir).Select(p => Path.GetFileName(p)!).ToArray();
        }
        catch { return; }
        foreach (var rel in ProjectArtifacts.ArtifactDirsFor(fileNames, subNames))
        {
            var full = Path.Combine(dir, rel);
            if (Directory.Exists(full) && !Scanner.IsReparse(full))
                candidates.Add((dir, full));
            if (candidates.Count >= 300) return;
        }
        if (depth >= 4) return;
        foreach (var sub in subNames)
        {
            if (candidates.Count >= 300) return;
            if (sub.StartsWith('.')) continue;
            if (string.Equals(sub, "AppData", StringComparison.OrdinalIgnoreCase)) continue;
            if (NeverDescendDirs.Contains(sub)) continue;
            var full = Path.Combine(dir, sub);
            if (Scanner.IsReparse(full)) continue;
            CollectProjectCandidates(full, depth + 1, candidates, ct);
        }
    }

    private static readonly HashSet<string> NeverDescendDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "target", "build", "bin", "obj", "Library", "Temp", "Logs",
        ".gradle", ".next", ".nuxt", ".turbo", ".dart_tool", "__pypackages__",
        ".tox", ".nox", ".pytest_cache", ".mypy_cache", ".ruff_cache",
        "cmake-build-debug", "cmake-build-release",
    };

    /// <summary>从项目目录向上找最近的含 .git 的祖先（不越过用户目录）；
    /// 没有返回 null。结果按项目目录缓存，一批扫描里不重复爬。</summary>
    private static string? FindRepoRoot(string projectDir, string profile, Dictionary<string, string?> cache)
    {
        if (cache.TryGetValue(projectDir, out var cached)) return cached;
        string? found = null;
        var cur = projectDir;
        while (cur.Length >= profile.Length)
        {
            if (Directory.Exists(Path.Combine(cur, ".git")) || File.Exists(Path.Combine(cur, ".git"))) { found = cur; break; }
            if (string.Equals(cur, profile, StringComparison.OrdinalIgnoreCase)) break;
            var parent = Path.GetDirectoryName(cur);
            if (parent == null) break;
            cur = parent;
        }
        cache[projectDir] = found;
        return found;
    }

    /// <summary>git 闸门探针：git ls-files 数产物目录下被跟踪的文件数。
    /// git 没装（进程起不来）单独标记——调用方据此把整批在仓产物判为
    /// 「无法核实」；超时/非零退出同样算核实失败，保守不报。</summary>
    private static (bool Ok, int TrackedCount, bool GitMissing) GitTrackedCount(string repoRoot, string artifactDir)
    {
        try
        {
            var rel = Path.GetRelativePath(repoRoot, artifactDir).Replace('\\', '/');
            var psi = new ProcessStartInfo("git")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = repoRoot,
            };
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(repoRoot);
            psi.ArgumentList.Add("ls-files");
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(rel);
            using var proc = Process.Start(psi);
            if (proc == null) return (false, 0, true);
            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(10_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, 0, false);
            }
            if (proc.ExitCode != 0) return (false, 0, false);
            int count = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
            return (true, count, false);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (false, 0, true);
        }
        catch
        {
            return (false, 0, false);
        }
    }

    /// <summary>
    /// 剪映草稿只报告（v0.3.7.9，三档）：量草稿工程目录
    /// （%LocalAppData%\JianyingPro\User Data\Projects\com.lveditor.draft）
    /// 整体大小。草稿是工程数据且手删会留「幽灵草稿」索引残留——只进
    /// ReportBytes 展示，永远不给删除入口，处置指路剪映内删草稿/改位置。
    /// </summary>
    private static ItemScanResult ScanJianyingDrafts(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dir = Path.Combine(localApp, @"JianyingPro\User Data\Projects\com.lveditor.draft");
        var picked = SpecialJudges.SelectReportDirs(
            new List<(string Label, string Dir)> { ("剪映草稿目录", dir) }, p => Directory.Exists(p));
        long total = 0;
        foreach (var (label, d) in picked)
        {
            long bytes = MeasureDirBytes(d, ct);
            if (bytes <= 0) continue;
            total += bytes;
            item.ReportLines.Add($"{label}：{d}｜{Format.Bytes(bytes)}");
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("这些是剪映的草稿工程（每个草稿都存了一份素材副本），极清只报大小、不提供删除入口——手工删文件夹会留下打不开的「幽灵草稿」。想清：打开剪映，在草稿列表里删不用的草稿，或在设置里把草稿位置改到别的盘。", "These are Jianying draft projects (each draft keeps its own copy of the media). JiQing only reports the size — deleting folders by hand leaves broken 'ghost drafts'. To clear: open Jianying and delete unused drafts in the draft list, or move the draft location to another drive in settings.");
        }
        return item;
    }

    /// <summary>
    /// WPS 云文档本地副本只报告（v0.3.8，B5，三档）：量用户目录下的
    /// WPS Cloud Files 同步目录整体。副本与本地独有文件分不清——只进
    /// ReportBytes 展示，永远不给删除入口，处置指路 WPS 内确认同步后
    /// 清本地缓存/改位置。路径经双源核实（B 站评论区狩猎实测＋公开教程）。
    /// </summary>
    private static ItemScanResult ScanWpsCloudFiles(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (userProfile.Length == 0) return item;
        var dir = Path.Combine(userProfile, "WPS Cloud Files");
        var picked = SpecialJudges.SelectReportDirs(
            new List<(string Label, string Dir)> { ("WPS 云文档本地目录", dir) }, p => Directory.Exists(p));
        long total = 0;
        foreach (var (label, d) in picked)
        {
            long bytes = MeasureDirBytes(d, ct);
            if (bytes <= 0) continue;
            total += bytes;
            item.ReportLines.Add($"{label}：{d}｜{Format.Bytes(bytes)}");
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("这是 WPS 云文档在本地的同步副本，极清只报大小、不提供删除入口——里面可能混着只在本地、还没同步上云的文件，手工删了就是真丢。想腾空间：先在 WPS 里确认云文档都同步完了，再到 WPS 的云文档设置里清本地缓存，或者把云文档位置改到别的盘。", "These are local synced copies of WPS cloud documents. JiQing only reports the size — files that exist only locally and have not synced yet may be mixed in, and deleting them by hand loses them for real. To free space: first make sure everything is synced in WPS, then clear the local cache in WPS cloud document settings, or move the cloud folder to another drive.");
        }
        return item;
    }

    // ---------------- 录屏/录像只报告批（v0.3.8.4，三档） ----------------
    // 录屏全是用户成果：本批七条（含大视频兜底）只进 ReportLines/
    // ReportBytes 纯展示口径，永远不给 Files、永远没有删除入口；清理
    // 执行对三档整项跳过，是数据层之外的第二重保险。

    /// <summary>
    /// 只报告目录批的共用量测：候选收敛走引擎 SelectReportDirs（不存在
    /// 丢弃/同目录去重/父子防重复计），逐个量大小进 ReportLines 与
    /// ReportBytes——与 MobileSync/剪映/WPS 三项同一红线。note 只在
    /// 量到内容时才挂（没量到就是干净，不刷说明）。
    /// </summary>
    private static ItemScanResult ScanReportDirs(CleanRule rule, List<(string Label, string Dir)> candidates, string note, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var picked = SpecialJudges.SelectReportDirs(candidates, p => Directory.Exists(p));
        long total = 0;
        foreach (var (label, d) in picked)
        {
            long bytes = MeasureDirBytes(d, ct);
            if (bytes <= 0) continue;
            total += bytes;
            item.ReportLines.Add($"{label}：{d}｜{Format.Bytes(bytes)}");
        }
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = note;
        }
        return item;
    }

    /// <summary>Steam 游戏录制候选：&lt;Steam&gt;\userdata\&lt;账号ID&gt;\gamerecordings，
    /// 每个账号一条。安装目录与引擎 %Steam% 同源（PathSafety 构造时从注册表
    /// 注入）；读不到（未装 Steam）返回空表、整项不报。账号段只认纯数字
    /// （Steam 账号目录即数字 ID），其余子目录不猜。</summary>
    private static List<(string Label, string Dir)> SteamGameRecordingDirs()
    {
        var list = new List<(string Label, string Dir)>();
        var steam = new PathSafety().GetVar("Steam");
        if (string.IsNullOrWhiteSpace(steam)) return list;
        var userdata = Path.Combine(steam, "userdata");
        if (!Directory.Exists(userdata)) return list;
        List<string> accounts;
        try { accounts = Directory.EnumerateDirectories(userdata).ToList(); }
        catch { return list; }
        foreach (var acc in accounts)
        {
            var id = Path.GetFileName(acc);
            if (id.Length == 0 || !id.All(char.IsDigit)) continue;
            list.Add((Loc.T($"Steam 账号 {id} 的游戏录制目录", $"Game recording folder of Steam account {id}"), Path.Combine(acc, "gamerecordings")));
        }
        return list;
    }

    /// <summary>Game Bar 录像候选：视频文件夹下的 Captures（SpecialFolder
    /// 跟随用户对「视频」库的重定向，默认即 %USERPROFILE%\Videos）。</summary>
    private static List<(string Label, string Dir)> GameBarCaptureDirs()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (videos.Length == 0) return new List<(string Label, string Dir)>();
        return new() { (Loc.T("Game Bar 录像目录", "Game Bar captures folder"), Path.Combine(videos, "Captures")) };
    }

    /// <summary>AMD ReLive 录像候选：视频文件夹下的 Radeon ReLive。</summary>
    private static List<(string Label, string Dir)> AmdReliveDirs()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (videos.Length == 0) return new List<(string Label, string Dir)>();
        return new() { (Loc.T("AMD ReLive 录像目录", "AMD ReLive recordings folder"), Path.Combine(videos, "Radeon ReLive")) };
    }

    /// <summary>Bandicam 录像候选：文档文件夹下的 Bandicam（默认即
    /// %USERPROFILE%\Documents\Bandicam）。</summary>
    private static List<(string Label, string Dir)> BandicamDirs()
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (docs.Length == 0) return new List<(string Label, string Dir)>();
        return new() { (Loc.T("Bandicam 录像目录", "Bandicam recordings folder"), Path.Combine(docs, "Bandicam")) };
    }

    /// <summary>LoL 候选：文档下 League of Legends 与 LeagueofLegends 两种
    /// 拼写各一条，leaf 为 Replays/Highlights，purpose 只喂展示标签。</summary>
    private static List<(string Label, string Dir)> LolDirs(string leaf, string purpose, string purposeEn)
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (docs.Length == 0) return new List<(string Label, string Dir)>();
        return new()
        {
            (Loc.T($"英雄联盟{purpose}目录（League of Legends）", $"League of Legends {purposeEn} folder (League of Legends)"), Path.Combine(docs, "League of Legends", leaf)),
            (Loc.T($"英雄联盟{purpose}目录（LeagueofLegends）", $"League of Legends {purposeEn} folder (LeagueofLegends)"), Path.Combine(docs, "LeagueofLegends", leaf)),
        };
    }

    private static ItemScanResult ScanSteamGameRecordings(CleanRule rule, CancellationToken ct)
        => ScanReportDirs(rule, SteamGameRecordingDirs(),
            Loc.T("这些是 Steam 游戏录制的录像（含后台滚动录制留下的原始会话），极清只报大小、不提供删除入口。想清：打开 Steam，在录制片段库里删不要的，或到「设置 → 游戏录制」关掉后台录制/改小保留时长——注意在资源管理器里删掉导出的剪辑后，原始录制会话可能还留着，得在 Steam 里处理才会释放。", "These are Steam game recordings (including raw sessions left by background recording). JiQing only reports sizes. To clear: delete clips in Steam's recording library, or turn off background recording / shorten retention in Settings → Game Recording. Note: deleting exported clips in Explorer may leave the raw sessions behind — handle them in Steam to actually free the space."), ct);

    private static ItemScanResult ScanGameBarCaptures(CleanRule rule, CancellationToken ct)
        => ScanReportDirs(rule, GameBarCaptureDirs(),
            Loc.T("这些是 Xbox Game Bar 录下的游戏片段，极清只报大小、不提供删除入口。想清：打开 Game Bar 的「图库」删不要的片段，或到「设置 → 游戏 → 捕获」把保存位置改到别的盘。", "These are game clips recorded by Xbox Game Bar. JiQing only reports sizes. To clear: delete clips in Game Bar's Gallery, or move the save location in Settings → Gaming → Captures."), ct);

    private static ItemScanResult ScanAmdRelive(CleanRule rule, CancellationToken ct)
        => ScanReportDirs(rule, AmdReliveDirs(),
            Loc.T("这些是 AMD ReLive 录下的视频，极清只报大小、不提供删除入口。想清：在 AMD Software 的录制设置里删不要的/改保存位置；用不上即时回放的话顺手关掉——它一直在后台滚动录。", "These are videos recorded by AMD ReLive. JiQing only reports sizes. To clear: delete unwanted ones or change the save location in AMD Software recording settings; if you do not use Instant Replay, turn it off — it records continuously in the background."), ct);

    private static ItemScanResult ScanBandicamOutput(CleanRule rule, CancellationToken ct)
        => ScanReportDirs(rule, BandicamDirs(),
            Loc.T("这些是 Bandicam 的录屏输出，极清只报大小、不提供删除入口。想清：在 Bandicam 里确认不要的自行删除，或到「常规 → 输出文件夹」把落点改到别的盘。", "These are Bandicam screen recordings. JiQing only reports sizes. To clear: delete the ones you do not need, or change the output folder in Bandicam (General → Output folder) to another drive."), ct);

    private static ItemScanResult ScanLolReplays(CleanRule rule, CancellationToken ct)
        => ScanReportDirs(rule, LolDirs("Replays", "回放", "replays"),
            Loc.T("这些是英雄联盟的对局回放（.rofl 观战数据），极清只报大小、不提供删除入口。游戏版本一更新，旧回放基本就打不开了——确认不要了可以在资源管理器里自行删除；不想再攒，可以在客户端设置里关掉自动保存回放。", "These are League of Legends match replays (.rofl spectator data). JiQing only reports sizes. Old replays usually stop working after a game update — delete them in Explorer if you are sure, or turn off automatic replay saving in the client settings."), ct);

    private static ItemScanResult ScanLolHighlights(CleanRule rule, CancellationToken ct)
        => ScanReportDirs(rule, LolDirs("Highlights", "精彩集锦", "highlights"),
            Loc.T("这些是英雄联盟精彩集锦录下来的视频，极清只报大小、不提供删除入口。想清：在游戏客户端的「精彩集锦」里删不要的，或在资源管理器里确认后自行删除。", "These are videos recorded by League of Legends Highlights. JiQing only reports sizes. To clear: delete them in the client's Highlights section, or confirm and delete them in Explorer."), ct);

    /// <summary>六条专项录屏规则的候选目录全集（大视频兜底的覆盖排除
    /// 范围）：与各 Scan 方法同一批构建器现算，不依赖扫描顺序与彼此的
    /// 扫描结果——哪条规则先跑、跑没跑，都不影响排除口径。</summary>
    private static List<string> RecordingCoveredDirs()
    {
        var dirs = new List<string>();
        void Add(List<(string Label, string Dir)> c) { foreach (var (_, d) in c) dirs.Add(d); }
        Add(SteamGameRecordingDirs());
        Add(GameBarCaptureDirs());
        Add(AmdReliveDirs());
        Add(BandicamDirs());
        Add(LolDirs("Replays", "回放", "replays"));
        Add(LolDirs("Highlights", "精彩集锦", "highlights"));
        return dirs;
    }

    /// <summary>
    /// 异常占地的大视频文件（v0.3.8.4，膨胀日志/转储的姊妹项、三档只
    /// 报告）：借全盘记录按名+大小兜底，边界由引擎 SelectOversizedVideos
    /// 先行排除——六条专项录屏规则已按目录报过的范围不重复计（覆盖计数
    /// 在警告行里如实报出）。命中只进 ReportLines/ReportBytes，永远不进
    /// Files：视频是用户成果，本项从数据层就没有删除入口。命中文件逐个
    /// 用 Scanner.IsReparse 复查（与大日志/大转储同口径），链接不跟随。
    /// </summary>
    private static ItemScanResult ScanBigVideos(CleanRule rule, CancellationToken ct)
    {
        var item = new ItemScanResult { Rule = rule };
        var driveRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var (raw, routeNote) = ReadDriveEntries(driveRoot, ct);
        var (hits, blacklisted, covered) = SpecialJudges.SelectOversizedVideos(raw, RecordingCoveredDirs());
        long total = 0;
        int reparse = 0;
        foreach (var h in hits)
        {
            if (Scanner.IsReparse(h.FullPath)) { reparse++; continue; }
            total += h.Size;
            item.ReportLines.Add($"{h.FullPath}｜{Format.Bytes(h.Size)}");
        }
        item.Skips.Blacklisted += blacklisted;
        item.Skips.ReparseSkipped += reparse;
        item.Warnings.Add(Loc.T($"扫描路线：{routeNote}；范围为系统盘全盘，只报单个 ≥ 1 GB 的视频文件；专项录屏规则已报过的目录不重复计（{covered} 个）", $"Scan route: {routeNote}; covers the whole system drive, single video files ≥ 1 GB only; folders already reported by the recording rules are not double-counted ({covered})"));
        if (total > 0)
        {
            item.ReportBytes = total;
            item.Note = Loc.T("这些大视频只报告、不提供删除入口——都是你自己的录屏/录像，确认不要了请到资源管理器里自行处理。", "These large videos are report-only — they are your own recordings; if you are sure you do not need them, handle them in File Explorer.");
        }
        return item;
    }

    private static ItemScanResult ScanDeliveryOpt(CleanRule rule)
    {
        var item = new ItemScanResult { Rule = rule };
        item.Note = Loc.T("大小由系统统计；清理时调用系统命令 Delete-DeliveryOptimizationCache，不进极.后悔箱。", "Size reported by the system; cleanup calls the system command Delete-DeliveryOptimizationCache and does not use Ji Regret Box.");
        return item;
    }

    /// <summary>系统盘根（VolumeCache 处理器的卷参数口径，如 C:\）。</summary>
    private static string SystemVolumeRoot()
        => Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

    /// <summary>
    /// VolumeCache 系统委托项的扫描（v0.3.6）：与传递优化同一口径——大小由
    /// 系统报、清理由系统执行。未提权时系统处理器不报数（Initialize 成功
    /// 也只给 0/失败），如实只给说明不给数字；提权后问得到多少报多少，
    /// 问不到（处理器缺失/接口失败）同样退回说明口径，不编造大小。
    /// </summary>
    private static ItemScanResult ScanVolumeCache(CleanRule rule)
    {
        var item = new ItemScanResult { Rule = rule };
        if (!VolumeCacheHandlers.ByRuleId.TryGetValue(rule.Id, out var handler))
        {
            item.Note = Loc.T("本项的系统处理器映射缺失，已跳过。", "The system handler mapping for this item is missing; skipped.");
            return item;
        }
        if (!IsElevated())
        {
            item.Note = Loc.T("大小由系统统计（需以管理员身份运行才报数）；清理时调用系统接口执行，不进极.后悔箱。", "Size reported by the system (only when running as administrator); cleanup calls the system API and does not use Ji Regret Box.");
            return item;
        }
        long used = VolumeCacheHost.QuerySpaceUsed(handler, SystemVolumeRoot());
        if (used > 0)
        {
            item.Note = Loc.T("大小由系统统计；清理时调用系统接口执行，不进极.后悔箱。", "Size reported by the system; cleanup calls the system API and does not use Ji Regret Box.");
            // 用一个虚拟命中承载大小显示（不参与隔离，与回收站同口径）
            item.Files.Add(new FileHit { Path = SystemVolumeRoot(), Size = used, LastWriteUtc = DateTime.UtcNow });
        }
        else if (used == 0)
        {
            item.Note = Loc.T("系统报告本项当前没有可清理的内容。", "The system reports nothing cleanable for this item right now.");
        }
        else
        {
            item.Note = Loc.T("系统这次没有报出大小；清理时仍可调用系统接口执行，不进极.后悔箱。", "The system did not report a size this time; cleanup can still call the system API and does not use Ji Regret Box.");
        }
        return item;
    }

    // ---------------- 快捷方式 ----------------

    private static ItemScanResult ScanShortcuts(CleanRule rule)
    {
        var item = new ItemScanResult { Rule = rule };
        var dirs = new List<string>();
        void AddDir(string? p) { if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) dirs.Add(p); }
        AddDir(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddDir(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        AddDir(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu));
        AddDir(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu));
        AddDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Internet Explorer\Quick Launch"));
        AddDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs)
        {
            IEnumerable<string> lnks;
            try { lnks = Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories); } catch { continue; }
            foreach (var lnk in lnks)
            {
                if (!seen.Add(lnk)) continue;
                string? target;
                try { target = ResolveShortcutTarget(lnk); } catch { continue; }
                var verdict = SpecialJudges.JudgeShortcut(target,
                    p => File.Exists(p) || Directory.Exists(p),
                    root =>
                    {
                        try
                        {
                            var di = new DriveInfo(root);
                            if (!di.IsReady) return SpecialJudges.DriveKind.Missing;
                            return di.DriveType switch
                            {
                                DriveType.Fixed => SpecialJudges.DriveKind.Fixed,
                                DriveType.Removable => SpecialJudges.DriveKind.Removable,
                                DriveType.Network => SpecialJudges.DriveKind.Network,
                                _ => SpecialJudges.DriveKind.Unknown
                            };
                        }
                        catch { return SpecialJudges.DriveKind.Missing; }
                    });
                if (verdict == SpecialJudges.ShortcutVerdict.Invalid)
                {
                    try
                    {
                        var fi = new FileInfo(lnk);
                        item.Files.Add(new FileHit { Path = lnk, Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc });
                        item.ReportLines.Add($"{lnk} → {target}");
                    }
                    catch { }
                }
            }
        }
        return item;
    }

    /// <summary>用 WScript.Shell COM 解析 .lnk 目标（仅 Windows）。</summary>
    private static string? ResolveShortcutTarget(string lnkPath)
    {
        object? shell = null, shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return null;
            shell = Activator.CreateInstance(shellType);
            shortcut = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
            var target = shortcut!.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, shortcut, null) as string;
            return string.IsNullOrWhiteSpace(target) ? null : Environment.ExpandEnvironmentVariables(target);
        }
        finally
        {
            if (shortcut != null) Marshal.FinalReleaseComObject(shortcut);
            if (shell != null) Marshal.FinalReleaseComObject(shell);
        }
    }

    // ---------------- 卸载残留 ----------------

    public static List<SpecialJudges.UninstallEntryInfo> ReadUninstallEntries()
    {
        var entries = new List<SpecialJudges.UninstallEntryInfo>();
        var views = new[] { RegistryView.Registry64, RegistryView.Registry32 };
        foreach (var view in views)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall == null) continue;
                foreach (var subName in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = uninstall.OpenSubKey(subName);
                        if (sub == null) continue;
                        var name = sub.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        entries.Add(new SpecialJudges.UninstallEntryInfo
                        {
                            DisplayName = name,
                            UninstallString = sub.GetValue("UninstallString") as string ?? "",
                            InstallLocation = sub.GetValue("InstallLocation") as string ?? "",
                            SystemComponent = (sub.GetValue("SystemComponent") as int? ?? 0) == 1,
                            RegistryPath = $@"HKLM\{view}\...\Uninstall\{subName}"
                        });
                    }
                    catch { }
                }
            }
            catch { }
        }
        try
        {
            using var hkcu = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (hkcu != null)
                foreach (var subName in hkcu.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = hkcu.OpenSubKey(subName);
                        if (sub == null) continue;
                        var name = sub.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        entries.Add(new SpecialJudges.UninstallEntryInfo
                        {
                            DisplayName = name,
                            UninstallString = sub.GetValue("UninstallString") as string ?? "",
                            InstallLocation = sub.GetValue("InstallLocation") as string ?? "",
                            SystemComponent = (sub.GetValue("SystemComponent") as int? ?? 0) == 1,
                            RegistryPath = $@"HKCU\...\Uninstall\{subName}"
                        });
                    }
                    catch { }
                }
        }
        catch { }
        return entries;
    }

    private static ItemScanResult ScanUninstallOrphans(CleanRule rule, out List<SpecialJudges.UninstallEntryInfo> orphans)
    {
        var item = new ItemScanResult { Rule = rule };
        orphans = new List<SpecialJudges.UninstallEntryInfo>();
        foreach (var e in ReadUninstallEntries())
        {
            if (SpecialJudges.IsOrphanedUninstallEntry(e, p => File.Exists(p) || Directory.Exists(p)))
            {
                orphans.Add(e);
                item.ReportLines.Add($"{e.DisplayName}（卸载程序：{e.UninstallString}）");
            }
        }
        if (orphans.Count > 0) item.Note = Loc.T($"发现 {orphans.Count} 条孤立卸载条目，只报告不删除（v0.1）", $"Found {orphans.Count} orphaned uninstall entries — report only, never deleted");
        return item;
    }

    private static ItemScanResult ScanAppVersions(CleanRule rule, Scanner scanner)
    {
        var item = new ItemScanResult { Rule = rule };
        var running = Scanner.CurrentProcessNames();
        var apps = new[]
        {
            (Name: "Edge", Dir: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application"), Exe: "msedge.exe"),
            (Name: "Edge", Dir: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\Edge\Application"), Exe: "msedge.exe"),
            (Name: "Chrome", Dir: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application"), Exe: "chrome.exe"),
            (Name: "Chrome", Dir: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application"), Exe: "chrome.exe"),
            // EdgeCore（v0.3.4，来源：肥鱼对照）：Edge 的共享运行时目录，同样按版本分子目录；
            // 沿用同一判定——没有任何版本目录含 msedge.exe 就判定不了现行版本、整项不列。
            (Name: "EdgeCore", Dir: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\EdgeCore"), Exe: "msedge.exe"),
            (Name: "EdgeCore", Dir: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\EdgeCore"), Exe: "msedge.exe"),
        };
        foreach (var app in apps)
        {
            if (!Directory.Exists(app.Dir)) continue;
            if (running.Contains(app.Exe)) { item.Warnings.Add(Loc.T($"{app.Name} 正在运行，其旧版本目录已跳过", $"{app.Name} is running; its old-version folders were skipped")); continue; }
            var subdirs = new List<(string, bool)>();
            try
            {
                foreach (var d in Directory.EnumerateDirectories(app.Dir))
                    subdirs.Add((Path.GetFileName(d), File.Exists(Path.Combine(d, app.Exe))));
            }
            catch { continue; }
            foreach (var old in SpecialJudges.JudgeOldVersionDirs(subdirs))
            {
                var full = Path.Combine(app.Dir, old);
                var (files, skips) = Scanner.CollectTreeFiles(full);
                item.Files.AddRange(files);
                item.Skips.Merge(skips);
                item.ReportLines.Add($"{app.Name} 旧版本目录：{full}");
            }
        }
        // 剪映专业版（v0.3.4 追加）与 CapCut（v0.3.29.0 并入，同构）：
        // %LocalAppData%\JianyingPro\Apps\<版本号>\、
        // %LocalAppData%\CapCut\Apps\<版本号>\，每代一整套程序，判定口径
        // 与浏览器不同——完整代（含主程序 exe）里版本号最高者为现行，
        // 其余完整代为旧版，判定不了就不列（引擎
        // JudgeOldVersionDirsByHighest）；各自运行中整项跳过并警告。
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var genApps = new[]
        {
            (Name: "剪映专业版", NameEn: "Jianying Pro", Dir: Path.Combine(localApp, @"JianyingPro\Apps"), Exe: "JianyingPro.exe"),
            (Name: "CapCut", NameEn: "CapCut", Dir: Path.Combine(localApp, @"CapCut\Apps"), Exe: "CapCut.exe"),
        };
        foreach (var app in genApps)
        {
            if (!Directory.Exists(app.Dir)) continue;
            if (running.Contains(app.Exe)) { item.Warnings.Add(Loc.T($"{app.Name} 正在运行，其旧版本目录已跳过", $"{app.NameEn} is running; its old-version folders were skipped")); continue; }
            var subdirs = new List<(string, bool)>();
            try
            {
                foreach (var d in Directory.EnumerateDirectories(app.Dir))
                    subdirs.Add((Path.GetFileName(d), File.Exists(Path.Combine(d, app.Exe))));
            }
            catch { subdirs.Clear(); }
            foreach (var old in SpecialJudges.JudgeOldVersionDirsByHighest(subdirs))
            {
                var full = Path.Combine(app.Dir, old);
                var (files, skips) = Scanner.CollectTreeFiles(full);
                item.Files.AddRange(files);
                item.Skips.Merge(skips);
                item.ReportLines.Add($"{app.Name} 旧版本目录：{full}");
            }
        }
        return item;
    }

    private static ItemScanResult ScanEmptyDirs(CleanRule rule)
    {
        var item = new ItemScanResult { Rule = rule };
        var installed = ReadUninstallEntries().Select(e => e.DisplayName).ToList();
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        };
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            IEnumerable<string> subs;
            try { subs = Directory.EnumerateDirectories(root); } catch { continue; }
            foreach (var sub in subs)
            {
                try
                {
                    if (Scanner.IsReparse(sub)) continue;
                    if (Directory.EnumerateFileSystemEntries(sub).Any()) continue; // 非空
                    var name = Path.GetFileName(sub);
                    if (SpecialJudges.IsLeftoverEmptyDir(name, installed))
                        item.ReportLines.Add(sub);
                }
                catch { }
            }
        }
        if (item.ReportLines.Count > 0) item.Note = Loc.T($"发现 {item.ReportLines.Count} 个疑似残留空目录，只报告不删除（v0.1）", $"Found {item.ReportLines.Count} suspected leftover empty folders — report only, never deleted");
        return item;
    }

    // ---------------- 清理执行 ----------------

    /// <summary>
    /// 读某盘可用空间，读不到回 -1（v0.3.7.7 设备隔离；v0.3.7.8 改走
    /// 探活中枢）：清理前后的实测差只是报告的一项读数，设备异常时宁可
    /// 记「未测得」，不许为它把整场清理（尤其已经干完的那一头）赔进去。
    /// 实现在 DriveProbeHub.SafeFreeSpace：缓存有结算用缓存、没有才在
    /// 这条后台链路上直读一次并回喂缓存。
    /// </summary>
    private static long SafeFreeSpace(string root) => DriveProbeHub.SafeFreeSpace(root);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);
    private const uint SHERB_NOCONFIRMATION = 0x1, SHERB_NOPROGRESSUI = 0x2, SHERB_NOSOUND = 0x4;

    /// <summary>
    /// 执行清理。sourceLabel（v0.3.19.0）：非空＝这批来自某个专页（如
    /// QQ/微信专清页），隔离批次来源与历史摘要都带上它——历史页一眼能
    /// 看出这批是哪儿清的；首页清理不传、沿用「清理」口径不变。
    /// </summary>
    public static async Task<CleanReport> CleanAsync(List<ItemScanResult> selected, bool dryRun, CancellationToken ct, IProgress<string>? progress = null, string? sourceLabel = null, bool chatScope = false)
    {
        return await Task.Run(() =>
        {
            var report = new CleanReport { TimeUtc = DateTime.UtcNow, DryRun = dryRun };
            // 实测差按盘测（v0.3.28.0 修真 bug）：旧版只量系统盘可用空间——
            // 清的是别的盘（如专清数据在 H 盘）时，报告里的「实测释放」
            // 量的是没动的 C 盘，数字纯属误导（2026-12-09 真机：H 盘直删
            // 73.73 GB，报告写 2.90 MB）。改成：本批文件涉及的每个盘各量
            // 一次，外加隔离区所在盘（文件搬进隔离区，那个盘的可用会降，
            // 一并入账才对得上「到底真释放了多少」）；逐盘差额进报告的
            // 按盘明细，总实测差＝各盘差额之和。任一盘读不到就只缺那一
            // 盘，全读不到才记未测得。
            var measureRoots = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in selected)
                foreach (var f in it.Files)
                {
                    var r0 = Path.GetPathRoot(f.Path);
                    if (!string.IsNullOrEmpty(r0)) measureRoots.Add(r0);
                }
            try
            {
                var qr = Path.GetPathRoot(WebState.Quarantine.Root);
                if (!string.IsNullOrEmpty(qr)) measureRoots.Add(qr);
            }
            catch { }
            if (measureRoots.Count == 0) measureRoots.Add(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\");
            var freeBeforeMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var r0 in measureRoots) freeBeforeMap[r0] = SafeFreeSpace(r0);
            report.EstimatedBytes = selected.Where(s => !s.Rule.NoQuarantine).Sum(s => s.TotalSize);

            // 专清整批分流（v0.3.22.0；A8 v0.3.23.0 补存量口径）：专清量级
            // （群图片单项可达上百 GB）经常装不进隔离区——整批超过隔离区
            // 可用额（上限 − 当前存量）就整批直删、不进隔离区；装得下仍
            // 整批进隔离区。判定收敛在 ForecastChatBatch 一处（引擎
            // DecideBatchDisposal 是其核心），桥接层 A3 过锁预判与本处
            // 执行共用它，不许各算各的。首页清理不传 chatScope，永远全
            // 走隔离区，口径一字不变。
            var forecast = ForecastChatBatch(selected, chatScope);
            long batchBytes = forecast.BatchBytes;
            bool directBatch = forecast.DirectDelete;
            if (directBatch)
                report.Notes.Add(dryRun
                    ? Loc.T($"本批共 {Format.Bytes(batchBytes)}，超过极.后悔箱可用额（上限 {WebState.Settings.QuarantineCapGB:F0} GB，已存 {Format.Bytes(forecast.UsedBytes)}）装不下：真实清理时将整批直接删除、不进极.后悔箱、不可恢复（本次演习未执行）。",
                        $"This batch totals {Format.Bytes(batchBytes)} — over the room left in Ji Regret Box (cap {WebState.Settings.QuarantineCapGB:F0} GB, {Format.Bytes(forecast.UsedBytes)} already held), so it cannot be held: a real cleanup would delete it all directly, with no Ji Regret Box and no recovery (dry run — nothing was executed).")
                    : Loc.T($"本批共 {Format.Bytes(batchBytes)}，超过极.后悔箱可用额（上限 {WebState.Settings.QuarantineCapGB:F0} GB，已存 {Format.Bytes(forecast.UsedBytes)}）装不下：将整批直接删除、不进极.后悔箱、不可恢复（逐项实际删除数见下方明细）。",
                        $"This batch totals {Format.Bytes(batchBytes)} — over the room left in Ji Regret Box (cap {WebState.Settings.QuarantineCapGB:F0} GB, {Format.Bytes(forecast.UsedBytes)} already held), so it cannot be held: it will be deleted directly, with no Ji Regret Box and no recovery (per-item actuals below)."));

            var elevated = IsElevated();
            if (!dryRun) EnforceQuarantineCap(); // F7：真实清理前先按上限淘汰最旧批次（演习不动任何文件，不淘汰）
            // F4：演习模式不建真批次——用内存批次组报告，隔离区不落任何盘，
            // 不会出现磁盘上不存在的幽灵批次/条目，报告也不再展示演习批次号。
            var batch = dryRun ? new QuarantineBatch { Source = Loc.T("演习运行", "Dry run") } : WebState.Quarantine.CreateBatch(sourceLabel ?? Loc.T("清理", "Cleanup"));
            report.BatchId = dryRun ? "" : batch.BatchId;
            bool batchUsed = false;
            // 失败呈现（v0.2.0.4）：逐文件原始错误先攒着，循环后统一归类——占用/无权限/
            // 已不存在计入跳过计数（不是失败），其他类按规则给人话计数行；英文原文只落日志。
            var rawErrors = new List<string>();
            var otherByRule = new Dictionary<string, int>();
            // 错误归类（通用路径与大日志分流共用同一口径，避免三处复制后漂移）
            void ClassifyError(string ruleName, string e)
            {
                rawErrors.Add($"{ruleName}：{e}");
                switch (CleanErrorClassifier.Classify(e))
                {
                    case CleanSkipKind.Locked: report.LockedSkips++; break;
                    case CleanSkipKind.Denied: report.DeniedSkips++; break;
                    case CleanSkipKind.Missing: report.MissingSkips++; break;
                    default: otherByRule[ruleName] = otherByRule.GetValueOrDefault(ruleName) + 1; break;
                }
            }
            // 本批已进隔离区的字节数（大日志分流的 used 口径之一；dryRun 的内存
            // 批次同样记账，演习与真实清理用同一判定、同一文案）
            long runQuarantinedBytes = 0;
            long BatchQuarantined() => batch.Entries.Where(e => e.Status == "Quarantined").Sum(e => e.Size);

            // 看删分离的删侧（v0.3.17.0）：进程守卫在清理执行前统一复查一次
            // 当前进程——扫描时在跑、现在已关的照常清；现在还在跑的整项跳过
            // 并在报告里明说（与扫描侧的 RunningGuards 提示同一口径）。
            var runningAtClean = Scanner.CurrentProcessNames();
            foreach (var item in selected)
            {
                ct.ThrowIfCancellationRequested();
                var rule = item.Rule;
                progress?.Report($"正在处理：{rule.Name}");

                if (rule.Tier == Tier.Three) { report.Notes.Add(Loc.T($"{rule.Name}：只报告项，已跳过", $"{Loc.Pick(rule.Name, rule.NameEn)}: report-only item, skipped")); continue; }
                var guardHit = rule.SkipIfProcessRunning.FirstOrDefault(pr => runningAtClean.Contains(pr));
                if (guardHit != null)
                {
                    report.SkippedFiles += item.Files.Count;
                    report.Notes.Add(Loc.T($"{rule.Name}：{guardHit} 正在运行，本项已跳过（关闭后可清）", $"{Loc.Pick(rule.Name, rule.NameEn)}: {guardHit} is running; this item was skipped (close it and clean again)"));
                    continue;
                }
                if (rule.NeedsAdmin && !elevated)
                {
                    report.SkippedFiles += item.Files.Count;
                    report.DeniedSkips += item.Files.Count;
                    continue;
                }

                if (rule.Special == "recyclebin")
                {
                    if (!dryRun)
                    {
                        // v0.3.4：系统接口只认登记项——索引损坏（E_UNEXPECTED）时
                        // 直接失败，孤儿 $R（索引丢失、资源管理器看不见）它也带不走。
                        // 流程改为：接口先行 → 物理复核 → 有残留就直清扫净 → 再复核，
                        // 结果由引擎 JudgeRecycleOutcome 判定后按四种口径如实报告。
                        var rbRoot = RecycleBinRoot();
                        // 接口只清系统盘（与扫描测量、卡面文案同一口径；旧版传 null
                        // 会连其他盘一起清，账却只记在系统盘上，本版对齐）
                        var hr = SHEmptyRecycleBin(IntPtr.Zero, Path.GetPathRoot(rbRoot), SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
                        var (afterApi, _) = MeasureRecycleBin(rbRoot);
                        long swept = 0;
                        if (afterApi > 0) swept = SweepRecycleBin(rbRoot);
                        var (remaining, _) = MeasureRecycleBin(rbRoot);
                        switch (SpecialJudges.JudgeRecycleOutcome(hr, swept, remaining))
                        {
                            case SpecialJudges.RecycleOutcome.ApiClean:
                                report.ProcessedFiles += 1;
                                break;
                            case SpecialJudges.RecycleOutcome.ApiPlusSweep:
                                report.ProcessedFiles += 1;
                                report.Notes.Add(Loc.T($"回收站：系统接口已清空，另有 {Format.Bytes(swept)} 是资源管理器看不见的残留（索引丢失的孤儿文件），已一并直清。", $"Recycle Bin: emptied via the system API; another {Format.Bytes(swept)} of leftovers invisible to Explorer (orphan files with lost index entries) were cleared directly as well."));
                                break;
                            case SpecialJudges.RecycleOutcome.DirectRepair:
                                report.ProcessedFiles += 1;
                                report.Notes.Add(Loc.T($"回收站：系统接口返回错误（{hr}），已自动改用直清方式修复——这是回收站元数据损坏时的标准修法，内容已清干净。", $"Recycle Bin: the system API returned an error ({hr}); switched to direct clearing automatically — the standard fix when Recycle Bin metadata is corrupted. Contents are fully cleared."));
                                break;
                            default:
                                report.Failures.Add($"回收站：系统接口返回 {hr}，直清后仍有 {Format.Bytes(remaining)} 没能删掉（可能正被系统占用），重启电脑后再试一次。");
                                break;
                        }
                    }
                    else report.Notes.Add(Loc.T("回收站：演习模式，未执行", "Recycle Bin: dry run, not executed"));
                    continue;
                }
                if (rule.Special == "deliveryopt")
                {
                    if (!dryRun)
                    {
                        var (ok, msg) = RunDeliveryOptClean();
                        if (ok) report.ProcessedFiles += 1; else report.Failures.Add($"传递优化：{msg}");
                    }
                    else report.Notes.Add(Loc.T("传递优化：演习模式，未执行", "Delivery Optimization: dry run, not executed"));
                    continue;
                }

                if (rule.Special == "volumecache")
                {
                    // 系统委托清理（v0.3.6）：请系统自己的处理器执行，极清不
                    // 碰任何文件；结果按接口返回如实入账（与传递优化同口径）。
                    if (!dryRun)
                    {
                        if (VolumeCacheHandlers.ByRuleId.TryGetValue(rule.Id, out var handler))
                        {
                            var (ok, note) = VolumeCacheHost.Purge(handler, SystemVolumeRoot());
                            if (ok) report.ProcessedFiles += 1;
                            else report.Failures.Add($"{rule.Name}：{note}");
                        }
                        else report.Failures.Add($"{rule.Name}：系统处理器映射缺失");
                    }
                    else report.Notes.Add(Loc.T($"{rule.Name}：演习模式，未执行", $"{Loc.Pick(rule.Name, rule.NameEn)}: dry run, not executed"));
                    continue;
                }

                if (rule.Special is "big-logs" or "big-dumps")
                {
                    // 异常膨胀文件的分流（v0.3.5.1 日志立，v0.3.7 转储共用同一
                    // 套）：判定与卡片确认文案共用引擎 DecideOversizedLogDisposal
                    // ——隔离区装得下的进隔离区，装不下的直删（沿用 NoQuarantine
                    // 直清先例，但本项不是整项直清，是逐文件分流）。used 口径＝
                    // 隔离区现有总量＋本批已隔离字节，命中文件已按大小降序，
                    // 逐个判定、逐个累计。
                    long capBytes = (long)(WebState.Settings.QuarantineCapGB * 1024d * 1024 * 1024);
                    long usedBytes = WebState.Quarantine.TotalQuarantinedBytes() + runQuarantinedBytes;
                    var qFiles = new List<(string Path, string RuleId, string RuleName)>();
                    var directFiles = new List<FileHit>();
                    foreach (var f in item.Files)
                    {
                        if (SpecialJudges.DecideOversizedLogDisposal(f.Size, capBytes, usedBytes)
                            == SpecialJudges.OversizedLogDisposal.Quarantine)
                        { qFiles.Add((f.Path, rule.Id, rule.Name)); usedBytes += f.Size; }
                        else directFiles.Add(f);
                    }
                    if (qFiles.Count > 0)
                    {
                        var qOutcome = WebState.Quarantine.MoveIn(batch, qFiles, dryRun, ct);
                        batchUsed = true;
                        report.ProcessedFiles += qOutcome.Moved;
                        report.SkippedFiles += qOutcome.Failed;
                        foreach (var e in qOutcome.Errors) ClassifyError(rule.Name, e);
                        runQuarantinedBytes = BatchQuarantined();
                    }
                    if (directFiles.Count > 0)
                    {
                        long directBytes = 0;
                        var directOk = new List<string>();
                        foreach (var f in directFiles)
                        {
                            ct.ThrowIfCancellationRequested(); // A7：直删循环补取消打点（旧版整段无检查）
                            if (dryRun) { directOk.Add(f.Path); directBytes += f.Size; report.ProcessedFiles++; continue; }
                            try
                            {
                                // 直清前先剥属性（回收站直清同款处理）：只读/系统
                                // 属性会让 File.Delete 直接失败，先归一再删、删后复核。
                                File.SetAttributes(f.Path, FileAttributes.Normal);
                                File.Delete(f.Path);
                                if (File.Exists(f.Path)) throw new IOException("删除后文件仍存在");
                                directOk.Add(f.Path); directBytes += f.Size; report.ProcessedFiles++;
                            }
                            catch (Exception ex)
                            {
                                report.SkippedFiles++;
                                ClassifyError(rule.Name, $"{f.Path}: {ex.Message}");
                            }
                        }
                        if (directOk.Count > 0)
                            report.Notes.Add(dryRun
                                ? Loc.T($"{rule.Name}：{directOk.Count} 个文件（共 {Format.Bytes(directBytes)}）超过极.后悔箱可收范围，真实清理时将直接删除、不进极.后悔箱、不可恢复（演习未执行）：{string.Join("；", directOk)}",
                                    $"{Loc.Pick(rule.Name, rule.NameEn)}: {directOk.Count} file(s) ({Format.Bytes(directBytes)}) exceed what Ji Regret Box can hold; a real cleanup would delete them directly — no Ji Regret Box, no recovery (dry run, not executed): {string.Join("; ", directOk)}")
                                : Loc.T($"{rule.Name}：{directOk.Count} 个文件（共 {Format.Bytes(directBytes)}）超过极.后悔箱可收范围，已直接删除、未进极.后悔箱、不可恢复：{string.Join("；", directOk)}",
                                    $"{Loc.Pick(rule.Name, rule.NameEn)}: {directOk.Count} file(s) ({Format.Bytes(directBytes)}) exceeded what Ji Regret Box can hold and were deleted directly — not held in the Ji Regret Box, not recoverable: {string.Join("; ", directOk)}"));
                    }
                    continue;
                }

                // 文件类：进隔离区（专清整批超上限时整批直删，判定见函数
                // 开头 directBatch；直删逐文件剥属性→删除→复核，与大日志
                // 直删段同一手法，错误同样归类进跳过计数）
                var files = item.Files.Select(f => (f.Path, rule.Id, rule.Name)).ToList();
                if (files.Count == 0) continue;
                if (directBatch)
                {
                    int okCount = 0; long okBytes = 0;
                    foreach (var f in item.Files)
                    {
                        ct.ThrowIfCancellationRequested(); // A7：整批直删逐文件取消打点，点取消秒级停
                        if (dryRun) { okCount++; okBytes += f.Size; report.ProcessedFiles++; continue; }
                        try
                        {
                            File.SetAttributes(f.Path, FileAttributes.Normal);
                            File.Delete(f.Path);
                            if (File.Exists(f.Path)) throw new IOException("删除后文件仍存在");
                            okCount++; okBytes += f.Size; report.ProcessedFiles++;
                        }
                        catch (Exception ex)
                        {
                            report.SkippedFiles++;
                            ClassifyError(rule.Name, $"{f.Path}: {ex.Message}");
                        }
                    }
                    if (okCount > 0)
                        report.Notes.Add(dryRun
                            ? Loc.T($"{rule.Name}：{okCount} 个文件（共 {Format.Bytes(okBytes)}）将直接删除、不进极.后悔箱、不可恢复（演习未执行）",
                                $"{Loc.Pick(rule.Name, rule.NameEn)}: {okCount} file(s) ({Format.Bytes(okBytes)}) would be deleted directly — no Ji Regret Box, no recovery (dry run, not executed)")
                            : Loc.T($"{rule.Name}：{okCount} 个文件（共 {Format.Bytes(okBytes)}）已直接删除、未进极.后悔箱、不可恢复",
                                $"{Loc.Pick(rule.Name, rule.NameEn)}: {okCount} file(s) ({Format.Bytes(okBytes)}) deleted directly — not held in the Ji Regret Box, not recoverable"));
                    continue;
                }
                var outcome = WebState.Quarantine.MoveIn(batch, files, dryRun, ct);
                batchUsed = true;
                report.ProcessedFiles += outcome.Moved;
                report.SkippedFiles += outcome.Failed;
                foreach (var e in outcome.Errors) ClassifyError(rule.Name, e);
                runQuarantinedBytes = BatchQuarantined();
            }
            foreach (var (ruleName, n) in otherByRule)
                report.Failures.Add($"{ruleName}：{n} 个文件没能处理（原因已记入诊断日志）");
            StartupLog.RawCleanErrors(rawErrors);

            if (!batchUsed && !dryRun)
            {
                // 没有任何文件进隔离区：删掉空批次目录，保持隔离区干净
                try { WebState.Quarantine.Purge(batch); report.BatchId = ""; } catch { }
            }

            // 清理后空间已变：先逐盘作废缓存结算再量，否则前后两次都读
            // 同一条缓存会把实测差抹成 0（v0.3.7.8 缓存口径的配套动作）。
            // 按盘测差（v0.3.28.0）：逐盘差额求和——文件清出某盘是正、
            // 搬进隔离区所在盘是负（空间只是搬家、还没真释放），合计才
            // 是这一批真正腾出来的量；逐盘明细另存 MeasuredBreakdown，
            // 报告与历史都摆出来，口径不再含糊。某盘任一头读不到就跳过
            // 那一盘，全跳过才记 null（未测得），不许为读数赔进整场清理。
            long measuredTotal = 0; bool anyMeasured = false;
            var breakdownParts = new List<string>();
            foreach (var r0 in measureRoots)
            {
                DriveProbeHub.Invalidate(r0);
                long after = SafeFreeSpace(r0);
                long before = freeBeforeMap.TryGetValue(r0, out var bf) ? bf : -1;
                if (before < 0 || after < 0) continue;
                long delta = after - before;
                measuredTotal += delta; anyMeasured = true;
                breakdownParts.Add($"{r0.TrimEnd('\\')} {Loc.T("盘", "drive")} {(delta >= 0 ? "+" : "−")}{Format.Bytes(Math.Abs(delta))}");
            }
            report.MeasuredFreedBytes = anyMeasured ? Math.Max(0, measuredTotal) : null;
            if (anyMeasured && breakdownParts.Count > 1)
                report.MeasuredBreakdown = Loc.T($"实测差按盘：{string.Join("、", breakdownParts)}（合计 {(measuredTotal >= 0 ? "+" : "−")}{Format.Bytes(Math.Abs(measuredTotal))}；负数那盘是极.后悔箱所在盘——文件搬过去先占着，到期删除或彻底删除后才真释放）。",
                    $"Measured difference by drive: {string.Join(", ", breakdownParts)} (total {(measuredTotal >= 0 ? "+" : "−")}{Format.Bytes(Math.Abs(measuredTotal))}; a negative drive holds the Ji Regret Box — files moved there still occupy space until they expire or are permanently deleted).");
            WebState.History.Append(new HistoryStore.Record
            {
                TimeUtc = DateTime.UtcNow,
                Kind = dryRun ? "clean-dryrun" : "clean",
                Summary = (sourceLabel == null ? "清理完成：" : $"清理完成（{sourceLabel}{(directBatch && !dryRun ? " · 专清直删、未进极.后悔箱" : "")}）：")
                          + $"处理 {report.ProcessedFiles} 个文件，跳过 {report.SkippedFiles}，实测释放 {(report.MeasuredFreedBytes is long mb ? Format.Bytes(mb) : "未测得")}",
                Bytes = report.EstimatedBytes,
                MeasuredFreeDelta = report.MeasuredFreedBytes,
                BatchId = report.BatchId,
                // 历史详情同样只放人话（归类计数行＋其他类人话行），英文原文只在诊断日志里；
                // 多盘时把实测差的按盘明细摆在最前，翻账时口径一眼对得上（v0.3.28.0）
                Details = (report.MeasuredBreakdown != null ? new[] { report.MeasuredBreakdown } : Array.Empty<string>())
                    .Concat(report.SkipSummaryLines()).Concat(report.Failures).Take(200).ToList()
            });
            // 回涨榜基线（v0.3.8，B2）：真实清理落一个时间标记，下次空间
            // 分析的回涨榜据此把基线说成「上次清理之后」并对比释放量。
            // 标记失败不许拖累清理报告，CleanMarkers 内部已吞错。
            if (!dryRun) CleanMarkers.Append(DateTime.UtcNow, report.EstimatedBytes);
            return report;
        }, ct);
    }

    /// <summary>
    /// 隔离区上限淘汰（F7）：总量超过设置里的 QuarantineCapGB 时，由引擎从最旧
    /// 批次起整批删除并逐批记历史——与隔离区页「已超上限，下次清理时会优先清掉
    /// 最旧的批次」的文案对齐（此前只有文案、没有实现）。启动与每次真实清理前
    /// 各跑一次；失败只记日志，不阻断主流程。
    /// </summary>
    public static void EnforceQuarantineCap()
    {
        // A9：与还原/彻底删除共用 QuarantineOpsMutex——淘汰不许与还原
        // 撞同一批次。同步 Wait：本方法被清理线程与启动流程同步调用。
        QuarantineOpsMutex.Wait();
        try
        {
            long cap = (long)(WebState.Settings.QuarantineCapGB * 1024d * 1024 * 1024);
            foreach (var b in WebState.Quarantine.EnforceCap(cap))
            {
                WebState.History.Append(new HistoryStore.Record
                {
                    TimeUtc = DateTime.UtcNow,
                    Kind = "purge",
                    Summary = $"极.后悔箱超过上限 {WebState.Settings.QuarantineCapGB:F0} GB，已自动清掉最旧批次 {b.BatchId}（{Format.Bytes(b.TotalSize)}）",
                    Bytes = b.TotalSize,
                    BatchId = b.BatchId
                });
            }
        }
        catch (Exception ex) { StartupLog.LogException("极.后悔箱上限淘汰失败（已跳过）", ex); }
        finally { QuarantineOpsMutex.Release(); }
    }

    private static (bool Ok, string Message) RunDeliveryOptClean()
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command \"Delete-DeliveryOptimizationCache -Force\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit(60000);
            return p.ExitCode == 0 ? (true, "") : (false, string.IsNullOrWhiteSpace(err) ? $"退出码 {p.ExitCode}" : err.Trim());
        }
        catch (Exception ex) { return (false, HumanError.ForException(ex)); }
    }

    // ---------------- 空间分析 ----------------

    public sealed class AnalysisOutcome
    {
        public required AnalysisResult Result { get; init; }
        public string RouteNote { get; init; } = "";
    }

    public static async Task<AnalysisOutcome> AnalyzeAsync(string rootPath, CancellationToken ct)
    {
        // 引擎入口校验（v0.3.7.6，与桥接层同口径双保险）：非法目标在这里
        // 就回人话错误，不许走到 DriveInfo/遍历深处才炸出框架原文。
        var targetCheck = AnalysisTarget.Validate(rootPath);
        if (!targetCheck.Ok) throw new InvalidOperationException(targetCheck.Error);
        rootPath = targetCheck.Normalized;
        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            AnalysisRoute route;
            string note;
            List<RawEntry> raw;
            MftScanStats? mftStats = null;
            // 残留全景旁路（v0.3.6）：MFT 路线顺带收已删记录与活条目，供整盘
            // 分析时汇总「已删文件残留」；文件夹根/遍历路线不收（sink 保持 null）。
            List<DeletedMftRecord>? deletedSink = null;
            List<MftEntry>? liveSink = null;
            int walkSkipped = 0; // B13：遍历路线跳过的目录数（链接/读不动），回填 AnalysisResult.SkippedDirs
            // 分析根可以是整盘（C:\）或任意自定义文件夹（v0.3.2）。自定义根的
            // 路线口径：所在盘是 NTFS 且已提权时，仍直读「整盘」MFT 再按根路径
            // 前缀过滤（MFT 是整卷结构，没有按目录读的读法；整盘读完也就几秒，
            // 过滤后树/榜单/快照都只含这个根）；否则直接遍历这个文件夹。
            var rootNorm = PathSafety.Normalize(rootPath);
            var driveRoot = Path.GetPathRoot(rootNorm) ?? rootNorm;
            bool isDriveRoot = string.Equals(rootNorm.TrimEnd('\\'), driveRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            // 分区格式读取也要隔离（v0.3.7.7）：目标盘中途掉线/未就绪时
            // DriveFormat 直接抛错，旧版整场分析就此以通用错误告终。读不到
            // 格式按「未知」走目录遍历降级（遍历自带逐目录容错与取消），
            // 并打 [设备] 日志留痕是哪块盘、哪一步。
            string fs = "";
            try { fs = new DriveInfo(driveRoot).DriveFormat; }
            catch (Exception ex) { StartupLog.LogException($"[设备] 分析目标 {driveRoot} 读不到分区格式，按未知格式走目录遍历", ex); }
            StartupLog.Stage($"[设备] 分析开始：目标 {rootNorm}（所在盘 {driveRoot}，格式 {(fs == "" ? "未知" : fs)}）");
            if (string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase) && IsElevated())
            {
                try
                {
                    mftStats = new MftScanStats();
                    deletedSink = new List<DeletedMftRecord>();
                    liveSink = new List<MftEntry>();
                    raw = NtfsMftVolumeReader.ReadDrive(driveRoot, mftStats, deletedSink, liveSink, ct);
                    if (!isDriveRoot) raw = FilterToRoot(raw, rootNorm);
                    route = AnalysisRoute.Mft;
                    note = isDriveRoot ? Loc.T("本次路线：直读 NTFS MFT", "Route: direct NTFS MFT read") : Loc.T("本次路线：直读 NTFS MFT（所在盘整盘读取后按此文件夹过滤）", "Route: direct NTFS MFT read (whole drive read, then filtered to this folder)");
                }
                catch (OperationCanceledException) { throw; } // 取消不许伪装成 MFT 失败再去遍历一遍
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                    StartupLog.LogException($"[设备] {driveRoot} MFT 读取失败，已降级目录遍历", ex);
                    raw = DirectoryWalker.Walk(rootNorm, GetClusterSize(driveRoot), ct, onSkipped: _ => walkSkipped++);
                    route = AnalysisRoute.Walk;
                    note = Loc.T($"本次路线：目录遍历（MFT 读取失败：{HumanError.Sanitize(ex.Message, "已改走目录遍历")}）", $"Route: folder walk (MFT read failed: {HumanError.Sanitize(ex.Message, "fell back to folder walk")})");
                }
            }
            else
            {
                raw = DirectoryWalker.Walk(rootNorm, GetClusterSize(driveRoot), ct, onSkipped: _ => walkSkipped++);
                route = AnalysisRoute.Walk;
                note = fs == ""
                    ? Loc.T("本次路线：目录遍历（读不到该盘的分区格式，设备可能未就绪）", "Route: folder walk (the drive's file system could not be read — the device may not be ready)")
                    : string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase)
                        ? Loc.T("本次路线：目录遍历（MFT 需管理员权限，当前未提权）", "Route: folder walk (MFT reads need administrator rights — not elevated)")
                        : Loc.T($"本次路线：目录遍历（分区格式 {fs}，非 NTFS）", $"Route: folder walk (file system {fs}, not NTFS)");
            }
            sw.Stop();
            if (sw.Elapsed.TotalSeconds >= 30)
                StartupLog.Stage($"[设备] 分析耗时较长：{driveRoot} 用了 {sw.Elapsed.TotalSeconds:F0} 秒（路线 {route}）——慢盘/坏盘上属常见，真卡死时看 [设备] 分析开始行定位");
            var rootNode = SpaceAnalyzer.BuildTree(rootNorm, raw);
            var result = new AnalysisResult { Root = rootNode, Route = route, Elapsed = sw.Elapsed };
            if (route == AnalysisRoute.Walk) result.SkippedDirs = walkSkipped;
            // 残留全景只对整盘 MFT 分析成立：文件夹根是整盘读后过滤的子集，
            // 拿子集算全盘残留会把数算小、口径还说不清，宁可整节不出现。
            if (isDriveRoot && route == AnalysisRoute.Mft && deletedSink != null && liveSink != null)
            {
                try { result.DeletedResidue = DeletedResidueAnalyzer.Summarize(liveSink, deletedSink, driveRoot); }
                catch (Exception ex) { StartupLog.LogException("已删残留汇总失败（本次不显示残留全景）", ex); }
            }
            if (mftStats != null)
            {
                result.ScanDiagnostics = mftStats.Summary();
                StartupLog.Stage(result.ScanDiagnostics);
            }
            result.Extensions.AddRange(SpaceAnalyzer.BuildExtensionStats(rootNode));
            result.TopFiles.AddRange(rootNode.AllFiles().OrderByDescending(f => f.Size).Take(1000));
            WebState.History.Append(new HistoryStore.Record
            {
                TimeUtc = DateTime.UtcNow,
                Kind = "analyze",
                Summary = $"空间分析 {rootNorm}：{note}，耗时 {sw.Elapsed.TotalSeconds:F2} 秒",
                Bytes = rootNode.TotalSize
            });
            return new AnalysisOutcome { Result = result, RouteNote = note };
        }, ct);
    }

    /// <summary>整盘 MFT 原始记录按自定义根过滤：只留根自身与根之下的条目（路径已规范化，大小写不敏感）。</summary>
    private static List<RawEntry> FilterToRoot(List<RawEntry> raw, string rootNorm)
    {
        var prefix = rootNorm.EndsWith('\\') ? rootNorm : rootNorm + "\\";
        return raw.Where(e =>
        {
            var p = PathSafety.Normalize(e.FullPath);
            return p.Equals(rootNorm, StringComparison.OrdinalIgnoreCase)
                || p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }).ToList();
    }

    private static long GetClusterSize(string driveRoot)
    {
        // 通过卷上临时文件无法可靠得知簇大小；用 4096 作为 NTFS 常见默认值（仅影响「分配」估算）
        return 4096;
    }

    public static void OpenInExplorer(string path, bool selectFile)
    {
        try
        {
            if (selectFile && File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else
            {
                var dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
                if (dir != null) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }
}

public static class Format
{
    public static string Bytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes; int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return $"{v:F2} {units[i]}";
    }
}
