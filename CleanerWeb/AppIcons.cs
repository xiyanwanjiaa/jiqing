using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace CleanerWeb;

/// <summary>
/// 应用品牌图标提取（v0.2.2）：首页应用类卡用对应 App 的真实图标方便识别。
/// 定位顺序：①注册表 App Paths → ②卸载项（DisplayIcon / InstallLocation+exe 名）→
/// ③已知默认安装路径（含一层 * 通配）。命中后 ExtractAssociatedIcon 提图标转 PNG。
/// 全程静默兜底：没装、定位不到、提取抛错一律返回 null，前端改用品牌色字母块；
/// 结果进程内缓存＋数据目录 icons/ 落盘缓存，重复启动直接读盘、不再翻注册表。
/// 本类只读注册表与文件存在性，不写任何东西。
/// </summary>
public static class AppIcons
{
    private sealed record Def(string[] ExeNames, string[] UninstallHints, string[] DefaultPaths);

    private static readonly Dictionary<string, Def> Defs = new()
    {
        ["wechat"] = new(new[] { "Weixin.exe", "WeChat.exe" }, new[] { "微信", "Weixin", "WeChat" },
            new[] { @"%ProgramFiles%\Tencent\Weixin\Weixin.exe", @"%ProgramFiles(x86)%\Tencent\Weixin\Weixin.exe",
                    @"%ProgramFiles%\Tencent\WeChat\WeChat.exe", @"%ProgramFiles(x86)%\Tencent\WeChat\WeChat.exe" }),
        ["qq"] = new(new[] { "QQ.exe" }, new[] { "腾讯QQ", "QQNT" },
            new[] { @"%ProgramFiles%\Tencent\QQNT\QQ.exe", @"%ProgramFiles(x86)%\Tencent\QQNT\QQ.exe",
                    @"%ProgramFiles(x86)%\Tencent\QQ\Bin\QQ.exe", @"%ProgramFiles%\Tencent\QQ\Bin\QQ.exe" }),
        ["cloudmusic"] = new(new[] { "cloudmusic.exe" }, new[] { "网易云音乐" },
            new[] { @"%ProgramFiles(x86)%\NetEase\CloudMusic\cloudmusic.exe", @"%ProgramFiles%\NetEase\CloudMusic\cloudmusic.exe" }),
        ["qqmusic"] = new(new[] { "QQMusic.exe" }, new[] { "QQ音乐" },
            new[] { @"%ProgramFiles(x86)%\Tencent\QQMusic\QQMusic.exe", @"%ProgramFiles%\Tencent\QQMusic\QQMusic.exe" }),
        ["telegram"] = new(new[] { "Telegram.exe" }, new[] { "Telegram" },
            new[] { @"%AppData%\Telegram Desktop\Telegram.exe" }),
        ["whatsapp"] = new(new[] { "WhatsApp.exe" }, new[] { "WhatsApp" }, Array.Empty<string>()),
        ["dingtalk"] = new(new[] { "DingTalk.exe" }, new[] { "钉钉", "DingTalk" },
            new[] { @"%ProgramFiles(x86)%\DingDing\DingTalk.exe", @"%ProgramFiles%\DingDing\DingTalk.exe",
                    @"%LocalAppData%\DingTalk\DingTalk.exe" }),
        ["feishu"] = new(new[] { "Feishu.exe" }, new[] { "飞书", "Feishu" },
            new[] { @"%LocalAppData%\Feishu\Feishu.exe", @"%ProgramFiles%\Feishu\Feishu.exe" }),
        ["wxwork"] = new(new[] { "WXWork.exe" }, new[] { "企业微信", "WXWork" },
            new[] { @"%ProgramFiles(x86)%\WXWork\WXWork.exe", @"%ProgramFiles%\WXWork\WXWork.exe" }),
        ["line"] = new(new[] { "LINE.exe" }, new[] { "LINE" },
            new[] { @"%LocalAppData%\LINE\bin\LINE.exe" }),
        ["chrome"] = new(new[] { "chrome.exe" }, new[] { "Google Chrome" },
            new[] { @"%ProgramFiles%\Google\Chrome\Application\chrome.exe", @"%ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe",
                    @"%LocalAppData%\Google\Chrome\Application\chrome.exe" }),
        ["edge"] = new(new[] { "msedge.exe" }, new[] { "Microsoft Edge" },
            new[] { @"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe", @"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe" }),
        ["firefox"] = new(new[] { "firefox.exe" }, new[] { "Firefox" },
            new[] { @"%ProgramFiles%\Mozilla Firefox\firefox.exe", @"%ProgramFiles(x86)%\Mozilla Firefox\firefox.exe" }),
        ["brave"] = new(new[] { "brave.exe" }, new[] { "Brave" },
            new[] { @"%ProgramFiles%\BraveSoftware\Brave-Browser\Application\brave.exe",
                    @"%LocalAppData%\BraveSoftware\Brave-Browser\Application\brave.exe" }),
        ["vivaldi"] = new(new[] { "vivaldi.exe" }, new[] { "Vivaldi" },
            new[] { @"%LocalAppData%\Vivaldi\Application\vivaldi.exe", @"%ProgramFiles%\Vivaldi\Application\vivaldi.exe" }),
        ["chromium"] = new(new[] { "chromium.exe", "chrome.exe" }, new[] { "Chromium" },
            new[] { @"%LocalAppData%\Chromium\Application\chrome.exe" }),
        ["jianying"] = new(new[] { "JianyingPro.exe" }, new[] { "剪映" },
            new[] { @"%LocalAppData%\JianyingPro\Apps\*\JianyingPro.exe", @"%LocalAppData%\JianyingPro\Apps\JianyingPro.exe" }),
        ["capcut"] = new(new[] { "CapCut.exe" }, new[] { "CapCut" },
            new[] { @"%LocalAppData%\CapCut\Apps\*\CapCut.exe", @"%LocalAppData%\CapCut\Apps\CapCut.exe" }),
        ["vscode"] = new(new[] { "Code.exe" }, new[] { "Visual Studio Code" },
            new[] { @"%LocalAppData%\Programs\Microsoft VS Code\Code.exe", @"%ProgramFiles%\Microsoft VS Code\Code.exe" }),
    };

    private static readonly ConcurrentDictionary<string, string?> Cache = new();

    /// <summary>批量取图标：未知键/取不到都回 Data=null，绝不抛错拖垮桥接。</summary>
    public static List<AppIconDto> GetIcons(IEnumerable<string> keys)
    {
        var result = new List<AppIconDto>();
        foreach (var key in keys.Distinct().Take(40))
            result.Add(new AppIconDto { Key = key, Data = Resolve(key) });
        return result;
    }

    private static string? Resolve(string key)
    {
        if (Cache.TryGetValue(key, out var cached)) return cached;
        string? data = null;
        try { data = ResolveCore(key); } catch { data = null; }
        Cache[key] = data;
        return data;
    }

    /// <summary>落盘图标的出处记录（F23）：提取时把源 exe 路径＋修改时间＋大小记下，
    /// 下次读盘前先对这三样——exe 换了版本（图标多半也换了）就重取，不再永远显旧图。</summary>
    private sealed class IconMeta
    {
        public string Exe { get; set; } = "";
        public long MtimeUtcTicks { get; set; }
        public long Length { get; set; }
    }

    private static string? ResolveCore(string key)
    {
        if (!Defs.TryGetValue(key, out var def)) return null;

        // 落盘缓存优先，但要先验出处（F23，v0.3.8.1）：旧口径落盘后永不失效，
        // 应用换了图标还显旧图。现在：出处记录在且源 exe 还在、修改时间与大小
        // 都没变 → 直接读盘；源 exe 还在但变了 → 就地重取刷新；没有出处记录
        // （老版本落的盘）或源 exe 已不在 → 照旧读盘兜底，定位不到新 exe 不硬来。
        string? cacheFile = null;
        string? metaFile = null;
        string? stalePng = null; // 有落盘但没验过的图：提取不到新图时兜底用
        try
        {
            var dir = Path.Combine(WebState.DataDir, "icons");
            cacheFile = Path.Combine(dir, key + ".png");
            metaFile = Path.Combine(dir, key + ".json");
            if (File.Exists(cacheFile))
            {
                stalePng = "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(cacheFile));
                IconMeta? meta = null;
                try { if (File.Exists(metaFile)) meta = System.Text.Json.JsonSerializer.Deserialize<IconMeta>(File.ReadAllText(metaFile)); }
                catch { meta = null; }
                if (meta != null && File.Exists(meta.Exe))
                {
                    var fi = new FileInfo(meta.Exe);
                    if (fi.LastWriteTimeUtc.Ticks == meta.MtimeUtcTicks && fi.Length == meta.Length)
                        return stalePng; // 出处验过、exe 没变：落盘图可信
                    // exe 变了：往下走提取并刷新落盘
                }
                else if (meta != null)
                    return stalePng; // 源 exe 已消失（应用多半已卸载）：图标只是品牌示意，读盘兜底
                // 无出处记录（老版本落的盘）：往下走一次提取，顺手补记出处；提取不到再用 stalePng 兜底
            }
        }
        catch { stalePng = null; /* 落盘缓存读不了就当没有，走正常定位提取 */ }

        var exe = LocateExe(def) ?? LocateFromRunningProcess(def);
        if (exe == null) return stalePng;

        using var icon = Icon.ExtractAssociatedIcon(exe);
        if (icon == null) return stalePng;
        using var bmp = icon.ToBitmap();
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        var bytes = ms.ToArray();
        if (cacheFile != null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
                File.WriteAllBytes(cacheFile, bytes);
                if (metaFile != null && File.Exists(exe))
                {
                    var fi = new FileInfo(exe);
                    File.WriteAllText(metaFile, System.Text.Json.JsonSerializer.Serialize(
                        new IconMeta { Exe = exe, MtimeUtcTicks = fi.LastWriteTimeUtc.Ticks, Length = fi.Length }));
                }
            }
            catch { /* 落盘失败不影响本次返回 */ }
        }
        return "data:image/png;base64," + Convert.ToBase64String(bytes);
    }

    /// <summary>
    /// 注册表链之后的新一环（v0.2.3）：从**正在运行的进程**的主模块路径定位 exe。
    /// QQ、网易云、Firefox 是已知漏网户——它们的注册表登记或指向启动器、或干脆
    /// 没有，但程序开着的时候进程的主模块路径就是真 exe，不会骗人。进程名与引擎
    /// 规则的 SkipIfProcessRunning 用同一套（Def.ExeNames 去扩展名）。
    /// 读不到主模块（系统进程/权限不足）一律跳过，静默回落字母块。
    /// </summary>
    // ---------------- 文件真图标（v0.2.6，对标 WizTree 的文件行真图标） ----------------
    // 文件行（目录树本级文件/大文件榜/明细行）显示 Windows 里的真图标：dll 是 dll 的
    // 样、cab/zip 是压缩包的样、exe 用它自己的图标。取法分两路：
    //  · 一般扩展名：SHGetFileInfo＋USEFILEATTRIBUTES 拿扩展名关联图标，不需要真文件；
    //  · exe/ico/lnk：ExtractAssociatedIcon 取文件自身图标（每个文件各一份）。
    // 缓存：扩展名一份进程内缓存（种类有限）、自身图标按路径缓存；负结果也缓存，
    // 前端懒加载批量来要，取不到回 null、前端保留通用符号，绝不抛错拖慢树。
    // v0.2.7：源图统一 32px（关联图标走 SHGFI_LARGEICON、自身图标按 32 选帧），
    // 前端放大到 20px 显示仍鲜明；缓存仍是进程内，旧小图不会跨启动残留。

    private static readonly ConcurrentDictionary<string, string?> FileIconCache = new();

    /// <summary>F23（v0.3.8.1）：文件图标缓存上限——旧口径只增不减，长会话浏览
    /// 大量 exe 后（每条一枚 PNG 的 base64 串）内存缓慢膨胀。超过上限时整表
    /// 清空重来（图标随时可重取，代价只是一轮重新提取），不做精细 LRU。</summary>
    private const int FileIconCacheCap = 1024;

    private static void CacheFileIcon(string key, string? data)
    {
        if (FileIconCache.Count >= FileIconCacheCap) FileIconCache.Clear();
        FileIconCache[key] = data;
    }

    /// <summary>批量取文件真图标：items=(前端键, 扩展名, 路径)。未知/失败一律 Data=null。</summary>
    public static List<FileIconDto> GetFileIcons(IEnumerable<(string Key, string Ext, string Path)> items)
    {
        var result = new List<FileIconDto>();
        foreach (var (key, ext, path) in items.Take(80))
        {
            string? data = null;
            try { data = ResolveFileIcon(ext, path); } catch { data = null; }
            result.Add(new FileIconDto { Key = key, Data = data });
        }
        return result;
    }

    /// <summary>批量取文件夹代表图标：items=(前端键, 代表 exe 路径)，取该 exe 自身图标。</summary>
    public static List<FileIconDto> GetFolderIcons(IEnumerable<(string Key, string ExePath)> items)
    {
        var result = new List<FileIconDto>();
        foreach (var (key, exePath) in items.Take(80))
        {
            string? data = null;
            try { data = string.IsNullOrEmpty(exePath) ? null : ResolveOwnIcon(exePath); } catch { data = null; }
            result.Add(new FileIconDto { Key = key, Data = data });
        }
        return result;
    }

    /// <summary>
    /// 批量取目录自身的系统图标（v0.3.8.5，用户拍板）：目录行本体不用线条
    /// 图标了，换资源管理器同款——SHGetFileInfo 按真实路径取（不带
    /// USEFILEATTRIBUTES），普通目录是系统黄色文件夹，下载/图片这类特殊
    /// 目录是它自己的专属图标，与资源管理器里看到的一模一样。与文件图标
    /// 共用同一进程内缓存与上限纪律；真实路径取不到时退通用文件夹图
    /// （黄色文件夹，见 ResolveDirIcon），前端占位同样是黄色文件夹图。
    /// </summary>
    public static List<FileIconDto> GetDirIcons(IEnumerable<(string Key, string Path)> items)
    {
        var result = new List<FileIconDto>();
        foreach (var (key, path) in items.Take(80))
        {
            string? data = null;
            try { data = string.IsNullOrEmpty(path) ? null : ResolveDirIcon(path); } catch { data = null; }
            result.Add(new FileIconDto { Key = key, Data = data });
        }
        return result;
    }

    private static string? ResolveDirIcon(string path)
    {
        var cacheKey = "dir:" + path.ToLowerInvariant();
        if (FileIconCache.TryGetValue(cacheKey, out var cached)) return cached;
        string? data = null;
        try
        {
            if (Directory.Exists(path)) data = ExtractDirIcon(path);
        }
        catch { data = null; }
        // 兜底（v0.3.9.0 图标修复）：真实路径取不到（目录不存在/系统没给图）时
        // 退到「通用文件夹」系统图标——资源管理器同款黄色文件夹，绝不返回
        // null 让前端落回线条占位图（Users 青色线框、Windows 白页压图的病根）。
        if (data == null)
        {
            try { data = ExtractGenericFolderIcon(); } catch { data = null; }
        }
        CacheFileIcon(cacheKey, data);
        return data;
    }

    private static string? _genericFolderIcon;
    private static bool _genericFolderTried;

    /// <summary>通用文件夹图标：USEFILEATTRIBUTES＋假目录名向系统要默认
    /// 文件夹图（黄色文件夹），进程内只取一次。</summary>
    private static string? ExtractGenericFolderIcon()
    {
        if (_genericFolderTried) return _genericFolderIcon;
        _genericFolderTried = true;
        var info = new SHFILEINFO();
        var hr = SHGetFileInfo("folder", 0x10 /* FILE_ATTRIBUTE_DIRECTORY */, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
            SHGFI_ICON | SHGFI_LARGEICON | SHGFI_USEFILEATTRIBUTES);
        if (hr == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;
        using var borrowed = Icon.FromHandle(info.hIcon);
        using var owned = (Icon)borrowed.Clone();
        DestroyIcon(info.hIcon);
        _genericFolderIcon = IconToPng(owned);
        return _genericFolderIcon;
    }

    private static string? ExtractDirIcon(string path)
    {
        var info = new SHFILEINFO();
        var hr = SHGetFileInfo(path, 0x10 /* FILE_ATTRIBUTE_DIRECTORY */, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
            SHGFI_ICON | SHGFI_LARGEICON);
        if (hr == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;
        // FromHandle 不拥有句柄：先克隆一份自有图标，再销毁系统句柄
        using var borrowed = Icon.FromHandle(info.hIcon);
        using var owned = (Icon)borrowed.Clone();
        DestroyIcon(info.hIcon);
        return IconToPng(owned);
    }

    private static string? ResolveFileIcon(string ext, string path)
    {
        ext = (ext ?? "").ToLowerInvariant();
        // exe/ico/lnk 的图标是文件自己的，按路径取；其余按扩展名取关联图标
        if (ext is ".exe" or ".ico" or ".lnk")
            return string.IsNullOrEmpty(path) ? null : ResolveOwnIcon(path);
        var cacheKey = "ext:" + ext;
        if (FileIconCache.TryGetValue(cacheKey, out var cached)) return cached;
        string? data = null;
        try { data = ExtractAssocIconByExt(ext); } catch { data = null; }
        CacheFileIcon(cacheKey, data);
        return data;
    }

    private static string? ResolveOwnIcon(string path)
    {
        var cacheKey = "own:" + path.ToLowerInvariant();
        if (FileIconCache.TryGetValue(cacheKey, out var cached)) return cached;
        string? data = null;
        try
        {
            if (File.Exists(path))
            {
                using var icon = Icon.ExtractAssociatedIcon(path);
                if (icon != null) data = IconToPng(icon);
            }
        }
        catch { data = null; }
        CacheFileIcon(cacheKey, data);
        return data;
    }

    private static string? ExtractAssocIconByExt(string ext)
    {
        var dummy = ext.Length > 0 ? "file" + ext : "file";
        var info = new SHFILEINFO();
        // v0.2.7：取大图标（SHGFI_LARGEICON，32px 源图）——前端显示放大到 20px 后，
        // 16px 小图源会被拉糊；大图源缩放显示才鲜明（对标 WizTree 的图标观感）。
        var hr = SHGetFileInfo(dummy, 0x80 /* FILE_ATTRIBUTE_NORMAL */, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
            SHGFI_ICON | SHGFI_LARGEICON | SHGFI_USEFILEATTRIBUTES);
        if (hr == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;
        // FromHandle 不拥有句柄：先克隆一份自有图标，再销毁系统句柄
        using var borrowed = Icon.FromHandle(info.hIcon);
        using var owned = (Icon)borrowed.Clone();
        DestroyIcon(info.hIcon);
        return IconToPng(owned);
    }

    private static string IconToPng(Icon icon)
    {
        // v0.2.7：统一取 32×32 帧出图——ExtractAssociatedIcon 的默认帧尺寸不保证，
        // 显式按 32 选帧，前端 20px 显示时是「大图缩小」而非「小图放大」，不糊。
        using var big = new Icon(icon, new Size(32, 32));
        using var bmp = big.ToBitmap();
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    private const uint SHGFI_ICON = 0x100;
    private const uint SHGFI_LARGEICON = 0x0;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x10;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static string? LocateFromRunningProcess(Def def)
    {
        foreach (var exeName in def.ExeNames)
        {
            var stem = Path.GetFileNameWithoutExtension(exeName);
            try
            {
                foreach (var p in Process.GetProcessesByName(stem))
                {
                    try
                    {
                        var file = p.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(file) && File.Exists(file)) return file;
                    }
                    catch { /* 主模块读不到就跳过这个进程 */ }
                    finally { p.Dispose(); }
                }
            }
            catch { }
        }
        return null;
    }

    private static string? LocateExe(Def def)
    {
        // ① App Paths（HKLM/HKCU）：浏览器与主流应用都会登记，最可靠。
        foreach (var exeName in def.ExeNames)
        {
            foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                try
                {
                    using var k = hive.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
                    var v = k?.GetValue("") as string;
                    if (!string.IsNullOrWhiteSpace(v))
                    {
                        var p = Environment.ExpandEnvironmentVariables(v.Trim().Trim('"'));
                        if (File.Exists(p)) return p;
                    }
                }
                catch { }
            }
        }
        // ② 卸载项：DisplayName 命中提示词后，优先用 DisplayIcon 指向的文件，
        //    否则 InstallLocation 拼 exe 名。64/32 位视图都看。
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view)
                    .OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (baseKey == null) continue;
                foreach (var subName in baseKey.GetSubKeyNames())
                {
                    using var sub = baseKey.OpenSubKey(subName);
                    var display = sub?.GetValue("DisplayName") as string;
                    if (display == null) continue;
                    if (!def.UninstallHints.Any(h => display.Contains(h, StringComparison.OrdinalIgnoreCase))) continue;
                    var iconPath = (sub!.GetValue("DisplayIcon") as string)?.Trim().Trim('"');
                    if (!string.IsNullOrEmpty(iconPath))
                    {
                        // DisplayIcon 形如 C:\...\app.exe,0 —— 去掉尾部的 ,索引
                        var comma = iconPath.LastIndexOf(',');
                        if (comma > 0 && int.TryParse(iconPath[(comma + 1)..], out _)) iconPath = iconPath[..comma];
                        iconPath = Environment.ExpandEnvironmentVariables(iconPath);
                        if (File.Exists(iconPath) && iconPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return iconPath;
                    }
                    var loc = sub.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrWhiteSpace(loc))
                    {
                        foreach (var exeName in def.ExeNames)
                        {
                            var p = Path.Combine(Environment.ExpandEnvironmentVariables(loc.Trim().Trim('"')), exeName);
                            if (File.Exists(p)) return p;
                        }
                    }
                }
            }
            catch { }
        }
        // ③ 已知默认路径（支持一层 * 通配段，如剪映的版本子目录）。
        foreach (var raw in def.DefaultPaths)
        {
            var p = Environment.ExpandEnvironmentVariables(raw);
            if (!p.Contains('*'))
            {
                if (File.Exists(p)) return p;
                continue;
            }
            var parts = p.Split('\\');
            var starAt = Array.FindIndex(parts, s => s.Contains('*'));
            if (starAt < 0) continue;
            var baseDir = string.Join("\\", parts.Take(starAt));
            var fileName = parts[^1];
            try
            {
                if (!Directory.Exists(baseDir)) continue;
                var hit = Directory.EnumerateFiles(baseDir, fileName, SearchOption.AllDirectories).FirstOrDefault();
                if (hit != null) return hit;
            }
            catch { }
        }
        return null;
    }
}
