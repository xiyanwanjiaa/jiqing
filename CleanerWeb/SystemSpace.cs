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

    // ---------------- 状态读取 ----------------

    public static SysStateDto GetState()
    {
        var entries = SystemSpaceLogic.ParsePageFileEntries(ReadPagingFilesRaw());
        var drives = DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
            .Select(d => d.Name.TrimEnd('\\'))   // "C:"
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
            throw new Exception("改页面文件需要管理员权限：先用左侧的「以管理员身份重启」，再回来改。");
        drive = (drive ?? "").Trim().TrimEnd('\\').ToUpperInvariant();
        if (drive.Length != 2 || drive[1] != ':') throw new Exception("盘符不对。");
        var current = SystemSpaceLogic.ParsePageFileEntries(ReadPagingFilesRaw());
        var before = current.Count == 0 ? "（一个页面文件都没有）"
            : string.Join("；", current.Select(SystemSpaceLogic.FormatPageFileEntry));

        List<SystemSpaceLogic.PageFileEntry> next;
        string changeDesc;
        switch (mode)
        {
            case "managed":
                next = SystemSpaceLogic.SetEntry(current, new SystemSpaceLogic.PageFileEntry(drive, 0, 0));
                changeDesc = $"{drive} 盘页面文件改为系统托管";
                break;
            case "custom":
                if (!SystemSpaceLogic.ValidateCustomSize(initialMB, maxMB, out var verr)) throw new Exception(verr);
                next = SystemSpaceLogic.SetEntry(current, new SystemSpaceLogic.PageFileEntry(drive, initialMB, maxMB));
                changeDesc = $"{drive} 盘页面文件改为自定义：初始 {initialMB} MB、最大 {maxMB} MB";
                break;
            case "none":
                next = SystemSpaceLogic.RemoveEntry(current, drive);
                changeDesc = $"{drive} 盘不再放页面文件";
                break;
            default:
                throw new Exception("未知的设置方式。");
        }
        if (next.Count == 0)
            throw new Exception("不能把所有盘的页面文件都去掉：Windows 至少要留一个页面文件（不然部分程序会崩、蓝屏时也生成不了转储）。极清不提供彻底关闭页面文件——想腾空间可以把页面文件移到别的盘，或者改小自定义大小。");

        var lines = next.Select(SystemSpaceLogic.FormatPageFileEntry).ToArray();
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(MemoryKey, writable: true)
                          ?? throw new Exception("打不开系统设置项。");
            k.SetValue("PagingFiles", lines, RegistryValueKind.MultiString);
        }
        catch (Exception ex) { throw new Exception($"写入失败：{ex.Message}"); }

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
        return new OpResultDto { Ok = true, Message = "已保存，重启 Windows 后生效。原设置已记入「历史」页，照着能改回来。" };
    }

    // ---------------- 休眠开关 ----------------

    public static OpResultDto SetHibernate(bool on)
    {
        if (!WebCleanerService.IsElevated())
            throw new Exception("开关休眠需要管理员权限：先用左侧的「以管理员身份重启」，再回来改。");
        var (code, output) = RunTool("powercfg.exe", on ? "/hibernate on" : "/hibernate off", TimeSpan.FromMinutes(2));
        if (code != 0)
            throw new Exception($"powercfg 执行失败（退出码 {code}）{(string.IsNullOrWhiteSpace(output) ? "" : "：" + output.Trim())}");
        WebState.History.Append(new HistoryStore.Record
        {
            TimeUtc = DateTime.UtcNow,
            Kind = "hibernate",
            Summary = on ? "已开启休眠（快速启动随之恢复）" : "已关闭休眠（hiberfil.sys 已删除，快速启动随之关闭）"
        });
        return new OpResultDto
        {
            Ok = true,
            Message = on ? "休眠已开启。" : "休眠已关闭，hiberfil.sys 已删除；快速启动也随之关闭了（它依赖休眠文件）。"
        };
    }

    // ---------------- DISM 组件存储 ----------------

    public static async Task<DismAnalyzeDto> DismAnalyzeAsync()
    {
        if (!WebCleanerService.IsElevated())
            throw new Exception("分析组件存储需要管理员权限：先用左侧的「以管理员身份重启」，再回来分析。");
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
    public static async Task<OpResultDto> DismCleanupAsync(bool resetBase)
    {
        if (!WebCleanerService.IsElevated())
            throw new Exception("清理组件存储需要管理员权限：先用左侧的「以管理员身份重启」，再回来清理。");
        var args = "/Online /Cleanup-Image /StartComponentCleanup" + (resetBase ? " /ResetBase" : "") + " /English";
        var (code, output) = await Task.Run(() => RunTool("dism.exe", args, TimeSpan.FromMinutes(30)));
        string tail = TailOf(output, 800);
        if (code != 0)
            throw new Exception($"DISM 清理没有成功（退出码 {code}）。输出末尾：{tail}");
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
            Message = "组件存储清理完成。" + (resetBase ? "注意：这次用了 ResetBase，已装更新已固化、之后无法卸载。" : "") + "具体回收量可以再点一次「分析组件存储」对比。"
        };
    }

    // ---------------- 还原点 / 卷影副本（WMI） ----------------

    /// <summary>
    /// 读卷影存储用量与还原点清单，全走 WMI/CIM（Win32_ShadowStorage /
    /// Win32_ShadowCopy）结构化数据——绝不解析 vssadmin 的本地化文本输出。
    /// 读不到（WMI 服务异常、权限不足）就 Available=false 带回错误原文，
    /// 前端显示「读取失败」，不编数字。排序与时间格式在引擎 SystemSpaceLogic。
    /// </summary>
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
            var copies = ReadShadowCopies();
            dto.Available = true;
            dto.ProtectionOn = anyStorage || copies.Count > 0;
            dto.UsedBytes = used;
            dto.UsedText = anyStorage ? Format.Bytes(used) : "";
            dto.MaxBytes = unbounded ? 0 : max;
            dto.MaxText = !anyStorage ? "" : unbounded ? "未设上限" : Format.Bytes(max);
            dto.Copies = SystemSpaceLogic.SortCopiesNewestFirst(copies)
                .Select(c => new ShadowCopyDto { Id = c.Id, TimeText = SystemSpaceLogic.FormatShadowTime(c.CreatedLocal) })
                .ToList();
        }
        catch (Exception ex)
        {
            dto.Available = false;
            dto.ErrorText = ex.Message;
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
    public static async Task<OpResultDto> DeleteShadowsAsync(string mode)
    {
        if (!WebCleanerService.IsElevated())
            throw new Exception("删除还原点需要管理员权限：先用左侧的「以管理员身份重启」，再回来操作。");
        if (mode is not ("keepNewest" or "all")) throw new Exception("未知的删除方式。");
        return await Task.Run(() =>
        {
            var copies = ReadShadowCopies();
            var sorted = SystemSpaceLogic.SortCopiesNewestFirst(copies);
            var ids = mode == "all"
                ? sorted.Select(c => c.Id).ToList()
                : SystemSpaceLogic.SelectAllButNewestIds(copies);
            if (ids.Count == 0)
                return new OpResultDto { Ok = true, Message = mode == "all" ? "现在没有还原点可删。" : "只有一个还原点（或一个都没有），没有可删的旧还原点。" };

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
                catch (Exception ex) { errors.Add(ex.Message); }
            }
            if (deleted == 0)
                throw new Exception($"一个还原点都没删掉：{errors.FirstOrDefault() ?? "未知错误"}");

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
                throw new Exception($"{exe} 执行超时（超过 {timeout.TotalMinutes:F0} 分钟），已终止。");
            }
            var text = (stdout.GetAwaiter().GetResult() ?? "") + "\n" + (stderr.GetAwaiter().GetResult() ?? "");
            return (p.ExitCode, text);
        }
        catch (Exception ex) when (ex.Message.Contains("超时")) { throw; }
        catch (Exception ex) { throw new Exception($"调用 {exe} 失败：{ex.Message}"); }
    }

    private static string TailOf(string s, int max)
    {
        var t = (s ?? "").Trim();
        return t.Length <= max ? t : "…" + t[^max..];
    }
}
