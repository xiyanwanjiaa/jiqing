using System.Text.RegularExpressions;

namespace CleanerEngine;

/// <summary>
/// 空间分析的「目标选择」纯逻辑（v0.3.7.6）：默认盘选定、目标合法性校验、
/// 盘符清单兜底。全部是无 IO 的纯函数（存在性检查可注入），宿主（下拉数据、
/// 分析入口）与自测共用同一份判定，不许两边各写一套。
///
/// 立这个文件的原因（真机回归定案）：v0.3.7.3/.4 把进页流程改成异步激活后，
/// 盘符填充被塞进可被超时/代际校验丢弃的异步续体——慢机上 drives.list
/// 迟到或失败，下拉就永远空着，用户点开始分析把空串喂给引擎，原始英文
/// 异常直接弹到脸上。自此口径：默认目标由纯逻辑在任何一环都能算出，
/// 空目标在入口就被中文拦下，绝不许流进引擎深处炸出框架原文。
/// </summary>
public static class AnalysisTarget
{
    /// <summary>一个可选盘（逻辑盘符根，如 "C:\\"）＋是否系统盘。</summary>
    public sealed record DriveChoice(string Name, bool IsSystem);

    /// <summary>目标校验结论：Ok 时 Normalized 是规范化后的目标；不 Ok 时 Error 是可直接示人的人话。</summary>
    public sealed record Verdict(bool Ok, string Normalized, string Error);

    public const string EmptyTargetError = "还没有选要分析的位置：先选一个盘或文件夹，再点开始分析。";
    public const string NotRootedError = "这个位置不能作为分析起点：请选择一个盘符（如 C:\\）或一个文件夹。";
    public const string MissingTargetError = "找不到这个位置：盘可能还没就绪，或者文件夹已经不存在了，换一个再试。";

    /// <summary>
    /// 从盘清单里挑默认选中项：上次/已有结果的目标优先，其次系统盘，
    /// 再其次第一项；清单为空返回 null（兜底在 EnsureDefaultDrive）。
    /// </summary>
    public static string? PickDefaultDrive(IReadOnlyList<DriveChoice> drives, string? preferred)
    {
        if (drives == null || drives.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            var hit = drives.FirstOrDefault(d => string.Equals(d.Name, preferred, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit.Name;
        }
        var sys = drives.FirstOrDefault(d => d.IsSystem);
        if (sys != null) return sys.Name;
        return drives[0].Name;
    }

    /// <summary>
    /// 保证「任何情况下都有一个默认目标」：清单能挑就挑，挑不出（清单为空——
    /// 异步枚举迟到/失败时的兜底情形）就用系统盘根。systemRoot 可传
    /// "C:" 或 "C:\\"，内部统一成根目录形。
    /// </summary>
    public static string EnsureDefaultDrive(IReadOnlyList<DriveChoice> drives, string? preferred, string? systemRoot)
    {
        var picked = PickDefaultDrive(drives, preferred);
        if (picked != null) return picked;
        var root = string.IsNullOrWhiteSpace(systemRoot) ? @"C:\" : systemRoot.Trim();
        if (root.Length == 2 && root[1] == ':') root += "\\";
        return root;
    }

    /// <summary>
    /// Windows 语义的 rooted 判定（纯字符串）：Normalize 之后的形态只有
    /// 「X:\…」盘符根、「\\…」UNC、或相对段串三种。不用 Path.IsPathRooted——
    /// 那是宿主 OS 语义，在非 Windows 上跑自测会把 "C:\" 判成相对路径，
    /// 与 PathSafety 全套手写 Windows 语义的口径不一致。
    /// </summary>
    private static bool IsRootedWindows(string norm)
        => norm.StartsWith(@"\\", StringComparison.Ordinal)
           || (norm.Length >= 3 && norm[1] == ':' && norm[2] == '\\');

    /// <summary>
    /// 分析目标入口校验：空 → 未 rooted → 不存在，三段人话错误。
    /// exists 可注入（自测用）；不传则用 Directory.Exists 实测。
    /// 注意 "C:" 这类盘符简写是合法目标（DriveInfo/Directory 都认），
    /// Normalize 会把它补成 "C:\"。
    /// </summary>
    public static Verdict Validate(string? target, Func<string, bool>? exists = null)
    {
        if (string.IsNullOrWhiteSpace(target)) return new Verdict(false, "", EmptyTargetError);
        var norm = PathSafety.Normalize(target);
        if (norm.Length == 0 || !IsRootedWindows(norm)) return new Verdict(false, "", NotRootedError);
        exists ??= static p => Directory.Exists(p);
        bool there;
        try { there = exists(norm); } catch { there = false; }
        if (!there) return new Verdict(false, "", MissingTargetError);
        return new Verdict(true, norm, "");
    }
}

/// <summary>
/// 错误文案人话守卫（v0.3.7.6 全局纪律）：任何要弹给用户的错误文案必须是
/// 中文人话；框架原始异常文本（英文＋参数名＋类型名那一类）只许进日志。
/// 判定口径：文案含中文且不含「原始异常特征串」才可直接示人；否则换成
/// 按异常类型挑的人话兜底。宿主所有错误出口（桥接回复、卡片错误态、
/// 报告与提示文案的异常拼串）统一过这一关，自测钉死特征串清单。
/// </summary>
public static class HumanError
{
    public const string GenericFallback = "操作失败，详情已记入日志。";

    // 原始异常特征串：命中任一即判「不是人话」。含框架异常的典型碎片——
    // 参数名标注、英文系动词句式、类型/命名空间名、十六进制错误码等。
    private static readonly string[] RawFeatures =
    {
        "Parameter '", "Parameter \"", "must be", "Must be",
        "Exception", "System.", "Microsoft.", "mscorlib", "netcore",
        "HRESULT", "Stack trace", "stack trace", "Object reference",
        "was not", "Was not", "cannot be", "Cannot be",
        "could not", "Could not", "failed to", "Failed to",
        "Unable to", "unable to", "Invalid ", "invalid ",
        "driveName", "Win32Exception", "UnauthorizedAccess",
        "ArgumentException", "IOException", "NullReference",
    };

    private static readonly Regex HexCode = new(@"0x[0-9A-Fa-f]{4,}", RegexOptions.Compiled);
    private static readonly Regex Cjk = new(@"[\u4e00-\u9fff]", RegexOptions.Compiled);

    /// <summary>文案是否疑似框架原始异常文本（英文原文）。</summary>
    public static bool LooksRaw(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text!;
        foreach (var f in RawFeatures)
            if (s.Contains(f, StringComparison.Ordinal)) return true;
        if (HexCode.IsMatch(s)) return true;
        // 整段没有一个中文字、又全是英文句子的，按原文处理（兜住没列进
        // 特征表的英文异常，如 "Drive name must be a root directory..."）。
        if (!Cjk.IsMatch(s) && s.Count(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z') >= 12) return true;
        return false;
    }

    /// <summary>文案可否直接示人：非空、含中文、且不带原始异常特征。</summary>
    public static bool IsDisplayable(string? text)
        => !string.IsNullOrWhiteSpace(text) && Cjk.IsMatch(text!) && !LooksRaw(text);

    /// <summary>原文可示人就用原文，否则用兜底人话。</summary>
    public static string Sanitize(string? raw, string fallback = GenericFallback)
        => IsDisplayable(raw) ? raw!.Trim() : fallback;

    /// <summary>
    /// 异常 → 示人文案：异常自带消息可示人（本程序自抛的中文错误）就用它；
    /// 否则按异常类型给人话兜底，原文由调用方落日志。
    /// </summary>
    public static string ForException(Exception ex, string fallback = GenericFallback)
    {
        if (ex == null) return fallback;
        if (IsDisplayable(ex.Message)) return ex.Message.Trim();
        return ex switch
        {
            UnauthorizedAccessException => "权限不够：这个操作需要管理员权限，或者文件正被别的程序占用。",
            OperationCanceledException => "已取消。",
            ArgumentException => "这个位置或选项不合法，换一个再试。",
            IOException => "读写磁盘时出错：盘可能还没就绪，或文件正被占用，稍后再试。",
            InvalidOperationException => fallback,
            _ => fallback,
        };
    }

    /// <summary>
    /// 「前缀：{异常消息}」型拼串的守卫版：消息可示人就拼上，
    /// 否则只留前缀＋日志提示，绝不把原文拼进用户可见文案。
    /// </summary>
    public static string Wrap(string prefix, Exception ex)
        => IsDisplayable(ex?.Message) ? $"{prefix}：{ex!.Message.Trim()}" : $"{prefix}（详情已记入日志）";
}
