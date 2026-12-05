using System.IO;
using System.Text.Json;
using CleanerEngine;

namespace CleanerApp;

public sealed class AppSettings
{
    public string QuarantineRoot { get; set; } = "";
    public int RetentionDays { get; set; } = 7;
    public double QuarantineCapGB { get; set; } = 20;
    public double TempAgeHours { get; set; } = 48;
    public double LogAgeDays { get; set; } = 30;
    public bool DryRun { get; set; }
    public bool DarkTheme { get; set; } = true;
    /// <summary>提权策略：ask（每次询问）/ session（本次会话记住）。</summary>
    public string ElevationPolicy { get; set; } = "ask";
    public long BigFileThresholdMB { get; set; } = 500;
}

public static class AppState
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
        ApplyTheme();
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
        DriveInfo? best = null;
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
            if (best == null || d.AvailableFreeSpace > best.AvailableFreeSpace) best = d;
        }
        var root = best?.RootDirectory.FullName ?? sysRoot;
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
        ApplyTheme();
    }

    /// <summary>纵向两段渐变（卡片面用：上亮下沉）。</summary>
    private static System.Windows.Media.LinearGradientBrush Grad(byte r1, byte g1, byte b1, byte r2, byte g2, byte b2)
    {
        var brush = new System.Windows.Media.LinearGradientBrush(
            System.Windows.Media.Color.FromRgb(r1, g1, b1),
            System.Windows.Media.Color.FromRgb(r2, g2, b2),
            new System.Windows.Point(0, 0), new System.Windows.Point(0, 1));
        brush.Freeze();
        return brush;
    }

    public static void ApplyTheme()
    {
        var res = System.Windows.Application.Current.Resources;
        if (Settings.DarkTheme)
        {
            // 深色：产品图标的深藏青打底 + 青绿点缀
            // 深色（默认）：深海军蓝近黑底 #0A1628 + 提亮的卡片面 + 青绿点缀（肥鱼式视觉语言）
            res["BgBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0a, 0x16, 0x28));
            res["PanelBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10, 0x20, 0x3a));
            res["FgBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xe8, 0xf0, 0xfa));
            res["MutedBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8c, 0xa3, 0xc3));
            res["BorderBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2b, 0x4d, 0x75));
            res["SubtleBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0d, 0x1d, 0x33));
            res["AccentSoftBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0d, 0x38, 0x3c));
            res["AltRowBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0c, 0x1a, 0x2e));
            // 精修层级：40% 档辅助字 / 环形图轨道（与卡面融合） / 卡片纵向渐变（上亮下沉半档）
            res["FaintBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x5e, 0x73, 0x96));
            res["TrackBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1c, 0x3a, 0x5e));
            res["CardGradBrush"] = Grad(0x16, 0x2a, 0x47, 0x10, 0x20, 0x3a);
            res["CardGradHoverBrush"] = Grad(0x1a, 0x30, 0x50, 0x13, 0x25, 0x42);
        }
        else
        {
            // 浅色：干净的浅蓝灰底 + 白卡片 + 藏青调文字
            res["BgBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xf2, 0xf5, 0xf9));
            res["PanelBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xff, 0xff, 0xff));
            res["FgBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1b, 0x24, 0x40));
            res["MutedBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x5b, 0x6b, 0x8c));
            res["BorderBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xd7, 0xdf, 0xec));
            res["SubtleBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xe9, 0xee, 0xf5));
            res["AccentSoftBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xdd, 0xf3, 0xf2));
            res["AltRowBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xf7, 0xfa, 0xfc));
            res["FaintBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x97, 0xa5, 0xbc));
            res["TrackBrush"] = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xe2, 0xea, 0xf2));
            res["CardGradBrush"] = Grad(0xff, 0xff, 0xff, 0xf3, 0xf7, 0xfb);
            res["CardGradHoverBrush"] = Grad(0xff, 0xff, 0xff, 0xe9, 0xf2, 0xf9);
        }
    }

    /// <summary>年龄门槛设置覆盖：48h 类（临时）与 720h 类（日志）跟随设置，其余用规则值。</summary>
    public static CleanRule WithAgeOverrides(CleanRule rule)
    {
        var clone = System.Text.Json.JsonSerializer.Deserialize<CleanRule>(System.Text.Json.JsonSerializer.Serialize(rule))!;
        if (Math.Abs(rule.MinAgeHours - 48) < 0.01) clone.MinAgeHours = Settings.TempAgeHours;
        else if (Math.Abs(rule.MinAgeHours - 720) < 0.01) clone.MinAgeHours = Settings.LogAgeDays * 24;
        return clone;
    }
}

public sealed class CleanReport
{
    public DateTime TimeUtc { get; set; }
    public long EstimatedBytes { get; set; }
    public long? MeasuredFreedBytes { get; set; }
    public int ProcessedFiles { get; set; }
    public int SkippedFiles { get; set; }
    public List<string> Failures { get; } = new();
    public List<string> Notes { get; } = new();
    public string BatchId { get; set; } = "";
    public bool DryRun { get; set; }
}
