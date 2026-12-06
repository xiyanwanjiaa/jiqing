namespace CleanerEngine;

/// <summary>
/// CapabilityAccessManager.db-wal 膨胀专项体检的纯逻辑（v0.3.7）：
/// 阈值、补丁构建判定、处置分流、待删文件路径的硬校验。IO（读文件大小、
/// 读注册表构建号、停/启服务、takeown/icacls、删除）在宿主 SystemSpace，
/// 口径都以这里的函数为准，离线可测。
///
/// 背景（多源核证，见 polish-queue 对应条目）：Win11 的 camsvc 服务把
/// 权限访问记录写进一个 SQLite 数据库，其预写日志 CapabilityAccessManager
/// .db-wal 本应定期回收，一个 bug 让它只涨不缩（约 2 GB/天，实证 70~513 GB）。
/// 微软已修：KB5095093（2026-06-23）起 24H2 构建 26100.8737、25H2 构建
/// 26200.8737 及之后含修复，且装上补丁重启后系统会自己清掉膨胀的日志。
/// </summary>
public static class CamLogic
{
    /// <summary>报告阈值：.db-wal ≥ 1 GB 才值得报。正常量级是几十 KB 到
    /// 几 MB，1 GB 已经是明确异常，又不至于把轻微膨胀当成事故报。</summary>
    public const long WalReportThresholdBytes = 1024L * 1024 * 1024;

    /// <summary>数据库目录（相对 %ProgramData%）与三个文件的确切名字。</summary>
    public const string DirFromProgramData = @"Microsoft\Windows\CapabilityAccessManager";
    public const string DbFileName = "CapabilityAccessManager.db";
    public const string WalFileName = "CapabilityAccessManager.db-wal";
    public const string ShmFileName = "CapabilityAccessManager.db-shm";

    /// <summary>含修复的最低构建（主构建号 → UBR 下限）：24H2 与 25H2 两条线。</summary>
    private static readonly IReadOnlyDictionary<int, int> FixedUbrByBuild =
        new Dictionary<int, int> { [26100] = 8737, [26200] = 8737 };

    /// <summary>
    /// 这台机器的构建是否已含修复：构建号在已知两条线内时按 UBR 比
    /// （达到下限＝已修）；不在表内的构建返回 null（说不清——可能是旧版
    /// Win11、Win10 或更新的未来版本，不许拿 null 当「没修」吓唬用户）。
    /// </summary>
    public static bool? IsFixedBuild(int build, int ubr)
    {
        if (!FixedUbrByBuild.TryGetValue(build, out var minUbr)) return null;
        return ubr >= minUbr;
    }

    public enum CamDisposition
    {
        /// <summary>没到报告阈值：一切正常，界面只给一句安心话。</summary>
        BelowThreshold,
        /// <summary>已膨胀且构建明确未含修复：先指路 Windows Update，
        /// 官方补丁装上重启后系统自己清，不给手工清理入口。</summary>
        NeedsUpdate,
        /// <summary>已膨胀且（已含修复或构建不在已知表内）：可走强确认
        /// 专项清理（停服务→夺权→只删 .db-wal→重启服务）。</summary>
        ReadyToClean
    }

    /// <summary>处置分流（纯函数）：大小先行，未达阈值一律 BelowThreshold；
    /// 达阈值后只有「明确未修」才 NeedsUpdate，其余（含构建未知）都归
    /// ReadyToClean——构建未知时清理文案里另有「删完又涨先打补丁」的提醒。</summary>
    public static CamDisposition JudgeCam(long walBytes, bool? isFixed)
    {
        if (walBytes < WalReportThresholdBytes) return CamDisposition.BelowThreshold;
        if (isFixed == false) return CamDisposition.NeedsUpdate;
        return CamDisposition.ReadyToClean;
    }

    /// <summary>
    /// 待删路径硬校验（纯函数，删除前的最后一道保险）：规范化后必须恰好
    /// 等于「数据库目录 + .db-wal 文件名」，且明确不是 .db 本体、不是
    /// .db-shm。宿主拼出的路径过不了这道校验就绝不许删——视频里的粗版
    /// 口径连 .db 一起删，本产品在代码层把这条路堵死。
    /// </summary>
    public static bool IsCamWalPath(string? path, string programDataDir)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(programDataDir)) return false;
        var expected = PathSafety.Normalize(
            programDataDir.TrimEnd('\\') + "\\" + DirFromProgramData + "\\" + WalFileName);
        var np = PathSafety.Normalize(path);
        if (!np.Equals(expected, StringComparison.OrdinalIgnoreCase)) return false;
        // 双保险：名字层再验一次，防目录常量日后被改串
        var name = np[(np.LastIndexOf('\\') + 1)..];
        return name.Equals(WalFileName, StringComparison.OrdinalIgnoreCase)
               && !name.Equals(DbFileName, StringComparison.OrdinalIgnoreCase)
               && !name.Equals(ShmFileName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>清理后 camsvc 的恢复校验结局。</summary>
    public enum CamServiceRecovery
    {
        /// <summary>校验时已在运行（收尾的重启已生效）。</summary>
        Running,
        /// <summary>校验时没在运行，补启一次后确认已运行。</summary>
        Recovered,
        /// <summary>补启一次后仍不在运行：宿主必须显式告警并记日志。</summary>
        Failed
    }

    /// <summary>
    /// 清理后服务恢复校验（纯状态机，探活/启动由宿主注入）：先探一次——
    /// 在运行直接 Running；不在运行则调 startOnce 补启一次，再探——起来了
    /// 是 Recovered，还没起来是 Failed。背景（B 站评论区楼中楼实测）：删
    /// .db-wal 本身不断网，翻车点是 camsvc 停了没被拉起来，下次开机才
    /// 连不上 WiFi/蓝牙——所以「重启服务」不能只是发个命令就完事，必须
    /// 校验实际状态。探活/启动抛错一律按「没起来」处理：校验本身绝不
    /// 许变成新的故障源，更不许把异常吞成「已恢复」。
    /// </summary>
    public static CamServiceRecovery VerifyCamService(Func<bool> isRunning, Action startOnce)
    {
        if (SafeProbe(isRunning)) return CamServiceRecovery.Running;
        try { startOnce(); } catch { /* 补启失败不抛，靠复探定结局 */ }
        return SafeProbe(isRunning) ? CamServiceRecovery.Recovered : CamServiceRecovery.Failed;
    }

    private static bool SafeProbe(Func<bool> isRunning)
    {
        try { return isRunning(); } catch { return false; }
    }
}
