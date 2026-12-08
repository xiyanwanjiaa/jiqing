using System.Text;
using System.Text.RegularExpressions;

namespace CleanerEngine;

/// <summary>
/// 浏览器 File System / OPFS「无名占用」身份识别（v0.3.16.0，纯函数层）：
/// 网页应用经 File System API / OPFS 在浏览器配置目录里落的大文件没有
/// 文件名、没有扩展名，空间分析里只剩一串编号路径，用户无从判断是什么。
/// 本类只做三件只读的事：①路径模式识别（定位浏览器/配置/编号段）；
/// ②文件头 magic bytes 格式识别（ZIP 额外解析首个本地文件头，给出包内
/// 首个文件名——导出包、离线包的真身往往就写在这一行）；③从 Origins
/// 归属库字节里提取明文站点地址（LevelDB 里域名是明文存的）。
/// 不做任何删除判定：这一带混着网盘暂存、在线文档工程等网页应用的用户
/// 文件，产品口径是只报告＋身份卡＋指路浏览器内按站点清理，永不给删除
/// 入口（宿主与前端共同守这条线）。
/// </summary>
public static class BrowserFileId
{
    /// <summary>路径命中信息：浏览器名、配置名（Default/Profile 1 等）、
    /// File System 根（到 ...\File System 为止）、编号段与余下相对尾。</summary>
    public sealed record Match(string Browser, string Profile, string FileSystemRoot, string Bucket, string Tail);

    /// <summary>
    /// 路径模式：...\&lt;浏览器&gt;\User Data\&lt;配置&gt;\File System\&lt;编号&gt;\...
    /// 只认 User Data 直属配置下的 File System 段，避免误伤别处同名目录。
    /// </summary>
    public static Match? MatchPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var segs = path.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 3; i < segs.Length; i++)
        {
            if (!string.Equals(segs[i], "File System", StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals(segs[i - 2], "User Data", StringComparison.OrdinalIgnoreCase)) continue;
            string profile = segs[i - 1];
            string browser = BrowserNameOf(segs[i - 3]);
            // segs[0] 是盘符（C:），Join 后即 C:\Users\... 形态，无需补根。
            string root = string.Join("\\", segs.Take(i + 1));
            string bucket = i + 1 < segs.Length ? segs[i + 1] : "";
            string tail = i + 2 < segs.Length ? string.Join("\\", segs.Skip(i + 2)) : "";
            return new Match(browser, profile, root, bucket, tail);
        }
        return null;
    }

    private static string BrowserNameOf(string segment)
    {
        if (segment.Contains("Edge", StringComparison.OrdinalIgnoreCase)) return "Microsoft Edge";
        if (segment.Contains("Chrome", StringComparison.OrdinalIgnoreCase)) return "Google Chrome";
        if (segment.Contains("Brave", StringComparison.OrdinalIgnoreCase)) return "Brave";
        if (segment.Contains("Vivaldi", StringComparison.OrdinalIgnoreCase)) return "Vivaldi";
        if (segment.Contains("Opera", StringComparison.OrdinalIgnoreCase)) return "Opera";
        if (segment.Contains("Chromium", StringComparison.OrdinalIgnoreCase)) return "Chromium";
        if (segment.Contains("QQBrowser", StringComparison.OrdinalIgnoreCase)) return "QQ 浏览器";
        if (segment.Contains("360", StringComparison.OrdinalIgnoreCase)) return "360 浏览器";
        return segment;
    }

    /// <summary>文件头识别结果：Format 是稳定键（zip/video/pdf/rar/7z/gzip/
    /// zstd/png/jpeg/gif/webp/sqlite/exe/text/unknown），宿主据键出本地化
    /// 人话；ZIP 时 ZipFirstEntry 给包内首个条目名（认不出为 null）。</summary>
    public sealed record Sniff(string Format, string? ZipFirstEntry);

    /// <summary>只看头部字节认格式。头部不足或对不上任何已知签名 → unknown。</summary>
    public static Sniff SniffHead(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 4 && head[0] == 0x50 && head[1] == 0x4B && head[2] == 0x03 && head[3] == 0x04)
            return new Sniff("zip", ZipFirstEntryOf(head));
        if (head.Length >= 8 && Encoding.ASCII.GetString(head.Slice(4, 4)) == "ftyp")
            return new Sniff("video", null);
        if (head.Length >= 4 && Encoding.ASCII.GetString(head.Slice(0, 4)) == "%PDF")
            return new Sniff("pdf", null);
        if ((head.Length >= 7 && Encoding.ASCII.GetString(head.Slice(0, 7)) == "Rar!\x1A\x07\x00") || (head.Length >= 8 && Encoding.ASCII.GetString(head.Slice(0, 8)) == "Rar!\x1A\x07\x01\x00"))
            return new Sniff("rar", null);
        if (head.Length >= 6 && head[0] == 0x37 && head[1] == 0x7A && head[2] == 0xBC && head[3] == 0xAF && head[4] == 0x27 && head[5] == 0x1C)
            return new Sniff("7z", null);
        if (head.Length >= 2 && head[0] == 0x1F && head[1] == 0x8B)
            return new Sniff("gzip", null);
        if (head.Length >= 4 && head[0] == 0x28 && head[1] == 0xB5 && head[2] == 0x2F && head[3] == 0xFD)
            return new Sniff("zstd", null);
        if (head.Length >= 8 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47)
            return new Sniff("png", null);
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
            return new Sniff("jpeg", null);
        if (head.Length >= 4 && Encoding.ASCII.GetString(head.Slice(0, 4)) == "GIF8")
            return new Sniff("gif", null);
        if (head.Length >= 12 && Encoding.ASCII.GetString(head.Slice(0, 4)) == "RIFF" && Encoding.ASCII.GetString(head.Slice(8, 4)) == "WEBP")
            return new Sniff("webp", null);
        if (head.Length >= 16 && Encoding.ASCII.GetString(head.Slice(0, 16)) == "SQLite format 3\0")
            return new Sniff("sqlite", null);
        if (head.Length >= 2 && head[0] == 0x4D && head[1] == 0x5A)
            return new Sniff("exe", null);
        // 纯文本启发：前 512 字节无 NUL 且大多可打印 → text（导出对话常是
        // 直接落的 .txt/.json，本分支只在没有二进制签名时才轮到）。
        var probe = head.Slice(0, Math.Min(head.Length, 512));
        if (probe.Length > 0 && !probe.Contains((byte)0))
            return new Sniff("text", null);
        return new Sniff("unknown", null);
    }

    /// <summary>
    /// ZIP 本地文件头解析：签名(4) 版本(2) 标志(2) 方法(2) 时间(2) 日期(2)
    /// CRC(4) 压缩后(4) 原始(4) 名长(2) 扩展长(2) 文件名…。标志位 11 置位
    /// ＝UTF-8 名，否则按 UTF-8 容错解码（中文 Windows 的老包是 GBK，解出
    /// 乱码也比没有强，宿主文案会注明「包内第一个文件」）。
    /// </summary>
    public static string? ZipFirstEntryOf(ReadOnlySpan<byte> head)
    {
        if (head.Length < 30) return null;
        int nameLen = head[26] | (head[27] << 8);
        if (nameLen <= 0 || 30 + nameLen > head.Length) return null;
        try
        {
            var name = Encoding.UTF8.GetString(head.Slice(30, nameLen)).Trim();
            return name.Length > 0 ? name : null;
        }
        catch { return null; }
    }

    private static readonly Regex OriginRegex = new(
        @"https?://[a-zA-Z0-9][a-zA-Z0-9.-]*[a-zA-Z0-9](?::[0-9]{1,5})?",
        RegexOptions.Compiled);

    /// <summary>
    /// 从 Origins 归属库（LevelDB）的原始字节里提取明文站点地址：按出现
    /// 顺序去重，上限 30 个。提取不到（库被锁/格式变了）返回空表，宿主
    /// 回落「给浏览器总量＋指路站点数据页」。
    /// </summary>
    public static List<string> ExtractOrigins(byte[] data)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        if (data.Length == 0) return list;
        var text = Encoding.ASCII.GetString(data);
        foreach (System.Text.RegularExpressions.Match m in OriginRegex.Matches(text))
        {
            var v = m.Value.TrimEnd('.', '-');
            if (seen.Add(v)) list.Add(v);
            if (list.Count >= 30) break;
        }
        return list;
    }
}
