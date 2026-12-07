namespace CleanerWeb;

/// <summary>
/// 界面语言（v0.3.9.0 双语）：全进程一份当前语言，宿主所有用户可见文案
/// 经 T() 取词。语言存设置（AppSettings.Language："zh" / "en"，空/未知
/// 一律按 zh——老用户升级零感知）；WebState.Init 读入、保存时同步刷新。
/// 规则文案走规则自带的英文字段（Pick），英文缺失时回落中文，绝不空白上屏。
/// 日志（StartupLog、History 的 Summary 等留痕文本）不走这里——留痕按
/// 中文原样，界面文案才双语。
/// </summary>
public static class Loc
{
    public static bool En { get; private set; }

    public static void Set(string? language) => En = language == "en";

    /// <summary>当前语言代码（下发前端用）。</summary>
    public static string Code => En ? "en" : "zh";

    /// <summary>双语取词：英文模式取 en，其余取 zh。</summary>
    public static string T(string zh, string en) => En ? en : zh;

    /// <summary>规则字段取词：英文模式且英文字段非空才用英文，否则回落中文。</summary>
    public static string Pick(string zh, string en)
        => En && !string.IsNullOrWhiteSpace(en) ? en : zh;

    private static readonly Dictionary<string, string> FileTypeNames = new()
    {
        ["可执行文件"] = "Executable", ["动态链接库"] = "DLL", ["系统驱动"] = "System driver",
        ["安装包"] = "Installer", ["压缩文件"] = "Archive", ["光盘映像"] = "Disc image",
        ["视频文件"] = "Video", ["音频文件"] = "Audio", ["图片文件"] = "Image",
        ["PDF 文档"] = "PDF document", ["Word 文档"] = "Word document", ["Excel 文档"] = "Excel document",
        ["文本文件"] = "Text file", ["日志文件"] = "Log file", ["JSON 数据"] = "JSON data",
        ["数据文件"] = "Data file", ["临时文件"] = "Temp file", ["缓存文件"] = "Cache file",
        ["数据库文件"] = "Database file", ["虚拟磁盘"] = "Virtual disk",
        ["无扩展名"] = "No extension", ["其他文件"] = "Other",
    };

    /// <summary>引擎文件类型名（中文定值）的英文映射：英文模式译出，其余原样。</summary>
    public static string FileTypeName(string zhTypeName)
        => En && FileTypeNames.TryGetValue(zhTypeName, out var en) ? en : zhTypeName;
}
