using System.Text.Json;
using System.Text.Json.Serialization;

namespace CleanerEngine;

/// <summary>规则加载：优先 exe 同目录 rules.json（用户可审阅/修改），缺失时用内嵌副本。</summary>
public static class RuleLoader
{
    private static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static List<CleanRule> LoadEmbedded()
    {
        using var stream = typeof(RuleLoader).Assembly.GetManifestResourceStream("CleanerEngine.rules.json")
            ?? throw new InvalidOperationException("内嵌 rules.json 缺失");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    public static List<CleanRule> Load(string? externalPath, out string sourceUsed)
    {
        if (externalPath != null && File.Exists(externalPath))
        {
            sourceUsed = externalPath;
            // 外置文件过合法域过滤（A6）：拒收清单留给宿主记账。
            var rules = ParseExternal(File.ReadAllText(externalPath), new PathSafety(), out var rejected);
            LastExternalRejections = rejected;
            return rules;
        }
        sourceUsed = "embedded";
        LastExternalRejections = Array.Empty<string>();
        return LoadEmbedded();
    }

    public static List<CleanRule> Parse(string json)
    {
        var rules = JsonSerializer.Deserialize<List<CleanRule>>(json, Opts) ?? new List<CleanRule>();
        Validate(rules);
        return rules;
    }

    // ---------------- 外置文件合法域（A6，v0.3.23.0） ----------------
    // 背景：exe 同目录 rules.json 是「用户可审阅/修改」的开放面，但校验
    // 以前只有字段域（F9）——一份被投毒/被改坏的外置文件写
    // {"Root":"%USERPROFILE%","Sub":"","Mode":"Tree"} 就能让提权进程
    // 把整个用户目录当清理目标，F9 的字段校验拦不住（每个字段都合法）。
    // 本层只对外置文件启用：按「有效路径」（Root 变量展开＋Sub 的非
    // 通配前缀段）判合法域，宽域即整条规则拒收并记账；内嵌规则不走
    // 本层（发布流程已审）。拒收清单经 LastExternalRejections 交宿主
    // 写启动日志——不许静默吞规则。

    /// <summary>最近一次外置加载被拒收的规则与理由（宿主启动时读出记账）。</summary>
    public static IReadOnlyList<string> LastExternalRejections { get; private set; } = Array.Empty<string>();

    /// <summary>外置文件允许引用的变量白名单（与内置规则实际在用集合一致）。</summary>
    private static readonly HashSet<string> KnownVars = new(StringComparer.OrdinalIgnoreCase)
    {
        "AppData", "LocalAppData", "ProgramData", "ProgramFiles", "ProgramFiles(x86)",
        "SystemRoot", "SystemDrive", "TEMP", "USERPROFILE", "Steam"
    };

    /// <summary>外置文件允许使用的 Special 白名单：与宿主/引擎实际有
    /// judge 分发的值一致（未知 Special 在宿主侧会落到默认扫描臂，
    /// 语义与作者意图脱钩，故外置文件不许自创）。</summary>
    private static readonly HashSet<string> KnownSpecials = new(StringComparer.OrdinalIgnoreCase)
    {
        "recyclebin", "deliveryopt", "volumecache", "shortcuts", "uninstall-orphans",
        "app-versions", "empty-dirs", "big-logs", "big-dumps", "dell-saremediation",
        "emulator-data", "mobilesync-backup", "ollama-models", "jianying-drafts",
        "wps-cloud-files", "steam-gamerecordings", "gamebar-captures", "amd-relive",
        "bandicam-output", "lol-replays", "lol-highlights", "big-videos",
        "ai-model-storage", "qianwen-report", "bcut-report", "huya-report",
        "foxit-addon-report", "nvidia-applogs-report", "crashreportclient-report",
        "wegame-recordings-report", "wechat-radium-report", "wsl-vhdx-report",
        "docker-vhdx-report", "packagecache-report",
        "discord-clips-report", "eventlogs-report", "patchcache-report",
        "officectr-report", "widgets-report", "ngen-report", "spotify-store-report",
        "kimi-updater-report", "doubao-cache-report", "doubao-hotfix-report",
        "codex-cache-report", "wemeet-recordings-report", "java-installcache-report",
        "diagtrack-report", "uso-logs-report", "capabilityaccess-wal-report", "pointintime-restore-report", "office-filecache-report",
        "sunlogin-logs-report", "iqiyi-report", "jetbrains-logs-report",
        "browsermetrics-report", "chrome-ondemandmodel-report", "edge-ondemandmodel-report", "kuwo-report", "yuanbao-report",
        "qq-group-files-report", "qq-files-report", "qq-msgbackup-report",
        "qq-databases-report", "qq-nt-files-report", "qq-nt-voices-report",
        "qq-nt-emoji-report", "qq-nt-databases-report", "qq-audio-report",
        "wechat-migrate-report", "wechat-backup-report", "offline-videos",
        "stale-downloads", "forgotten-archives", "project-artifacts",
        // v0.3.29.0 规则八件新增三条仅报告（VS 安装包缓存同批升二档
        // 走普通 Targets，其旧 Special 已退役）
        "codex-runtime-report", "lightroom-previews-report", "windows-sandbox-report"
    };

    private static readonly string[] ProfileShellFolders = { "Documents", "Pictures", "Desktop", "Downloads", "Videos", "Music" };

    public static List<CleanRule> ParseExternal(string json, PathSafety safety, out List<string> rejected)
    {
        var rules = Parse(json);
        var kept = FilterExternal(rules, safety, out rejected);
        if (kept.Count == 0 && rules.Count > 0)
            throw new InvalidOperationException("外置规则全部被合法域校验拒收（详见拒收清单）");
        return kept;
    }

    /// <summary>外置合法域过滤：逐条判，坏一条拒一条（不连坐整份文件），
    /// 拒收理由逐条进 rejected。有效路径口径见类注释。</summary>
    public static List<CleanRule> FilterExternal(List<CleanRule> rules, PathSafety safety, out List<string> rejected)
    {
        rejected = new List<string>();
        var forbidden = BuildForbiddenDomains(safety);
        var kept = new List<CleanRule>();
        foreach (var r in rules)
        {
            var why = ExternalViolation(r, safety, forbidden);
            if (why != null) { rejected.Add($"规则 {r.Id}：{why}"); continue; }
            kept.Add(r);
        }
        return kept;
    }

    private static HashSet<string> BuildForbiddenDomains(PathSafety safety)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? p) { if (!string.IsNullOrWhiteSpace(p)) set.Add(PathSafety.Normalize(p)); }
        var profile = safety.GetVar("USERPROFILE");
        Add(profile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            foreach (var f in ProfileShellFolders) Add(profile + "\\" + f);
            Add(profile + "\\AppData");
        }
        Add(safety.GetVar("SystemRoot"));
        Add(safety.GetVar("ProgramFiles"));
        Add(safety.GetVar("ProgramFiles(x86)"));
        Add(safety.GetVar("ProgramData"));
        Add(safety.GetVar("LocalAppData"));
        Add(safety.GetVar("AppData"));
        return set;
    }

    /// <summary>Windows 语义的绝对路径判定（盘符根或 UNC），不随运行平台变。</summary>
    private static bool IsWindowsQualified(string p)
        => (p.Length >= 3 && char.IsLetter(p[0]) && p[1] == ':' && p[2] == '\\')
           || p.StartsWith(@"\\", StringComparison.Ordinal);

    private static string? ExternalViolation(CleanRule r, PathSafety safety, HashSet<string> forbidden)
    {
        if (r.Targets.Count > 64) return $"Targets 过多（{r.Targets.Count}，外置上限 64）";
        if (r.SkipIfProcessRunning.Count > 32) return $"SkipIfProcessRunning 过多（{r.SkipIfProcessRunning.Count}，外置上限 32）";
        if (!string.IsNullOrWhiteSpace(r.Special) && !KnownSpecials.Contains(r.Special))
            return $"Special 不在白名单：{r.Special}";
        foreach (var t in r.Targets)
        {
            // 变量白名单先于展开：环境里恰好存在的变量（如 %OneDrive%）
            // 也不许外置文件引用——引用面只开内置规则在用的这一组。
            // Root 与 Sub 一起查（Sub 段同样会被运行时展开）。
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(t.Root + "\\" + (t.Sub ?? ""), @"%([^%]+)%"))
                if (!KnownVars.Contains(m.Groups[1].Value))
                    return $"Target 引用了白名单外变量 %{m.Groups[1].Value}%";
            // 有效路径 = Root ＋ Sub 的非通配前缀段（通配段之后的路径由
            // 扫描期逐个命中决定，不构成「整域」；Sub 为空或纯通配时
            // 有效路径就是 Root 本身）。整串用与运行时同一个 PathSafety
            // 展开：展开失败（Expand 返回 null）只可能是白名单变量在本机
            // 不可解析（如未装 Steam 时的 %Steam%、服务上下文缺 TEMP）——
            // 运行时对这种规则是整体跳过、本就不会执行，与「宽域」无关，
            // 故保留规则、跳过该目标的域校验（宁按运行时语义，不误杀
            // 出厂规则）；能展开的才判域。绝对性按 Windows 语义判
            // （盘符根/UNC）——Path.IsPathFullyQualified 是平台相关的，
            // 在非 Windows 自测环境里会把 C:\ 判成相对路径。
            var rawEff = t.Root;
            foreach (var seg in (t.Sub ?? "").Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg.Contains('*') || seg.Contains('?')) break;
                rawEff += "\\" + seg;
            }
            var expanded = safety.Expand(rawEff);
            if (expanded == null) continue;
            var eff = PathSafety.Normalize(expanded);
            if (!IsWindowsQualified(eff)) return $"Target.Root 不是绝对路径：{t.Root}";
            // 文件名限定豁免：FilesOnly＋具名 FilePattern 的目标只删有效
            // 路径直属的匹配名文件，不递归、不吞整域——出厂规则里就有
            // 这种正当形态（thumbcache 在 %LocalAppData% 直属删
            // IconCache.db、sys.dumps 在 %SystemRoot% 直属删 MEMORY.DMP），
            // 故整盘根/宽域顶层两道判定对它不适用。FilePattern 为空或
            // 全通配（*、*.*）等于整夹直属全删，不豁免。
            var pat = (t.FilePattern ?? "").Trim();
            bool fileScoped = t.Mode == TargetMode.FilesOnly && pat.Length > 0 && pat != "*" && pat != "*.*";
            if (fileScoped) continue;
            // 整域根判定同样按 Windows 语义（盘符根/UNC 共享根），不靠
            // 平台相关的 GetPathRoot（非 Windows 下对 C:\ 返回空）。
            bool isDriveRoot = (eff.Length == 3 && char.IsLetter(eff[0]) && eff[1] == ':' && eff[2] == '\\')
                || (eff.Length == 2 && char.IsLetter(eff[0]) && eff[1] == ':');
            bool isUncRoot = eff.StartsWith(@"\\", StringComparison.Ordinal)
                && eff[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Length <= 2;
            if (isDriveRoot || isUncRoot)
                return $"有效路径是整盘/共享根：{eff}";
            if (forbidden.Contains(eff))
                return $"有效路径是受保护的宽域顶层（用户目录/系统目录/程序目录等本身）：{eff}";
        }
        return null;
    }

    /// <summary>
    /// 字段合法域校验（F9）：外部 rules.json 与内嵌规则同过一遍。以前只查 ID
    /// 重复——语法合法但数值离谱的文件（档位越界、负年龄、空 Id/Root、KeepNewest
    /// 为负）照样能加载，提权运行的程序等于在执行一份没验过的清单。现在任一
    /// 字段出合法域即抛 InvalidOperationException，宿主（WebState.Init）捕获后
    /// 回落内嵌规则并在启动日志留据。上限按现行 62 条的实际量级留足余量，
    /// 只拦明显损坏/被篡改的值，正常扩规则不受影响。
    /// </summary>
    public static void Validate(List<CleanRule> rules)
    {
        if (rules.Count == 0) throw new InvalidOperationException("规则集为空");
        if (rules.Count > 5000) throw new InvalidOperationException($"规则条数异常：{rules.Count}");
        var dup = rules.GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dup != null) throw new InvalidOperationException($"规则 ID 重复：{dup.Key}");
        foreach (var r in rules)
        {
            if (string.IsNullOrWhiteSpace(r.Id) || r.Id.Length > 128) throw Bad(r, "Id 为空或过长");
            if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 200) throw Bad(r, "Name 为空或过长");
            if (!Enum.IsDefined(r.Tier)) throw Bad(r, $"Tier 越界：{(int)r.Tier}");
            if (r.MinAgeHours < 0 || r.MinAgeHours > 24 * 366) throw Bad(r, $"MinAgeHours 越界：{r.MinAgeHours}");
            if (r.Group.Length > 200 || r.Description.Length > 4000 || r.Cost.Length > 4000 || r.Special.Length > 100)
                throw Bad(r, "文本字段过长");
            // 英文字段（v0.3.9.0）：允许为空（老文件回落中文），但给了就同样过长度域
            if (r.NameEn.Length > 200 || r.GroupEn.Length > 200 || r.DescriptionEn.Length > 4000 || r.CostEn.Length > 4000)
                throw Bad(r, "英文文本字段过长");
            if (r.Targets == null || r.SkipIfProcessRunning == null) throw Bad(r, "Targets/SkipIfProcessRunning 为 null");
            foreach (var proc in r.SkipIfProcessRunning)
                if (string.IsNullOrWhiteSpace(proc) || proc.Length > 260) throw Bad(r, "SkipIfProcessRunning 条目非法");
            foreach (var t in r.Targets)
            {
                if (string.IsNullOrWhiteSpace(t.Root) || t.Root.Length > 1024) throw Bad(r, "Target.Root 为空或过长");
                if (!Enum.IsDefined(t.Mode)) throw Bad(r, $"Target.Mode 越界：{(int)t.Mode}");
                if (t.Sub.Length > 1024 || t.FilePattern.Length > 260) throw Bad(r, "Target.Sub/FilePattern 过长");
                if (t.KeepNewest < 0 || t.KeepNewest > 1000) throw Bad(r, $"KeepNewest 越界：{t.KeepNewest}");
                if (t.KeepNewestDirs < 0 || t.KeepNewestDirs > 1000) throw Bad(r, $"KeepNewestDirs 越界：{t.KeepNewestDirs}");
                if (t.MinAgeHours is < 0 or > 24 * 366) throw Bad(r, $"Target.MinAgeHours 越界：{t.MinAgeHours}");
            }
        }
    }

    private static InvalidOperationException Bad(CleanRule r, string what)
        => new($"规则 {(string.IsNullOrWhiteSpace(r.Id) ? "(无 Id)" : r.Id)} 非法：{what}");
}
