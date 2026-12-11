using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// 删不掉会诊宿主（v0.3.8，B4）：占用查询走系统 Restart Manager（资源管理器
/// 「文件正在使用」对话框同款接口），所有者走 ACL 读取——都只读。判定与
/// 文案在引擎 LockClinic。处置动作只有一个：按既有安全模型「移入隔离区」
/// （强确认在前端、进隔离区可还原），绝不强杀进程、不夺权、不做驱动级强删。
/// </summary>
public static class LockClinicService
{
    // ---------------- Restart Manager ----------------

    private const int CCH_RM_SESSION_KEY = 32;
    private const int CCH_RM_MAX_APP_NAME = 255;
    private const int CCH_RM_MAX_SVC_NAME = 63;

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int DwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    private enum RM_APP_TYPE
    {
        RmUnknownApp = 0, RmMainWindow = 1, RmOtherWindow = 2, RmService = 3,
        RmExplorer = 4, RmConsole = 5, RmCritical = 1000
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_APP_NAME + 1)]
        public string StrAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_SVC_NAME + 1)]
        public string StrServiceShortName;
        public RM_APP_TYPE ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)]
        public bool BRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[]? rgsFileNames,
        uint nApplications, RM_UNIQUE_PROCESS[]? rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint pSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps, ref uint lpdwRebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    /// <summary>查占用：返回 (成功否, 占用进程表)。RM 说没人占用就是空表＋成功。</summary>
    private static (bool Ok, List<LockingProcessInfo> Lockers) QueryLockers(string path)
    {
        var lockers = new List<LockingProcessInfo>();
        uint handle;
        var key = Guid.NewGuid().ToString("N")[..CCH_RM_SESSION_KEY];
        if (RmStartSession(out handle, 0, key) != 0) return (false, lockers);
        try
        {
            if (RmRegisterResources(handle, 1, new[] { path }, 0, null, 0, null) != 0) return (false, lockers);
            uint needed = 0, count = 0, reasons = 0;
            int res = RmGetList(handle, out needed, ref count, null, ref reasons);
            if (res == 0) return (true, lockers); // 无占用
            if (res != 234 /* ERROR_MORE_DATA */) return (false, lockers);
            var infos = new RM_PROCESS_INFO[needed];
            count = needed;
            res = RmGetList(handle, out needed, ref count, infos, ref reasons);
            if (res != 0) return (false, lockers);
            for (int i = 0; i < count; i++)
            {
                var info = infos[i];
                string name = !string.IsNullOrWhiteSpace(info.StrAppName) ? info.StrAppName : "";
                int pid = info.Process.DwProcessId;
                if (name.Length == 0 && pid > 0)
                {
                    try { name = System.Diagnostics.Process.GetProcessById(pid).ProcessName + ".exe"; } catch { name = Loc.T($"进程 {pid}", $"Process {pid}"); }
                }
                lockers.Add(new LockingProcessInfo
                {
                    Name = name,
                    Id = pid,
                    IsExplorer = info.ApplicationType == RM_APP_TYPE.RmExplorer
                                 || name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase),
                    IsServiceOrSystem = info.ApplicationType is RM_APP_TYPE.RmService or RM_APP_TYPE.RmCritical
                                        || info.TSSessionId == 0
                });
            }
            return (true, lockers);
        }
        finally { RmEndSession(handle); }
    }

    // ---------------- 所有者 ----------------

    private static void FillOwner(string path, bool isDir, LockProbeFacts facts)
    {
        try
        {
            ObjectSecurity sec = isDir
                ? new DirectoryInfo(path).GetAccessControl()
                : new FileInfo(path).GetAccessControl();
            if (sec.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier sid) return;
            facts.OwnerSid = sid.Value;
            try
            {
                _ = sid.Translate(typeof(NTAccount));
                facts.OwnerResolvable = true;
            }
            catch (IdentityNotMappedException) { facts.OwnerResolvable = false; }
            try
            {
                using var me = WindowsIdentity.GetCurrent();
                facts.OwnerIsCurrentUser = me.User != null && sid.Equals(me.User);
            }
            catch { }
            facts.OwnerIsAdminsOrSystem =
                sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
                sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
                sid.IsWellKnown(WellKnownSidType.LocalServiceSid) ||
                sid.IsWellKnown(WellKnownSidType.NetworkServiceSid);
        }
        catch { /* 所有者读不到就留空：判定会按「无异常证据」走，不编 */ }
    }

    // ---------------- 对外 ----------------

    public static ClinicDto Diagnose(string path)
    {
        path = (path ?? "").Trim().Trim('"');
        if (path.Length == 0) throw new Exception(Loc.T("先填一个删不掉的文件或文件夹路径，或用右边的按钮选。", "Enter the path of a file or folder you cannot delete, or pick one with the button on the right."));
        var facts = new LockProbeFacts();
        bool isDir = Directory.Exists(path);
        bool isFile = File.Exists(path);
        facts.Exists = isDir || isFile;
        facts.IsDir = isDir;
        LockDiagnosis diagnosis;
        List<LockingProcessInfo> lockers = new();
        if (facts.Exists)
        {
            var (ok, found) = QueryLockers(path);
            facts.ProbeFailed = !ok;
            lockers = found;
            facts.Lockers = found;
            FillOwner(path, isDir, facts);
            diagnosis = LockClinic.Diagnose(facts);
        }
        else diagnosis = LockClinic.Diagnose(facts);
        StartupLog.Stage($"[会诊] {path} → {diagnosis.Category}（占用 {lockers.Count} 个，探查失败 {facts.ProbeFailed}）");
        // 双语（v0.3.9.0）：判定逻辑仍走引擎 Diagnose（分类/可否隔离不许两处漂移）；
        // 英文模式下文案按同一 facts 在宿主侧重组，中文模式用引擎原文。
        var (title, explanation, steps) = Loc.En
            ? ClinicTextEn(facts, diagnosis)
            : (diagnosis.Title, diagnosis.Explanation, diagnosis.Steps);
        return new ClinicDto
        {
            Path = path,
            Category = diagnosis.Category switch
            {
                LockCategory.NotFound => "notFound",
                LockCategory.NotLocked => "notLocked",
                LockCategory.LockedByApp => "app",
                LockCategory.LockedByExplorer => "explorer",
                LockCategory.LockedByService => "service",
                LockCategory.OwnerAnomaly => "owner",
                _ => "unknown"
            },
            Title = title,
            Explanation = explanation,
            Steps = steps,
            CanTryQuarantine = diagnosis.CanTryQuarantine,
            Lockers = lockers.Select(p => p.Name).Where(n => n.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToList()
        };
    }

    /// <summary>英文会诊文案（v0.3.9.0）：与引擎 LockClinic.Diagnose 的分支
    /// 一一对应（NotFound / Explorer / Service / App / Owner / Unknown /
    /// NotLocked），事实输入同一份 facts；引擎分支若增改，这里必须同步。</summary>
    private static (string Title, string Explanation, List<string> Steps) ClinicTextEn(
        LockProbeFacts f, LockDiagnosis d)
    {
        bool ownerAnomaly = f.OwnerSid != null && !f.OwnerResolvable && !f.OwnerIsCurrentUser && !f.OwnerIsAdminsOrSystem;
        string ownerNote = ownerAnomaly
            ? " One more thing: the owner of this file is an old account that no longer resolves (most likely left over from before a Windows reinstall). Even with nothing locking it, permissions may still block you — see the permission steps below."
            : "";
        var names = string.Join(", ", f.Lockers.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(5));
        string suffix = names.Length == 0 ? "" : $" ({names})";
        return d.Category switch
        {
            LockCategory.NotFound => (
                "This path no longer exists",
                "The target is not on disk anymore — it may already have been deleted, moved or renamed. What you wanted to handle is most likely already handled; refresh File Explorer to confirm.",
                new List<string> { "Refresh in File Explorer (F5) to confirm it is really gone — then this is settled." }),
            LockCategory.LockedByExplorer => (
                "Held by File Explorer",
                $"The holder is File Explorer (explorer.exe){suffix}. Usually a context-menu extension, the preview pane or the thumbnail cache is holding it — this happens even with no program open." + ownerNote,
                new List<string>
                {
                    "Close File Explorer's preview pane and details pane, then try deleting again.",
                    "Still stuck: in Task Manager find 'Windows Explorer', right-click → Restart (the desktop and taskbar will flicker — that is normal), then delete.",
                    "Still no: use 'Move to Ji Regret Box' below and let JiQing try; failing that, restart the computer and delete it before opening anything."
                }),
            LockCategory.LockedByService => (
                "Held by a system service",
                $"A system service process is among the holders{suffix}. Files held by services cannot be released by closing windows, and force-killing the process can destabilize the system — JiQing does not do that." + ownerNote,
                new List<string>
                {
                    "Restart the computer and delete it first thing after boot, before the service grabs it again.",
                    "If you know which app's service it is, exit that app (tray icon → Exit) or stop its service in Services, then delete.",
                    "Last resort: delete it in Safe Mode (Settings → System → Recovery → Advanced startup, then Troubleshoot → Startup Settings → Safe Mode)."
                }),
            LockCategory.LockedByApp => (
                "Held by a running program",
                $"Holders: {names}. The file is open in these programs, and Windows does not allow deleting open files — this is not a permission problem; just wait for them to let go." + ownerNote,
                new List<string>
                {
                    "Close the programs above normally (check the tray for background processes), then delete again.",
                    "If it is still held after closing, confirm in Task Manager that the process has really exited, then delete.",
                    "In a hurry: use 'Move to Ji Regret Box' below and let JiQing try (while the program is open it will most likely fail — close it and retry)."
                }),
            LockCategory.OwnerAnomaly => (
                "Owned by an old account from before a reinstall",
                "Nothing is locking it, but its owner is an account SID that no longer exists (a classic leftover of reinstalling Windows or switching accounts). You currently have no rights over it, so it will not delete — the file is not broken; the permission ledger just does not add up.",
                new List<string>
                {
                    "Proper fix: right-click it → Properties → Security → Advanced, change the owner to your current account, then delete. JiQing only points out the problem and does not change permissions for you (ACL changes are irreversible and a mistake can break the system's own access too).",
                    "Simpler: restart into Safe Mode — the administrator account can usually delete such files directly.",
                    "Or try 'Move to Ji Regret Box' below first: if it moves, you are done; if not, use the two steps above."
                }),
            LockCategory.Unknown => (
                "Could not pin it down this time",
                "The lock query (the system's Restart Manager) could not complete this time, so JiQing draws no conclusion — finding nothing is not proof that nothing is holding it. Retry once, or just try the action below.",
                new List<string>
                {
                    "Run the diagnosis again.",
                    "Use 'Move to Ji Regret Box' and let JiQing actually try: if it moves, nothing was locking it; if not, the error will say what blocked it."
                }),
            _ => (
                "Not locked right now — safe to handle",
                "No program is holding it and the owner looks normal. The earlier failure was probably a momentary lock (a program had just closed, the system had just let go) that has since cleared.",
                new List<string>
                {
                    "Delete it in File Explorer, or use 'Move to Ji Regret Box' below (Ji Regret Box first, restorable within the retention period — steadier than deleting outright)."
                }),
        };
    }

    /// <summary>
    /// 移入隔离区（会诊的唯一处置动作）：文件直移；文件夹逐个文件移（复用
    /// Scanner.CollectTreeFiles 的黑名单/链接口径）。前端已强确认，这里再
    /// 过一遍黑名单与根目录闸。移不动的如实报数与归类原因，不强来。
    /// </summary>
    public static (bool Ok, string Message) TryQuarantine(string path)
    {
        path = (path ?? "").Trim().Trim('"');
        bool isDir = Directory.Exists(path);
        if (!isDir && !File.Exists(path)) throw new Exception(Loc.T("这个路径已经不存在了，不用处理。", "This path no longer exists — nothing to handle."));
        var root = Path.GetPathRoot(PathSafety.Normalize(path));
        if (root != null && string.Equals(PathSafety.Normalize(path).TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new Exception(Loc.T("盘根目录不能整体处理。", "A drive root cannot be handled as a whole."));
        if (PathSafety.IsBlacklisted(path, out var reason))
            throw new Exception(Loc.T($"这个路径在硬保护名单里，不能动：{reason}", $"This path is on the hard-protection list and must not be touched: {reason}"));

        var hits = new List<FileHit>();
        if (isDir)
        {
            var (files, _) = Scanner.CollectTreeFiles(path);
            hits.AddRange(files);
        }
        else
        {
            if (Scanner.IsReparse(path))
            {
                var final = PathSafety.GetFinalPath(path);
                if (final == null || PathSafety.IsBlacklisted(final, out _))
                    throw new Exception(Loc.T("这个文件是一个链接，它的实际指向无法确认或命中黑名单保护，已拒绝处理。", "This file is a link whose real target cannot be confirmed or is blacklist-protected — handling refused."));
            }
            var fi = new FileInfo(path);
            hits.Add(new FileHit { Path = path, Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc });
        }
        if (hits.Count == 0) throw new Exception(Loc.T("这个目标下没有可移动的文件（可能全是空目录）。", "There are no movable files under this target (it may be all empty folders)."));

        var batch = WebState.Quarantine.CreateBatch(Loc.T("删不掉会诊", "Undeletable diagnosis"));
        var outcome = WebState.Quarantine.MoveIn(batch,
            hits.Select(h => (h.Path, "manual.clinic", Loc.T("删不掉会诊", "Undeletable diagnosis"))));
        if (outcome.Moved == 0)
        {
            try { WebState.Quarantine.Purge(batch); } catch { }
            StartupLog.RawCleanErrors(outcome.Errors);
            return (false, Loc.T("一个都没移走：", "Not a single file could be moved: ") + CleanErrorClassifier.Summarize(outcome.Errors) +
                           Loc.T("。多半还被占着——先按会诊步骤把占用放开，再回来试。", ". It is most likely still held — release the lock following the diagnosis steps, then try again."));
        }
        WebState.History.Append(new HistoryStore.Record
        {
            TimeUtc = DateTime.UtcNow,
            Kind = "clean",
            Summary = $"删不掉会诊移入极.后悔箱：{path}（{outcome.Moved} 个文件）",
            Bytes = hits.Where(h => !File.Exists(h.Path)).Sum(h => h.Size),
            BatchId = batch.BatchId
        });
        string msg = Loc.T($"已把 {outcome.Moved} 个文件移入极.后悔箱（保留 {WebState.Settings.RetentionDays} 天，期间能在「极.后悔箱」页还原）。", $"Moved {outcome.Moved} file(s) into Ji Regret Box (kept {WebState.Settings.RetentionDays} days, restorable on the Ji Regret Box page).");
        if (outcome.Failed > 0)
        {
            StartupLog.RawCleanErrors(outcome.Errors);
            msg += Loc.T($"另有 {outcome.Failed} 个没移走（{CleanErrorClassifier.Summarize(outcome.Errors)}），按会诊步骤处理后可再试。", $"{outcome.Failed} more could not be moved ({CleanErrorClassifier.Summarize(outcome.Errors)}) — follow the diagnosis steps, then try again.");
        }
        if (isDir && Directory.Exists(path))
            msg += Loc.T("文件夹本身还留着（可能正被资源管理器开着，或里面还有没移走的文件），里面的文件处理完后它通常就能删了。",
                "The folder itself is still there (File Explorer may have it open, or files that could not be moved remain inside) — once its contents are handled, it can usually be deleted.");
        return (true, msg);
    }
}
