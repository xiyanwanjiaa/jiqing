using System.Text.Json;
using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// 设置模型：与 WPF 版 AppSettings 逐字段同名同义，settings.json 老文件直接认（数据无缝的前提）。
/// </summary>
public sealed class AppSettings
{
    public string QuarantineRoot { get; set; } = "";
    public int RetentionDays { get; set; } = 7;
    public double QuarantineCapGB { get; set; } = 20;
    public double TempAgeHours { get; set; } = 48;
    public double LogAgeDays { get; set; } = 30;
    public bool DryRun { get; set; }
    public bool DarkTheme { get; set; } = true;
    // 多主题（v0.2.4 新增，新壳专用）：配色家族与明暗模式。WPF 版不认识这两个字段、
    // 反序列化时自动忽略，与老 settings.json 双向兼容。ThemeMode 存空串＝老文件从未
    // 写过——归一化时按 DarkTheme 推导（见 WebState.ThemeModeNormalized），不丢老用户
    // 原来的深/浅选择。DarkTheme 字段保留并在每次保存主题时同步为「当前实际生效的
    // 深/浅」，WPF 版读到的仍是用户眼睛看到的明暗。
    /// <summary>配色家族：navy 藏青（默认）/ ink 墨绿 / graphite 石墨 / wine 酒红。</summary>
    public string ThemeFamily { get; set; } = "navy";
    /// <summary>明暗模式：dark / light / system（跟随 Windows）。空串＝未写过，按 DarkTheme 推导。</summary>
    public string ThemeMode { get; set; } = "";
    /// <summary>提权策略：ask（每次先问）/ auto（自动以管理员身份重启）/ never（不用管理员权限）。
    /// 与 WPF 版同字段；WPF 版存的旧值 session 在新壳按 ask 归一化（见 ElevationPolicyNormalized）。
    /// WPF 版读取本文件时不认识的新值会被它自己的保存逻辑覆盖回 ask/session，属可接受的降级。</summary>
    public string ElevationPolicy { get; set; } = "ask";
    public long BigFileThresholdMB { get; set; } = 500;
    // 窗口记忆（v0.2.0.4 新增，新壳专用）：WPF 版不认识这些字段、反序列化时自动忽略，
    // 与老 settings.json 双向兼容。0 表示从未保存过（用默认尺寸）。
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
    public int WindowX { get; set; }
    public int WindowY { get; set; }
    public bool WindowMaximized { get; set; }
    // 内置 AI（v0.3.0 新增，新壳专用，WPF 版不认识、反序列化自动忽略）：
    // 接口地址与模型名由用户自填（DeepSeek 兼容/OpenAI 格式），不预置 Key、
    // 不代填。API Key 只存 DPAPI（当前用户）加密后的 Base64——明文从不落盘、
    // settings.get 也从不回传，只回「有没有存过」的布尔。
    /// <summary>AI 接口地址（OpenAI 兼容），如 https://api.deepseek.com。</summary>
    public string AiBaseUrl { get; set; } = "https://api.deepseek.com";
    /// <summary>模型名，如 deepseek-chat。</summary>
    public string AiModel { get; set; } = "deepseek-chat";
    /// <summary>DPAPI 加密后的 API Key（Base64）；空串＝未配置。</summary>
    public string AiApiKeyProtected { get; set; } = "";
    /// <summary>发给 AI 前把路径里的 Windows 用户名抹成 &lt;用户&gt;（与导出报告的脱敏开关同一口径、同一实现 RedactUserPaths），默认开。</summary>
    public bool AiRedactPaths { get; set; } = true;
}

/// <summary>
/// 全局状态：由 WPF 版 AppState 平移，去掉一切 WPF 依赖（主题画刷改由前端按 DarkTheme 数据渲染）。
/// 数据目录解析、隔离区默认位置、规则加载回落逻辑与 WPF 版逐行一致——老用户升级零迁移。
/// </summary>
public static class WebState
{
    public static string DataDir { get; private set; } = "";
    public static AppSettings Settings { get; private set; } = new();
    public static QuarantineStore Quarantine { get; private set; } = null!;
    public static HistoryStore History { get; private set; } = null!;
    public static List<CleanRule> Rules { get; private set; } = new();
    public static string RulesSource { get; private set; } = "";
    public static List<ItemScanResult> LastScan { get; set; } = new();
    public static CleanReport? LastReport { get; set; }
    public static bool SessionElevationOk { get; set; }
    /// <summary>本次是否由提权重启拉起（命令行带 /elevated）。新壳自有概念（WPF 版无此
    /// 机制——它靠 IsElevated 直接判）；v0.2.0.4 前 RelaunchAsAdmin 没传 /elevated 参数，
    /// 本标志恒为 false、「已以管理员身份启动」提示从未触发过，本版已补传。</summary>
    public static bool LaunchedElevated { get; set; }

    /// <summary>提权策略归一化：新值 ask/auto/never 原样；旧值 session 与任何未知值按 ask。</summary>
    public static string ElevationPolicyNormalized =>
        Settings.ElevationPolicy is "auto" or "never" ? Settings.ElevationPolicy : "ask";

    // ---------------- 多主题（v0.2.4） ----------------

    /// <summary>合法配色家族集合，前后端共用同一份名单（前端 app.js THEME_FAMILIES 与此对应）。</summary>
    public static readonly string[] ThemeFamilies = { "navy", "ink", "graphite", "wine" };

    /// <summary>配色家族归一化：未知值一律回落默认藏青 navy。</summary>
    public static string ThemeFamilyNormalized =>
        Array.IndexOf(ThemeFamilies, Settings.ThemeFamily) >= 0 ? Settings.ThemeFamily : "navy";

    /// <summary>明暗模式归一化：dark/light/system 原样；空串与未知值按老字段 DarkTheme 推导。</summary>
    public static string ThemeModeNormalized =>
        Settings.ThemeMode is "dark" or "light" or "system"
            ? Settings.ThemeMode
            : (Settings.DarkTheme ? "dark" : "light");

    /// <summary>Windows 当前是否深色外观：读个性化注册表 AppsUseLightTheme
    /// （1＝应用浅色、0＝应用深色）。键缺失时按 Windows 出厂默认（浅色）处理；
    /// 读取异常一律回落浅色——跟随系统失败绝不许拖死启动或主题应用。</summary>
    public static bool SystemDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    /// <summary>当前实际生效的明暗：模式为 system 时取系统值，否则取模式本身。
    /// DarkTheme 字段在保存主题时同步为此值（见 Bridge.SettingsSave）。</summary>
    public static bool ResolvedDark() => ThemeModeNormalized switch
    {
        "system" => SystemDark(),
        "light" => false,
        _ => true
    };

    private static string SettingsPath => Path.Combine(DataDir, "settings.json");

    public static void Init()
    {
        DataDir = ResolveDataDir();
        Directory.CreateDirectory(DataDir);
        LoadSettings();
        if (string.IsNullOrWhiteSpace(Settings.QuarantineRoot)) Settings.QuarantineRoot = DefaultQuarantineRoot();
        Quarantine = new QuarantineStore(Settings.QuarantineRoot);
        History = new HistoryStore(DataDir);
        var exeDir = AppContext.BaseDirectory;
        try
        {
            Rules = RuleLoader.Load(Path.Combine(exeDir, "rules.json"), out var src);
            RulesSource = src;
        }
        catch (Exception ex)
        {
            // 同目录 rules.json 损坏/被改坏时不许拖死启动：回落内嵌规则并在启动日志留据
            StartupLog.LogException("外部 rules.json 加载失败，已回落内嵌规则", ex);
            Rules = RuleLoader.LoadEmbedded();
            RulesSource = "embedded (external rules.json failed)";
        }
    }

    /// <summary>便携优先：exe 同目录可写则用之，否则 %LocalAppData%\CDiskCleaner。</summary>
    private static string ResolveDataDir()
    {
        var exeDir = AppContext.BaseDirectory;
        try
        {
            var probe = Path.Combine(exeDir, ".write-probe");
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return Path.Combine(exeDir, "CDiskCleanerData");
        }
        catch
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CDiskCleaner");
        }
    }

    /// <summary>隔离区默认放空间最宽裕的非系统盘；只有系统盘时用系统盘并由界面提示。</summary>
    private static string DefaultQuarantineRoot()
    {
        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        // 逐盘隔离（v0.3.7.7）：旧版循环逐盘读 IsReady/AvailableFreeSpace
        // 全无包裹，而 Init 在调用处裸奔——一个怪设备（掉线的外置盘/坏
        // U 盘）在首次启动选盘时抛错，就能让程序起不来还不留痕。改走
        // 引擎 DriveGuard 逐盘探活：抛错只跳过它自己并打 [设备] 日志，
        // 全军覆没回落系统盘，Init 永不因选盘失败。
        var probes = new List<DriveGuard.Probe<DriveGuard.DriveFacts>>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                string name;
                try { name = d.Name; } catch { continue; }
                var captured = d;
                probes.Add(new DriveGuard.Probe<DriveGuard.DriveFacts>(name, () =>
                {
                    bool ready = captured.IsReady;
                    return new DriveGuard.DriveFacts(captured.DriveType == DriveType.Fixed, ready,
                        ready ? captured.AvailableFreeSpace : 0);
                }));
            }
        }
        catch (Exception ex) { StartupLog.LogException("[设备] 隔离区选盘枚举失败，回落系统盘", ex); }
        var outcomes = DriveGuard.ProbeAll(probes);
        foreach (var o in outcomes.Where(o => !o.Ok))
            StartupLog.Stage($"[设备] 隔离区选盘{o.SkipText}");
        var root = DriveGuard.PickRoomiestFixed(outcomes) ?? sysRoot;
        return Path.Combine(root, "CDiskCleanerQuarantine");
    }

    public static bool QuarantineOnSystemDrive =>
        string.Equals(Path.GetPathRoot(Settings.QuarantineRoot), Path.GetPathRoot(Environment.SystemDirectory),
                      StringComparison.OrdinalIgnoreCase);

    public static void LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
                Settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
        }
        catch { Settings = new AppSettings(); }
    }

    public static void SaveSettings()
    {
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));
        Quarantine = new QuarantineStore(Settings.QuarantineRoot);
    }

    /// <summary>年龄门槛设置覆盖：48h 类（临时）与 720h 类（日志）跟随设置，其余用规则值。</summary>
    public static CleanRule WithAgeOverrides(CleanRule rule)
    {
        var clone = JsonSerializer.Deserialize<CleanRule>(JsonSerializer.Serialize(rule))!;
        if (Math.Abs(rule.MinAgeHours - 48) < 0.01) clone.MinAgeHours = Settings.TempAgeHours;
        else if (Math.Abs(rule.MinAgeHours - 720) < 0.01) clone.MinAgeHours = Settings.LogAgeDays * 24;
        return clone;
    }
}

/// <summary>清理报告：与 WPF 版 CleanReport 同形状。</summary>
public sealed class CleanReport
{
    public DateTime TimeUtc { get; set; }
    public long EstimatedBytes { get; set; }
    public long? MeasuredFreedBytes { get; set; }
    public int ProcessedFiles { get; set; }
    public int SkippedFiles { get; set; }
    /// <summary>跳过项按原因归类计数（v0.2.0.4）：占用/无权限/已不存在三类不算失败、
    /// 不进红字区，只在报告里给人话计数行；英文异常原文只落诊断日志。</summary>
    public int LockedSkips { get; set; }
    public int DeniedSkips { get; set; }
    public int MissingSkips { get; set; }
    /// <summary>只放人话化的「其他」类失败（不含异常原文）。</summary>
    public List<string> Failures { get; } = new();

    /// <summary>跳过项的人话计数行（报告与历史共用同一口径）。</summary>
    public List<string> SkipSummaryLines()
    {
        var lines = new List<string>();
        if (LockedSkips > 0) lines.Add($"有 {LockedSkips} 个文件正被其他程序或系统占用，已跳过——关掉相关程序后重新扫描即可清理。");
        if (DeniedSkips > 0) lines.Add($"有 {DeniedSkips} 个文件因权限不足已跳过——以管理员身份重启后可清理。");
        if (MissingSkips > 0) lines.Add($"有 {MissingSkips} 个文件在清理时已经不存在了，已跳过。");
        return lines;
    }
    public List<string> Notes { get; } = new();
    public string BatchId { get; set; } = "";
    public bool DryRun { get; set; }
}
