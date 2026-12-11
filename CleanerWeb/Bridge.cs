using System.IO;
using System.Text.Json;
using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// WebView2 消息桥：前端 postMessage 发 {id, method, params}，这里白名单分发到引擎/宿主能力，
/// 回 {id, ok, result|error}；长任务进度以 {event, data} 推送。
/// 安全：方法名写死白名单、前端不能指定任意类型/程序；所有路径类参数在宿主侧再过引擎的
/// PathSafety/NodeOps 保护校验后才执行，前端传什么都越不过引擎的黑名单与年龄门槛。
/// 本类方法默认在 UI 线程被调用（WebMessageReceived），await 之后可能切线程，
/// 凡碰窗口/剪贴板/对话框的一律经 Ui() 封送回 UI 线程。
/// </summary>
public sealed class Bridge
{
    private readonly MainForm _form;
    private readonly AnalysisSession _analysis = new();
    private CancellationTokenSource? _scanCts;
    // 扫描门（v0.3.19.1 真机定案）：首页/单项/专清三扫描共用——进行中再来
    // 一发不许抛「扫描正在进行中」给用户（旧口径下专清扫 259GB 数据根时
    // 前端先超时、用户重试正撞这条异常，两条错误叠成一条假 toast）。
    // 新口径：后来者排队等前一轮扫完再跑自己这轮，结果照常回。_scanCts
    // 仍是「正有一轮在执行」的标记（scan.cancel 与隔离区搬迁守卫认它）。
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    // 残留扫描同病同治：自有门＋自有令牌，与上面三扫描互不阻塞。
    private readonly SemaphoreSlim _residueGate = new(1, 1);
    // AI 盘点闸（A1，v0.3.23.0）：census 两臂旧版无闸且传
    // CancellationToken.None——全盘盘点（遍历＋注册表）跑几分钟期间
    // 再点一次就是两份全盘遍历＋两路 AI 请求对撞。排队口径同扫描闸。
    private readonly SemaphoreSlim _censusGate = new(1, 1);
    private CancellationTokenSource? _cleanCts;
    private CancellationTokenSource? _analysisCts;
    // 隔离区搬迁令牌（v0.3.8.6）：非 null＝正在搬——搬迁期间清理/扫描/隔离区
    // 增删改一律拒绝（ThrowIfMigrating），防两边同时动同一批文件。
    private CancellationTokenSource? _migrateCts;

    // 分析会话门（v0.3.7.3 引入；v0.3.7.4 加超时＋持门者留痕）：会话状态由这把
    // 信号量门串行化——分发臂级别取门，会话内部方法一律不重复取门（信号量
    // 不可重入）；analysis.cancel 不取门（它只 Cancel 令牌，必须随时能进）。
    // ★ v0.3.7.4 教训（v0.3.7.3 笔记本真机复现）：旧版轻臂走 InAnalysis 在
    // UI 线程上同步 Wait() 无限等门——门一旦被占住（无论被谁、为何），
    // UI 线程当场停摆、窗口未响应，前端连超时兜底都跑不了（JS 侧 withTimeout
    // 只能救前端自己的等待，救不了宿主 UI 线程）。本版起所有取门一律
    // WaitAsync＋超时：等不到就把「哪个臂在等、持门者是谁、已持有多久」
    // 写进诊断日志并回人话错误，前端降级为空态——任何一环都不许无限等。
    private readonly SemaphoreSlim _analysisGate = new(1, 1);
    private readonly object _gateBookLock = new();
    private string _gateHolder = "";
    private long _gateSinceTick;

    private static readonly TimeSpan LightGateTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HeavyGateTimeout = TimeSpan.FromSeconds(120);

    public Bridge(MainForm form)
    {
        _form = form;
        // 探活增量刷新（v0.3.7.8）：后台探活有新结算时推一个空事件，
        // 前端相关页面（空间分析盘符下拉、系统空间）收到后自己再来取
        // 一次——取的仍是缓存快照，瞬时返回。推送只作信号，不带数据。
        DriveProbeHub.Updated += () => Push("drives.updated", new { });
        // 更新提醒（v0.3.8.2）：启动检查拿到结果后推一份状态快照，前端自己决定
        // 首页提示条/关于页标记怎么显示；推送只带状态、不带动作，绝不弹窗。
        UpdateService.Changed += () => Push("update.changed", UpdateService.Snapshot());
    }

    /// <summary>取门（带超时）：成功记持门者；超时把现场（等待臂/持门者/已持有
    /// 时长）落诊断日志后回 false，调用方降级——下次再卡，日志直接点名。</summary>
    private async Task<bool> AcquireAnalysisGateAsync(string arm, TimeSpan timeout)
    {
        if (await _analysisGate.WaitAsync(timeout))
        {
            lock (_gateBookLock) { _gateHolder = arm; _gateSinceTick = Environment.TickCount64; }
            return true;
        }
        string holder; long heldMs;
        lock (_gateBookLock) { holder = _gateHolder; heldMs = Environment.TickCount64 - _gateSinceTick; }
        StartupLog.PageSwitch($"[分析门] 等待超时 arm={arm} 持门者={(holder.Length > 0 ? holder : "未知")} 已持有约 {heldMs}ms，本次调用已降级");
        return false;
    }

    private void ReleaseAnalysisGate()
    {
        lock (_gateBookLock) { _gateHolder = ""; }
        _analysisGate.Release();
    }

    /// <summary>轻臂（会话状态读写，本身毫秒级）：门内在当前线程执行——取门走
    /// WaitAsync 不堵 UI 线程，拿到门后要么本就在 UI 线程、要么由 UI 线程的
    /// 同步上下文续体回来，碰对话框的臂（导出/选目录/属性）语义与旧版一致。</summary>
    private async Task<object?> AnalysisLightAsync(string arm, Func<object?> f)
    {
        if (!await AcquireAnalysisGateAsync(arm, LightGateTimeout))
            throw new Exception(Loc.T("分析正忙（另一项分析操作还没结束），请稍等一下再试。", "Analysis is busy (another analysis operation has not finished) — wait a moment and try again."));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { return f(); }
        finally
        {
            ReleaseAnalysisGate();
            if (sw.ElapsedMilliseconds > 1500)
                StartupLog.PageSwitch($"[分析门] {arm} 慢完成 {sw.ElapsedMilliseconds}ms");
        }
    }

    /// <summary>重臂（整树枚举/布局级别）：门内、线程池上执行，UI 线程只收回复。</summary>
    private async Task<object?> AnalysisHeavyAsync(string arm, Func<object?> f)
    {
        if (!await AcquireAnalysisGateAsync(arm, HeavyGateTimeout))
            throw new Exception(Loc.T("分析正忙（另一项分析操作还没结束），请稍等一下再试。", "Analysis is busy (another analysis operation has not finished) — wait a moment and try again."));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { return await Task.Run(f); }
        finally
        {
            ReleaseAnalysisGate();
            if (sw.ElapsedMilliseconds > 1500)
                StartupLog.PageSwitch($"[分析门] {arm} 慢完成 {sw.ElapsedMilliseconds}ms");
        }
    }

    // ---------------- 基础设施 ----------------

    private void Post(object payload) => _form.PostToWeb(payload);
    private void Reply(long id, object? result) => Post(new { id, ok = true, result });
    private void ReplyError(long id, string error) => Post(new { id, ok = false, error });
    private void Push(string evt, object data) => Post(new { @event = evt, data });

    private T Ui<T>(Func<T> f) => _form.InvokeRequired ? (T)_form.Invoke(f) : f();
    private void Ui(Action a) { if (_form.InvokeRequired) _form.Invoke(a); else a(); }

    private static string PS(JsonElement p, string name, string def = "")
        => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? def : def;
    private static bool PB(JsonElement p, string name, bool def = false)
        => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : def;
    private static double PD(JsonElement p, string name, double def = 0)
        => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : def;
    private static int PI(JsonElement p, string name, int def = 0) => (int)PD(p, name, def);
    private static List<string> PList(JsonElement p, string name)
        => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
            : new List<string>();

    public async Task HandleAsync(string messageJson)
    {
        long id = 0;
        string method = "";
        try
        {
            using var doc = JsonDocument.Parse(UnwrapStringBody(messageJson));
            var root = doc.RootElement;
            if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number) id = idEl.GetInt64();
            method = root.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? "" : "";
            if (method.Length == 0)
            {
                // 解不出方法名的消息以前会被静默回给 0 号、前端干等到死；现在至少在
                // 启动日志留一行，下次同类故障能直接从日志定位（v0.2.0.3 防线）。
                StartupLog.Stage("桥接收到无法识别的消息（已忽略）：根节点不是请求对象");
                return;
            }
            var p = root.TryGetProperty("params", out var pEl) ? pEl : default;
            var result = await DispatchAsync(method, p);
            Reply(id, result);
        }
        catch (OperationCanceledException)
        {
            ReplyError(id, "已取消。");
        }
        catch (Exception ex)
        {
            // 全局纪律（v0.3.7.6）：回给前端的错误文案必须过人话守卫——框架
            // 原始异常（英文＋参数名，如 DriveInfo 的 driveName 原文）只落
            // 日志，绝不直达 UI。真机实证：空盘符目标把英文 ArgumentException
            // 原文弹成 toast，就是从这一行漏出去的。
            StartupLog.LogException($"桥接 {method} 出错（原文只记日志）", ex);
            ReplyError(id, HumanError.ForException(ex));
        }
    }

    /// <summary>
    /// 解开「双层编码」：消息若整体被 JSON 编码成了一个字符串（根节点 ValueKind=String），
    /// 其内容才是真正的请求体。v0.2.0 的根因就是宿主用 WebMessageAsJson 取字符串消息、
    /// 拿到双层编码串后在这里对 String 根节点取属性当场抛错、回复发往 0 号被前端丢弃，
    /// 每条 B.call 永不落定。MainForm.ReadWebMessage 已改用字符串 API 取原文，这里再
    /// 解包一层作兜底：无论消息经哪条路进来，都按请求对象解析。
    /// </summary>
    private static string UnwrapStringBody(string json)
    {
        try
        {
            using var probe = JsonDocument.Parse(json);
            return probe.RootElement.ValueKind == JsonValueKind.String
                ? probe.RootElement.GetString() ?? json
                : json;
        }
        catch { return json; }
    }

    private async Task<object?> DispatchAsync(string method, JsonElement p) => method switch
    {
        "app.init" => AppInit(),
        "app.icons" => await Task.Run(() => new { items = AppIcons.GetIcons(PList(p, "keys")) }),
        "app.logError" => LogFrontendError(p),
        "app.stage" => StageLog(p),
        "app.openUrl" => OpenExternalUrl(p),
        "app.dismissUpdate" => UpdateService.Dismiss(PS(p, "tag")),
        "feedback.preview" => FeedbackService.Preview(PS(p, "note")),
        "feedback.send" => await FeedbackService.SendAsync(PS(p, "note")),
        "app.getHome" => GetHome(),
        "app.relaunchAdmin" => RelaunchAdmin(),
        "window.minimize" => WindowOp(() => Ui(() => _form.WindowState = FormWindowState.Minimized)),
        "window.toggleMaximize" => ToggleMaximize(),
        "window.close" => WindowOp(() => Ui(() => _form.Close())),
        "window.setDragRect" => WindowOp(() => Ui(() => _form.SetDragRect(PD(p, "y"), PD(p, "h"), PD(p, "btnX")))),
        "window.setTheme" => WindowOp(() => Ui(() => _form.SetTheme(PB(p, "dark", true), PS(p, "bg")))),
        "scan.start" => await ScanStartAsync(),
        "scan.rule" => await ScanRuleRescanAsync(p),
        "rules.setShaderMode" => RuleSetShaderMode(p),
        "scan.cancel" => ScanCancel(),
        "scan.getLast" => ScanGetLast(),
        "chat.scan" => await ChatScanAsync(),
        "chat.getLast" => ChatGetLast(),
        "chat.roots" => ChatRoots(),
        "chat.setIntroDismissed" => ChatSetIntroDismissed(p),
        "card.detail" => CardDetail(p),
        "rules.addPath" => RuleAddPath(p),
        "rules.pickPath" => RulePickPath(p),
        "rules.removePath" => RuleRemovePath(p),
        "card.openTargetDir" => CardOpenTargetDir(p),
        "card.exportItem" => CardExportItem(p),
        "clean.execute" => await CleanExecuteAsync(p),
        "clean.cancel" => CleanCancel(),
        "report.get" => WebState.LastReport == null ? null : ReportDto(WebState.LastReport),
        "quarantine.list" => QuarantineListDto(),
        "quarantine.restoreAll" => await QuarantineRestoreAllAsync(p),
        "quarantine.restoreEntry" => await QuarantineRestoreEntryAsync(p),
        "quarantine.purge" => await QuarantinePurgeAsync(p),
        "quarantine.lockSet" => QuarantineLockSet(p),
        "quarantine.lockChange" => QuarantineLockChange(p),
        "quarantine.lockDisable" => QuarantineLockDisable(p),
        "quarantine.openDir" => OpenDir(WebState.Settings.QuarantineRoot),
        "quarantine.migrate" => await QuarantineMigrateAsync(p),
        "quarantine.migrateCancel" => QuarantineMigrateCancel(),
        "history.list" => HistoryList(),
        "history.openDataDir" => OpenDir(WebState.DataDir),
        "settings.get" => SettingsGet(),
        "settings.save" => SettingsSave(p),
        "settings.quarantineImpact" => SettingsQuarantineImpact(p),
        "settings.pickQuarantineDir" => PickQuarantineDir(),
        "drives.list" => DrivesList(),
        "analysis.start" => await AnalysisStartAsync(p),
        "analysis.cancel" => AnalysisCancel(),
        "analysis.getCurrent" => await AnalysisLightAsync("analysis.getCurrent", () => AnalysisState()),
        "analysis.setSort" => await AnalysisLightAsync("analysis.setSort", () => AnalysisSetSort(p)),
        "analysis.children" => await AnalysisHeavyAsync("analysis.children", () => AnalysisChildren(p)),
        "analysis.localFiles" => await AnalysisHeavyAsync("analysis.localFiles", () => AnalysisLocalFiles(p)),
        "file.icons" => await Task.Run(() => FileIcons(p)),
        "folder.icons" => await Task.Run(() => FolderIcons(p)),
        "dir.icons" => await Task.Run(() => DirIcons(p)),
        "analysis.setCurrent" => await AnalysisHeavyAsync("analysis.setCurrent", () => AnalysisSetCurrent(p)),
        "analysis.up" => await AnalysisLightAsync("analysis.up", () => AnalysisUp()),
        "analysis.files" => await AnalysisHeavyAsync("analysis.files", () => AnalysisFiles(p)),
        "analysis.extStats" => await AnalysisHeavyAsync("analysis.extStats", () => new { rows = _analysis.ExtStats() }),
        "analysis.compare" => await AnalysisHeavyAsync("analysis.compare", () => AnalysisCompare()),
        "analysis.ledger" => await AnalysisHeavyAsync("analysis.ledger", () => _analysis.BuildLedger()),
        "analysis.regrowth" => await AnalysisHeavyAsync("analysis.regrowth", () => _analysis.BuildRegrowth()),
        "analysis.residue" => await AnalysisHeavyAsync("analysis.residue", () => _analysis.BuildResidue()),
        "analysis.downloads" => await AnalysisHeavyAsync("analysis.downloads", () => _analysis.BuildDownloads()),
        "analysis.cachePreview" => await AnalysisHeavyAsync("analysis.cachePreview", () => AnalysisCachePreview(p)),
        "analysis.treemap" => await AnalysisHeavyAsync("analysis.treemap", () => new { items = _analysis.Treemap(PD(p, "w"), PD(p, "h"), PS(p, "selectedPath", "") is { Length: > 0 } s ? s : null) }),
        "analysis.export" => await AnalysisLightAsync("analysis.export", () => AnalysisExport(p)),
        "analysis.pickFolder" => AnalysisPickFolder(),
        "analysis.exportItem" => await AnalysisLightAsync("analysis.exportItem", () => AnalysisExportItem(p)),
        "analysis.identify" => await AnalysisLightAsync("analysis.identify", () => AnalysisIdentify(p)),
        "node.open" => await AnalysisLightAsync("node.open", () => NodeOpen(p)),
        "node.openInExplorer" => await AnalysisLightAsync("node.openInExplorer", () => NodeOpenInExplorer(p)),
        "node.locateInExplorer" => await AnalysisLightAsync("node.locateInExplorer", () => NodeLocate(p)),
        "node.properties" => await AnalysisLightAsync("node.properties", () => NodeProperties(p)),
        "node.rename" => await AnalysisLightAsync("node.rename", () => NodeRename(p)),
        "node.deletePreview" => await AnalysisHeavyAsync("node.deletePreview", () => NodeDeletePreview(p)),
        "node.deleteCommit" => await AnalysisHeavyAsync("node.deleteCommit", () => NodeDeleteCommit(p)),
        "node.sendToClean" => await AnalysisHeavyAsync("node.sendToClean", () => NodeSendToClean(p)),
        "sys.getState" => await Task.Run(() => SystemSpace.GetState()),
        "sys.setPageFile" => SystemSpace.SetPageFile(PS(p, "drive"), PS(p, "mode"), (long)PD(p, "initialMB"), (long)PD(p, "maxMB")),
        "sys.setHibernate" => SystemSpace.SetHibernate(PB(p, "on")),
        "sys.dismAnalyze" => await SystemSpace.DismAnalyzeAsync(),
        "sys.dismCleanup" => await SystemSpace.DismCleanupAsync(PB(p, "resetBase")),
        "sys.getShadowState" => await Task.Run(() => SystemSpace.GetShadowState()),
        "sys.deleteShadows" => await SystemSpace.DeleteShadowsAsync(PS(p, "mode")),
        "sys.resizeShadow" => await SystemSpace.ResizeShadowStorageAsync(PS(p, "drive"), (long)PD(p, "maxGB")),
        "clinic.diagnose" => await Task.Run(() => LockClinicService.Diagnose(PS(p, "path"))),
        "clinic.quarantine" => await ClinicQuarantineAsync(p),
        "clinic.pickFile" => ClinicPickFile(),
        "clinic.pickFolder" => ClinicPickFolder(),
        "sys.getCamState" => await Task.Run(() => SystemSpace.GetCamState()),
        "sys.camCleanup" => await SystemSpace.CamCleanupAsync(),
        "ai.status" => AiStatus(),
        "ai.censusAsk" => await AiCensusAskAsync(),
        "ai.censusExport" => await AiCensusExportAsync(p),
        "ai.interpretScan" => await AiInterpretScanAsync(),
        "ai.ask" => await AiAskAsync(p),
        "ai.askAnalysis" => await AiAskAnalysisAsync(),
        "ai.askAnalysisDir" => await AiAskAnalysisDirAsync(p),
        "userfiles.get" => await UserFilesGetAsync(),
        "userfiles.explain" => await UserFilesExplainAsync(),
        "userfiles.sendToClean" => await UserFilesSendToCleanAsync(p),
        "residue.scan" => await ResidueScanAsync(),
        "residue.cancel" => ResidueCancel(),
        "residue.explain" => await ResidueExplainAsync(),
        "residue.manualUnlock" => ResidueManualUnlock(),
        "residue.export" => ResidueExport(p),
        "residue.sendToClean" => await ResidueSendToCleanAsync(p),
        "residue.sendCancel" => ResidueSendCancel(),
        "web.search" => WebSearchOpen(p),
        "clipboard.setText" => ClipboardSet(p),
        _ => throw new Exception(Loc.T($"未知方法：{method}", $"Unknown method: {method}"))
    };

    private object WindowOp(Action a) { a(); return new { ok = true }; }

    // ---------------- 前端异常上报 ----------------

    private int _frontendErrorCount;

    /// <summary>
    /// 前端全局错误上报落点（app.logError）：window.onerror / unhandledrejection 抓到的
    /// 异常写进宿主启动日志（[前端异常] 行），下次前端故障先看日志、不再靠猜。
    /// 每进程最多记 50 条防日志被刷爆；单字段截断 2000 字防超长堆栈灌满日志。
    /// </summary>
    private object LogFrontendError(JsonElement p)
    {
        if (Interlocked.Increment(ref _frontendErrorCount) <= 50)
        {
            var kind = PS(p, "kind", "error");
            var message = Truncate(PS(p, "message"), 2000);
            var source = Truncate(PS(p, "source"), 500);
            var stack = Truncate(PS(p, "stack"), 2000);
            var text = $"[{kind}] {message}";
            if (source.Length > 0) text += Loc.T($"\r\n来源：{source}", $"\r\nSource: {source}");
            if (stack.Length > 0) text += $"\r\n{stack}";
            StartupLog.FrontendError(text);
        }
        return new { ok = true };
    }

    private int _stageCount;

    /// <summary>
    /// 切页面包屑落点（app.stage，v0.3.7.3）：前端每次切页打「[切页] 开始/完成
    /// 页名 耗时」两行。再冻死时：有开始没完成＝冻在那一页的渲染/桥接里；两行
    /// 齐全＝冻在切页之外。单进程上限 1000 条，防前端异常时刷爆日志。
    /// </summary>
    private object StageLog(JsonElement p)
    {
        if (Interlocked.Increment(ref _stageCount) <= 1000)
            StartupLog.PageSwitch(Truncate(PS(p, "text"), 300));
        return new { ok = true };
    }

    /// <summary>
    /// 外链打开（app.openUrl，v0.3.7.3 关于页）：只允许本项目地址——极清
    /// GitHub 仓库前缀，或小极人设页这一个固定地址（v0.3.23.0 改判：
    /// 软件内不再嵌小极详情页，指南入口点开用系统浏览器看人设页；只放
    /// 行这一个固定地址，不做任意 URL 通用口）。用系统默认浏览器打开
    /// （UseShellExecute）。打不开回 ok=false＋人话，前端给一行提示——
    /// 不许抛错崩壳。关于页「检查更新」按钮同走这里：点了才开浏览器。
    /// 另有 v0.3.8.2 的启动一次性轻量检查（UpdateService）：只查版本号、
    /// 只挂一行提醒，下载永远由用户在这里点开页面手动完成。
    /// </summary>
    private object OpenExternalUrl(JsonElement p)
    {
        var url = PS(p, "url");
        bool allowed = url.StartsWith("https://github.com/xiyanwanjiaa/jiqing", StringComparison.Ordinal)
            || url.StartsWith("https://github.com/xiyanwanjiaa/jibo-player", StringComparison.Ordinal)
            || url.Equals("https://xiyanwanjiaa.github.io/jiqing/xiaoji.html", StringComparison.Ordinal);
        if (!allowed)
            return new { ok = false, message = Loc.T("只允许打开极清的 GitHub 项目页。", "Only the JiQing GitHub project page may be opened.") };
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            return new { ok = true };
        }
        catch (Exception ex)
        {
            StartupLog.LogException("打开浏览器失败", ex);
            return new { ok = false, message = Loc.T($"没能打开浏览器。地址是 {url}，可以手动复制到浏览器打开。", $"The browser could not be opened. The address is {url} — you can copy it into a browser manually.") };
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    // ---------------- 应用 / 窗口 ----------------

    private object AppInit()
    {
        // 盘符同步清单（v0.3.7.6）：宿主本来就知道逻辑盘符（GetLogicalDrives
        // 是纯内核清单、不探 IsReady、同步毫秒级），随 init 一次性给前端——
        // 空间分析页进页时先用这份同步清单把下拉填上（默认系统盘当场可选），
        // drives.list 的异步精查（IsReady 过滤）只做增量刷新，迟到/被代际
        // 校验丢弃都不再影响下拉有内容。回归定案见 build-v0.3.7.6-record。
        var choices = LogicalDriveChoices();
        var def = AnalysisTarget.EnsureDefaultDrive(choices, null, SystemRoot());
        StartupLog.Stage($"[盘符] 启动同步清单：[{string.Join(", ", choices.Select(c => c.Name))}]，默认 {def}");
        // 更新提醒状态快照（v0.3.8.2）：与 update.changed 推送共用同一份缓存——
        // 检查多半还没回来，这里先给「暂无」，回来后靠推送事件刷新，不额外发请求。
        return new
        {
            version = Program.AppVersion,
            isAdmin = WebCleanerService.IsElevated(),
            launchedElevated = WebState.LaunchedElevated,
            isMaximized = Ui(() => _form.WindowState == FormWindowState.Maximized),
            darkTheme = WebState.ResolvedDark(),
            language = Loc.Code,
            themeFamily = WebState.ThemeFamilyNormalized,
            themeMode = WebState.ThemeModeNormalized,
            systemDark = WebState.SystemDark(),
            dataDir = WebState.DataDir,
            rulesSource = WebState.RulesSource,
            elevationPolicy = WebState.ElevationPolicyNormalized,
            drives = choices.Select(c => new { name = c.Name, isSystem = c.IsSystem }).ToList(),
            defaultDrive = def,
            update = UpdateService.Snapshot()
        };
    }

    private object RelaunchAdmin()
    {
        try
        {
            WebCleanerService.RelaunchAsAdmin();
            Ui(() => _form.Close());
            return new { relaunched = true };
        }
        catch (Exception ex)
        {
            StartupLog.LogException("提权启动失败", ex);
            throw new Exception(Loc.T("提权失败（可能在 UAC 弹窗中点了取消）。", "Elevation failed (you may have cancelled the UAC prompt)."));
        }
    }

    private object ToggleMaximize()
    {
        Ui(() =>
        {
            _form.WindowState = _form.WindowState == FormWindowState.Maximized
                ? FormWindowState.Normal : FormWindowState.Maximized;
        });
        return new { isMaximized = Ui(() => _form.WindowState == FormWindowState.Maximized) };
    }

    private object OpenDir(string path)
    {
        WebCleanerService.OpenInExplorer(path, selectFile: false);
        return new { ok = true };
    }

    private object ClipboardSet(JsonElement p)
    {
        var text = PS(p, "text");
        Ui(() => Clipboard.SetText(text));
        return new { ok = true };
    }

    /// <summary>
    /// 联网搜索（v0.2.3，用户提议）：只拿名字去百度/必应/谷歌搜「这是什么」。
    /// 隐私口径：前端只传名字，宿主再过一遍引擎的 NameOnly 剥目录——就算前端
    /// 传来完整路径，出去的也只有文件名，绝不带路径与用户名。
    /// </summary>
    private object WebSearchOpen(JsonElement p)
    {
        var url = SystemSpaceLogic.BuildSearchUrl(PS(p, "engine"), PS(p, "name"))
                  ?? throw new Exception(Loc.T("没有可搜的名字。", "There is no name to search for."));
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        return new { ok = true };
    }

    // ---------------- 首页 ----------------

    private object GetHome()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        // 容量走探活缓存（v0.3.7.8；.7.7 是同步直读＋try 包裹）：缓存有
        // 结算就用结算，没结算按未知出页面、后台补一轮探活——首页这条
        // 同步桥接臂上不许再出现任何 DriveInfo 直读。
        long driveTotal = 0, driveFree = 0;
        var facts = DriveProbeHub.Facts(root);
        if (facts is { HasFacts: true } && facts.Facts.IsReady && facts.Facts.TotalBytes > 0)
        {
            driveTotal = facts.Facts.TotalBytes;
            driveFree = facts.Facts.FreeBytes;
        }
        DriveProbeHub.RequestRefresh();
        var warnings = new List<string>();
        if (WebState.QuarantineOnSystemDrive)
            warnings.Add(Loc.T("极.后悔箱在系统盘：文件移入极.后悔箱不会立即释放空间，要等保留期满删除后才真正腾出。", "Ji Regret Box is on the system drive: moving files in does not free space immediately — space is only released when they are deleted after the retention period."));
        if (WebState.Settings.DryRun)
            warnings.Add(Loc.T("当前是演习模式：扫描和清理都不会真的动文件。", "Dry-run mode is on: scanning and cleaning will not actually touch any files."));
        int skipped = WebState.LastScan.Count(i => CardCatalog.IsProcessSkipped(i, out _));
        if (skipped > 0)
            warnings.Add(Loc.T($"有 {skipped} 项因为对应程序正在运行被跳过了（关掉程序后重新扫描就能清）。", $"{skipped} item(s) were skipped because their programs are running (close the programs and scan again to clean them)."));
        int expired = WebState.Quarantine.ExpiredBatches(WebState.Settings.RetentionDays).Count;
        if (expired > 0) warnings.Add(Loc.T($"有 {expired} 个极.后悔箱批次已过期，下次启动时自动清理。", $"{expired} Ji Regret Box batch(es) have expired and will be cleaned automatically on the next start."));

        var lastClean = WebState.History.ReadAll().FirstOrDefault(h => h.Kind is "clean" or "clean-dryrun");
        long t12 = 0;
        if (WebState.LastScan.Count > 0)
            t12 = WebState.LastScan.Where(i => i.Rule.Tier != Tier.Three).Sum(i => i.TotalSize);
        // 专清直删预判（v0.3.22.0 起，A8 于 v0.3.23.0 改可用额）：前端确认
        // 弹窗同口径比对整批总量与上限 − 存量；最终判定在引擎
        // DecideBatchDisposal。注释不挂字段行尾：契约解析按逗号切分，
        // 行尾注释会粘到下一字段头上让它解析不到。
        return new
        {
            driveText = Loc.T($"{root} 盘空间", $"Drive {root} space"),
            driveDetail = driveTotal > 0
                ? Loc.T($"共 {Format.Bytes(driveTotal)} · 已用 {Format.Bytes(driveTotal - driveFree)} · 可用 {Format.Bytes(driveFree)}", $"Total {Format.Bytes(driveTotal)} · Used {Format.Bytes(driveTotal - driveFree)} · Free {Format.Bytes(driveFree)}")
                : Loc.T("这次没读到该盘的容量信息", "Drive capacity could not be read this time"),
            usedBytes = driveTotal - driveFree,
            totalBytes = driveTotal,
            usedPctText = driveTotal > 0 ? $"{(driveTotal - driveFree) * 100.0 / driveTotal:F0}%" : "",
            totalText = Format.Bytes(driveTotal),
            warnings,
            lastCleanText = lastClean == null
                ? Loc.T("暂无清理记录。", "No cleanup records yet.")
                : $"{lastClean.TimeUtc.ToLocalTime():yyyy-MM-dd HH:mm} — {lastClean.Summary}",
            quarantineText = Loc.T($"极.后悔箱：{WebState.Settings.QuarantineRoot}（保留 {WebState.Settings.RetentionDays} 天）", $"Ji Regret Box: {WebState.Settings.QuarantineRoot} (kept {WebState.Settings.RetentionDays} days)"),
            hasScan = WebState.LastScan.Count > 0,
            totalText2 = WebState.LastScan.Count == 0 ? "" :
                Loc.T($"可清理：放心清 {Format.Bytes(WebState.LastScan.Where(i => i.Rule.Tier == Tier.One).Sum(i => i.TotalSize))}；含需确认共 {Format.Bytes(t12)}（口径为实际文件字节数）", $"Cleanable: {Format.Bytes(WebState.LastScan.Where(i => i.Rule.Tier == Tier.One).Sum(i => i.TotalSize))} safe to clean; {Format.Bytes(t12)} including items to check (actual file bytes)"),
            dryRun = WebState.Settings.DryRun,
            retentionDays = WebState.Settings.RetentionDays,
            quarantineRoot = WebState.Settings.QuarantineRoot,
            quarantineCapGB = WebState.Settings.QuarantineCapGB,
            quarantineUsedBytes = WebState.Quarantine.TotalQuarantinedBytes(),
            isAdmin = WebCleanerService.IsElevated()
        };
    }

    // ---------------- 扫描 / 清理 ----------------

    private async Task<object> ScanStartAsync()
    {
        ThrowIfMigrating();
        // 进行中再点：排队等前一轮结束再扫，不抛异常（v0.3.19.1 扫描门口径）。
        await _scanGate.WaitAsync();
        try
        {
            _scanCts = new CancellationTokenSource();
            try
            {
                var progress = new Progress<string>(s => Push("scan.progress", new { text = s }));
                var result = await WebCleanerService.ScanAllAsync(_scanCts.Token, progress);
                WebState.LastScan = result;
                return new { cards = CardCatalog.Build(result, includeFiles: false) };
            }
            finally { _scanCts.Dispose(); _scanCts = null; }
        }
        finally { _scanGate.Release(); }
    }

    private object ScanCancel() { _scanCts?.Cancel(); return new { ok = true }; }

    /// <summary>
    /// 单项重扫（v0.3.18.0）：给规则加/删替代根后，前端调它把该规则的整个
    /// 「根族」重扫一遍并并回 LastScan（保序替换；LastScan 为空时直接置入），
    /// 免得为一条路径重扫全盘。与全量扫描共用 _scanGate 排队（v0.3.19.1：
    /// 进行中不抛异常，等前一轮扫完再重扫——加完路径正赶上整轮扫描时，
    /// 旧口径会把「扫描正在进行中」当错误甩给用户）。
    /// </summary>
    private async Task<object> ScanRuleRescanAsync(JsonElement p)
    {
        ThrowIfMigrating();
        var ruleId = PS(p, "ruleId");
        var rule = WebState.Rules.FirstOrDefault(r => r.Id == ruleId)
                   ?? throw new Exception(Loc.T("没有这条规则。", "No such rule."));
        await _scanGate.WaitAsync();
        try
        {
            _scanCts = new CancellationTokenSource();
            try
            {
            var family = ExtraRootSharing.FamilyIds(rule.Id);
            var fresh = await WebCleanerService.RescanRulesAsync(family, _scanCts.Token);
            var byId = fresh.ToDictionary(i => i.Rule.Id, StringComparer.OrdinalIgnoreCase);
            // 专清族的重扫只并回 LastChatScan 并回专清页载荷（v0.3.19.0）：
            // 绝不许把 QQ/微信结果并进 LastScan——那等于首页又能看到它们，
            // 切割当场破功。非专清族沿用旧路并回 LastScan。
            if (ChatDataFamily.IsFamily(rule.Id))
            {
                if (WebState.LastChatScan.Count == 0) WebState.LastChatScan = fresh;
                else
                    WebState.LastChatScan = WebState.LastChatScan
                        .Select(i => byId.TryGetValue(i.Rule.Id, out var n) ? n : i).ToList();
                var dto = CardCatalog.BuildChat(WebState.LastChatScan);
                return new
                {
                    chat = true,
                    hasScan = WebState.LastChatScan.Count > 0,
                    qqCards = dto.QqCards,
                    reportCards = dto.ReportCards,
                    wechatCards = dto.WechatCards
                };
            }
            if (WebState.LastScan.Count == 0) WebState.LastScan = fresh;
            else
                WebState.LastScan = WebState.LastScan
                    .Select(i => byId.TryGetValue(i.Rule.Id, out var n) ? n : i).ToList();
            return new { cards = CardCatalog.Build(WebState.LastScan, includeFiles: false) };
            }
            finally { _scanCts.Dispose(); _scanCts = null; }
        }
        finally { _scanGate.Release(); }
    }

    /// <summary>
    /// 记住一条日期三模式规则的模式选择（v0.3.18.0）：前端每次改下拉/勾月
    /// 都顺手存一份，下次打开直接是上次的样子。只对名单内规则生效。
    /// </summary>
    private object RuleSetShaderMode(JsonElement p)
    {
        var ruleId = PS(p, "ruleId");
        if (!ShaderCache.IsShaderRule(ruleId))
            throw new Exception(Loc.T("这一项没有日期清理模式。", "This item has no date-based clean modes."));
        var mode = ShaderCache.ParseMode(PS(p, "mode")) switch
        {
            ShaderCache.Mode.All => "all",
            ShaderCache.Mode.Months => "months",
            ShaderCache.Mode.None => "none",
            _ => "age30",
        };
        var months = new List<string>();
        if (p.TryGetProperty("months", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var m in arr.EnumerateArray())
                if (m.ValueKind == JsonValueKind.String && m.GetString() is { Length: 7 } s) months.Add(s);
        WebState.Settings.ShaderModes[ruleId] = new ShaderModePref { Mode = mode, Months = months };
        WebState.SaveSettings();
        return new { ok = true };
    }

    private object ScanGetLast() => new
    {
        hasScan = WebState.LastScan.Count > 0,
        cards = CardCatalog.Build(WebState.LastScan, includeFiles: false)
    };

    // ---------------- QQ/微信专清页（v0.3.19.0） ----------------
    // 专清族自成一页：进页不自动扫，用户在页首选/确认数据根后自己点扫描；
    // 扫描只走 ChatScanAsync、结果只落 LastChatScan，与首页 LastScan 互不
    // 串账。数据根的增删仍走 rules.addPath / rules.pickPath /
    // rules.removePath 既有端点（代表规则取各族的缓存条：根族共享会把
    // 添加传播到全族），本节只负责「列已加的根」与「扫」。

    /// <summary>专清页扫描：与首页扫描共用 _scanGate 排队（两边不许同时扫；
    /// 进行中再来一发排队等候、不抛异常——v0.3.19.1 真机定案：259GB 数据
    /// 根全族扫完是分钟级，旧口径前端 30 秒先判超时、重试又撞「进行中」
    /// 异常，两条错误叠成一条假 toast，扫描本身其实一直在跑）。</summary>
    private async Task<object> ChatScanAsync()
    {
        ThrowIfMigrating();
        await _scanGate.WaitAsync();
        try
        {
            _scanCts = new CancellationTokenSource();
            try
            {
                var progress = new Progress<string>(s => Push("chat.progress", new { text = s }));
                var result = await WebCleanerService.ChatScanAsync(_scanCts.Token, progress);
                WebState.LastChatScan = result;
                return ChatPayload();
            }
            finally { _scanCts.Dispose(); _scanCts = null; }
        }
        finally { _scanGate.Release(); }
    }

    private object ChatGetLast() => ChatPayload();

    /// <summary>专清页进页说明弹窗的「不再提示」开关（v0.3.22.0）：说明窗里
    /// 勾选后置 true、设置页重置时置 false；只存这一个布尔，立即落盘。</summary>
    private object ChatSetIntroDismissed(JsonElement p)
    {
        WebState.Settings.ChatIntroDismissed = PB(p, "dismissed", false);
        WebState.SaveSettings();
        return new { ok = true, chatIntroDismissed = WebState.Settings.ChatIntroDismissed };
    }

    /// <summary>专清页三区卡片载荷：hasScan 只认专清自己的扫描。</summary>
    private object ChatPayload()
    {
        var dto = CardCatalog.BuildChat(WebState.LastChatScan);
        return new
        {
            hasScan = WebState.LastChatScan.Count > 0,
            qqCards = dto.QqCards,
            reportCards = dto.ReportCards,
            wechatCards = dto.WechatCards
        };
    }

    /// <summary>专清页页首的数据根清单：QQ 与微信各一份（代表规则的根族
    /// 并集，与详情里给单条规则加路径看到的是同一份）。</summary>
    private object ChatRoots() => new
    {
        qq = RootsDto("qq.cache"),
        wechat = RootsDto("wechat.cache")
    };

    private static object RootsDto(string repRuleId) => new
    {
        repRuleId,
        roots = ExtraRootSharing.UnionRoots(repRuleId)
            .Select(p => new { path = p, exists = Directory.Exists(p) }).ToList()
    };

    /// <summary>跨两份扫描结果找一项（v0.3.19.0）：明细/导出/打开目录/问 AI
    /// 这些按规则取项的入口，首页项查 LastScan、专清项查 LastChatScan，
    /// 先首页后专清（两边 Id 不重叠，不会串）。</summary>
    private static ItemScanResult? FindScannedItem(string ruleId) =>
        WebState.LastScan.FirstOrDefault(i => i.Rule.Id == ruleId)
        ?? WebState.LastChatScan.FirstOrDefault(i => i.Rule.Id == ruleId);

    private object CardDetail(JsonElement p)
    {
        var ruleId = PS(p, "ruleId");
        var item = FindScannedItem(ruleId)
                   ?? throw new Exception(Loc.T("该项不在最近一次扫描结果里。", "This item is not in the latest scan result."));
        var cards = CardCatalog.Build(new List<ItemScanResult> { item }, includeFiles: true);
        return cards[0].Rows[0];
    }

    // ---------------- 规则手动添加路径（v0.3.17.0） ----------------
    // 用户给单条规则添加「替代根目录」（如挪到别的盘的 QQ 数据根）：只扩展
    // 引擎「去哪找」，规则自身的清理模式/年龄门槛/文件范围/黑名单约束对新
    // 路径同样生效（引擎 ExtraRoots 口径）。存 settings.json 与其余设置同处，
    // 升级不丢；开放范围与 CardCatalog 的 CanAddPath 同口径（普通规则＋
    // QQ 数据根报告组，v0.3.18.0 起由引擎 QqReportSpecials 统管），其余
    // Special 填了不生效、一律拒绝，免得用户白填。

    private CleanRule RuleForPathEdit(JsonElement p)
    {
        var ruleId = PS(p, "ruleId");
        var rule = WebState.Rules.FirstOrDefault(r => r.Id == ruleId)
                   ?? throw new Exception(Loc.T("没有这条规则。", "No such rule."));
        if (!(string.IsNullOrEmpty(rule.Special) || ExtraRoots.QqReportSpecials.Contains(rule.Special)))
            throw new Exception(Loc.T("这一项的位置由程序自己定位，不用手动添加路径。", "This item locates its files itself; no manual path is needed."));
        return rule;
    }

    private object RuleAddPath(JsonElement p)
    {
        var rule = RuleForPathEdit(p);
        var raw = PS(p, "path").Trim();
        if (raw.Length == 0) throw new Exception(Loc.T("先填一个路径。", "Enter a path first."));
        string full;
        try { full = Path.GetFullPath(raw); }
        catch { throw new Exception(Loc.T("这个路径看不懂，检查一下再填。", "That path could not be parsed — check it and try again.")); }
        if (!Path.IsPathFullyQualified(raw))
            // 示例口径（v0.3.20.0）：与前端 xpExampleFor 同规矩——按规则族
            // 给真实目录名（QQ=Tencent Files、微信=WeChat Files），其余给
            // 真实存在的系统目录示意完整路径的样子，不用自造名、不串词。
            throw new Exception(rule.Id.StartsWith("wechat.")
                ? Loc.T("要填完整路径（如 D:\\WeChat Files），不能是相对路径。", "Use a full path (e.g. D:\\WeChat Files), not a relative one.")
                : rule.Id.StartsWith("qq.")
                    ? Loc.T("要填完整路径（如 D:\\Tencent Files），不能是相对路径。", "Use a full path (e.g. D:\\Tencent Files), not a relative one.")
                    : Loc.T("要填完整路径（如 C:\\Users\\Public），不能是相对路径。", "Use a full path (e.g. C:\\Users\\Public), not a relative one."));
        var settings = WebState.Settings;
        // 根族共享（v0.3.17.1）：同锚规则共用一份替代根——在任意一条里
        // 添加，全族同步落存；判重与上限按全族并集算。
        var union = ExtraRootSharing.UnionRoots(rule.Id);
        if (union.Any(x => string.Equals(WebState.RootKey(x), WebState.RootKey(full), StringComparison.OrdinalIgnoreCase)))
            throw new Exception(Loc.T("这个路径已经加过了。", "That path is already added."));
        if (union.Count >= 8)
            throw new Exception(Loc.T("最多加 8 个路径，先删掉不用的再加。", "At most 8 paths — remove one you no longer need first."));
        foreach (var id in ExtraRootSharing.FamilyIds(rule.Id))
        {
            if (!settings.RuleExtraRoots.TryGetValue(id, out var list))
                settings.RuleExtraRoots[id] = list = new List<string>();
            if (!list.Any(x => string.Equals(WebState.RootKey(x), WebState.RootKey(full), StringComparison.OrdinalIgnoreCase)))
                list.Add(full);
        }
        WebState.SaveSettings();
        return new { ok = true, extraRoots = ExtraRootSharing.UnionRoots(rule.Id), exists = Directory.Exists(full) };
    }

    /// <summary>
    /// 添加路径的「选择文件夹…」（v0.3.18.1）：用户不必手打/粘贴路径——原生
    /// 文件夹对话框选好根目录，回前端回填输入框，再走既有 rules.addPath 同一
    /// 添加流程（校验、根族共享传播、加完自动单项重扫全在那条路上，本方法不
    /// 另起逻辑）。资格与 RuleAddPath 同口径、先经 RuleForPathEdit 把关（不许
    /// 给定位自理的项白开对话框）；对话框在 UI 线程上开、owner 是主窗体
    /// （Ui()＋ShowDialog(_form)，与 PickQuarantineDir 等既有选择框同模式）；
    /// 用户取消回 path=null，前端什么都不做。
    /// </summary>
    private object RulePickPath(JsonElement p)
    {
        RuleForPathEdit(p);
        string? picked = Ui(() =>
        {
            using var dlg = new FolderBrowserDialog { Description = Loc.T("选择数据实际存放的根目录", "Pick the root folder where the data actually lives"), UseDescriptionForTitle = true };
            return dlg.ShowDialog(_form) == DialogResult.OK ? dlg.SelectedPath : null;
        });
        return new { path = picked };
    }

    private object RuleRemovePath(JsonElement p)
    {
        var rule = RuleForPathEdit(p);
        var raw = PS(p, "path").Trim();
        var settings = WebState.Settings;
        // 根族共享（v0.3.17.1）：删除同样全族同步——在任意一条里删掉，
        // 全族每个成员的存储清单都摘除，免得并集里又冒出来。
        foreach (var id in ExtraRootSharing.FamilyIds(rule.Id))
        {
            if (settings.RuleExtraRoots.TryGetValue(id, out var list))
            {
                list.RemoveAll(x => string.Equals(WebState.RootKey(x), WebState.RootKey(raw), StringComparison.OrdinalIgnoreCase));
                if (list.Count == 0) settings.RuleExtraRoots.Remove(id);
            }
        }
        WebState.SaveSettings();
        return new { ok = true, extraRoots = ExtraRootSharing.UnionRoots(rule.Id) };
    }

    /// <summary>
    /// 明细弹窗「导出给 AI 分析」（v0.3.4.1）：清理项的单项导出，与分析页
    /// analysis.exportItem 同口径——报告由引擎 AiAdvisor.BuildRuleItemReport
    /// 构建（同一模板头、同一 RedactUserPaths 脱敏），宿主只负责选保存位置
    /// 与落盘；文件名与分析单项导出同式（单项占用报告-名称-时间）。
    /// </summary>
    private object CardExportItem(JsonElement p)
    {
        var ruleId = PS(p, "ruleId");
        var item = FindScannedItem(ruleId)
                   ?? throw new Exception(Loc.T("该项不在最近一次扫描结果里。", "This item is not in the latest scan result."));
        bool redact = PB(p, "redact", true);
        string safeName = string.Concat(item.Rule.Name.Select(c =>
            Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        string? file = Ui(() =>
        {
            using var dlg = new SaveFileDialog
            {
                Filter = Loc.T("Markdown 文件|*.md", "Markdown files|*.md"),
                FileName = Loc.T($"单项占用报告-{safeName}-{DateTime.Now:yyyyMMdd-HHmm}.md", $"item-usage-report-{safeName}-{DateTime.Now:yyyyMMdd-HHmm}.md")
            };
            return dlg.ShowDialog(_form) == DialogResult.OK ? dlg.FileName : null;
        });
        if (file == null) return new { saved = false };
        File.WriteAllText(file, AiAdvisor.BuildRuleItemReport(item, redact));
        return new { saved = true, path = file };
    }

    /// <summary>
    /// 明细弹窗「打开文件路径」：在资源管理器中打开该规则项的目标目录，不依赖文件清单
    /// （被进程跳过、没有清单时也能用）。选目录逻辑：先按已扫描文件给各候选目录称重
    /// （命中文件字节数最大者优先）；没有已扫描文件时取第一个真实存在的候选目录。
    /// 候选来自规则 Targets：Root 展开环境变量，Sub 逐段解析（段内 * 通配枚举实际目录）。
    /// 特殊项没有目录型 Targets 时给人话说明；候选全不存在时如实告知。
    /// </summary>
    private object CardOpenTargetDir(JsonElement p)
    {
        var ruleId = PS(p, "ruleId");
        var item = FindScannedItem(ruleId)
                   ?? throw new Exception(Loc.T("该项不在最近一次扫描结果里。", "This item is not in the latest scan result."));
        var rule = item.Rule;
        if (rule.Targets.Count == 0)
            throw new Exception(Loc.T("这一项没有对应的文件夹（它走的是系统接口或只出报告）。", "This item has no folder of its own (it goes through a system API or is report-only)."));
        var safety = new PathSafety();
        var candidates = new List<string>();
        foreach (var t in rule.Targets)
        {
            var root = safety.Expand(t.Root);
            if (root == null) continue;
            foreach (var dir in ResolveTargetDirs(root, t.Sub))
                if (!candidates.Contains(dir, StringComparer.OrdinalIgnoreCase)) candidates.Add(dir);
        }
        var existing = candidates.Where(Directory.Exists).ToList();
        if (existing.Count == 0)
            throw new Exception(Loc.T("这个目录现在不存在（可能还没生成——相关程序运行过之后才会创建）。", "This folder does not exist right now (it may not have been created yet — the related program creates it after it runs)."));
        string pick = existing[0];
        if (item.Files.Count > 0)
        {
            long best = -1;
            foreach (var dir in existing)
            {
                var prefix = dir.EndsWith("\\") ? dir : dir + "\\";
                long bytes = item.Files.Where(f => f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Sum(f => f.Size);
                if (bytes > best) { best = bytes; pick = dir; }
            }
        }
        WebCleanerService.OpenInExplorer(pick, selectFile: false);
        return new { path = pick };
    }

    /// <summary>把 Root+Sub 解析成实际目录列表：Sub 按段走，含 * 的段枚举匹配的实际子目录。</summary>
    private static List<string> ResolveTargetDirs(string root, string sub)
    {
        var current = new List<string> { root };
        foreach (var seg in (sub ?? "").Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = new List<string>();
            foreach (var dir in current)
            {
                if (seg.Contains('*'))
                {
                    try { next.AddRange(Directory.EnumerateDirectories(dir, seg)); } catch { }
                }
                else next.Add(Path.Combine(dir, seg));
            }
            current = next;
            if (current.Count == 0) break;
        }
        return current;
    }

    private async Task<object> CleanExecuteAsync(JsonElement p)
    {
        // F13（v0.3.8.1）：与 scan 同款守卫——旧口径无并发闸且 token 写死 None，
        // 前端按钮禁用只是呈现层，重复触发（双击/脚本重放/状态错乱）能并发两轮
        // 清理对同一批文件建两个批次互相竞争，长清理也无法取消。现在：正在
        // 清理时再触发直接拒绝；取消走 clean.cancel 臂，令牌一路传进引擎。
        ThrowIfMigrating();
        if (_cleanCts != null) throw new Exception(Loc.T("清理正在进行中。", "A cleanup is already running."));
        _cleanCts = new CancellationTokenSource();
        // 旧报告换新（v0.3.28.0）：新一轮清理一开始就把上一轮报告撤下——
        // 旧版报告一直挂到新报告落账为止，用户 2026-12-08 截图实证容易
        // 看串。撤下后 report.get 回 null，前端清理中不再画旧报告；新
        // 报告在 CleanAsync 返回时照常落 LastReport。
        WebState.LastReport = null;
        try
        {
            var ids = new HashSet<string>(PList(p, "ruleIds"));
            // 清理来源（v0.3.19.0）：scope=chat＝专清页发起，选项只从
            // LastChatScan 取、批次与历史带「QQ/微信专清」来源；缺省＝首页，
            // 从 LastScan 取、口径不变。两份扫描的规则 Id 不重叠，不串账。
            bool fromChat = PS(p, "scope") == "chat";
            var selected = (fromChat ? WebState.LastChatScan : WebState.LastScan)
                .Where(i => ids.Contains(i.Rule.Id) && i.Rule.Tier != Tier.Three && i.DisabledReason == null)
                .ToList();
            if (selected.Count == 0) throw new Exception(Loc.T("还没有勾选任何可清理项。", "Nothing cleanable is selected yet."));
            // 着色器缓存三模式（v0.3.9.0）：前端把每条着色器规则所选模式随
            // shaderModes 回传；宿主用引擎同一判定（ShaderCache.Filter）把
            // 扫描项裁成副本再交给清理——LastScan 原件不动（报告/复扫还要用），
            // 未回传模式的着色器规则按默认 Age30 裁剪，与卡片展示口径一致。
            // 账号可勾选（v0.3.29.0）：前端把子集选择的账号名随 accountSel
            // 回传（{ruleId:[names]}，只传子集、全选不传）；先用引擎
            // ChatDataFamily.FilterByAccounts 按账号裁、再按四模式裁，两道
            // 裁剪的交集才是真清的量，与卡面「已选择合计」同一口径。非四
            // 模式行（缓存/缩略图/接收文件）带账号子集时同样裁副本。
            bool hasModes = p.TryGetProperty("shaderModes", out var modesEl) && modesEl.ValueKind == JsonValueKind.Object;
            Dictionary<string, List<string>>? accountSel = null;
            if (p.TryGetProperty("accountSel", out var acctEl) && acctEl.ValueKind == JsonValueKind.Object)
            {
                accountSel = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (var prop in acctEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                    accountSel[prop.Name] = prop.Value.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString()!).ToList();
                }
            }
            if (hasModes || accountSel != null)
            {
                var utcNow = DateTime.UtcNow;
                for (int i = 0; i < selected.Count; i++)
                {
                    var item = selected[i];
                    bool shaderRule = ShaderCache.IsShaderRule(item.Rule.Id);
                    List<string>? acctNames = null;
                    if (accountSel != null) accountSel.TryGetValue(item.Rule.Id, out acctNames);
                    if (!shaderRule && acctNames == null) continue;
                    if (shaderRule && !hasModes && acctNames == null) continue;
                    var files = acctNames == null
                        ? item.Files
                        : ChatDataFamily.FilterByAccounts(item.Files, acctNames);
                    if (shaderRule && hasModes)
                    {
                        var mode = ShaderCache.Mode.Age30;
                        List<string>? months = null;
                        if (modesEl.TryGetProperty(item.Rule.Id, out var mEl) && mEl.ValueKind == JsonValueKind.Object)
                        {
                            if (mEl.TryGetProperty("mode", out var modeEl) && modeEl.ValueKind == JsonValueKind.String)
                                mode = ShaderCache.ParseMode(modeEl.GetString());
                            if (mEl.TryGetProperty("months", out var monthsEl) && monthsEl.ValueKind == JsonValueKind.Array)
                                months = monthsEl.EnumerateArray()
                                    .Where(e => e.ValueKind == JsonValueKind.String)
                                    .Select(e => e.GetString()!).ToList();
                        }
                        files = ShaderCache.Filter(files, mode, months, utcNow);
                    }
                    var copy = new ItemScanResult { Rule = item.Rule };
                    copy.Files.AddRange(files);
                    copy.Warnings.AddRange(item.Warnings);
                    copy.RunningGuards.AddRange(item.RunningGuards);
                    selected[i] = copy;
                }
            }
            // A3（v0.3.23.0，用户授权口径）：专清整批直删过密码锁。直删是
            // 与「彻底删除」同级、且不可恢复的动作——密码锁开启时，预判
            // 本批走直删（ForecastChatBatch 与执行同源）就必须先过锁，
            // 与 purge 同口径（GateQuarantineAction：未设密码直通、没带
            // 密码回 Required、带错回 Denied）；锁关（默认）时行为不变。
            // 演习（DryRun）不删任何东西，不拦。前端在确认弹窗阶段已先
            // 问过密码并随本次调用带上（见 app.js doChatClean）。
            if (fromChat && !WebState.Settings.DryRun
                && WebCleanerService.ForecastChatBatch(selected, fromChat).DirectDelete)
                GateQuarantineAction(p);
            var progress = new Progress<string>(s => Push("clean.progress", new { text = s }));
            try
            {
                var report = await WebCleanerService.CleanAsync(selected, WebState.Settings.DryRun, _cleanCts.Token, progress,
                    fromChat ? Loc.T("QQ/微信专清", "QQ/WeChat cleanup") : null, fromChat);
                WebState.LastReport = report;
                return ReportDto(report);
            }
            catch (OperationCanceledException)
            {
                // 取消不是出错：已处理的文件照常在隔离区里（批次清单增量落盘），
                // 没轮到的原样不动。给前端一句人话，别让它把取消报成「清理出错」。
                throw new Exception(Loc.T("清理已取消。已经处理的文件照常进了极.后悔箱（可在极.后悔箱查看或还原），没处理到的文件原样未动。",
                    "Cleanup cancelled. Files already processed are in Ji Regret Box as usual (view or restore them there); the rest were left untouched."));
            }
        }
        finally { _cleanCts.Dispose(); _cleanCts = null; }
    }

    private object CleanCancel() { _cleanCts?.Cancel(); return new { ok = true }; }

    private static object ReportDto(CleanReport r)
    {
        var lines = new List<string>
        {
            Loc.T($"处理文件 {r.ProcessedFiles} 个，跳过 {r.SkippedFiles} 个。",
                $"Processed {r.ProcessedFiles} file(s), skipped {r.SkippedFiles}."),
            Loc.T($"预计可释放（文件字节口径）：{Format.Bytes(r.EstimatedBytes)}。极.后悔箱位于系统盘时，空间在隔离到期删除后才真正释放，两个数字不一致以实测差为准。",
                $"Estimated from file bytes: {Format.Bytes(r.EstimatedBytes)}. When Ji Regret Box sits on the system drive, space is only truly freed once the files in the Ji Regret Box expire and are deleted — if the two numbers disagree, trust the measured difference.")
        };
        if (!string.IsNullOrEmpty(r.BatchId))
            lines.Add(Loc.T($"极.后悔箱批次：{r.BatchId}（保留 {WebState.Settings.RetentionDays} 天，可在极.后悔箱还原）",
                $"Ji Regret Box batch: {r.BatchId} (kept {WebState.Settings.RetentionDays} days, restorable in Ji Regret Box)"));
        lines.AddRange(r.Notes);
        // 实测差按盘明细（v0.3.28.0）：多盘时逐盘摆明，免得再出现「清的是
        // H 盘、报告量的是 C 盘」那种对不上的账。
        if (!string.IsNullOrEmpty(r.MeasuredBreakdown)) lines.Add(r.MeasuredBreakdown);
        // 跳过项按原因归类的人话行（占用/无权限/已不存在）：走普通行样式，不进红字失败区；
        // 英文异常原文只进诊断日志（见 WebCleanerService.CleanAsync 的归类与落盘）。
        var skipLines = r.SkipSummaryLines();
        var summary = r.DryRun
            ? Loc.T($"演习完成：共 {r.ProcessedFiles} 个文件本应被移入极.后悔箱（实际未动任何文件）。",
                $"Dry run done: {r.ProcessedFiles} file(s) would have been moved to Ji Regret Box (nothing was actually touched).")
            : r.MeasuredFreedBytes is long mfb
                ? Loc.T($"实际释放空间（按本批涉及的盘逐盘测差合计）：{Format.Bytes(mfb)}",
                    $"Space actually freed (measured per involved drive, summed): {Format.Bytes(mfb)}")
                : Loc.T("实际释放空间：这次没测得（清理前后没读到磁盘可用空间，清理本身已完成）。",
                    "Space actually freed: not measured this time (free space could not be read before/after; the cleanup itself completed).");
        return new { summary, lines, skipLines, failures = r.Failures, dryRun = r.DryRun, batchId = r.BatchId };
    }

    // ---------------- 隔离区 ----------------

    /// <summary>搬迁忙碌门（v0.3.8.6）：隔离区正在搬家时，凡会读写隔离内容或
    /// 改隔离区指向的操作一律先拒绝——搬迁的复制/校验/删源与清理、还原、
    /// 彻底删除并发会互相踩文件。文案给人话，前端直接 toast。</summary>
    private void ThrowIfMigrating()
    {
        if (_migrateCts != null) throw new Exception(Loc.T("极.后悔箱正在搬迁中，等它搬完再操作。", "Ji Regret Box is being moved — wait until the move finishes."));
    }

    private QuarantineBatch? FindBatch(string id)
        => WebState.Quarantine.ListBatches().FirstOrDefault(b => b.BatchId == id);

    private static string HumanTime(DateTime utc)
    {
        var local = utc.ToLocalTime();
        var today = DateTime.Today;
        if (local.Date == today) return Loc.T($"今天 {local:HH:mm}", $"Today {local:HH:mm}");
        if (local.Date == today.AddDays(-1)) return Loc.T($"昨天 {local:HH:mm}", $"Yesterday {local:HH:mm}");
        if (local.Year == today.Year) return local.ToString("MM-dd HH:mm");
        return local.ToString("yyyy-MM-dd HH:mm");
    }

    private object QuarantineListDto()
    {
        var batches = WebState.Quarantine.ListBatches();
        long total = batches.Sum(b => b.TotalSize);
        string summary = Loc.T($"极.后悔箱总量 {Format.Bytes(total)} / 上限 {WebState.Settings.QuarantineCapGB:F0} GB · 位置 {WebState.Settings.QuarantineRoot} · 保留 {WebState.Settings.RetentionDays} 天", $"Ji Regret Box total {Format.Bytes(total)} / cap {WebState.Settings.QuarantineCapGB:F0} GB · at {WebState.Settings.QuarantineRoot} · kept {WebState.Settings.RetentionDays} days");
        if (total > WebState.Settings.QuarantineCapGB * 1024 * 1024 * 1024)
            summary += Loc.T("（已超上限，下次清理时会优先清掉最旧的批次）", " (over the cap — the oldest batches will be purged first at the next cleanup)");
        var now = DateTime.UtcNow;
        int retention = WebState.Settings.RetentionDays;
        return new
        {
            summary,
            // 密码锁状态（v0.3.16.0）：前端据此决定恢复/彻底删除前要不要先问密码
            lockSet = QuarantineLock.IsSet(WebState.Settings.QuarantineLockSalt, WebState.Settings.QuarantineLockHash),
            leftovers = LeftoverDtos(),
            batches = batches.Select(b =>
            {
                var expires = b.ExpiresUtc(retention);
                int daysLeft = (int)Math.Ceiling((expires - now).TotalDays);
                return new
                {
                    id = b.BatchId,
                    createdText = b.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                    humanTime = HumanTime(b.CreatedUtc),
                    source = b.Source,
                    count = b.Entries.Count(e => e.Status == "Quarantined"),
                    sizeText = Format.Bytes(b.TotalSize),
                    totalSize = b.TotalSize,
                    expiresText = expires.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                    daysLeftText = daysLeft > 0 ? Loc.T($"还能留 {daysLeft} 天", $"{daysLeft} day(s) left") : daysLeft == 0 ? Loc.T("今天到期", "Expires today") : Loc.T($"已过期 {-daysLeft} 天", $"Expired {-daysLeft} day(s) ago"),
                    entries = b.Entries.Where(e => e.Status == "Quarantined").Select(e => new
                    {
                        id = e.Id,
                        path = e.OriginalPath,
                        sizeText = Format.Bytes(e.Size),
                        size = e.Size,
                        ruleName = e.RuleName
                    }).ToList()
                };
            }).ToList()
        };
    }

    // ---------------- 隔离区密码锁（v0.3.16.0） ----------------
    // 形态定版：锁「彻底删除」「恢复」「改隔离区设置（位置/保留天数/
    // 上限）」三个动作，v0.3.23.0（A3）起加第四个：专清整批直删（与
    // 彻底删除同级、不可恢复，见 CleanExecuteAsync）；密码只存 PBKDF2
    // 哈希＋盐，校验全在本地。解锁不落状态——每个动作各自带 password
    // 字段过闸，天然只活在当前这一次操作里。输错不锁定（无惩罚），靠
    // 明确报错让用户重试。到期自动清理与容量回收是宿主内部逻辑，不经
    // 这里，锁开着也照常工作。

    /// <summary>受锁动作过闸：未设密码直接放行；设了密码必须带对的密码。</summary>
    private static void GateQuarantineAction(JsonElement p)
    {
        var s = WebState.Settings;
        ThrowIfGateFails(QuarantineLock.Decide(s.QuarantineLockSalt, s.QuarantineLockHash, PS(p, "password")));
    }

    private static void ThrowIfGateFails(QuarantineLock.Gate gate)
    {
        switch (gate)
        {
            case QuarantineLock.Gate.Required:
                throw new Exception(Loc.T("极.后悔箱密码锁已开启：这个操作要先输入密码，这次没有执行。", "The Ji Regret Box password lock is on: this action needs the password first — nothing was done."));
            case QuarantineLock.Gate.Denied:
                throw new Exception(Loc.T("密码不对，这个操作没有执行。再试一次；实在想不起来，可以照使用说明「常见问题」里的办法，清掉设置里的锁记录再重设新密码。", "Wrong password — this action was not performed. Try again; if you truly cannot remember it, the FAQ in the user guide explains how to clear the lock record in the settings file and set a new password."));
        }
    }

    /// <summary>设置变更过闸：只有隔离区三项（位置/保留天数/上限）真的变了
    /// 才要密码——主题、语言等其它设置同表保存时不许被这把锁误伤。比较
    /// 口径与 ApplySettingsPayload 的落值口径一致（天数钳制 1–30、上限
    /// 非正数视为不改、位置按 RootKey 归一化比）。</summary>
    private static void GateQuarantineSettingsChange(JsonElement p)
    {
        var s = WebState.Settings;
        if (!QuarantineLock.IsSet(s.QuarantineLockSalt, s.QuarantineLockHash)) return;
        var root = PS(p, "quarantineRoot");
        bool rootChanged = !string.IsNullOrWhiteSpace(root)
            && !string.Equals(WebState.RootKey(root.Trim()), WebState.RootKey(s.QuarantineRoot), StringComparison.OrdinalIgnoreCase);
        int days = Math.Clamp(PI(p, "retentionDays", s.RetentionDays), 1, 30);
        double cap = PD(p, "capGB", s.QuarantineCapGB);
        bool changed = rootChanged || days != s.RetentionDays || (cap > 0 && cap != s.QuarantineCapGB);
        // 设置表的密码字段叫 quarantinePassword（与隔离区动作的 password
        // 分开，免得整表里混进同名字段时口径漂移）。
        if (changed) ThrowIfGateFails(QuarantineLock.Decide(s.QuarantineLockSalt, s.QuarantineLockHash, PS(p, "quarantinePassword")));
    }

    private static void CheckNewPassword(string password)
    {
        if (password.Length < 4) throw new Exception(Loc.T("密码至少 4 位。", "The password must be at least 4 characters."));
        if (password.Length > 64) throw new Exception(Loc.T("密码太长了（最多 64 位）。", "The password is too long (64 characters max)."));
    }

    private object QuarantineLockSet(JsonElement p)
    {
        var s = WebState.Settings;
        if (QuarantineLock.IsSet(s.QuarantineLockSalt, s.QuarantineLockHash))
            throw new Exception(Loc.T("密码锁已经开启了——改密码请用「修改密码」，关闭请用「关闭密码锁」。", "The password lock is already on — use Change password to change it, or Turn off to disable it."));
        var password = PS(p, "password");
        CheckNewPassword(password);
        (s.QuarantineLockSalt, s.QuarantineLockHash) = QuarantineLock.CreateHash(password);
        WebState.SaveSettings();
        return new { ok = true, message = Loc.T("密码锁已开启。", "Password lock is on."), settings = SettingsGet() };
    }

    private object QuarantineLockChange(JsonElement p)
    {
        var s = WebState.Settings;
        if (!QuarantineLock.IsSet(s.QuarantineLockSalt, s.QuarantineLockHash))
            throw new Exception(Loc.T("密码锁还没开启。", "The password lock is not on yet."));
        // 改密先验旧密码：不知道旧密码的人不许换锁（与关锁同一口径）。
        if (QuarantineLock.Decide(s.QuarantineLockSalt, s.QuarantineLockHash, PS(p, "currentPassword")) != QuarantineLock.Gate.Granted)
            throw new Exception(Loc.T("现在的密码不对，密码没有改。再试一次；实在想不起来，可以照使用说明「常见问题」里的办法，清掉设置里的锁记录再重设新密码。", "The current password is wrong — the password was not changed. Try again; if you truly cannot remember it, the FAQ in the user guide explains how to clear the lock record in the settings file and set a new password."));
        var password = PS(p, "password");
        CheckNewPassword(password);
        (s.QuarantineLockSalt, s.QuarantineLockHash) = QuarantineLock.CreateHash(password);
        WebState.SaveSettings();
        return new { ok = true, message = Loc.T("密码已修改。", "Password changed."), settings = SettingsGet() };
    }

    private object QuarantineLockDisable(JsonElement p)
    {
        var s = WebState.Settings;
        if (!QuarantineLock.IsSet(s.QuarantineLockSalt, s.QuarantineLockHash))
            throw new Exception(Loc.T("密码锁还没开启。", "The password lock is not on yet."));
        if (QuarantineLock.Decide(s.QuarantineLockSalt, s.QuarantineLockHash, PS(p, "currentPassword")) != QuarantineLock.Gate.Granted)
            throw new Exception(Loc.T("密码不对，密码锁没有关闭。再试一次；实在想不起来，可以照使用说明「常见问题」里的办法，清掉设置里的锁记录再重设新密码。", "Wrong password — the password lock was not turned off. Try again; if you truly cannot remember it, the FAQ in the user guide explains how to clear the lock record in the settings file and set a new password."));
        s.QuarantineLockSalt = ""; s.QuarantineLockHash = "";
        WebState.SaveSettings();
        return new { ok = true, message = Loc.T("密码锁已关闭。", "Password lock is off."), settings = SettingsGet() };
    }

    // A9（v0.3.23.0）：还原/彻底删除改异步——旧版是同步方法、在桥消息
    // 线程上跑完整批搬移/删除（几十万文件＝几分钟），消息泵被占死、
    // 前端 30 秒假超时后重试又叠一发。现在：Task.Run 执行＋与清理的
    // EnforceQuarantineCap 共用 QuarantineOpsMutex，还原/删除/淘汰三者
    // 互斥，同一批次不会被两边同时动。过锁与找批次仍在取互斥之前
    // （毫秒级，不占锁）。

    private async Task<object> QuarantineRestoreAllAsync(JsonElement p)
    {
        ThrowIfMigrating();
        GateQuarantineAction(p);
        var b = FindBatch(PS(p, "batchId")) ?? throw new Exception(Loc.T("批次不存在（可能已被清理）。", "This batch no longer exists (it may have been purged)."));
        await WebCleanerService.QuarantineOpsMutex.WaitAsync();
        try
        {
            var o = await Task.Run(() => WebState.Quarantine.Restore(b));
            WebState.History.Append(new HistoryStore.Record
            {
                TimeUtc = DateTime.UtcNow,
                Kind = "restore",
                Summary = $"极.后悔箱整批还原 {b.BatchId}：成功 {o.Restored}，冲突 {o.Conflicts}，失败 {o.Failed}",
                BatchId = b.BatchId
            });
            return new
            {
                message = Loc.T($"还原完成：成功 {o.Restored}，冲突 {o.Conflicts}，失败 {o.Failed}。", $"Restore done: {o.Restored} restored, {o.Conflicts} conflicts, {o.Failed} failed.") + (o.Messages.Count > 0 ? "\n" + string.Join("\n", o.Messages.Take(3)) : ""),
                list = QuarantineListDto()
            };
        }
        finally { WebCleanerService.QuarantineOpsMutex.Release(); }
    }

    private async Task<object> QuarantineRestoreEntryAsync(JsonElement p)
    {
        ThrowIfMigrating();
        GateQuarantineAction(p);
        var b = FindBatch(PS(p, "batchId")) ?? throw new Exception(Loc.T("批次不存在（可能已被清理）。", "This batch no longer exists (it may have been purged)."));
        var entry = b.Entries.FirstOrDefault(e => e.Id == PS(p, "entryId")) ?? throw new Exception(Loc.T("该文件记录不存在。", "This file record no longer exists."));
        await WebCleanerService.QuarantineOpsMutex.WaitAsync();
        try
        {
            var o = await Task.Run(() => WebState.Quarantine.Restore(b, new[] { entry.Id }));
            WebState.History.Append(new HistoryStore.Record
            {
                TimeUtc = DateTime.UtcNow,
                Kind = "restore",
                Summary = $"极.后悔箱还原：{entry.OriginalPath}（批次 {b.BatchId}）",
                BatchId = b.BatchId
            });
            return new
            {
                message = o.Restored > 0 ? Loc.T("已还原。", "Restored.") : Loc.T("还原失败：", "Restore failed: ") + string.Join(Loc.T("；", "; "), o.Messages.Take(2)),
                list = QuarantineListDto()
            };
        }
        finally { WebCleanerService.QuarantineOpsMutex.Release(); }
    }

    private async Task<object> QuarantinePurgeAsync(JsonElement p)
    {
        ThrowIfMigrating();
        GateQuarantineAction(p);
        var b = FindBatch(PS(p, "batchId")) ?? throw new Exception(Loc.T("批次不存在（可能已被清理）。", "This batch no longer exists (it may have been purged)."));
        await WebCleanerService.QuarantineOpsMutex.WaitAsync();
        try
        {
            long bytesBefore = b.TotalSize;
            PurgeOutcome outcome;
            try { outcome = await Task.Run(() => WebState.Quarantine.Purge(b)); }
            catch (Exception ex) { throw new Exception(HumanError.Wrap(Loc.T("删除失败", "Delete failed"), ex)); }
            // v0.3.24.0：逐文件删可能部分失败——批次登记已由引擎按实况
            // 保留，这时不许报「已彻底删除」假成功：把删不掉的文件指名
            // 道姓抛给前端，历史也不记这笔（没删完不算删）。
            if (!outcome.Completed)
                throw new Exception(Loc.T("没能删干净，批次已保留，可以重试或改走还原：", "Not fully deleted — the batch has been kept, so you can retry or restore instead: ")
                    + string.Join(Loc.T("；", "; "), outcome.Errors.Take(3)));
            WebState.History.Append(new HistoryStore.Record
            {
                TimeUtc = DateTime.UtcNow,
                Kind = "purge",
                Summary = $"极.后悔箱彻底删除批次 {b.BatchId}（{Format.Bytes(bytesBefore)}）",
                Bytes = bytesBefore,
                BatchId = b.BatchId
            });
            return new { message = Loc.T("已彻底删除。", "Permanently deleted."), list = QuarantineListDto() };
        }
        finally { WebCleanerService.QuarantineOpsMutex.Release(); }
    }

    /// <summary>改址遗留提示 DTO（v0.3.8.6）：设置页与隔离区页共用同一份。</summary>
    private static object LeftoverDtos() => WebState.LeftoverQuarantines()
        .Select(l => new { path = l.Root, count = l.Count, totalBytes = l.Bytes, bytesText = Format.Bytes(l.Bytes) })
        .ToList();

    /// <summary>
    /// 隔离区搬迁（v0.3.8.6）：前端在保存设置时发现位置变了且旧位置有内容、
    /// 用户选了「一起搬过去」才调这里（参数与 settings.save 同一份整表）。
    /// 顺序是定版口径：先经引擎 MigrateTo 把文件搬完并校验（失败＝抛错、
    /// 设置一个字都不改），成功后才套用整表设置并落盘切换指向。进度经
    /// quarantine.migrateProgress 推送，取消走 quarantine.migrateCancel。
    /// </summary>
    private async Task<object> QuarantineMigrateAsync(JsonElement p)
    {
        GateQuarantineSettingsChange(p);
        if (_migrateCts != null) throw new Exception(Loc.T("极.后悔箱正在搬迁中。", "Ji Regret Box is being moved."));
        if (_cleanCts != null) throw new Exception(Loc.T("清理正在进行中，等它完成再搬迁极.后悔箱。", "A cleanup is running — wait for it to finish before moving Ji Regret Box."));
        if (_scanCts != null) throw new Exception(Loc.T("扫描正在进行中，等它完成再搬迁极.后悔箱。", "A scan is running — wait for it to finish before moving Ji Regret Box."));
        var newRoot = PS(p, "quarantineRoot").Trim();
        if (string.IsNullOrWhiteSpace(newRoot)) throw new Exception(Loc.T("新位置是空的。", "The new location is empty."));
        var oldRoot = WebState.Settings.QuarantineRoot;
        _migrateCts = new CancellationTokenSource();
        try
        {
            var store = WebState.Quarantine;
            var progress = new Progress<string>(s => Push("quarantine.migrateProgress", new { text = s }));
            var outcome = await Task.Run(() => store.MigrateTo(newRoot, progress, _migrateCts.Token));
            if (!outcome.Success)
                throw new Exception(outcome.Error ?? Loc.T("搬迁失败，旧位置原样未动，设置也没有切换。", "The move failed — the old location is untouched and the setting was not switched."));
            // 文件已落位且校验通过，此刻才套用设置并切换指向
            ApplySettingsPayload(p);
            WebState.SaveSettings();
            TrackOrphanAfterRepoint(oldRoot);
            string msg = outcome.FileCount > 0
                ? Loc.T($"极.后悔箱已搬到 {WebState.Settings.QuarantineRoot}：{outcome.BatchCount} 批、{outcome.FileCount} 个文件（{Format.Bytes(outcome.TotalBytes)}）逐个校验无误。", $"Ji Regret Box moved to {WebState.Settings.QuarantineRoot}: {outcome.BatchCount} batch(es), {outcome.FileCount} file(s) ({Format.Bytes(outcome.TotalBytes)}), each verified.")
                : Loc.T("已保存。", "Saved.");
            foreach (var w in outcome.Warnings) msg += Loc.T(" 注意：", " Note: ") + w;
            if (WebState.QuarantineOnSystemDrive) msg += Loc.T(" 注意：极.后悔箱在系统盘，移入不会立即释放空间。", " Note: Ji Regret Box is on the system drive, so moving files in will not free space immediately.");
            WebState.History.Append(new HistoryStore.Record
            {
                TimeUtc = DateTime.UtcNow,
                Kind = "migrate",
                Summary = $"极.后悔箱搬迁：{oldRoot} → {WebState.Settings.QuarantineRoot}（{outcome.BatchCount} 批、{outcome.FileCount} 个文件，{Format.Bytes(outcome.TotalBytes)}）",
                Bytes = outcome.TotalBytes,
                Details = outcome.Warnings
            });
            return new { message = msg, settings = SettingsGet(), list = QuarantineListDto() };
        }
        finally { _migrateCts.Dispose(); _migrateCts = null; }
    }

    private object QuarantineMigrateCancel() { _migrateCts?.Cancel(); return new { ok = true }; }

    // ---------------- 历史 ----------------

    private object HistoryList()
    {
        var records = WebState.History.ReadAll().Take(200).ToList();
        return new
        {
            rows = records.Select(h => new
            {
                timeText = h.TimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                humanTime = HumanTime(h.TimeUtc),
                kind = h.Kind,
                kindText = h.Kind switch
                {
                    "scan" => Loc.T("扫描", "Scan"), "clean" => Loc.T("清理", "Clean"), "clean-dryrun" => Loc.T("演习清理", "Dry-run clean"),
                    "restore" => Loc.T("还原", "Restore"), "purge" => Loc.T("彻底删除", "Purge"), "rename" => Loc.T("重命名", "Rename"), "migrate" => Loc.T("极.后悔箱搬迁", "Ji Regret Box move"),
                    "residue" => Loc.T("残留识别", "Leftover check"),
                    "pagefile" => Loc.T("虚拟内存", "Page file"), "hibernate" => Loc.T("休眠开关", "Hibernation"), "dism" => Loc.T("组件清理", "Component cleanup"), _ => h.Kind
                },
                summary = h.Summary,
                batchId = h.BatchId,
                details = h.Details
            }).ToList()
        };
    }

    // ---------------- 设置 ----------------

    private object SettingsGet() => new
    {
        quarantineRoot = WebState.Settings.QuarantineRoot,
        defaultQuarantineRoot = WebState.GetDefaultQuarantineRoot(),
        leftoverQuarantines = LeftoverDtos(),
        retentionDays = WebState.Settings.RetentionDays,
        capGB = WebState.Settings.QuarantineCapGB,
        tempAgeHours = WebState.Settings.TempAgeHours,
        logAgeDays = WebState.Settings.LogAgeDays,
        bigFileThresholdMB = WebState.Settings.BigFileThresholdMB,
        dryRun = WebState.Settings.DryRun,
        darkTheme = WebState.ResolvedDark(),
        themeFamily = WebState.ThemeFamilyNormalized,
        themeMode = WebState.ThemeModeNormalized,
        systemDark = WebState.SystemDark(),
        elevationPolicy = WebState.ElevationPolicyNormalized,
        quarantineOnSystemDrive = WebState.QuarantineOnSystemDrive,
        rulesSource = WebState.RulesSource,
        dataDir = WebState.DataDir,
        // 内置 AI（v0.3.0）：只回地址/模型/「有没有 Key」，Key 本身永不回前端
        aiBaseUrl = WebState.Settings.AiBaseUrl,
        aiModel = WebState.Settings.AiModel,
        aiHasKey = AiService.HasKey,
        aiRedact = WebState.Settings.AiRedactPaths,
        // 隔离区密码锁（v0.3.16.0）：只回「有没有设」，哈希/盐永不回前端
        quarantineLockSet = QuarantineLock.IsSet(WebState.Settings.QuarantineLockSalt, WebState.Settings.QuarantineLockHash),
        chatIntroDismissed = WebState.Settings.ChatIntroDismissed, // 专清页进页说明弹窗（v0.3.22.0）：true＝用户勾过「不再提示」
        // 界面语言（v0.3.9.0）："zh" / "en"，前端据此渲染
        language = Loc.Code
    };

    /// <summary>改址影响预检（v0.3.8.6）：前端保存前发现位置输入与当前不同才问。
    /// 只读不改：变没变、旧位置还有多少隔离内容、同卷还是跨卷（给确认弹窗定措辞）。</summary>
    private object SettingsQuarantineImpact(JsonElement p)
    {
        var target = PS(p, "root").Trim();
        var cur = WebState.Quarantine;
        bool changed = !string.IsNullOrWhiteSpace(target)
            && !string.Equals(WebState.RootKey(target), WebState.RootKey(cur.Root), StringComparison.OrdinalIgnoreCase);
        int count = 0; long bytes = 0;
        if (changed)
            foreach (var b in cur.ListBatches())
                foreach (var e in b.Entries)
                    if (e.Status == "Quarantined") { count++; bytes += e.Size; }
        bool sameVolume = changed && QuarantineStore.SameVolume(cur.Root, target);
        return new { changed, hasContent = count > 0, fileCount = count, totalBytes = bytes, totalText = Format.Bytes(bytes), sameVolume };
    }

    /// <summary>整表设置套用（settings.save 与 quarantine.migrate 共用同一口径）：
    /// 只改内存里的 Settings，不落盘——落盘由调用方在合适的时机做
    /// （保存＝立刻；搬迁＝文件校验全过之后）。</summary>
    private void ApplySettingsPayload(JsonElement p)
    {
        var s = WebState.Settings;
        var root = PS(p, "quarantineRoot");
        if (!string.IsNullOrWhiteSpace(root)) s.QuarantineRoot = root.Trim();
        s.RetentionDays = Math.Clamp(PI(p, "retentionDays", s.RetentionDays), 1, 30);
        double cap = PD(p, "capGB", s.QuarantineCapGB);
        if (cap > 0) s.QuarantineCapGB = cap;
        double tempAge = PD(p, "tempAgeHours", s.TempAgeHours);
        if (tempAge >= 0) s.TempAgeHours = tempAge;
        double logAge = PD(p, "logAgeDays", s.LogAgeDays);
        if (logAge >= 0) s.LogAgeDays = logAge;
        long bigFile = (long)PD(p, "bigFileThresholdMB", s.BigFileThresholdMB);
        if (bigFile > 0) s.BigFileThresholdMB = bigFile;
        s.DryRun = PB(p, "dryRun", s.DryRun);
        // 多主题（v0.2.4）：带 themeMode/themeFamily 的保存以它们为准；只带老字段
        // darkTheme 的保存（老前端）折算成显式 dark/light 模式，两种写法不打架。
        var fam = PS(p, "themeFamily");
        if (Array.IndexOf(WebState.ThemeFamilies, fam) >= 0) s.ThemeFamily = fam;
        var mode = PS(p, "themeMode");
        if (mode is "dark" or "light" or "system") s.ThemeMode = mode;
        else if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("darkTheme", out _))
            s.ThemeMode = PB(p, "darkTheme", s.DarkTheme) ? "dark" : "light";
        // DarkTheme 同步为实际生效明暗：WPF 版与老逻辑读到的永远是用户正看到的样子。
        s.DarkTheme = WebState.ResolvedDark();
        var policy = PS(p, "elevationPolicy");
        if (policy is "ask" or "auto" or "never") s.ElevationPolicy = policy;
        // 内置 AI（v0.3.0）：地址/模型留空表示不改；Key 留空表示不改、aiClearKey
        // 才清除；新 Key 经 DPAPI 加密后落盘，明文不进 settings.json。
        var aiUrl = PS(p, "aiBaseUrl");
        if (!string.IsNullOrWhiteSpace(aiUrl)) s.AiBaseUrl = aiUrl.Trim();
        var aiModel = PS(p, "aiModel");
        if (!string.IsNullOrWhiteSpace(aiModel)) s.AiModel = aiModel.Trim();
        if (PB(p, "aiClearKey")) AiService.ClearKey();
        else
        {
            var aiKey = PS(p, "aiApiKey");
            if (!string.IsNullOrWhiteSpace(aiKey)) AiService.SetKey(aiKey);
        }
        s.AiRedactPaths = PB(p, "aiRedact", s.AiRedactPaths);
        // 界面语言（v0.3.9.0）：只认 "en"/"zh"，其余一律 zh；保存即生效，
        // 前端保存后整页刷新切换语言，宿主文案同步走新语言。
        var lang = PS(p, "language");
        if (lang.Length > 0) { s.Language = lang == "en" ? "en" : "zh"; Loc.Set(s.Language); }
    }

    private object SettingsSave(JsonElement p)
    {
        ThrowIfMigrating();
        GateQuarantineSettingsChange(p);
        var s = WebState.Settings;
        var oldRoot = s.QuarantineRoot;
        ApplySettingsPayload(p);
        WebState.SaveSettings();
        TrackOrphanAfterRepoint(oldRoot);
        string msg = Loc.T("已保存。", "Saved.")
            + (WebState.QuarantineOnSystemDrive
                ? Loc.T(" 注意：极.后悔箱在系统盘，移入不会立即释放空间。", " Note: Ji Regret Box is on the system drive, so moving files in will not free space immediately.")
                : "");
        // 改址没搬走、旧位置还留着隔离内容时，保存回执里当场点名（设置页/
        // 隔离区页另有常驻提示行，这里是保存那一刻的第一声）。
        if (!string.Equals(WebState.RootKey(oldRoot), WebState.RootKey(s.QuarantineRoot), StringComparison.OrdinalIgnoreCase))
        {
            var left = WebState.LeftoverQuarantines()
                .FirstOrDefault(l => string.Equals(WebState.RootKey(l.Root), WebState.RootKey(oldRoot), StringComparison.OrdinalIgnoreCase));
            if (left.Root != null)
                msg += Loc.T($" 注意：旧位置 {left.Root} 里还有 {left.Count} 个极.后悔箱文件（{Format.Bytes(left.Bytes)}），没有丢，还在那里。",
                    $" Note: the old location {left.Root} still holds {left.Count} Ji Regret Box file(s) ({Format.Bytes(left.Bytes)}) — nothing was lost, they are still there.");
        }
        // F31（v0.3.8.1）：AI 地址是 http 明文且非本机时，Key 会以明文 Bearer
        // 头出门——localhost 自建服务是正当用例不硬禁，但保存时必须明说让用户知情。
        if (IsInsecureAiUrl(s.AiBaseUrl))
            msg += Loc.T(" 注意：AI 接口地址用的是 http 明文，API Key 会明文发出去——只在自家局域网或可信中转时才这样用，公网地址请改成 https。",
                " Note: the AI endpoint uses plain http, so the API key would be sent in clear text — only do this on your own LAN or a trusted relay; use https for public endpoints.");
        return new { message = msg, settings = SettingsGet() };
    }

    /// <summary>改址后的遗留登记（v0.3.8.6）：指向变了之后——新位置若本身是
    /// 登记过的旧位置（用户改回去了）从清单摘掉；旧位置现查还有隔离内容就
    /// 登记进去（上限 5 个，防清单无限长）。清单有变才再落一次盘。
    /// 搬迁路径也走这里：搬净的旧位置现查为空、不会登记；删源没删净的
    /// 旧位置还有真内容，登记＋提示恰如其分。</summary>
    private void TrackOrphanAfterRepoint(string oldRoot)
    {
        var s = WebState.Settings;
        var list = s.OrphanedQuarantineRoots;
        bool changed = false;
        var newKey = WebState.RootKey(s.QuarantineRoot);
        for (int i = list.Count - 1; i >= 0; i--)
            if (string.Equals(WebState.RootKey(list[i]), newKey, StringComparison.OrdinalIgnoreCase))
            { list.RemoveAt(i); changed = true; }
        if (!string.IsNullOrWhiteSpace(oldRoot)
            && !string.Equals(WebState.RootKey(oldRoot), newKey, StringComparison.OrdinalIgnoreCase)
            && !list.Any(r => string.Equals(WebState.RootKey(r), WebState.RootKey(oldRoot), StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                bool has = new QuarantineStore(oldRoot).ListBatches()
                    .Any(b => b.Entries.Any(e => e.Status == "Quarantined"));
                if (has)
                {
                    list.Add(oldRoot);
                    while (list.Count > 5) list.RemoveAt(0);
                    changed = true;
                }
            }
            catch { }
        }
        if (changed) WebState.SaveSettings();
    }

    /// <summary>F31：AI 接口地址是否「http 明文且非本机」（本机回环不算，IsLoopback 覆盖 localhost/127.0.0.1/[::1]）。</summary>
    private static bool IsInsecureAiUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return false;
        return string.Equals(u.Scheme, "http", StringComparison.OrdinalIgnoreCase) && !u.IsLoopback;
    }

    private object PickQuarantineDir()
    {
        string? picked = Ui(() =>
        {
            using var dlg = new FolderBrowserDialog { SelectedPath = WebState.Settings.QuarantineRoot };
            return dlg.ShowDialog(_form) == DialogResult.OK ? dlg.SelectedPath : null;
        });
        return new { path = picked };
    }

    // ---------------- 删不掉会诊（v0.3.8，B4） ----------------

    private async Task<object> ClinicQuarantineAsync(JsonElement p)
    {
        ThrowIfMigrating();
        var (ok, message) = await Task.Run(() => LockClinicService.TryQuarantine(PS(p, "path")));
        return new { ok, message };
    }

    private object ClinicPickFile()
    {
        string? picked = Ui(() =>
        {
            using var dlg = new OpenFileDialog { CheckFileExists = false, Title = Loc.T("选一个删不掉的文件", "Pick a file you cannot delete") };
            return dlg.ShowDialog(_form) == DialogResult.OK ? dlg.FileName : null;
        });
        return new { path = picked };
    }

    private object ClinicPickFolder()
    {
        string? picked = Ui(() =>
        {
            using var dlg = new FolderBrowserDialog { Description = Loc.T("选一个删不掉的文件夹", "Pick a folder you cannot delete") };
            return dlg.ShowDialog(_form) == DialogResult.OK ? dlg.SelectedPath : null;
        });
        return new { path = picked };
    }

    // ---------------- 盘符清单（v0.3.7.6 重构；v0.3.7.8 改异步探活） ----------------
    // 三层口径：①同步层 LogicalDriveChoices——GetLogicalDrives 纯清单、
    // 不探就绪、毫秒级，app.init 随启动给前端做进页直填；②快照层
    // DrivesList（v0.3.7.8）——只读 DriveProbeHub 的探活缓存结算拼清单，
    // 瞬时返回、永不为空（回落链：快照→逻辑清单→系统盘根）；③探活层
    // DriveProbeHub——后台专用线程逐盘探活＋TTL 缓存，结算后推
    // drives.updated 让前端增量刷新。.7.6/.7.7 的教训：精查放在桥接
    // 调用里同步做，单个慢盘（未就绪映射盘冷探活 21 秒）既拖垮整表、
    // 又饿死桥接消息泵——本版起桥接路径上不许出现任何同步探活。

    private static string SystemRoot() => Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

    private static bool IsSystemDrive(string name)
        => string.Equals(name, SystemRoot(), StringComparison.OrdinalIgnoreCase);

    private static List<AnalysisTarget.DriveChoice> LogicalDriveChoices()
    {
        var list = new List<AnalysisTarget.DriveChoice>();
        try
        {
            foreach (var n in Environment.GetLogicalDrives())
                list.Add(new AnalysisTarget.DriveChoice(n, IsSystemDrive(n)));
        }
        catch { /* 连逻辑盘符都取不到时返回空表，由调用方走系统盘根兜底 */ }
        return list;
    }

    private int _drivesListCalls;

    private object DrivesList()
    {
        // 缓存快照直读（v0.3.7.8）：本方法只读逻辑清单＋探活缓存的最近
        // 结算（纯内存、毫秒级），同时在后台发起一轮探活刷新——探活再
        // 慢（未就绪映射盘冷探活实测 21 秒）也只慢它自己的专用线程，
        // 结算后经 drives.updated 事件让前端再来取。旧版（.7.6/.7.7）
        // 在这里同步逐盘探 IsReady：单个慢盘就能把整表拖到前端超时，
        // 还连带饿死排在桥接消息泵后面的其他调用（诊断包 1114 定案）。
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var choices = DriveProbeHub.SnapshotChoices();
        var preferred = _analysis.HasResult ? _analysis.Drive : null;
        var def = AnalysisTarget.EnsureDefaultDrive(choices, preferred, SystemRoot());
        DriveProbeHub.RequestRefresh();
        var n = Interlocked.Increment(ref _drivesListCalls);
        StartupLog.Stage($"[盘符] drives.list 第{n}次：返回 {choices.Count} 项 [{string.Join(", ", choices.Select(c => c.Name))}]，默认 {def}，耗时 {sw.ElapsedMilliseconds}ms（缓存快照，探活走后台）");
        return new
        {
            drives = choices.Select(c => new { name = c.Name, isSystem = c.IsSystem }).ToList(),
            defaultDrive = def
        };
    }

    // ---------------- 空间分析 ----------------

    private async Task<object> AnalysisStartAsync(JsonElement p)
    {
        if (_analysisCts != null) throw new Exception(Loc.T("分析正在进行中。", "An analysis is already running."));
        // 入口校验（v0.3.7.6）：目标合法性在过门之前先判——空目标/相对
        // 路径/不存在的位置直接回人话，绝不许流进引擎深处炸出框架原文
        // （真机实证：空串一路喂到 DriveInfo，英文 ArgumentException
        // 原文弹到用户脸上）。校验逻辑在引擎 AnalysisTarget，自测钉死。
        var targetCheck = AnalysisTarget.Validate(PS(p, "drive", ""));
        if (!targetCheck.Ok) throw new Exception(targetCheck.Error);
        // 取门同样走带超时的入口（v0.3.7.4）：万一门被占死，分析起不来也只是
        // 回一句人话，不许把 UI 线程拖进无限等。
        // A2（v0.3.23.0）：_analysisCts 必须在取门成功之后才建——旧顺序
        // 先建 CTS 再取门，取门失败的 throw 在 try/finally 之外，CTS 没人
        // 清理，「分析正在进行中」的守卫从此恒成立，分析功能在进程内
        // 永久锁死（只能重启软件）。现在失败路径上根本不存在 CTS。
        if (!await AcquireAnalysisGateAsync("analysis.start", HeavyGateTimeout))
            throw new Exception(Loc.T("分析正忙（另一项分析操作还没结束），请稍等一下再试。", "Analysis is busy (another analysis operation has not finished) — wait a moment and try again."));
        _analysisCts = new CancellationTokenSource();
        // 扫描全程持门（v0.3.7.3）：StartAsync 会整体换掉会话结果树，期间不许
        // 其它分析臂读到半成品；扫描期间前端停在进度态、本就不会发其它分析
        // 调用，持门不挡任何人。取消走 AnalysisCancel（不取门）照常生效。
        try
        {
            await _analysis.StartAsync(targetCheck.Normalized, _analysisCts.Token);
            return AnalysisState();
        }
        finally { ReleaseAnalysisGate(); _analysisCts.Dispose(); _analysisCts = null; }
    }

    private object AnalysisCancel() { _analysisCts?.Cancel(); return new { ok = true }; }

    private object AnalysisState()
    {
        if (!_analysis.HasResult || _analysis.Current == null) return new { hasResult = false };
        var cur = _analysis.Current;
        var crumbs = new List<object>();
        var chain = new List<DirNode>();
        for (var n = cur; n != null; n = n.Parent) chain.Add(n);
        chain.Reverse();
        foreach (var n in chain) crumbs.Add(new { name = n.Name, path = n.FullPath });
        return new
        {
            hasResult = true,
            drive = _analysis.Drive,
            routeNote = _analysis.RouteNote,
            current = _analysis.DirDtoOf(cur, isRoot: _analysis.DriveRoot != null && ReferenceEquals(cur, _analysis.DriveRoot)),
            currentPath = cur.FullPath,
            canUp = _analysis.CanGoUp,
            crumbs,
            sortKey = _analysis.SortKey,
            sortDesc = _analysis.SortDesc,
            children = _analysis.ChildrenDtos(cur)
        };
    }

    private object AnalysisSetSort(JsonElement p)
    {
        if (_analysis.Current == null) throw new Exception(Loc.T("还没有分析结果。", "There is no analysis result yet."));
        var (key, desc) = _analysis.ClickSort(PS(p, "key", "size"));
        return new { sortKey = key, sortDesc = desc, children = _analysis.ChildrenDtos(_analysis.Current) };
    }

    private object AnalysisChildren(JsonElement p)
    {
        var node = _analysis.FindDir(PS(p, "path")) ?? throw new Exception(Loc.T("目录不在当前分析结果里。", "This folder is not in the current analysis result."));
        return new { rows = _analysis.ChildrenDtos(node) };
    }

    private object AnalysisLocalFiles(JsonElement p)
    {
        var node = _analysis.FindDir(PS(p, "path")) ?? throw new Exception(Loc.T("目录不在当前分析结果里。", "This folder is not in the current analysis result."));
        // F34：limit>0 只回按大小排序的前 N 个＋总数；limit 缺省/0 = 全量（兼容旧前端与「显示全部」）
        var (rows, total) = _analysis.LocalFilesOf(node, PI(p, "limit", 0));
        return new { rows, total };
    }

    /// <summary>
    /// 文件真图标（v0.2.6）：前端按行懒批量来要（items=[{key,ext,path}]），宿主按
    /// 扩展名取系统关联图标、exe 取自身图标；取不到回 Data=null，前端保留通用符号。
    /// </summary>
    private object FileIcons(JsonElement p)
    {
        var items = new List<(string Key, string Ext, string Path)>();
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var el in arr.EnumerateArray())
                if (el.ValueKind == JsonValueKind.Object)
                    items.Add((PS(el, "key"), PS(el, "ext"), PS(el, "path")));
        return new { items = AppIcons.GetFileIcons(items) };
    }

    /// <summary>文件夹代表图标（v0.2.6）：items=[{key,exePath}]，取代表 exe 的自身图标。</summary>
    private object FolderIcons(JsonElement p)
    {
        var items = new List<(string Key, string ExePath)>();
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var el in arr.EnumerateArray())
                if (el.ValueKind == JsonValueKind.Object)
                    items.Add((PS(el, "key"), PS(el, "exePath")));
        return new { items = AppIcons.GetFolderIcons(items) };
    }

    /// <summary>目录系统图标（v0.3.8.5）：items=[{key,path}]，取资源管理器同款
    /// 目录图标（普通目录=系统黄色文件夹，特殊目录=专属图标）；
    /// 取不到回 Data=null，前端保留线条图标。</summary>
    private object DirIcons(JsonElement p)
    {
        var items = new List<(string Key, string Path)>();
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var el in arr.EnumerateArray())
                if (el.ValueKind == JsonValueKind.Object)
                    items.Add((PS(el, "key"), PS(el, "path")));
        return new { items = AppIcons.GetDirIcons(items) };
    }

    private object AnalysisSetCurrent(JsonElement p)
    {
        if (!_analysis.SetCurrent(PS(p, "path"))) throw new Exception(Loc.T("目录不在当前分析结果里。", "This folder is not in the current analysis result."));
        return AnalysisState();
    }

    private object AnalysisUp()
    {
        _analysis.GoUp();
        return AnalysisState();
    }

    private object AnalysisFiles(JsonElement p)
    {
        // ext 契约（v0.2.0.4 修正）：参数缺失或为 null ＝ 不过滤；字符串（含空串）＝ 按此
        // 扩展名过滤，空串专指「无扩展名」——旧写法把空串折叠成 null，扩展名统计里
        // 点「(无)」那一行永远筛不出东西。
        string? ext = null;
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("ext", out var ev)
            && ev.ValueKind == JsonValueKind.String)
            ext = ev.GetString();
        var (rows, note) = _analysis.Files(PB(p, "bigOnly"), ext);
        return new { rows, note };
    }

    /// <summary>空间对比（v0.2.5）：本次快照与上一份的「谁长大了」榜，直接回 CompareDto（形状在契约脚本 SHAPES 声明）。</summary>
    private object AnalysisCompare() => _analysis.BuildCompare();

    /// <summary>缓存内容预览（v0.3.6）：核验与抠图都在 AnalysisSession.CachePreview，这里只转手。</summary>
    private object AnalysisCachePreview(JsonElement p)
    {
        var (images, note) = _analysis.CachePreview(PS(p, "path", ""));
        return new { images, note };
    }

    private object AnalysisExport(JsonElement p)
    {
        if (!_analysis.HasResult) throw new Exception(Loc.T("还没有分析结果。", "There is no analysis result yet."));
        // AI 可读报告（v0.2.3）：Markdown 单文件、文件名带日期；脱敏默认开，
        // 前端开关可关（PB 默认值与前端 checkbox 的默认勾选一致）。
        bool redact = PB(p, "redact", true);
        string? file = Ui(() =>
        {
            using var dlg = new SaveFileDialog
            {
                Filter = Loc.T("Markdown 文件|*.md", "Markdown files|*.md"),
                FileName = Loc.T($"C盘占用报告-{DateTime.Now:yyyyMMdd-HHmm}.md", $"drive-usage-report-{DateTime.Now:yyyyMMdd-HHmm}.md")
            };
            return dlg.ShowDialog(_form) == DialogResult.OK ? dlg.FileName : null;
        });
        if (file == null) return new { saved = false };
        _analysis.ExportTo(file, redact);
        return new { saved = true, path = file };
    }

    /// <summary>自定义文件夹分析（v0.3.2）：系统文件夹选择框，选中回路径、取消回 null（前端回落原选择）。</summary>
    private object AnalysisPickFolder()
    {
        string? picked = Ui(() =>
        {
            using var dlg = new FolderBrowserDialog { Description = Loc.T("选一个文件夹，以它为根开始分析", "Pick a folder to analyze as the root"), UseDescriptionForTitle = true };
            return dlg.ShowDialog(_form) == DialogResult.OK ? dlg.SelectedPath : null;
        });
        return new { path = picked };
    }

    /// <summary>单项导出给 AI（v0.3.2）：保存对话框选位置后写单项小报告；回形状与 analysis.export 一致。</summary>
    private object AnalysisExportItem(JsonElement p)
    {
        if (!_analysis.HasResult) throw new Exception(Loc.T("还没有分析结果。", "There is no analysis result yet."));
        string path = PS(p, "path");
        bool isDir = PB(p, "isDir");
        bool redact = PB(p, "redact", true);
        string itemName = Path.GetFileName(path.TrimEnd('\\'));
        if (itemName.Length == 0) itemName = Loc.T("根目录", "root");
        string? file = Ui(() =>
        {
            using var dlg = new SaveFileDialog
            {
                Filter = Loc.T("Markdown 文件|*.md", "Markdown files|*.md"),
                FileName = Loc.T($"单项占用报告-{itemName}-{DateTime.Now:yyyyMMdd-HHmm}.md", $"item-usage-report-{itemName}-{DateTime.Now:yyyyMMdd-HHmm}.md")
            };
            return dlg.ShowDialog(_form) == DialogResult.OK ? dlg.FileName : null;
        });
        if (file == null) return new { saved = false };
        _analysis.ExportItemTo(file, path, isDir, redact);
        return new { saved = true, path = file };
    }

    /// <summary>
    /// 身份识别（v0.3.16.0）：空间分析里对浏览器 File System 无名占用出
    /// 身份卡。只读采集（文件头＋Origins 归属库），没有任何删除入口；
    /// 路径不命中模式时回 found=false，前端就不显示这一项。
    /// </summary>
    private object AnalysisIdentify(JsonElement p)
    {
        var path = PS(p, "path");
        var id = _analysis.DescribeBrowserFile(path);
        if (id == null) return new BrowserIdentityDto { Found = false };
        return new BrowserIdentityDto
        {
            Found = true,
            Browser = id.Browser,
            Profile = id.Profile,
            Path = id.Path,
            Size = id.Size,
            SizeText = Format.Bytes(id.Size),
            LastWriteText = id.LastWriteUtc == DateTime.MinValue ? "" : id.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            FormatText = AnalysisSession.BrowserFormatText(id.FormatKey),
            ZipFirstEntry = id.ZipFirstEntry,
            Origins = id.Origins,
            FileSystemTotalText = id.FileSystemTotal > 0 ? Format.Bytes(id.FileSystemTotal) : "",
            Cause = AnalysisSession.BrowserFsCauseText(),
            Guidance = AnalysisSession.BrowserFsGuidanceText(id.Browser),
        };
    }

    // ---------------- 内置 AI（v0.3.0） ----------------

    private object AiStatus() => new
    {
        configured = AiService.Configured,
        hasKey = AiService.HasKey,
        baseUrl = WebState.Settings.AiBaseUrl,
        model = WebState.Settings.AiModel,
        redact = WebState.Settings.AiRedactPaths
    };

    /// <summary>落点 A：解读最近一次扫描。没扫描/没配置/调用失败都回结构化结果，前端就地展示，不弹错。</summary>
    private async Task<object> AiInterpretScanAsync()
    {
        var r = await AiService.InterpretScanAsync();
        return new { configured = AiService.Configured, ok = r.Ok, text = r.Text, error = r.Error, conflicts = r.Conflicts };
    }

    /// <summary>
    /// 一键询问 AI（v0.3.7）：本机只读盘点 → 询问包 → 内置 AI 解读。
    /// 未配 Key 时前端改走 ai.censusExport 导出询问包，这里只回未配置态。
    /// AI 只解读给建议，返回的只有文字，没有任何执行入口。
    /// </summary>
    private async Task<object> AiCensusAskAsync()
    {
        if (!AiService.Configured)
            return new { configured = false, ok = false, text = "", error = Loc.T("尚未配置 AI。", "AI is not configured yet.") };
        await _censusGate.WaitAsync();
        try
        {
            var r = await CensusService.AskAsync(redact: true, CancellationToken.None);
            return new { configured = true, ok = r.Ok, text = r.Text, error = r.Error };
        }
        finally { _censusGate.Release(); }
    }

    /// <summary>未配 Key 时导出询问包文件（模板＋盘点数据），用户可丢给任意 AI；风格同既有导出。</summary>
    private async Task<object> AiCensusExportAsync(JsonElement p)
    {
        bool redact = PB(p, "redact", true);
        await _censusGate.WaitAsync();
        try
        {
            var data = await CensusService.CollectAsync(CancellationToken.None);
            var package = AiAdvisor.BuildCensusPackage(data, redact);
            string? file = Ui(() =>
            {
                using var dlg = new SaveFileDialog
                {
                    Filter = Loc.T("Markdown 文件|*.md", "Markdown files|*.md"),
                    FileName = Loc.T($"一键询问AI盘点-{DateTime.Now:yyyyMMdd-HHmm}.md", $"ask-ai-census-{DateTime.Now:yyyyMMdd-HHmm}.md")
                };
                return dlg.ShowDialog(_form) == DialogResult.OK ? dlg.FileName : null;
            });
            if (file == null) return new { saved = false };
            await File.WriteAllTextAsync(file, package);
            return new { saved = true, path = file };
        }
        finally { _censusGate.Release(); }
    }

    private static object AskDto(AiService.AskResult r) => new
    {
        configured = AiService.Configured,
        ok = r.Ok,
        text = r.Text,
        error = r.Error,
        verdictLevel = r.Verdict.Level.ToString(),
        verdictText = r.Verdict.Text,
        conflict = r.Conflict,
        conflictNote = r.ConflictNote
    };

    /// <summary>
    /// 落点 B：选中行提问。kind=rule 查最近扫描的规则项；kind=path 用空间分析
    /// 的模型数据（不在模型里则回落文件系统现查）。verdict 永远由引擎规则算，
    /// 与 AI 回答分开回前端——冲突时前端以 verdict 为准并标注。
    /// </summary>
    private async Task<object> AiAskAsync(JsonElement p)
    {
        if (PS(p, "kind") == "rule")
        {
            var item = FindScannedItem(PS(p, "ruleId"))
                       ?? throw new Exception(Loc.T("该项不在最近一次扫描结果里。", "This item is not in the latest scan result."));
            return AskDto(await AiService.AskRuleAsync(item));
        }
        var path = PS(p, "path");
        bool isDir = PB(p, "isDir");
        long size = 0;
        int fileCount = 0, dirCount = 0;
        string typeName = "", timeText = "";
        var t = _analysis.TargetOf(path, isDir);
        if (t?.Dir is { } d)
        {
            size = d.TotalSize; fileCount = d.FileCount; dirCount = d.DirCount;
            timeText = d.LastWriteUtc == DateTime.MinValue ? "" : d.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }
        else if (t?.File is { } f)
        {
            size = f.Size; typeName = Loc.FileTypeName(SpaceAnalyzer.TypeNameOf(f.Extension));
            timeText = f.LastWriteUtc == DateTime.MinValue ? "" : f.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }
        else if (isDir && Directory.Exists(path))
        {
            var (files, _) = Scanner.CollectTreeFiles(path);
            size = files.Sum(x => x.Size); fileCount = files.Count;
        }
        else if (!isDir && File.Exists(path))
        {
            var fi = new FileInfo(path);
            size = fi.Length; typeName = Loc.FileTypeName(SpaceAnalyzer.TypeNameOf(fi.Extension));
            timeText = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm");
        }
        return AskDto(await AiService.AskPathAsync(path, isDir, size, fileCount, dirCount, typeName, timeText));
    }

    /// <summary>
    /// 空间分析整盘问 AI（v0.3.16.0）：第一层只发总览——当前分析会话的
    /// BuildAiReport（与导出报告同一份分层结构、同一脱敏口径）。未配
    /// Key 时回未配置态，前端引导走导出路线（免费 AI 也能看同一份报告）。
    /// </summary>
    private async Task<object> AiAskAnalysisAsync()
    {
        if (!_analysis.HasResult) throw new Exception(Loc.T("还没有分析结果，先完成一次空间分析再问 AI。", "There is no analysis result yet — finish a space analysis first, then ask the AI."));
        if (!AiService.Configured)
            return new { configured = false, ok = false, text = "", error = Loc.T("尚未配置 AI。可以先用上面的「导出报告」把报告拿去问任意 AI（免费的也行）。", "AI is not configured yet. You can use Export report above and take the report to any AI (free ones work too).") };
        var report = _analysis.BuildAiReport(WebState.Settings.AiRedactPaths);
        var r = await AiService.AskAnalysisAsync(report);
        return new { configured = true, ok = r.Ok, text = r.Text, error = r.Error };
    }

    /// <summary>下钻续问（v0.3.16.0）：只发点名目录/文件的明细报告。</summary>
    private async Task<object> AiAskAnalysisDirAsync(JsonElement p)
    {
        if (!_analysis.HasResult) throw new Exception(Loc.T("还没有分析结果。", "There is no analysis result yet."));
        if (!AiService.Configured)
            return new { configured = false, ok = false, text = "", error = Loc.T("尚未配置 AI。", "AI is not configured yet.") };
        var path = PS(p, "path");
        bool isDir = PB(p, "isDir", true);
        var itemReport = _analysis.BuildItemReport(path, isDir, WebState.Settings.AiRedactPaths);
        var r = await AiService.AskAnalysisDirAsync(itemReport);
        return new { configured = true, ok = r.Ok, text = r.Text, error = r.Error };
    }

    // ---------------- 用户文件区（v0.3.0） ----------------

    private List<AiService.UserFolderInfo>? _userFolders;

    private object UserFilesDto() => new
    {
        configured = AiService.Configured,
        unlocked = AiService.UserFilesUnlocked,
        folders = (_userFolders ?? new List<AiService.UserFolderInfo>()).Select(f => new
        {
            label = f.Label,
            rootPath = f.RootPath,
            totalSize = f.TotalSize,
            totalText = Format.Bytes(f.TotalSize),
            items = f.Items.Select(i => new
            {
                path = i.Path, name = i.Name, isDir = i.IsDir,
                size = i.Size, sizeText = Format.Bytes(i.Size), timeText = i.TimeText
            }).ToList()
        }).ToList()
    };

    private async Task<object> UserFilesGetAsync()
    {
        _userFolders ??= await AiService.ScanUserFoldersAsync();
        return UserFilesDto();
    }

    private async Task<object> UserFilesExplainAsync()
    {
        _userFolders ??= await AiService.ScanUserFoldersAsync();
        var call = await AiService.ExplainUserFilesAsync(_userFolders);
        return new { configured = AiService.Configured, ok = call.Ok, text = call.Text, error = call.Error, unlocked = AiService.UserFilesUnlocked };
    }

    /// <summary>
    /// 用户文件送去清理（v0.3.7.1 同形修复）：与残留送清同一个形状——逐夹
    /// CollectTreeFiles 全树收集，旧实现同步跑在 UI 线程，大文件夹同样能
    /// 把界面拖死。移出 UI 线程＋面包屑，口径与残留侧一致。
    /// </summary>
    private async Task<object> UserFilesSendToCleanAsync(JsonElement p)
    {
        var paths = PList(p, "paths");
        StartupLog.Stage($"[用户文件] 送去清理开始：{paths.Count} 个路径");
        var (ok, error, count) = await Task.Run(() => AiService.SendUserFilesToClean(paths));
        if (!ok) throw new Exception(error);
        StartupLog.Stage($"[用户文件] 送去清理完成：共 {count} 个文件");
        return new { ok = true, count };
    }

    // ---------------- 残留识别（v0.3.4） ----------------

    private CancellationTokenSource? _residueCts;

    /// <summary>残留扫描结果 DTO：疑似残留全列（可勾选，解锁前禁用）、有主只报
    /// 大户（≥100 MB，最多 30 个，不可勾选）、系统组件只给计数。在装清单与有主
    /// 的全量名单都不出宿主——前端只拿到它需要展示的这些。</summary>
    private object ResidueDto()
    {
        var all = ResidueService.LastResidue;
        var orphans = all.Where(r => r.Kind == ResidueKind.Orphan).ToList();
        var owned = all.Where(r => r.Kind == ResidueKind.Owned).ToList();
        return new
        {
            hasScan = true,
            unlocked = ResidueService.ResidueUnlocked,
            unlockVia = ResidueService.ResidueUnlockVia,
            orphans = orphans.Select(r => new
            {
                path = r.Path, name = r.Name, rootLabel = r.RootLabel,
                size = r.Size, sizeText = Format.Bytes(r.Size), fileCount = r.FileCount
            }).ToList(),
            orphanTotalText = Format.Bytes(orphans.Sum(r => r.Size)),
            ownedBig = owned.Where(r => r.Size >= 100L * 1024 * 1024).Take(30).Select(r => new
            {
                path = r.Path, name = r.Name, rootLabel = r.RootLabel,
                size = r.Size, sizeText = Format.Bytes(r.Size), matchedApp = r.MatchedApp
            }).ToList(),
            ownedCount = owned.Count,
            ownedTotalText = Format.Bytes(owned.Sum(r => r.Size)),
            systemCount = all.Count(r => r.Kind == ResidueKind.SystemComponent),
            // 重装失败会诊（v0.3.8，B7）：专业软件家族的疑似残留单独成组，
            // 附官方出路与红线边界口径；没有命中时为空数组，前端整卡不出现。
            clinics = ProResidueClinic.Build(all).Select(m => new
            {
                family = m.Family.DisplayName,
                officialRoute = m.Family.OfficialRoute,
                totalText = Format.Bytes(m.TotalSize),
                folders = m.Folders.Select(f => new { path = f.Path, name = f.Name, sizeText = Format.Bytes(f.Size) }).ToList()
            }).ToList(),
            clinicBoundary = ProResidueClinic.BoundaryNote
        };
    }

    private async Task<object> ResidueScanAsync()
    {
        // 同口径收口（v0.3.19.1）：残留扫描也是长任务＋进度推送，进行中
        // 再来一发排队等候、不抛异常，前端亦归入不设超时一类。
        await _residueGate.WaitAsync();
        try
        {
            StartupLog.Stage("[残留] 扫描开始");
            _residueCts = new CancellationTokenSource();
            try
            {
                var progress = new Progress<string>(s => Push("residue.progress", new { text = s }));
                await ResidueService.ScanResidueAsync(_residueCts.Token, progress);
                return ResidueDto();
            }
            finally { _residueCts.Dispose(); _residueCts = null; }
        }
        finally { _residueGate.Release(); }
    }

    private async Task<object> ResidueExplainAsync()
    {
        StartupLog.Stage("[残留] AI 讲解开始");
        var call = await ResidueService.ExplainResidueAsync();
        StartupLog.Stage($"[残留] AI 讲解完成：{(call.Ok ? "成功，已解锁" : "失败/未解锁")}");
        return new { configured = AiService.Configured, ok = call.Ok, text = call.Text, error = call.Error, unlocked = ResidueService.ResidueUnlocked };
    }

    private CancellationTokenSource? _residueSendCts;

    /// <summary>
    /// 残留送去清理（v0.3.7.1 假死修复）：旧实现同步在 UI 线程逐夹全树收集，
    /// 大文件夹能把界面拖死（Win11 真机定案）。现走 Task.Run 移出 UI 线程，
    /// 带进度推送（residue.sendProgress）与取消（residue.sendCancel），
    /// 并发重入直接拒绝——双击叠加两趟收集同样是假死放大器。
    /// </summary>
    private async Task<object> ResidueSendToCleanAsync(JsonElement p)
    {
        if (_residueSendCts != null) throw new Exception(Loc.T("正在收集上一批残留的文件，请稍候。", "Still collecting the previous batch of leftover files — please wait."));
        _residueSendCts = new CancellationTokenSource();
        try
        {
            var paths = PList(p, "paths");
            var progress = new Progress<string>(s => Push("residue.sendProgress", new { text = s }));
            var (ok, error, count) = await Task.Run(
                () => ResidueService.SendResidueToClean(paths, _residueSendCts.Token, progress),
                _residueSendCts.Token);
            if (!ok) throw new Exception(error);
            return new { ok = true, count };
        }
        finally { var cts = _residueSendCts; _residueSendCts = null; cts?.Dispose(); }
    }

    private object ResidueSendCancel()
    {
        _residueSendCts?.Cancel();
        StartupLog.Stage("[残留] 送去清理已取消（用户）");
        return new { ok = true };
    }

    /// <summary>残留扫描取消（v0.3.25.0 补齐）：_residueCts 自 v0.3.4 起
    /// 就存在、令牌也一路传进 ResidueScanner，但桥上一直没有取消臂、
    /// 前端也没有按钮——令牌无从触发，扫描只能等它跑完。本臂只 Cancel
    /// 令牌（与 scan.cancel 同形态、不取 _residueGate，扫描中必须随时
    /// 能进）；扫描臂的 OCE 由分发层统一回「已取消。」。</summary>
    private object ResidueCancel()
    {
        // 扫描臂收尾会 Dispose 并置空 _residueCts：与它擦肩而过时
        // Cancel 可能撞上已释放的 CTS——取消是尽力而为，吞掉不报。
        try { _residueCts?.Cancel(); } catch { }
        StartupLog.Stage("[残留] 扫描已取消（用户）");
        return new { ok = true };
    }

    /// <summary>
    /// 手动解锁（v0.3.4.4，用户裁决）：前端已弹平话确认（认错可能、丢设置/
    /// 存档、先进隔离区可还原），用户确认后才调这里；把关在 ResidueService
    /// （引擎纯函数判定这批结果配不配解锁）。成功回最新 DTO，前端据此重绘。
    /// </summary>
    private object ResidueManualUnlock()
    {
        var (ok, error) = ResidueService.ManualUnlock();
        if (!ok) throw new Exception(error);
        StartupLog.Stage("[残留] 手动解锁完成");
        return ResidueDto();
    }

    /// <summary>
    /// 残留页「导出给 AI 分析」（v0.3.4.4）：与分析导出、清理项单项导出同
    /// 口径——报告由引擎 AiAdvisor.BuildResidueReport 构建（同一模板头、
    /// 同一 RedactUserPaths 脱敏；在装清单不进报告，引擎侧已把关），宿主
    /// 只负责选保存位置与落盘；文件名与单项导出同式（名称-时间）。
    /// </summary>
    private object ResidueExport(JsonElement p)
    {
        if (ResidueService.LastResidue.Count == 0)
            throw new Exception(Loc.T("还没有残留扫描结果：先点「扫描残留」。", "There is no leftover scan result yet: run Scan leftovers first."));
        StartupLog.Stage("[残留] 导出报告开始");
        bool redact = PB(p, "redact", true);
        string? file = Ui(() =>
        {
            using var dlg = new SaveFileDialog
            {
                Filter = Loc.T("Markdown 文件|*.md", "Markdown files|*.md"),
                FileName = Loc.T($"残留识别报告-{DateTime.Now:yyyyMMdd-HHmm}.md", $"leftover-report-{DateTime.Now:yyyyMMdd-HHmm}.md")
            };
            return dlg.ShowDialog(_form) == DialogResult.OK ? dlg.FileName : null;
        });
        if (file == null) return new { saved = false };
        File.WriteAllText(file, AiAdvisor.BuildResidueReport(ResidueService.LastResidue, redact));
        StartupLog.Stage($"[残留] 导出报告完成：{Path.GetFileName(file)}");
        return new { saved = true, path = file };
    }

    // ---------------- 节点操作 ----------------

    private NodeTarget NodeTargetOf(JsonElement p)
        => _analysis.TargetOf(PS(p, "path"), PB(p, "isDir")) ?? throw new Exception(Loc.T("该项已不在当前分析结果里。", "This item is no longer in the current analysis result."));

    private object NodeOpen(JsonElement p)
    {
        var t = NodeTargetOf(p);
        var (ok, err) = _analysis.OpenNode(t);
        if (!ok) throw new Exception(err ?? Loc.T("打开失败。", "Could not open it."));
        return new { navigated = t.IsDir, state = t.IsDir ? AnalysisState() : null };
    }

    private object NodeOpenInExplorer(JsonElement p)
    {
        var t = NodeTargetOf(p);
        if (t.IsDir) WebCleanerService.OpenInExplorer(t.FullPath, selectFile: false);
        else
        {
            var parent = Path.GetDirectoryName(t.FullPath);
            if (parent != null) WebCleanerService.OpenInExplorer(parent, selectFile: false);
        }
        return new { ok = true };
    }

    private object NodeLocate(JsonElement p)
    {
        NodeOps.LocateInExplorer(PS(p, "path"));
        return new { ok = true };
    }

    private object NodeProperties(JsonElement p)
    {
        var t = NodeTargetOf(p);
        var hwnd = Ui(() => _form.Handle);
        if (NodeOps.TryShowSystemProperties(hwnd, t.FullPath)) return new { shown = true };
        return new { shown = false, infoText = NodeOps.BuildInfoText(t) };
    }

    private object NodeRename(JsonElement p)
    {
        var r = _analysis.Rename(PS(p, "path"), PB(p, "isDir"), PS(p, "newName"));
        if (!r.Ok) throw new Exception(r.Error ?? Loc.T("重命名失败。", "Rename failed."));
        return new { newPath = r.NewPath, state = AnalysisState() };
    }

    private object NodeDeletePreview(JsonElement p)
    {
        var r = _analysis.DeletePreview(PS(p, "path"), PB(p, "isDir"));
        if (r.RemovedFromModel) return new { removedFromModel = true, message = r.Error, state = AnalysisState() };
        if (!r.Ok) throw new Exception(r.Error ?? Loc.T("无法删除。", "Cannot delete."));
        // path/retentionDays 供前端拼防误删确认框（完整路径＋大小＋后果，v0.2.3 第 5 项口径）
        return new { token = r.Token, count = r.Count, total = r.Total, totalText = Format.Bytes(r.Total), message = r.Message, path = PS(p, "path"), retentionDays = WebState.Settings.RetentionDays };
    }

    private object NodeDeleteCommit(JsonElement p)
    {
        var r = _analysis.DeleteCommit(PS(p, "token"));
        if (!r.Ok) throw new Exception(r.Error ?? Loc.T("删除失败。", "Delete failed."));
        return new { moved = r.Moved, failed = r.Failed, errors = r.Errors ?? new List<string>(), state = AnalysisState() };
    }

    private object NodeSendToClean(JsonElement p)
    {
        var r = _analysis.SendToClean(PS(p, "path"), PB(p, "isDir"));
        if (!r.Ok) throw new Exception(r.Error ?? Loc.T("无法送去清理。", "Cannot send to cleanup."));
        return new { ok = true };
    }
}
