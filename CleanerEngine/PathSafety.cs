using System.Text.RegularExpressions;

namespace CleanerEngine;

/// <summary>
/// 路径展开与安全校验：环境变量展开 → 规范化 → 根包含校验 → 黑名单拦截。
/// 环境变量来源可注入，便于离线单测。
/// </summary>
public sealed class PathSafety
{
    private readonly IReadOnlyDictionary<string, string> _env;

    public PathSafety(IReadOnlyDictionary<string, string>? env = null)
    {
        if (env != null) { _env = env; return; }
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            d[(string)e.Key] = (string)e.Value!;
        // 常用变量兜底（服务/提权上下文里可能缺失）
        if (!d.ContainsKey("SystemRoot")) d["SystemRoot"] = @"C:\Windows";
        if (!d.ContainsKey("SystemDrive")) d["SystemDrive"] = "C:";
        if (!d.ContainsKey("ProgramData")) d["ProgramData"] = @"C:\ProgramData";
        if (!d.ContainsKey("ProgramFiles")) d["ProgramFiles"] = @"C:\Program Files";
        if (!d.ContainsKey("ProgramFiles(x86)")) d["ProgramFiles(x86)"] = @"C:\Program Files (x86)";
        // Steam 安装目录伪变量（v0.3.4.5）：Steam 装在哪儿只有注册表知道
        // （HKCU\Software\Valve\Steam 的 SteamPath），规则数据用 %Steam% 引用。
        // 读不到（未装 Steam）就不注入——引用它的规则按未知变量整体跳过
        // （Expand 返回 null 的既有语义），宁漏勿错，绝不猜默认安装路径。
        var steam = TryReadSteamPath();
        if (steam != null) d["Steam"] = steam;
        _env = d;
    }

    /// <summary>读注册表定位 Steam 安装目录；非 Windows/未装/读失败一律 null。</summary>
    private static string? TryReadSteamPath()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using (var cu = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                if (cu?.GetValue("SteamPath") is string s && !string.IsNullOrWhiteSpace(s)) return s;
            using (var lm = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam"))
                if (lm?.GetValue("InstallPath") is string s2 && !string.IsNullOrWhiteSpace(s2)) return s2;
            using (var lm2 = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam"))
                if (lm2?.GetValue("InstallPath") is string s3 && !string.IsNullOrWhiteSpace(s3)) return s3;
        }
        catch { }
        return null;
    }

    public string? GetVar(string name) => _env.TryGetValue(name, out var v) ? v : null;

    private static readonly Regex VarPattern = new(@"%([^%]+)%", RegexOptions.Compiled);

    /// <summary>展开 %VAR%；未知变量返回 null（整条规则跳过并记日志，宁漏勿错）。</summary>
    public string? Expand(string path)
    {
        string? failure = null;
        var result = VarPattern.Replace(path, m =>
        {
            if (_env.TryGetValue(m.Groups[1].Value, out var v)) return v;
            failure = m.Groups[1].Value;
            return m.Value;
        });
        if (failure != null) return null;
        // IO 路径统一为当前系统原生分隔符（Windows 上即反斜杠，无变化）
        if (Path.DirectorySeparatorChar != '\\') result = result.Replace('\\', Path.DirectorySeparatorChar);
        return result;
    }

    /// <summary>规范化：统一分隔符、折叠 . 与 ..、去尾分隔符（根除外）、盘符大写。</summary>
    public static string Normalize(string path)
    {
        var p = path.Replace('/', '\\').Trim();
        var parts = new List<string>();
        string prefix = "";
        var rest = p;
        if (rest.StartsWith(@"\\")) { prefix = @"\\"; rest = rest[2..]; }
        else if (rest.Length >= 2 && rest[1] == ':') { prefix = char.ToUpperInvariant(rest[0]) + ":"; rest = rest[2..].TrimStart('\\'); prefix += "\\"; }
        foreach (var rawSeg in rest.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawSeg == ".") continue;
            if (rawSeg == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            // Windows 语义（F2）：Win32 打开路径时会剥掉每段尾随的点与空格，
            // 比较层必须先按同一语义规范化——否则 "System32."、"MicroMsg.db."、
            // "pagefile.sys " 这类写法能绕过字符串黑名单，却仍被系统解析到真身。
            // 剥尾分两段：先只剥空格判一次导航段（".. " 按 ".." 处理——系统口径
            // 若有分歧，安全侧宁可多折一层），再剥点+空格判第二次（".. ." 同理）；
            // 直接 TrimEnd('.', ' ') 会把 ".." 本身剥成空段，导航语义全灭。
            var seg = rawSeg.TrimEnd(' ');
            if (seg == ".") continue;
            if (seg == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            seg = seg.TrimEnd('.', ' ');
            if (seg.Length == 0 || seg == ".") continue; // 纯点/纯空格段等价于 "."（"..." 同理）
            if (seg == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(seg);
        }
        return prefix + string.Join("\\", parts);
    }

    /// <summary>child 是否位于 root 之内（含相等）。大小写不敏感。</summary>
    public static bool IsWithin(string child, string root)
    {
        var c = Normalize(child); var r = Normalize(root);
        if (c.Equals(r, StringComparison.OrdinalIgnoreCase)) return true;
        return c.StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

    // ---------------- 黑名单（硬编码，规则无权覆盖） ----------------

    /// <summary>
    /// 按系统根目录生成绝对路径前缀黑名单（F3）：以前写死 C 盘，Windows 装在
    /// 非 C 盘的机器上前缀保护整体落空。现按 %SystemRoot% 动态生成（其所在盘
    /// 决定 System Volume Information / $Recycle.Bin 的盘符），C 盘结果与旧表逐字一致。
    /// </summary>
    public static string[] BuildBlacklistPrefixes(string? systemRoot)
    {
        var root = string.IsNullOrWhiteSpace(systemRoot) ? @"C:\Windows" : Normalize(systemRoot);
        var drive = root.Length >= 2 && root[1] == ':' ? root[..2] : "C:";
        return new[]
        {
            root + @"\WinSxS",
            root + @"\System32",
            root + @"\SysWOW64",
            root + @"\System32\DriverStore",
            drive + @"\System Volume Information",
            drive + @"\$Recycle.Bin", // 回收站只走 G1 系统接口，不许文件规则直碰
        };
    }

    /// <summary>绝对路径前缀黑名单（规范化后比较），按本机 %SystemRoot% 生成。</summary>
    public static readonly string[] BlacklistPrefixes =
        BuildBlacklistPrefixes(Environment.GetEnvironmentVariable("SystemRoot"));

    /// <summary>
    /// 绝对路径文件黑名单（规范化后逐字比较）：单个文件就是某软件的配置本体，
    /// 任何规则/AI 都不许碰。不能按文件名拦——settings.db 这种名字满地都是，
    /// 只有这个确切路径是罗技 G HUB 的配置本体（DPI 档位、宏、灯效全在里面，
    /// 多源互证，见 ghub-cache-research.md）。LocalAppData 取不到时返回空表
    /// （宁可少拦一个文件，也不许拼错路径误拦）。
    /// </summary>
    public static string[] BuildBlacklistFiles(string? localAppData)
    {
        if (string.IsNullOrWhiteSpace(localAppData)) return Array.Empty<string>();
        return new[] { Normalize(localAppData.TrimEnd('\\') + @"\LGHUB\settings.db") };
    }

    /// <summary>绝对路径文件黑名单，按本机 %LocalAppData% 生成。</summary>
    public static readonly string[] BlacklistFiles =
        BuildBlacklistFiles(Environment.GetEnvironmentVariable("LocalAppData"));

    /// <summary>文件名黑名单（浏览器资产等），任何目录下命中即拦。</summary>
    public static readonly string[] BlacklistFileNames =
    {
        "pagefile.sys", "swapfile.sys", "hiberfil.sys",
        "Login Data", "Login Data For Account", "Bookmarks", "Web Data",
        "logins.json", "key4.db", "cert9.db", "SignedInAccounts.json",
        // 聊天数据库（微信经典版 MicroMsg/ChatMsg、QQ 经典版 Msg3.0 系）：删了等于删聊天记录，
        // 与浏览器资产同级硬保护；微信/QQ 专项规则本身也从不指向 Msg/db_storage 目录，双保险。
        "MicroMsg.db", "ChatMsg.db", "Msg3.0.db", "Msg3.0index.db",
    };

    /// <summary>路径中任一段命中即拦的目录名（杀软/备份工作目录等特征）。</summary>
    public static readonly string[] BlacklistSegments =
    {
        "DriverStore",
    };

    /// <summary>
    /// 路径片段硬保护（规范化后按连续段序列匹配，v0.3.4.5）：有些目录名字
    /// 长得像缓存、实为用户数据本体，靠单段名拦不住、靠全路径又随版本漂移，
    /// 只能按「段序列」钉死——
    /// office6\backup 是 WPS 的文档自动备份本体（winapp2 竟把它列成可清，
    /// 见 rules-hunting-2026-12-06 C 组）；OfflineCache 是优酷等客户端的
    /// 离线下载目录（名字带 Cache，装的是下载好的视频本体）。
    /// 命中即拦、规则无权覆盖；拦的方向永远是少清，不会误伤数据。
    /// </summary>
    public static readonly string[] BlacklistPathFragments =
    {
        @"office6\backup",
        "OfflineCache",
    };

    public static bool IsBlacklisted(string path, out string reason)
    {
        var p = Normalize(path);
        // F2 残口（A5，v0.3.23.0）：8.3 短名先展开再比——纯字符串口径下
        // C:\WINDOW~1、C:\Windows\System~1 这类短名形态不命中 System32 等
        // 前缀，Win32 打开时却解析到真身。展开后按长名再过一遍同一套
        // 校验；路径含短名却展开不了（不存在/非 Windows/API 失败）按
        // fail-closed 拦下：查不清来历的路径不许蒙混过关。
        var expanded = ExpandShortName(p);
        if (expanded == null)
        {
            reason = "路径含 8.3 短名且无法展开核实，按黑名单拦截";
            return true;
        }
        if (CheckBlacklistNormalized(p, out reason)) return true;
        if (!expanded.Equals(p, StringComparison.OrdinalIgnoreCase)
            && CheckBlacklistNormalized(expanded, out reason))
        {
            reason += "（8.3 短名展开后命中）";
            return true;
        }
        reason = "";
        return false;
    }

    private static bool CheckBlacklistNormalized(string p, out string reason)
    {
        foreach (var pre in BlacklistPrefixes)
            if (IsWithin(p, pre)) { reason = $"命中黑名单目录 {pre}"; return true; }
        var segs = p.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segs)
            foreach (var bs in BlacklistSegments)
                if (seg.Equals(bs, StringComparison.OrdinalIgnoreCase)) { reason = $"命中黑名单目录段 {bs}"; return true; }
        foreach (var frag in BlacklistPathFragments)
        {
            var f = Normalize(frag);
            if (p.Contains("\\" + f + "\\", StringComparison.OrdinalIgnoreCase)
                || p.EndsWith("\\" + f, StringComparison.OrdinalIgnoreCase))
            { reason = $"命中硬保护目录 {frag}（用户数据本体）"; return true; }
        }
        var name = segs.Length > 0 ? segs[^1] : "";
        foreach (var fn in BlacklistFileNames)
            if (name.Equals(fn, StringComparison.OrdinalIgnoreCase)) { reason = $"命中黑名单文件 {fn}"; return true; }
        foreach (var bf in BlacklistFiles)
            if (p.Equals(bf, StringComparison.OrdinalIgnoreCase)) { reason = $"命中硬保护文件 {bf}（软件配置本体）"; return true; }
        reason = "";
        return false;
    }

    // ---------------- 最终路径解析（F1：junction/短名复检） ----------------

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr template);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(IntPtr h, System.Text.StringBuilder buf, uint len, uint flags);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    /// <summary>8.3 短名签名：任一段含「~＋数字」（如 ~1、~2）。</summary>
    private static bool HasShortNameSignature(string path)
    {
        for (int i = 0; i + 1 < path.Length; i++)
            if (path[i] == '~' && char.IsDigit(path[i + 1])) return true;
        return false;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetLongPathName(string shortPath, System.Text.StringBuilder longPath, uint bufferLength);

    /// <summary>展开路径中的 8.3 短名（A5）：短名的签名是段内「~＋数字」
    /// （PROGRA~1/WINDOW~1 一类）；没有这个签名的路径——包括
    /// $Windows.~BT 这种名字里带 ~ 的真长名——原样返回（热路径零成本）。
    /// 有签名时调 GetLongPathName 取长名再 Normalize。展开失败（非
    /// Windows／路径不存在／API 失败）返回 null——短名形态恰好是
    /// 「字符串看着人畜无害、系统却解析到别处」的一类，查不清就来历
    /// 不明，调用方按 fail-closed 处理。</summary>
    public static string? ExpandShortName(string path)
    {
        if (!HasShortNameSignature(path)) return path;
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var sb = new System.Text.StringBuilder(512);
            uint n = GetLongPathName(path, sb, (uint)sb.Capacity);
            if (n == 0) return null;
            if (n > sb.Capacity)
            {
                sb.Capacity = (int)n;
                n = GetLongPathName(path, sb, (uint)sb.Capacity);
                if (n == 0 || n > sb.Capacity) return null;
            }
            return Normalize(sb.ToString());
        }
        catch { return null; }
    }

    /// <summary>
    /// 取路径的最终形态：解析掉沿途全部 junction/符号链接与 8.3 短名，得到
    /// Win32 实际会打开的那个位置（再过 Normalize）。仅 Windows；非 Windows、
    /// 路径不存在或句柄打不开时返回 null——调用方按「解析不了就保守跳过」处理，
    /// 绝不拿字符串路径蒙混过关（F1）。
    /// </summary>
    public static string? GetFinalPath(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000; // 打开目录句柄必需
        const uint OPEN_EXISTING = 3;
        var h = CreateFile(path, 0, 0x1 | 0x2, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) return null;
        try
        {
            var sb = new System.Text.StringBuilder(512);
            uint n = GetFinalPathNameByHandle(h, sb, (uint)sb.Capacity, 0); // FILE_NAME_NORMALIZED | VOLUME_NAME_DOS
            if (n == 0) return null;
            if (n > sb.Capacity)
            {
                sb.Capacity = (int)n;
                n = GetFinalPathNameByHandle(h, sb, (uint)sb.Capacity, 0);
                if (n == 0 || n > sb.Capacity) return null;
            }
            var s = sb.ToString();
            if (s.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) s = @"\\" + s[8..];
            else if (s.StartsWith(@"\\?\", StringComparison.Ordinal)) s = s[4..];
            return Normalize(s);
        }
        catch { return null; }
        finally { CloseHandle(h); }
    }
}
