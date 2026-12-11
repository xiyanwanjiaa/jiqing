using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// 残留识别宿主服务（v0.3.4）：在装清单枚举（只读注册表＋Program Files 目录）、
/// 残留扫描编排、AI 讲解与按次解锁、疑似残留送去清理。纯判定在引擎
/// ResidueMatcher/ResidueScanner，本类只做 IO 与进程内状态。
///
/// 红线落法（与用户文件区同一套）：
/// - 在装清单只在本机内存里当场匹配：不进 AI 请求（提示词由引擎
///   BuildResiduePrompt 拼装，只有疑似残留自身的元数据）、不进导出报告、
///   不落盘；扫描结果同样只活在进程内存里。
/// - 注册表只读不写：卸载项只读 DisplayName/InstallLocation/UninstallString
///   等值做令牌，一个键都不改——红线管的是手，不是眼睛。
/// - 动手门槛：残留先「仅报告」；解锁两条路并存（v0.3.4.4 起，2026-12-06
///   用户裁决变更——原设计只有 AI 讲解一条路）：① AI 讲解成功解锁；
///   ② 手动解锁，用户在平话确认里认下风险后解锁。两种解锁都只对本批
///   结果、本次运行有效（重新扫描/关软件失效），送去清理也只是拼成普通
///   手动项进 LastScan，照常走确认＋隔离区。
/// </summary>
public static class ResidueService
{
    /// <summary>最近一次残留扫描结果（进程内存，关软件即没）。</summary>
    public static List<ResidueFolderInfo> LastResidue { get; private set; } = new();

    /// <summary>本次是否已解锁（进程内存，关软件失效；与用户文件区同口径）。</summary>
    public static bool ResidueUnlocked { get; private set; }

    /// <summary>解锁走的哪条路："ai"（听完讲解）/ "manual"（手动确认风险）/ ""（未解锁）。</summary>
    public static string ResidueUnlockVia { get; private set; } = "";

    /// <summary>
    /// 在装清单来源：注册表卸载项（HKLM 双视图＋HKCU，复用既有只读枚举）
    /// ＋ Program Files / Program Files (x86) / 本地 Programs 的顶层目录名
    /// （很多软件卸载项写得简略，安装目录本身是最硬的在装证据）。
    /// </summary>
    public static List<InstalledAppInfo> BuildInstalledApps()
    {
        var apps = new List<InstalledAppInfo>();
        foreach (var e in WebCleanerService.ReadUninstallEntries())
        {
            var keyName = e.RegistryPath.Contains('\\') ? e.RegistryPath[(e.RegistryPath.LastIndexOf('\\') + 1)..] : "";
            apps.Add(ResidueMatcher.BuildApp(e.DisplayName, e.InstallLocation, e.UninstallString, keyName));
        }
        void AddDirApps(string? root)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
            try
            {
                foreach (var d in Directory.EnumerateDirectories(root))
                    apps.Add(ResidueMatcher.BuildApp(Path.GetFileName(d), d, null, null));
            }
            catch { }
        }
        AddDirApps(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        AddDirApps(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local.Length > 0) AddDirApps(Path.Combine(local, "Programs"));
        return apps;
    }

    /// <summary>四个根：Local / Roaming / LocalLow / ProgramData（不存在的跳过）。</summary>
    public static List<(string Label, string Path)> ResidueRoots()
    {
        var roots = new List<(string, string)>();
        void Add(string label, string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path)) roots.Add((label, path!));
        }
        Add("本地（Local）", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        Add("漫游（Roaming）", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0) Add("LocalLow", Path.Combine(profile, "AppData", "LocalLow"));
        Add("ProgramData", Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        return roots;
    }

    public static Task<List<ResidueFolderInfo>> ScanResidueAsync(CancellationToken ct, IProgress<string>? progress = null)
        => Task.Run(() =>
        {
            var apps = BuildInstalledApps();
            var scanner = new ResidueScanner();
            var result = scanner.Scan(ResidueRoots(), apps, ct, progress);
            StartupLog.Stage($"[残留] 扫描完成：疑似残留 {result.Count(r => r.Kind == ResidueKind.Orphan)} 个、" +
                             $"有主 {result.Count(r => r.Kind == ResidueKind.Owned)} 个、系统组件 {result.Count(r => r.Kind == ResidueKind.SystemComponent)} 个");
            LastResidue = result;
            ResidueUnlocked = false; // 重新扫描后旧解锁作废（讲解/手动都一样），要重新解锁才能勾
            ResidueUnlockVia = "";
            WebState.History.Append(new HistoryStore.Record
            {
                TimeUtc = DateTime.UtcNow,
                Kind = "residue",
                Summary = $"残留识别：疑似残留 {result.Count(r => r.Kind == ResidueKind.Orphan)} 个（{Format.Bytes(result.Where(r => r.Kind == ResidueKind.Orphan).Sum(r => r.Size))}），" +
                          $"有主 {result.Count(r => r.Kind == ResidueKind.Owned)} 个，系统组件 {result.Count(r => r.Kind == ResidueKind.SystemComponent)} 个",
                Bytes = result.Where(r => r.Kind == ResidueKind.Orphan).Sum(r => r.Size)
            });
            return result;
        }, ct);

    /// <summary>AI 讲解疑似残留：成功才解锁本次勾选；失败只回人话、不解锁。</summary>
    public static async Task<AiService.CallResult> ExplainResidueAsync()
    {
        var orphans = LastResidue.Where(r => r.Kind == ResidueKind.Orphan).ToList();
        if (orphans.Count == 0)
            return new AiService.CallResult(false, "", Loc.T("还没有疑似残留可讲：先点「扫描残留」，或者这次没扫出疑似残留。", "There are no suspected leftovers to explain yet: run Scan leftovers first, or this scan found none."));
        var owned = LastResidue.Where(r => r.Kind == ResidueKind.Owned).ToList();
        int systemCount = LastResidue.Count(r => r.Kind == ResidueKind.SystemComponent);
        var (system, user) = AiAdvisor.BuildResiduePrompt(
            orphans, owned.Count, owned.Sum(r => r.Size), systemCount, WebState.Settings.AiRedactPaths);
        var call = await AiService.ChatAsync(system, user);
        if (call.Ok) { ResidueUnlocked = true; ResidueUnlockVia = "ai"; }
        return call;
    }

    /// <summary>
    /// 手动解锁（v0.3.4.4，用户裁决）：不用 AI——用户在前端的平话确认里认下
    /// 风险（认错可能、丢设置/存档先进隔离区可还原）后解锁本批。与 AI 讲解
    /// 解锁置同一个标记、同一种有效期；前置判定走引擎纯函数
    /// ResidueUnlockPolicy，送去清理的把关（名单命中＋黑名单复检）一字不变。
    /// </summary>
    public static (bool Ok, string Error) ManualUnlock()
    {
        var block = ResidueUnlockPolicy.ManualUnlockBlockReason(LastResidue);
        if (block != null) return (false, block);
        ResidueUnlocked = true;
        ResidueUnlockVia = "manual";
        return (true, "");
    }

    /// <summary>
    /// 把勾选的疑似残留送去清理：双重把关——必须已解锁，且路径必须命中最近
    /// 一次扫描里的疑似残留（前端传什么都不许越过这份名单）；逐个再过黑名单，
    /// 收集文件拼成普通手动项进 LastScan，后续照常确认＋隔离区。
    ///
    /// v0.3.7.1 假死修复：逐夹 CollectTreeFiles 是全树递归＋逐文件 FileInfo，
    /// 大文件夹能走几分钟——旧实现被桥接在 UI 线程同步调用，真机（Win11）
    /// 假死定案。本方法现在只许在后台线程调用（桥接已改 Task.Run），并接
    /// 令牌（按目录层取消）与进度；关键步骤打 [残留] 面包屑进诊断日志，
    /// 再假死时日志能定位到卡在哪个文件夹。
    /// </summary>
    public static (bool Ok, string Error, int Count) SendResidueToClean(
        IReadOnlyList<string> paths, CancellationToken ct = default, IProgress<string>? progress = null)
    {
        StartupLog.Stage($"[残留] 送去清理开始：{paths.Count} 个路径");
        if (!ResidueUnlocked)
            return (false, Loc.T("还没解锁：先让 AI 讲一遍这些残留是什么，或者手动解锁确认风险，这次才能勾选。", "Not unlocked yet: let the AI explain these leftovers first, or unlock manually and accept the risk — then you can select them this time."), 0);
        var orphanPaths = LastResidue.Where(r => r.Kind == ResidueKind.Orphan)
            .Select(r => PathSafety.Normalize(r.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hits = new List<FileHit>();
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (!orphanPaths.Contains(PathSafety.Normalize(path)))
                return (false, Loc.T($"「{path}」不在这次扫出的疑似残留名单里，不能送去清理。", $"'{path}' is not in the suspected-leftovers list from this scan and cannot be sent to cleanup."), 0);
            if (PathSafety.IsBlacklisted(path, out var reason))
                return (false, Loc.T($"「{path}」命中硬保护，不能清理：{reason}", $"'{path}' hits hard protection and cannot be cleaned: {reason}"), 0);
            if (Directory.Exists(path))
            {
                progress?.Report(Loc.T($"正在收集：{Path.GetFileName(path)}", $"Collecting: {Path.GetFileName(path)}"));
                StartupLog.Stage($"[残留] 收集开始：{path}");
                var (files, _) = Scanner.CollectTreeFiles(path, ct);
                hits.AddRange(files);
                StartupLog.Stage($"[残留] 收集完成：{path}（{files.Count} 个文件）");
            }
            else if (File.Exists(path))
            {
                var fi = new FileInfo(path);
                hits.Add(new FileHit { Path = path, Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc });
            }
        }
        if (hits.Count == 0) return (false, Loc.T("勾选的残留里没有可清理的文件（可能已被移动或删除）。", "The selected leftovers contain no cleanable files (they may have been moved or deleted)."), 0);
        StartupLog.Stage($"[残留] 送去清理完成：共 {hits.Count} 个文件");
        var rule = new CleanRule
        {
            Id = "manual.residue", Name = Loc.T("手动选择（来自残留识别）", "Manually selected (from Leftover check)"), Group = Loc.T("手动清理", "Manual"), Tier = Tier.Two,
            DefaultChecked = true, Description = Loc.T("残留识别里亲手挑出的疑似残留文件夹，照常走确认流程、先进极.后悔箱。", "Suspected leftover folders you picked by hand in Leftover check; they go through the usual confirmation flow and land in the Ji Regret Box first."),
            Cost = Loc.T("这些是疑似已卸载软件的残留，删前请再确认原软件确实不用了。", "These look like leftovers of uninstalled software — before deleting, make sure the original software is really no longer used.")
        };
        var item = new ItemScanResult { Rule = rule };
        item.Files.AddRange(hits);
        WebState.LastScan.RemoveAll(i => i.Rule.Id == "manual.residue");
        WebState.LastScan.Insert(0, item);
        return (true, "", hits.Count);
    }
}
