using System.Diagnostics;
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
    /// <summary>隔离区密码锁（v0.3.16.0）：只存 PBKDF2 哈希与盐（Base64），
    /// 绝不存明文；两字段为空＝锁未开启（默认关）。WPF 版不认识、自动忽略。</summary>
    public string QuarantineLockSalt { get; set; } = "";
    public string QuarantineLockHash { get; set; } = "";
    public double TempAgeHours { get; set; } = 48;
    public double LogAgeDays { get; set; } = 30;
    public bool DryRun { get; set; }
    // 默认值只在「从未保存过设置」（新装首启、或 settings.json 损坏回落）时
    // 生效：v0.3.10.0 起新装默认浅色（用户定版）。已存文件里的值由反序列化
    // 原样读入，老用户深/浅选择零影响（fixture 锁定这两条）。
    public bool DarkTheme { get; set; } = false;
    // 多主题（v0.2.4 新增，新壳专用）：配色家族与明暗模式。WPF 版不认识这两个字段、
    // 反序列化时自动忽略，与老 settings.json 双向兼容。ThemeMode 存空串＝老文件从未
    // 写过——归一化时按 DarkTheme 推导（见 WebState.ThemeModeNormalized），不丢老用户
    // 原来的深/浅选择。DarkTheme 字段保留并在每次保存主题时同步为「当前实际生效的
    // 深/浅」，WPF 版读到的仍是用户眼睛看到的明暗。
    /// <summary>配色家族：navy 藏青 / ink 墨绿 / graphite 石墨 / wine 酒红；
    /// v0.3.10.0 增四套 Suwayomi 参考配色：suwayomi 雾蓝 / lavender 薰衣草 /
    /// forestdew 林露 / rosegold 玫瑰金（色值出处见 app.css 主题段注释）。
    /// 默认值只在「从未保存过设置」时生效：v0.3.10.3 起新装默认林露；
    /// 老文件没有这个字段的（WPF 时代）由 LoadSettings 钉回 navy（他们眼里
    /// 一直是藏青），已存了家族的老用户反序列化原样读入、零影响。</summary>
    public string ThemeFamily { get; set; } = "forestdew";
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
    /// <summary>专清页进页说明弹窗的「不再提示」（v0.3.22.0，新壳专用）：
    /// true＝用户在说明窗里勾过不再提示，进专清页不再弹；设置页行为组
    /// 可重置。WPF 版不认识、反序列化自动忽略。</summary>
    public bool ChatIntroDismissed { get; set; }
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
    // 更新提醒（v0.3.8.2 新增，新壳专用）：用户关掉过提示的线上版本 tag（如 v0.3.9.0）。
    // 同一版本不再重复提示，出了更新的版本才再提示；空串＝从未关过。
    /// <summary>已关掉提示的更新版本 tag；空串＝未关过任何版本。</summary>
    public string DismissedUpdateTag { get; set; } = "";
    // 隔离区改址遗留（v0.3.8.6 新增，新壳专用，WPF 版不认识、反序列化自动忽略）：
    // 用户改过隔离区位置又没把旧内容搬走时，旧位置记在这里——设置页/隔离区页
    // 据此提示「旧位置还有隔离文件、没丢」，免得用户以为文件凭空消失。内容被
    // 搬走/清掉后现查为空、自动不再提示（见 WebState.LeftoverQuarantines）。
    /// <summary>改址时没搬走、可能还留有隔离内容的旧位置清单。</summary>
    public List<string> OrphanedQuarantineRoots { get; set; } = new();
    // 界面语言（v0.3.9.0 新增，新壳专用，WPF 版不认识、反序列化自动忽略）：
    // "zh" 中文（默认）/ "en" English。空串与未知值一律按 zh（Loc.Set 归一化）。
    /// <summary>界面语言："zh" / "en"，默认 zh。</summary>
    public string Language { get; set; } = "zh";
    // 规则手动添加路径（v0.3.17.0 新增，新壳专用，WPF 版不认识、反序列化自动忽略）：
    // 规则 Id → 用户添加的「替代根目录」清单（如把 QQ 数据挪到的 D:\Tencent Files）。
    // 与其余设置同存 settings.json、升级不丢；引擎扫描＝默认路径＋这些根
    // （替代根展开口径见引擎 ExtraRoots）。未知/已删规则的残留键由扫描侧
    // 与呈现侧一律忽略，绝不因此崩。
    /// <summary>每条规则的用户添加路径（替代根目录）。</summary>
    public Dictionary<string, List<string>> RuleExtraRoots { get; set; } = new();
    // 日期三模式的按规则记忆（v0.3.18.0 新增，新壳专用，WPF 版不认识、
    // 反序列化自动忽略）：规则 Id → 上次选定的模式与按月勾选。选过一次
    // 就记住，免得每次打开卡片都回默认「仅删 30 天前」。
    /// <summary>每条日期三模式规则的用户选定模式。</summary>
    public Dictionary<string, ShaderModePref> ShaderModes { get; set; } = new();
}

/// <summary>一条规则的日期三模式记忆（v0.3.18.0）：Mode＝all/age30/months，
/// Months＝按月模式下勾选的月份键（yyyy-MM）。</summary>
public sealed class ShaderModePref
{
    public string Mode { get; set; } = "";
    public List<string> Months { get; set; } = new();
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
    /// <summary>QQ/微信专清页的最近一次单独扫描结果（v0.3.19.0）：与首页
    /// LastScan 完全分开存——专清族不进 LastScan（首页不扫、不计数），
    /// 首页结果也不进这里；两边各自扫描、各自清理，互不串账。</summary>
    public static List<ItemScanResult> LastChatScan { get; set; } = new();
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
    public static readonly string[] ThemeFamilies =
        { "navy", "ink", "graphite", "wine", "suwayomi", "lavender", "forestdew", "rosegold" };

    /// <summary>配色家族归一化：未知值一律回落藏青 navy（新装默认林露只走
    /// AppSettings 默认值与 LoadSettings 的老文件口径，不经这里）。</summary>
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

    /// <summary>隔离区位置是本轮启动按默认口径选的（设置里原本没有）——
    /// 供启动后的异步选盘复核判断要不要留一条对比日志（见 DriveProbeHub.WarmUp）。</summary>
    public static bool QuarantineRootWasDefaulted { get; private set; }

    public static void Init()
    {
        // 子步计时面包屑（v0.3.7.8）：Init 每一步耗时都落 [启动] 日志——
        // .7.7 在这一步里同步探盘、被未就绪的映射盘堵过 45 秒而日志只
        // 停在一行「配置与规则加载」上；本版起哪一步慢，日志直接点名。
        var total = Stopwatch.StartNew();
        DataDir = Timed("数据目录定位", ResolveDataDir);
        Directory.CreateDirectory(DataDir);
        Timed("设置加载", () => { LoadSettings(); return 0; });
        Loc.Set(Settings.Language);   // 界面语言（v0.3.9.0）：宿主文案取词在规则加载前就位
        if (string.IsNullOrWhiteSpace(Settings.QuarantineRoot))
        {
            Settings.QuarantineRoot = Timed("极.后悔箱选盘（本地口径）", () => DefaultQuarantineRoot());
            QuarantineRootWasDefaulted = true;
        }
        Timed("极.后悔箱与历史存储", () =>
        {
            Quarantine = new QuarantineStore(Settings.QuarantineRoot);
            History = new HistoryStore(DataDir);
            return 0;
        });
        Timed("规则加载", () =>
        {
            var exeDir = AppContext.BaseDirectory;
            try
            {
                Rules = RuleLoader.Load(Path.Combine(exeDir, "rules.json"), out var src);
                RulesSource = src;
                foreach (var rej in RuleLoader.LastExternalRejections)
                    StartupLog.Stage($"[规则] 外置 rules.json 拒收一条：{rej}");
            }
            catch (Exception ex)
            {
                // 同目录 rules.json 损坏/被改坏时不许拖死启动：回落内嵌规则并在启动日志留据
                StartupLog.LogException("外部 rules.json 加载失败，已回落内嵌规则", ex);
                Rules = RuleLoader.LoadEmbedded();
                RulesSource = "embedded (external rules.json failed)";
            }
            return 0;
        });
        StartupLog.Stage($"[启动] Init 合计 {total.ElapsedMilliseconds}ms（规则来源：{RulesSource}）");
    }

    /// <summary>Init 子步计时：执行并把耗时打成 [启动] 面包屑后原样返回。</summary>
    private static T Timed<T>(string step, Func<T> f)
    {
        var sw = Stopwatch.StartNew();
        var r = f();
        StartupLog.Stage($"[启动] {step} {sw.ElapsedMilliseconds}ms");
        return r;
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

    /// <summary>设置页「恢复默认」与 settings.get 下发用：与启动选盘同一口径现算默认位置
    /// （不打启动面包屑日志，其余逻辑——选盘、建目录验证、回落系统盘——与启动完全一致）。</summary>
    public static string GetDefaultQuarantineRoot() => DefaultQuarantineRoot(announce: false);

    /// <summary>路径比较键：全路径＋去尾分隔符（盘符根不许修没），供改址/遗留清单比对共用。</summary>
    public static string RootKey(string p)
    {
        try
        {
            var full = Path.GetFullPath(p.Trim());
            var t = full.TrimEnd('\\', '/');
            var rootLen = Path.GetPathRoot(full)?.Length ?? 0;
            return t.Length >= rootLen ? t : full;
        }
        catch { return p.Trim().TrimEnd('\\', '/'); }
    }

    /// <summary>还真留有隔离内容的旧位置（v0.3.8.6）：登记过的旧位置逐个现查，
    /// 只报有 Quarantined 条目的；当前根目录本身、已搬空/已清掉的自动不报。
    /// 读不了（盘没插等）就跳过那一个，绝不拖死设置页/隔离区页。</summary>
    public static List<(string Root, int Count, long Bytes)> LeftoverQuarantines()
    {
        var result = new List<(string Root, int Count, long Bytes)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RootKey(Settings.QuarantineRoot) };
        foreach (var root in Settings.OrphanedQuarantineRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            if (!seen.Add(RootKey(root))) continue;
            try
            {
                int count = 0; long bytes = 0;
                foreach (var b in new QuarantineStore(root).ListBatches())
                    foreach (var e in b.Entries)
                        if (e.Status == "Quarantined") { count++; bytes += e.Size; }
                if (count > 0) result.Add((root, count, bytes));
            }
            catch { }
        }
        return result;
    }

    /// <summary>隔离区默认放非系统固定盘（按盘符顺序第一块）；只有系统盘时用系统盘并由界面提示。</summary>
    private static string DefaultQuarantineRoot(bool announce = true)
    {
        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        // 启动零同步探活（v0.3.7.8）：.7.7 在这里同步逐盘探就绪状态与
        // 可用空间——真机实证未就绪的映射盘 Z: 冷探活
        // 在系统层等 45 秒，Init 当场堵死、连开三次才靠系统负缓存放行。
        // 本版选盘只用逻辑清单＋盘类型（本地判断、不触发设备往返，纯
        // 逻辑在引擎 DriveSelection），候选盘只做一次「目录能不能建」
        // 的本地验证：建不出（盘不在/没权限）立刻回落系统盘。哪块盘
        // 其实最宽裕，留给启动后的后台探活复核（DriveProbeHub.WarmUp）
        // ——只记日志、不自动搬家。
        var picked = DriveSelection.PickStartupDrive(
            DriveProbeHub.LogicalNames(),
            name => { try { return new DriveInfo(name).DriveType; } catch { return null; } },
            sysRoot);
        var root = Path.Combine(picked, "CDiskCleanerQuarantine");
        if (!string.Equals(picked, sysRoot, StringComparison.OrdinalIgnoreCase))
        {
            try { Directory.CreateDirectory(root); }
            catch (Exception ex)
            {
                StartupLog.LogException($"[设备] 极.后悔箱候选盘 {picked} 建目录失败，回落系统盘", ex);
                root = Path.Combine(sysRoot, "CDiskCleanerQuarantine");
            }
        }
        if (announce) StartupLog.Stage($"[启动] 极.后悔箱默认位置：{root}（本地口径选盘，未探就绪/容量）");
        return root;
    }

    public static bool QuarantineOnSystemDrive =>
        string.Equals(Path.GetPathRoot(Settings.QuarantineRoot), Path.GetPathRoot(Environment.SystemDirectory),
                      StringComparison.OrdinalIgnoreCase);

    public static void LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var raw = File.ReadAllText(SettingsPath);
                Settings = JsonSerializer.Deserialize<AppSettings>(raw) ?? new AppSettings();
                // 老文件（WPF 时代）没有 ThemeFamily 字段：他们实际生效的一直是
                // 藏青，不许被 v0.3.10.3 的新装默认值（林露）顺手换掉——文件里
                // 没写这个键就钉回 navy。文件缺失/损坏走 new AppSettings()，
                // 那才是真·没存过设置，按新装默认 forestdew。
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    !doc.RootElement.TryGetProperty("ThemeFamily", out _))
                    Settings.ThemeFamily = "navy";
                // v0.3.18.0 专项大改的规则改名迁移：qq.media / wechat.media
                // 拆成图片/视频两条，旧 Id 名下存过的替代根并入两条新规则，
                // 不让用户白填。ShaderModes 的旧 Id 不迁移（模式回落默认即可）。
                bool migrated = false;
                foreach (var (oldId, newIds) in new[]
                {
                    ("qq.media", new[] { "qq.chat.images", "qq.chat.videos" }),
                    ("wechat.media", new[] { "wechat.chat.images", "wechat.chat.videos" }),
                })
                {
                    if (!Settings.RuleExtraRoots.TryGetValue(oldId, out var roots) || roots.Count == 0) continue;
                    foreach (var nid in newIds)
                    {
                        if (!Settings.RuleExtraRoots.TryGetValue(nid, out var list))
                            Settings.RuleExtraRoots[nid] = list = new List<string>();
                        foreach (var r in roots)
                            if (!list.Contains(r, StringComparer.OrdinalIgnoreCase)) list.Add(r);
                    }
                    Settings.RuleExtraRoots.Remove(oldId);
                    migrated = true;
                }
                if (migrated) SaveSettings();
            }
        }
        catch { Settings = new AppSettings(); }
    }

    public static void SaveSettings()
    {
        // F22-a（v0.3.8.1）：原子替换（tmp＋Move）——直写中途崩溃会把 settings.json
        // 写坏，读回时整份设置（含 AI Key 密文、隔离区位置）静默回落默认。
        // B7（v0.3.23.0）：tmp 名带进程内唯一后缀——旧版固定名，两路保存
        // 并发（设置页保存与主题切换的 fire-and-forget）会撞同一 tmp：
        // 一方 Move 走后另一方 WriteAllText/Move 抛错，设置静默没存上。
        var tmp = SettingsPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, SettingsPath, overwrite: true);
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
    /// <summary>实测差的按盘明细（v0.3.28.0）：涉及多个盘时才有值，
    /// 逐盘列差额并说明负数盘（隔离区所在盘）的口径；报告与历史共用。</summary>
    public string? MeasuredBreakdown { get; set; }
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
        if (LockedSkips > 0) lines.Add(Loc.T($"有 {LockedSkips} 个文件正被其他程序或系统占用，已跳过——关掉相关程序后重新扫描即可清理。",
            $"{LockedSkips} file(s) are in use by other programs or the system and were skipped — close the related programs and scan again to clean them."));
        if (DeniedSkips > 0) lines.Add(Loc.T($"有 {DeniedSkips} 个文件因权限不足已跳过——以管理员身份重启后可清理。",
            $"{DeniedSkips} file(s) were skipped for lack of permission — restart as administrator to clean them."));
        if (MissingSkips > 0) lines.Add(Loc.T($"有 {MissingSkips} 个文件在清理时已经不存在了，已跳过。",
            $"{MissingSkips} file(s) no longer existed at clean time and were skipped."));
        return lines;
    }
    public List<string> Notes { get; } = new();
    public string BatchId { get; set; } = "";
    public bool DryRun { get; set; }
}
