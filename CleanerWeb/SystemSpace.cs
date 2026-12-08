using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using CleanerEngine;
using Microsoft.Win32;

namespace CleanerWeb;

/// <summary>
/// 「系统空间」宿主服务（v0.2.3）：虚拟内存（页面文件）、休眠开关、DISM 组件存储
/// 清理。全部走官方接口——页面文件读写注册表 PagingFiles（系统属性高级页同路）、
/// 休眠走 powercfg、组件存储走 DISM；不自创野路子、不清注册表、不碰驱动。
/// 所有改动先把原状态记入操作历史（可照着改回），且都要管理员权限；
/// 页面文件改动要重启 Windows 才生效，返回值里如实说明。
/// 纯逻辑（解析/组装/校验）在引擎 SystemSpaceLogic，自测覆盖。
/// </summary>
public static class SystemSpace
{
    private const string MemoryKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
    private const string PowerKey = @"SYSTEM\CurrentControlSet\Control\Power";

    // 系统工具闸（A1，v0.3.23.0）：DISM/卷影/CAM 这几个长任务旧版无任何
    // 并发闸——前端假超时后用户再点一次，两个 DISM 进程就能对撞（DISM
    // 自己会报「另一个操作正在进行」，CAM 停服务流程对撞更危险）。与
    // 扫描闸同口径：静态信号量串行化，后到者排队等前一个跑完（WaitAsync
    // 无超时），不双开、不拒绝。
    private static readonly SemaphoreSlim _toolGate = new(1, 1);

    private static async Task<T> WithToolGate<T>(Func<Task<T>> body)
    {
        await _toolGate.WaitAsync();
        try { return await body(); }
        finally { _toolGate.Release(); }
    }

    // ---------------- 状态读取 ----------------

    public static SysStateDto GetState()
    {
        var entries = SystemSpaceLogic.ParsePageFileEntries(ReadPagingFilesRaw());
        // 盘表走探活中枢快照（v0.3.7.8；.7.7 是在本方法里同步逐盘探活）：
        // .7.7 的同步探活在真机上被未就绪映射盘拖到 21 秒——而本方法当时
        // 还是桥接的同步臂、跑在 UI 线程上，消息泵被占，整页 15 秒超时
        // （诊断包 1114 定案）。本版 GetState 只读 DriveProbeHub 缓存结算
        // 拼盘表（没探过的固定盘乐观纳入），同时后台发起一轮探活刷新，
        // 结算后前端经 drives.updated 再来取一次；桥接分发也已改走
        // Task.Run，本方法不再占用 UI 线程。
        DriveProbeHub.RequestRefresh();
        var drives = DriveProbeHub.FixedReadyDrives()
            .Select(n => n.TrimEnd('\\'))   // "C:"
            .ToList();
        var rows = drives.Select(drive =>
        {
            var e = entries.FirstOrDefault(x => string.Equals(x.Drive, drive, StringComparison.OrdinalIgnoreCase));
            long fileSize = 0;
            try { var fi = new FileInfo(drive + @"\pagefile.sys"); if (fi.Exists) fileSize = fi.Length; } catch { }
            return new PageFileEntryDto
            {
                Drive = drive,
                Mode = e == null ? "none" : e.IsManaged ? "managed" : "custom",
                InitialMB = e?.InitialMB ?? 0,
                MaxMB = e?.MaxMB ?? 0,
                FileSize = fileSize,
                FileSizeText = fileSize > 0 ? Format.Bytes(fileSize) : ""
            };
        }).ToList();

        bool hibernate = ReadDword(PowerKey, "HibernateEnabled", 1) != 0;
        bool fastStartup = ReadDword(PowerKey, "HiberbootEnabled", 1) != 0;
        var sysDrive = (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\").TrimEnd('\\');
        long hiberfil = 0;
        try { var fi = new FileInfo(sysDrive + @"\hiberfil.sys"); if (fi.Exists) hiberfil = fi.Length; } catch { }

        return new SysStateDto
        {
            IsAdmin = WebCleanerService.IsElevated(),
            TotalRamText = Format.Bytes(TotalRamBytes()),
            Entries = rows,
            Drives = drives,
            HibernateEnabled = hibernate,
            FastStartup = fastStartup,
            HiberfilBytes = hiberfil,
            HiberfilText = hiberfil > 0 ? Format.Bytes(hiberfil) : ""
        };
    }

    private static string[] ReadPagingFilesRaw()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(MemoryKey);
            return k?.GetValue("PagingFiles") as string[] ?? Array.Empty<string>();
        }
        catch { return Array.Empty<string>(); }
    }

    private static int ReadDword(string subKey, string name, int def)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(subKey);
            return k?.GetValue(name) is int v ? v : def;
        }
        catch { return def; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint DwLength;
        public uint DwMemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    private static long TotalRamBytes()
    {
        try
        {
            var m = new MemoryStatusEx { DwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref m)) return (long)m.TotalPhys;
        }
        catch { }
        return 0;
    }

    // ---------------- 页面文件修改 ----------------

    /// <summary>
    /// 改某个盘的页面文件设置。mode: managed（系统托管）/ custom（自定义）/ none（不在这个盘放）。
    /// 红线（用户定版口径）：改完之后一个页面文件都不剩 = 彻底关闭——服务层直接拒绝，
    /// 界面也不给这个按钮；想腾空间只能移盘或改小。
    /// 动手前先把原设置全文记入历史（Summary 写新旧对比，Details 存原 PagingFiles，
    /// 照着历史就能一字不差改回来）。
    /// </summary>
    public static OpResultDto SetPageFile(string drive, string mode, long initialMB, long maxMB)
    {
        if (!WebCleanerService.IsElevated())
            throw new Exception(Loc.T("改页面文件需要管理员权限：先用左侧的「以管理员身份重启」，再回来改。", "Changing the page file needs administrator rights: restart JiQing as administrator from the left sidebar first, then come back."));
        drive = (drive ?? "").Trim().TrimEnd('\\').ToUpperInvariant();
        if (drive.Length != 2 || drive[1] != ':') throw new Exception(Loc.T("盘符不对。", "That drive letter does not look right."));
        // F11（v0.3.8.1）：回写以注册表原文行为底，只动目标盘那一行——解析不了的
        // 行（\??\ 前缀、自定义文件名、路径带空格）原样透传，不再被整体回写抹掉。
        // 历史里的「原设置」也记原文，照着能一字不差改回来。
        var rawLines = ReadPagingFilesRaw();
        var before = rawLines.Length == 0 ? "（一个页面文件都没有）" : string.Join("；", rawLines);

        SystemSpaceLogic.PageFileEntry? change;
        string changeDesc;
        switch (mode)
        {
            case "managed":
                change = new SystemSpaceLogic.PageFileEntry(drive, 0, 0);
                changeDesc = $"{drive} 盘页面文件改为系统托管";
                break;
            case "custom":
                if (!SystemSpaceLogic.ValidateCustomSize(initialMB, maxMB, out var verr)) throw new Exception(verr);
                change = new SystemSpaceLogic.PageFileEntry(drive, initialMB, maxMB);
                changeDesc = $"{drive} 盘页面文件改为自定义：初始 {initialMB} MB、最大 {maxMB} MB";
                break;
            case "none":
                change = null;
                changeDesc = $"{drive} 盘不再放页面文件";
                break;
            default:
                throw new Exception(Loc.T("未知的设置方式。", "Unknown setting mode."));
        }
        var lines = SystemSpaceLogic.MergePagingFileLines(rawLines,
            new Dictionary<string, SystemSpaceLogic.PageFileEntry?> { [drive] = change }).ToArray();
        if (lines.Length == 0)
            throw new Exception(Loc.T("不能把所有盘的页面文件都去掉：Windows 至少要留一个页面文件（不然部分程序会崩、蓝屏时也生成不了转储）。极清不提供彻底关闭页面文件——想腾空间可以把页面文件移到别的盘，或者改小自定义大小。", "The page file cannot be removed from every drive: Windows needs at least one (otherwise some programs crash and no dump is written on a blue screen). JiQing does not offer turning the page file off completely — to free space, move it to another drive or set a smaller custom size."));
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(MemoryKey, writable: true)
                          ?? throw new Exception(Loc.T("打不开系统设置项。", "Could not open the system settings key."));
            k.SetValue("PagingFiles", lines, RegistryValueKind.MultiString);
        }
        catch (Exception ex) { throw new Exception(HumanError.Wrap(Loc.T("写入失败", "Write failed"), ex)); }

        var after = string.Join("；", lines);
        WebState.History.Append(new HistoryStore.Record
        {
            TimeUtc = DateTime.UtcNow,
            Kind = "pagefile",
            Summary = $"虚拟内存设置变更：{changeDesc}（重启后生效）",
            Details = new List<string>
            {
                $"原设置：{before}",
                $"新设置：{after}",
                "如需还原：回到本页，按原设置逐盘改回即可（同样重启后生效）。"
            }
        });
        return new OpResultDto { Ok = true, Message = Loc.T("已保存，重启 Windows 后生效。原设置已记入「历史」页，照着能改回来。", "Saved — takes effect after restarting Windows. The previous settings were recorded on the History page, so you can change them back exactly.") };
    }

    // ---------------- 休眠开关 ----------------

    public static OpResultDto SetHibernate(bool on)
    {
        if (!WebCleanerService.IsElevated())
            throw new Exception(Loc.T("开关休眠需要管理员权限：先用左侧的「以管理员身份重启」，再回来改。", "Toggling hibernation needs administrator rights: restart JiQing as administrator from the left sidebar first, then come back."));
        var (code, output) = RunTool("powercfg.exe", on ? "/hibernate on" : "/hibernate off", TimeSpan.FromMinutes(2));
        if (code != 0)
            throw new Exception(Loc.T($"powercfg 执行失败（退出码 {code}）{(string.IsNullOrWhiteSpace(output) ? "" : "：" + output.Trim())}", $"powercfg failed (exit code {code}){(string.IsNullOrWhiteSpace(output) ? "" : ": " + output.Trim())}"));
        WebState.History.Append(new HistoryStore.Record
        {
            TimeUtc = DateTime.UtcNow,
            Kind = "hibernate",
            Summary = on ? "已开启休眠（快速启动随之恢复）" : "已关闭休眠（hiberfil.sys 已删除，快速启动随之关闭）"
        });
        return new OpResultDto
        {
            Ok = true,
            Message = on ? Loc.T("休眠已开启。", "Hibernation is on.") : Loc.T("休眠已关闭，hiberfil.sys 已删除；快速启动也随之关闭了（它依赖休眠文件）。", "Hibernation is off and hiberfil.sys was deleted; Fast Startup turned off with it (it depends on the hibernation file).")
        };
    }

    // ---------------- DISM 组件存储 ----------------

    public static async Task<DismAnalyzeDto> DismAnalyzeAsync() => await WithToolGate(() => DismAnalyzeAsyncCore());
    private static async Task<DismAnalyzeDto> DismAnalyzeAsyncCore()
    {
        if (!WebCleanerService.IsElevated())
            throw new Exception(Loc.T("分析组件存储需要管理员权限：先用左侧的「以管理员身份重启」，再回来分析。", "Analyzing the component store needs administrator rights: restart JiQing as administrator from the left sidebar first, then come back."));
        var (_, output) = await Task.Run(() =>
            RunTool("dism.exe", "/Online /Cleanup-Image /AnalyzeComponentStore /English", TimeSpan.FromMinutes(10)));
        var info = SystemSpaceLogic.ParseDismAnalyze(output);
        string tail = TailOf(output, 800);
        return new DismAnalyzeDto
        {
            ActualSizeText = info.ActualSizeBytes is { } a ? Format.Bytes(a) : "",
            SharedText = info.SharedSizeBytes is { } s ? Format.Bytes(s) : "",
            BackupText = info.BackupSizeBytes is { } b ? Format.Bytes(b) : "",
            CacheText = info.CacheSizeBytes is { } c ? Format.Bytes(c) : "",
            ReclaimablePackages = info.ReclaimablePackages,
            CleanupRecommended = info.CleanupRecommended ?? false,
            HasResult = info.ReclaimablePackages != null || info.ActualSizeBytes != null,
            RawTail = tail
        };
    }

    /// <summary>
    /// 组件存储清理：普通清理 = StartComponentCleanup（一档口径）；
    /// ResetBase 是单独一项（默认关）：把已装更新全部固化、之后无法卸载任何
    /// 已安装更新，且与系统重置有冲突——确认文案在前端写满，这里只执行官方命令。
    /// </summary>
    public static async Task<OpResultDto> DismCleanupAsync(bool resetBase) => await WithToolGate(() => DismCleanupAsyncCore(resetBase));
    private static async Task<OpResultDto> DismCleanupAsyncCore(bool resetBase)
    {
        if (!WebCleanerService.IsElevated())
            throw new Exception(Loc.T("清理组件存储需要管理员权限：先用左侧的「以管理员身份重启」，再回来清理。", "Cleaning the component store needs administrator rights: restart JiQing as administrator from the left sidebar first, then come back."));
        var args = "/Online /Cleanup-Image /StartComponentCleanup" + (resetBase ? " /ResetBase" : "") + " /English";
        var (code, output) = await Task.Run(() => RunTool("dism.exe", args, TimeSpan.FromMinutes(30)));
        string tail = TailOf(output, 800);
        if (code != 0)
            throw new Exception(Loc.T($"DISM 清理没有成功（退出码 {code}）。输出末尾：{tail}", $"DISM cleanup did not succeed (exit code {code}). End of output: {tail}"));
        WebState.History.Append(new HistoryStore.Record
        {
            TimeUtc = DateTime.UtcNow,
            Kind = "dism",
            Summary = resetBase
                ? "组件存储清理完成（StartComponentCleanup /ResetBase：已装更新已固化，之后无法卸载）"
                : "组件存储清理完成（StartComponentCleanup）"
        });
        return new OpResultDto
        {
            Ok = true,
            Message = Loc.T("组件存储清理完成。", "Component store cleanup finished.") + (resetBase ? Loc.T("注意：这次用了 ResetBase，已装更新已固化、之后无法卸载。", "Note: ResetBase was used this time — installed updates are now permanent and can no longer be uninstalled.") : "") + Loc.T("具体回收量可以再点一次「分析组件存储」对比。", "Run Analyze component store again to compare how much was reclaimed.")
        };
    }

    // ---------------- 还原点 / 卷影副本（WMI） ----------------

    /// <summary>
    /// 读卷影存储用量与还原点清单，全走 WMI/CIM（Win32_ShadowStorage /
    /// Win32_ShadowCopy）结构化数据——绝不解析 vssadmin 的本地化文本输出。
    /// 读不到（WMI 服务异常、权限不足）就 Available=false 带回错误原文，
    /// 前端显示「读取失败」，不编数字。排序与时间格式在引擎 SystemSpaceLogic。
    /// </summary>
    /// <summary>一个卷的卷影存储行（WMI 原始读数＋卷引用串，映射盘符在 ReadShadowVolumes）。</summary>
    private sealed record ShadowStorageRow(long Used, long Max, bool Unbounded, string VolumeRef);

    private static List<ShadowStorageRow> ReadShadowStorageRows()
    {
        var rows = new List<ShadowStorageRow>();
        using var s = new ManagementObjectSearcher(@"root\CIMV2", "SELECT UsedSpace, MaxSpace, Volume FROM Win32_ShadowStorage");
        foreach (ManagementObject mo in s.Get())
        {
            using (mo)
            {
                var used = unchecked((long)Convert.ToUInt64(mo["UsedSpace"] ?? 0UL));
                var m = Convert.ToUInt64(mo["MaxSpace"] ?? 0UL);
                rows.Add(new ShadowStorageRow(used, m == ulong.MaxValue ? 0 : unchecked((long)m),
                    m == ulong.MaxValue, mo["Volume"] as string ?? ""));
            }
        }
        return rows;
    }

    /// <summary>卷引用（Win32_Volume.DeviceID）→ 盘符（"C:"）映射；读不到就空表，调用方回落汇总口径。</summary>
    private static Dictionary<string, string> VolumeDriveMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var s = new ManagementObjectSearcher(@"root\CIMV2", "SELECT DeviceID, DriveLetter FROM Win32_Volume");
            foreach (ManagementObject mo in s.Get())
            {
                using (mo)
                {
                    var id = mo["DeviceID"] as string ?? "";
                    var letter = mo["DriveLetter"] as string ?? "";
                    if (id.Length > 0 && letter.Length > 0) map[id] = letter;
                }
            }
        }
        catch { }
        return map;
    }

    /// <summary>从 WMI 卷引用串里抠出 DeviceID：引用形如 Win32_Volume.DeviceID="\\?\Volume{guid}\"。</summary>
    private static string DeviceIdOfRef(string volumeRef)
    {
        var i = volumeRef.IndexOf('"');
        var j = volumeRef.LastIndexOf('"');
        return i >= 0 && j > i ? volumeRef[(i + 1)..j].Replace("\\\\", "\\") : "";
    }

    /// <summary>
    /// 按卷拆开的卷影存储（v0.3.8，B3 SVI 总账）：每卷一行（盘符/已用/上限），
    /// 映射不出盘符的卷标「其他卷」。对账单按盘取数也走这里。
    /// </summary>
    public static List<(string Drive, long Used, long Max, bool Unbounded)> ReadShadowVolumes()
    {
        var rows = ReadShadowStorageRows();
        var map = VolumeDriveMap();
        var result = new List<(string Drive, long Used, long Max, bool Unbounded)>();
        foreach (var r in rows)
        {
            var id = DeviceIdOfRef(r.VolumeRef);
            var drive = id.Length > 0 && map.TryGetValue(id, out var d) ? d : "其他卷";
            result.Add((drive, r.Used, r.Max, r.Unbounded));
        }
        return result.OrderBy(v => v.Drive, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>某盘（"C:" 或 "C:\"）的卷影存储已用；没有该卷的卷影存储或读不到返回 null（对账单据此回落）。</summary>
    public static long? ShadowUsedBytesForDrive(string drive)
    {
        try
        {
            var want = (drive ?? "").Trim().TrimEnd('\\').ToUpperInvariant();
            foreach (var v in ReadShadowVolumes())
                if (string.Equals(v.Drive, want, StringComparison.OrdinalIgnoreCase)) return v.Used;
            return null;
        }
        catch { return null; }
    }

    public static ShadowStateDto GetShadowState()
    {
        var dto = new ShadowStateDto { IsAdmin = WebCleanerService.IsElevated() };
        try
        {
            long used = 0, max = 0;
            bool anyStorage = false, unbounded = false;
            using (var s = new ManagementObjectSearcher(@"root\CIMV2", "SELECT UsedSpace, MaxSpace FROM Win32_ShadowStorage"))
            {
                foreach (ManagementObject mo in s.Get())
                {
                    using (mo)
                    {
                        anyStorage = true;
                        used += unchecked((long)Convert.ToUInt64(mo["UsedSpace"] ?? 0UL));
                        var m = Convert.ToUInt64(mo["MaxSpace"] ?? 0UL);
                        if (m == ulong.MaxValue) unbounded = true; else max += unchecked((long)m);
                    }
                }
            }
            // SVI 总账（v0.3.8，B3）：同一个数按卷再拆一份给前端逐卷展示——
            // 用户在还原点页问的「删完怎么还剩这么多」，答案先要能按卷看见。
            try
            {
                dto.Volumes = ReadShadowVolumes().Select(v => new ShadowVolumeDto
                {
                    Drive = v.Drive,
                    UsedBytes = v.Used,
                    UsedText = Format.Bytes(v.Used),
                    MaxBytes = v.Unbounded ? 0 : v.Max,
                    MaxText = v.Unbounded ? Loc.T("未设上限", "No cap") : Format.Bytes(v.Max),
                    Unbounded = v.Unbounded
                }).ToList();
            }
            catch { dto.Volumes = new List<ShadowVolumeDto>(); }
            var copies = ReadShadowCopies();
            dto.Available = true;
            dto.ProtectionOn = anyStorage || copies.Count > 0;
            dto.UsedBytes = used;
            dto.UsedText = anyStorage ? Format.Bytes(used) : "";
            dto.MaxBytes = unbounded ? 0 : max;
            dto.MaxText = !anyStorage ? "" : unbounded ? Loc.T("未设上限", "No cap") : Format.Bytes(max);
            dto.Copies = SystemSpaceLogic.SortCopiesNewestFirst(copies)
                .Select(c => new ShadowCopyDto { Id = c.Id, TimeText = SystemSpaceLogic.FormatShadowTime(c.CreatedLocal) })
                .ToList();
        }
        catch (Exception ex)
        {
            dto.Available = false;
            dto.ErrorText = HumanError.ForException(ex);
        }
        return dto;
    }

    private static List<SystemSpaceLogic.ShadowCopyInfo> ReadShadowCopies()
    {
        var list = new List<SystemSpaceLogic.ShadowCopyInfo>();
        using var s = new ManagementObjectSearcher(@"root\CIMV2", "SELECT ID, InstallDate FROM Win32_ShadowCopy");
        foreach (ManagementObject mo in s.Get())
        {
            using (mo)
            {
                var id = mo["ID"] as string ?? "";
                // System.Management 把 WMI datetime 自动转成本地 DateTime；转不动的条目跳过，不猜时间。
                if (id.Length > 0 && mo["InstallDate"] is DateTime dt)
                    list.Add(new SystemSpaceLogic.ShadowCopyInfo(id, dt));
            }
        }
        return list;
    }

    /// <summary>
    /// 删还原点。mode: keepNewest（删旧留新，保留判定在引擎）/ all（全删）。
    /// 逐个走 Win32_ShadowCopy 实例的 Delete()（官方接口），绝不手工碰
    /// System Volume Information 目录。删前把清单记入历史；部分失败如实报数。
    /// 强确认在前端（全删双重确认），这里是最后一道管理员闸。
    /// </summary>
    public static async Task<OpResultDto> DeleteShadowsAsync(string mode) => await WithToolGate(() => DeleteShadowsAsyncCore(mode));
    private static async Task<OpResultDto> DeleteShadowsAsyncCore(string mode)
    {
        if (!WebCleanerService.IsElevated())
            throw new Exception(Loc.T("删除还原点需要管理员权限：先用左侧的「以管理员身份重启」，再回来操作。", "Deleting restore points needs administrator rights: restart JiQing as administrator from the left sidebar first, then come back."));
        if (mode is not ("keepNewest" or "all")) throw new Exception(Loc.T("未知的删除方式。", "Unknown delete mode."));
        return await Task.Run(() =>
        {
            var copies = ReadShadowCopies();
            var sorted = SystemSpaceLogic.SortCopiesNewestFirst(copies);
            var ids = mode == "all"
                ? sorted.Select(c => c.Id).ToList()
                : SystemSpaceLogic.SelectAllButNewestIds(copies);
            if (ids.Count == 0)
                return new OpResultDto { Ok = true, Message = mode == "all" ? Loc.T("现在没有还原点可删。", "There are no restore points to delete right now.") : Loc.T("只有一个还原点（或一个都没有），没有可删的旧还原点。", "There is only one restore point (or none), so there are no old ones to delete.") };

            int deleted = 0;
            var errors = new List<string>();
            foreach (var id in ids)
            {
                try
                {
                    using var mo = new ManagementObject(@"root\CIMV2", $"Win32_ShadowCopy.ID='{id}'", null);
                    mo.Delete();
                    deleted++;
                }
                catch (Exception ex) { errors.Add(HumanError.ForException(ex)); }
            }
            if (deleted == 0)
                throw new Exception(Loc.T($"一个还原点都没删掉：{errors.FirstOrDefault() ?? "未知错误"}", $"Not a single restore point could be deleted: {errors.FirstOrDefault() ?? "unknown error"}"));

            WebState.History.Append(new HistoryStore.Record
            {
                TimeUtc = DateTime.UtcNow,
                Kind = "shadowcopy",
                Summary = mode == "all"
                    ? $"已删除全部 {deleted} 个系统还原点"
                    : $"已删除 {deleted} 个旧还原点（保留最新一个：{SystemSpaceLogic.FormatShadowTime(sorted[0].CreatedLocal)}）",
                Details = sorted.Where(c => ids.Contains(c.Id))
                    .Select(c => $"删除的还原点：{SystemSpaceLogic.FormatShadowTime(c.CreatedLocal)}")
                    .ToList()
            });
            var msg = mode == "all"
                ? $"已删除全部 {deleted} 个还原点。之后无法再用还原点回滚系统。"
                : $"已删除 {deleted} 个旧还原点，最新的一个保留着。";
            if (errors.Count > 0) msg += $"另有 {errors.Count} 个删除失败（可能正被系统占用），可以稍后再试。";
            return new OpResultDto { Ok = true, Message = msg };
        });
    }

    /// <summary>
    /// 调整某卷的卷影存储上限（v0.3.8，B3）：走系统自带 vssadmin resize
    /// shadowstorage（与还原点删除同属系统空间管理），只看退出码、绝不解析
    /// 它的本地化输出。上限调到比当前已用还小时，系统会自己从最旧的卷影
    /// 副本开始删——这个后果在前端强确认与这里的结果文案里都要说清。
    /// 校验（下限/单位）在引擎 ValidateShadowMaxSize，参数组装在引擎
    /// BuildResizeShadowArgs，口径单点。
    /// </summary>
    public static async Task<OpResultDto> ResizeShadowStorageAsync(string drive, long maxGB) => await WithToolGate(() => ResizeShadowStorageAsyncCore(drive, maxGB));
    private static async Task<OpResultDto> ResizeShadowStorageAsyncCore(string drive, long maxGB)
    {
        if (!WebCleanerService.IsElevated())
            throw new Exception(Loc.T("调整卷影上限需要管理员权限：先用左侧的「以管理员身份重启」，再回来操作。", "Adjusting the shadow copy cap needs administrator rights: restart JiQing as administrator from the left sidebar first, then come back."));
        drive = (drive ?? "").Trim().TrimEnd('\\').ToUpperInvariant();
        if (drive.Length != 2 || drive[1] != ':') throw new Exception(Loc.T("盘符不对。", "That drive letter does not look right."));
        long maxMB = maxGB * 1024;
        return await Task.Run(() =>
        {
            long volumeBytes = 0;
            try { volumeBytes = new DriveInfo(drive + "\\").TotalSize; } catch { }
            if (!SystemSpaceLogic.ValidateShadowMaxSize(maxMB, volumeBytes, out var verr)) throw new Exception(verr);
            var before = GetShadowState();
            var (code, output) = RunTool("vssadmin.exe", SystemSpaceLogic.BuildResizeShadowArgs(drive, maxMB), TimeSpan.FromMinutes(2));
            if (code != 0)
                throw new Exception(Loc.T($"调整没有成功（vssadmin 退出码 {code}）。{TailOf(output, 200)}", $"The adjustment did not succeed (vssadmin exit code {code}). {TailOf(output, 200)}"));
            WebState.History.Append(new HistoryStore.Record
            {
                TimeUtc = DateTime.UtcNow,
                Kind = "shadowresize",
                Summary = $"已把 {drive} 盘卷影存储上限调整为 {maxGB} GB（调整前已用 {(before.Available ? Format.Bytes(before.UsedBytes) : "未知")}）"
            });
            return new OpResultDto
            {
                Ok = true,
                Message = Loc.T($"已把 {drive} 盘的卷影存储上限设为 {maxGB} GB。如果新上限比当前已用还小，系统会自动删掉最旧的卷影副本（含旧还原点）腾到上限以内——这是系统自己的行为，删了就找不回来了。", $"The shadow copy storage cap on drive {drive} is now {maxGB} GB. If the new cap is smaller than what is currently used, the system automatically deletes the oldest shadow copies (including old restore points) to fit — that is the system's own behavior, and deleted copies cannot be recovered.")
            };
        });
    }

    // ---------------- CapabilityAccessManager 膨胀专项体检（v0.3.7） ----------------

    /// <summary>待检文件的完整路径（目录常量在引擎 CamLogic，全产品只此一处拼装）。</summary>
    private static string CamWalFullPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        CamLogic.DirFromProgramData, CamLogic.WalFileName);

    /// <summary>读 Windows 构建号与 UBR（只读注册表）；读不到回 (0,0)，引擎判定自然落「未知」。</summary>
    private static (int Build, int Ubr) ReadWindowsBuild()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var b = int.TryParse(key?.GetValue("CurrentBuildNumber") as string, out var bv) ? bv : 0;
            var u = key?.GetValue("UBR") as int? ?? 0;
            return (b, u);
        }
        catch { return (0, 0); }
    }

    /// <summary>
    /// 专项体检状态：量 .db-wal 大小＋读构建号，处置分流全走引擎 JudgeCam。
    /// 这个目录受系统保护，未提权时大小多半读不到——如实 Available=false，
    /// 与还原点段同一口径：不猜数、不拿 0 冒充正常。
    /// </summary>
    public static CamStateDto GetCamState()
    {
        var dto = new CamStateDto { IsAdmin = WebCleanerService.IsElevated() };
        try
        {
            var (build, ubr) = ReadWindowsBuild();
            dto.BuildText = build > 0 ? Loc.T($"构建 {build}.{ubr}", $"Build {build}.{ubr}") : "";
            dto.Fixed = CamLogic.IsFixedBuild(build, ubr);
            long bytes;
            try
            {
                var fi = new FileInfo(CamWalFullPath());
                bytes = fi.Exists ? fi.Length : 0;
            }
            catch { bytes = -1; }
            if (bytes < 0)
            {
                dto.Available = false;
                dto.ErrorText = Loc.T("读不到这个文件的大小（它在系统保护目录里，普通权限读不到是正常的；以管理员身份重启极清后再看）。", "The size of this file cannot be read (it sits in a system-protected folder — normal permissions cannot read it, which is expected; restart JiQing as administrator to see it).");
                return dto;
            }
            dto.Available = true;
            dto.WalBytes = bytes;
            dto.WalText = Format.Bytes(bytes);
            dto.Disposition = CamLogic.JudgeCam(bytes, dto.Fixed) switch
            {
                CamLogic.CamDisposition.NeedsUpdate => "needsUpdate",
                CamLogic.CamDisposition.ReadyToClean => "ready",
                _ => "below",
            };
        }
        catch (Exception ex)
        {
            dto.Available = false;
            dto.ErrorText = HumanError.ForException(ex);
        }
        return dto;
    }

    /// <summary>
    /// 强确认专项清理（前端已双重确认，这里是最后一道闸）：仅当引擎分流为
    /// 「可清理」时动手——未达修复构建的先指路 Windows Update，不给删。
    /// 流程：停 camsvc → takeown/icacls 夺权 → 只删 .db-wal（删前过引擎
    /// IsCamWalPath 硬校验，.db 本体与 .db-shm 绝不碰）→ 重启服务 →
    /// **校验服务实际运行状态**（v0.3.7.9 补硬：实测翻车点不在删 wal，
    /// 而在服务停了没拉起来；校验走引擎 VerifyCamService 状态机，没在
    /// 运行就补启一次，仍失败在结果里显式告警＋记日志）→ 复量记账。
    /// 整个过程不碰数据库本体，权限历史数据都在 .db 里。
    /// </summary>
    public static async Task<OpResultDto> CamCleanupAsync() => await WithToolGate(() => CamCleanupAsyncCore());
    private static async Task<OpResultDto> CamCleanupAsyncCore()
    {
        if (!WebCleanerService.IsElevated())
            throw new Exception(Loc.T("清理这个文件需要管理员权限：先用左侧的「以管理员身份重启」，再回来操作。", "Cleaning this file needs administrator rights: restart JiQing as administrator from the left sidebar first, then come back."));
        return await Task.Run(() =>
        {
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            var wal = CamWalFullPath();
            if (!CamLogic.IsCamWalPath(wal, programData))
                throw new Exception(Loc.T("内部路径校验未通过，已中止，没有删除任何文件。", "The internal path check failed — aborted, nothing was deleted."));
            long before;
            try
            {
                var fi = new FileInfo(wal);
                before = fi.Exists ? fi.Length : 0;
            }
            catch (Exception ex) { throw new Exception(HumanError.Wrap(Loc.T("读不到这个文件的大小", "Cannot read this file's size"), ex)); }
            if (before <= 0)
                return new OpResultDto { Ok = true, Message = Loc.T("这个文件现在不在了（多半已被系统更新自动清掉），不用处理。", "This file is gone now (most likely cleared automatically by a system update) — nothing to do.") };
            var (build, ubr) = ReadWindowsBuild();
            if (CamLogic.JudgeCam(before, CamLogic.IsFixedBuild(build, ubr)) == CamLogic.CamDisposition.NeedsUpdate)
                throw new Exception(Loc.T("当前 Windows 构建还没包含官方修复：先去「设置 → Windows 更新」装上最新补丁并重启，系统会自己清掉它；现在手工删了也会再涨回来。", "This Windows build does not include the official fix yet: install the latest updates in Settings → Windows Update and restart — the system will clear it itself. Deleting it by hand now would just let it grow back."));
            if (CamLogic.JudgeCam(before, CamLogic.IsFixedBuild(build, ubr)) == CamLogic.CamDisposition.BelowThreshold)
                return new OpResultDto { Ok = true, Message = Loc.T("这个文件现在没到需要处理的量级，不用动它。", "This file is not at a size that needs action — leave it alone.") };

            bool stopped = false;
            Exception? failure = null;
            try
            {
                RunTool("net", "stop camsvc /y", TimeSpan.FromSeconds(60));
                stopped = true;
                var (ownCode, ownOut) = RunTool("takeown", $"/f \"{wal}\"", TimeSpan.FromSeconds(60));
                if (ownCode != 0) throw new Exception(Loc.T($"取得文件所有权失败：{TailOf(ownOut, 200)}", $"Taking ownership of the file failed: {TailOf(ownOut, 200)}"));
                var (aclCode, aclOut) = RunTool("icacls", $"\"{wal}\" /grant *S-1-5-32-544:F", TimeSpan.FromSeconds(60));
                if (aclCode != 0) throw new Exception(Loc.T($"授予管理员权限失败：{TailOf(aclOut, 200)}", $"Granting administrator permission failed: {TailOf(aclOut, 200)}"));
                try { File.SetAttributes(wal, FileAttributes.Normal); } catch { }
                File.Delete(wal);
                if (File.Exists(wal)) throw new Exception(Loc.T("删除后文件仍在（可能正被系统占用），重启电脑后再试一次。", "The file is still there after deletion (it may be in use by the system) — restart the computer and try again."));
            }
            catch (Exception ex) { failure = ex; }

            // 收尾硬步骤（v0.3.7.9）：只要停过服务，就必须把「服务恢复」
            // 走完并校验实际状态——成败两条路都走，不许只在成功路上做。
            // 实测教训（B 站评论区楼中楼）：翻车不在删 wal，在 camsvc 停了
            // 没拉起来，下次开机才发现 WiFi/蓝牙连不上。
            var recovery = CamLogic.CamServiceRecovery.Running;
            if (stopped)
            {
                try { RunTool("net", "start camsvc", TimeSpan.FromSeconds(60)); } catch { }
                recovery = CamLogic.VerifyCamService(IsCamServiceRunning,
                    () => { try { RunTool("net", "start camsvc", TimeSpan.FromSeconds(60)); } catch { } });
                StartupLog.Note($"[CAM] 清理后 camsvc 恢复校验：{recovery}");
                if (recovery == CamLogic.CamServiceRecovery.Failed)
                    StartupLog.Note("[CAM] 警告：camsvc 补启一次后仍未运行，已在结果中告警用户重启电脑。");
            }
            bool serviceAlarm = stopped && recovery == CamLogic.CamServiceRecovery.Failed;
            var alarmText = Loc.T("另外提醒一句：camsvc 服务（系统权限记录服务）没能重新启动，它停着可能影响蓝牙、WiFi 和应用权限弹窗——请重启一次电脑，重启后它会随系统自己恢复。", "One more thing: the camsvc service (the system permission-recording service) could not be restarted. While it is stopped, Bluetooth, WiFi and app permission prompts may misbehave — please restart the computer once; it comes back with the system.");
            if (failure != null)
            {
                if (serviceAlarm)
                    throw new Exception(failure.Message + " " + alarmText);
                throw failure;
            }

            long after = 0;
            try { var fi2 = new FileInfo(wal); after = fi2.Exists ? fi2.Length : 0; } catch { }
            long freed = Math.Max(0, before - after);
            string serviceLine = recovery switch
            {
                CamLogic.CamServiceRecovery.Recovered => "camsvc 服务一度未启动，已再次启动并校验确认正在运行。",
                CamLogic.CamServiceRecovery.Failed => "警告：camsvc 服务未能重新启动，已提醒用户重启电脑（可能影响蓝牙/WiFi）。",
                _ => "camsvc 服务已重启，并校验确认正在运行。"
            };
            WebState.History.Append(new HistoryStore.Record
            {
                TimeUtc = DateTime.UtcNow,
                Kind = "cam-wal",
                Summary = $"已清理 CapabilityAccessManager 膨胀日志（.db-wal），释放 {Format.Bytes(freed)}",
                Details = new List<string>
                {
                    $"删除前：{wal}｜{Format.Bytes(before)}",
                    $"删除后：{(after > 0 ? Format.Bytes(after) : "已删除")}",
                    "只删了 .db-wal 预写日志；.db 本体与 .db-shm 未碰。",
                    serviceLine
                }
            });
            var message = Loc.T($"已删掉膨胀的日志文件，释放约 {Format.Bytes(freed)}。camsvc 服务已重新启动并确认在运行，应用权限记录都在数据库本体里、没有丢。", $"Deleted the bloated log file and freed about {Format.Bytes(freed)}. The camsvc service was restarted and confirmed running; app permission records live in the database itself and are all intact.");
            if (recovery == CamLogic.CamServiceRecovery.Recovered)
                message = Loc.T($"已删掉膨胀的日志文件，释放约 {Format.Bytes(freed)}。camsvc 服务中途确认了一次才拉起来、现在正在运行，应用权限记录都在数据库本体里、没有丢。", $"Deleted the bloated log file and freed about {Format.Bytes(freed)}. The camsvc service needed one retry to come up and is now running; app permission records live in the database itself and are all intact.");
            else if (serviceAlarm)
                message = Loc.T($"已删掉膨胀的日志文件，释放约 {Format.Bytes(freed)}。但", $"Deleted the bloated log file and freed about {Format.Bytes(freed)}. However, ") + alarmText;
            return new OpResultDto { Ok = true, Message = message };
        });
    }

    /// <summary>
    /// 查 camsvc 当前是否在运行：走 WMI 结构化读 Win32_Service.State，
    /// 不解析 sc/net 的本地化文本输出。读不到（WMI 异常/服务不存在）一律
    /// 按「没在运行」处理——校验会据此补启一次，宁可多试，不许把读不到
    /// 冒充成在运行。
    /// </summary>
    private static bool IsCamServiceRunning()
    {
        try
        {
            using var s = new ManagementObjectSearcher(@"root\CIMV2",
                "SELECT State FROM Win32_Service WHERE Name='camsvc'");
            foreach (ManagementObject mo in s.Get())
            {
                using (mo)
                {
                    return string.Equals(mo["State"] as string, "Running", StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        catch { }
        return false;
    }

    // ---------------- 工具进程 ----------------

    private static (int Code, string Output) RunTool(string exe, string args, TimeSpan timeout)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                throw new Exception(Loc.T($"{exe} 执行超时（超过 {timeout.TotalMinutes:F0} 分钟），已终止。", $"{exe} timed out (over {timeout.TotalMinutes:F0} minutes) and was terminated."));
            }
            var text = (stdout.GetAwaiter().GetResult() ?? "") + "\n" + (stderr.GetAwaiter().GetResult() ?? "");
            return (p.ExitCode, text);
        }
        catch (Exception ex) when (ex.Message.Contains("超时")) { throw; }
        catch (Exception ex) { throw new Exception(HumanError.Wrap(Loc.T($"调用 {exe} 失败", $"Running {exe} failed"), ex)); }
    }

    private static string TailOf(string s, int max)
    {
        var t = (s ?? "").Trim();
        return t.Length <= max ? t : "…" + t[^max..];
    }
}
