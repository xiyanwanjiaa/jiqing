using System.Text.RegularExpressions;

namespace CleanerEngine;

/// <summary>从缓存数据库字节里抠出的一张内嵌图片（原始字节＋MIME）。</summary>
public sealed class CarvedImage
{
    public required byte[] Bytes { get; init; }
    public required string Mime { get; init; }
}

/// <summary>
/// 缓存文件内容预览（v0.3.6）：Windows 的缩略图/图标缓存（thumbcache_*.db、
/// iconcache_*.db）是把大量小图原样塞进一个数据库文件的容器——不解析其
/// 私有索引格式，只按图片自身的魔数在字节流里抠图（JPEG/PNG/BMP 三种，
/// 缩略图缓存里实际就这三种）。纯逻辑、可离线单测；抠不到就返回空表，
/// 界面如实说「没抠到可预览的图片」，不猜不编。
/// </summary>
public static class CachePreview
{
    private static readonly Regex CacheDbName = new(
        @"^(thumbcache|iconcache)(_.+)?\.db$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>文件名是否为可预览的缩略图/图标缓存数据库。</summary>
    public static bool IsPreviewableCacheFile(string fileName) => CacheDbName.IsMatch(fileName);

    /// <summary>单次最多抠出的图片数（缓存文件里可有上万张缩略图，预览只取靠前的）。</summary>
    public const int MaxImages = 24;
    /// <summary>单张图片字节上限：超过的图片多半是误报的魔数巧合，跳过。</summary>
    public const int MaxImageBytes = 4 * 1024 * 1024;

    public static List<CarvedImage> ExtractImages(ReadOnlySpan<byte> data, int maxImages = MaxImages)
    {
        var found = new List<(int Offset, CarvedImage Image)>();
        ScanJpeg(data, found);
        ScanPng(data, found);
        ScanBmp(data, found);
        // 三路扫描各自按偏移推进，合并后按文件内偏移排序再截断——预览顺序
        // 与图片在缓存里的存放顺序一致，不按格式分堆。
        return found.OrderBy(f => f.Offset).Take(Math.Max(0, maxImages)).Select(f => f.Image).ToList();
    }

    private static void ScanJpeg(ReadOnlySpan<byte> d, List<(int, CarvedImage)> found)
    {
        int i = 0;
        while (i + 4 < d.Length)
        {
            // SOI FFD8FF 后一字节限定为常见标记（E0 JFIF / E1 Exif / EE / DB），
            // 把随机字节恰好凑出 FFD8FF 的误报压到最低
            if (d[i] == 0xFF && d[i + 1] == 0xD8 && d[i + 2] == 0xFF
                && (d[i + 3] == 0xE0 || d[i + 3] == 0xE1 || d[i + 3] == 0xEE || d[i + 3] == 0xDB))
            {
                int end = -1;
                for (int j = i + 2; j + 1 < d.Length; j++)
                    if (d[j] == 0xFF && d[j + 1] == 0xD9) { end = j + 2; break; }
                if (end > i && end - i <= MaxImageBytes && end - i >= 32)
                {
                    found.Add((i, new CarvedImage { Bytes = d[i..end].ToArray(), Mime = "image/jpeg" }));
                    i = end;
                    continue;
                }
                i += 4;
                continue;
            }
            i++;
        }
    }

    private static void ScanPng(ReadOnlySpan<byte> d, List<(int, CarvedImage)> found)
    {
        ReadOnlySpan<byte> sig = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        int i = 0;
        while (i + 8 < d.Length)
        {
            if (d[i..].StartsWith(sig))
            {
                int end = PngEnd(d, i);
                if (end > i && end - i <= MaxImageBytes)
                {
                    found.Add((i, new CarvedImage { Bytes = d[i..end].ToArray(), Mime = "image/png" }));
                    i = end;
                    continue;
                }
                i += 8;
                continue;
            }
            i++;
        }
    }

    /// <summary>从 PNG 签名处逐块走 chunk 表，走到 IEND 块末尾返回总末端；
    /// 首块必须为 IHDR、任一块长度越界即判误报返回 -1（不靠找 IEND 字样蒙）。</summary>
    private static int PngEnd(ReadOnlySpan<byte> d, int start)
    {
        int p = start + 8;
        bool first = true;
        while (p + 12 <= d.Length)
        {
            uint len = ((uint)d[p] << 24) | ((uint)d[p + 1] << 16) | ((uint)d[p + 2] << 8) | d[p + 3];
            if (len > 16 * 1024 * 1024) return -1;
            string type = System.Text.Encoding.ASCII.GetString(d.Slice(p + 4, 4));
            if (first && type != "IHDR") return -1;
            first = false;
            long next = (long)p + 12 + len;
            if (next > d.Length) return -1;
            p = (int)next;
            if (type == "IEND") return p;
        }
        return -1;
    }

    private static void ScanBmp(ReadOnlySpan<byte> d, List<(int, CarvedImage)> found)
    {
        int i = 0;
        while (i + 26 < d.Length)
        {
            if (d[i] == (byte)'B' && d[i + 1] == (byte)'M')
            {
                uint size = BitConverter.ToUInt32(d.Slice(i + 2, 4));
                uint dib = BitConverter.ToUInt32(d.Slice(i + 14, 4));
                // DIB 头大小只认 Windows 实际用过的几种；文件头声明的总长必须
                // 恰好落在数据内——两条一起把「BM 开头的普通数据」误报滤掉
                if (size >= 26 && size <= MaxImageBytes && i + (long)size <= d.Length
                    && (dib == 12 || dib == 40 || dib == 52 || dib == 56 || dib == 108 || dib == 124))
                {
                    found.Add((i, new CarvedImage { Bytes = d.Slice(i, (int)size).ToArray(), Mime = "image/bmp" }));
                    i += (int)size;
                    continue;
                }
                i += 2;
                continue;
            }
            i++;
        }
    }
}
