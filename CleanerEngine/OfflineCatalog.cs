using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace CleanerEngine;

/// <summary>
/// 离线视频定位（v0.3.8.5）：三大客户端的离线下载目录是用户自选的、没有固定
/// 落点，只能反过来读客户端自己的下载记录反推实际目录——
///   腾讯视频：%AppData%\Tencent\QQLive\xml\0\QLDownload.xml 里的下载快捷方式路径；
///   优酷：%AppData%\youku-app-arm\data.json 的 download.taskList[].filePath；
///   爱奇艺：%AppData%\IQIYI Video\LStyle\PPSDownLoad.db（SQLite）里
///           table_file 表 Name='Downloaded.xml' 的 Data（下载清单 XML）。
/// 全部只读解析、任一步对不上就整体放弃（返回 null）——宁可不报，绝不猜目录。
/// 本类只做「字节 → 目录字符串」的纯解析；目录存不存在、命不命中黑名单由宿主
/// 再验一道（黑名单是红线，定位结果绝不绕过 PathSafety）。
/// 解析口径参考开源项目 MangoDisk 的同名机制（路径情报可用、代码自研）；
/// SQLite 读取为自研极简只读实现：只沿 B 树活页走，删掉的行/空闲页天然读不到，
/// 结构稍有异常即整体失败关闭，不引入任何第三方驱动。
/// </summary>
public static class OfflineCatalog
{
    static OfflineCatalog()
    {
        // 爱奇艺 Downloaded.xml 实测是 GBK 字节（声明却写 UTF-8）；注册代码页
        // 提供程序后才能按 GBK 解码。注册失败也不抛——解码时自然失败关闭。
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
    }

    // ---------------- 腾讯视频：QLDownload.xml ----------------

    /// <summary>从 QLDownload.xml 字节反推下载根目录：取下载列表（list parent=4）
    /// 里每个下载项的快捷方式路径——快捷方式必须躺在名为「下载剧集快捷方式」的
    /// 目录里、其上两级目录名必须是 32 位十六进制（QQLive 下载仓的指纹）；
    /// 所有下载项必须指向同一个根，对不上/对不齐一律 null。</summary>
    public static string? TencentDownloadRoot(byte[]? xmlBytes)
    {
        if (xmlBytes == null || xmlBytes.Length == 0 || xmlBytes.Length > 8 * 1024 * 1024) return null;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
            };
            using var ms = new MemoryStream(xmlBytes);
            using var xr = XmlReader.Create(ms, settings);
            string? root = null;
            bool inDownloadList = false, inItem = false;
            int listDepth = -1;
            string? shortcut = null;
            while (xr.Read())
            {
                if (xr.NodeType == XmlNodeType.Element)
                {
                    if (xr.Name == "list" && xr.GetAttribute("parent") == "4")
                    {
                        inDownloadList = true;
                        listDepth = xr.Depth;
                    }
                    else if (inDownloadList && xr.Name == "item")
                    {
                        inItem = true;
                        shortcut = null;
                        if (xr.IsEmptyElement) inItem = false;
                    }
                    else if (inItem && xr.Name == "FormatSegment")
                    {
                        shortcut = xr.GetAttribute("ShortCutFile");
                    }
                }
                else if (xr.NodeType == XmlNodeType.EndElement)
                {
                    if (xr.Name == "item" && inItem)
                    {
                        inItem = false;
                        if (string.IsNullOrWhiteSpace(shortcut)) continue;
                        var r = TencentRootFromShortcut(shortcut);
                        if (r == null) return null;
                        if (root == null) root = r;
                        else if (!string.Equals(root, r, StringComparison.OrdinalIgnoreCase)) return null;
                    }
                    else if (xr.Name == "list" && inDownloadList && xr.Depth == listDepth)
                    {
                        inDownloadList = false;
                    }
                }
            }
            return root;
        }
        catch (Exception) { return null; }
    }

    /// <summary>快捷方式路径 → 下载根：&lt;根&gt;\&lt;fid&gt;\下载剧集快捷方式\&lt;名&gt;.lnk，
    /// 根的目录名必须是 32 位十六进制。根可以埋得更深（用户自选盘/目录），
    /// 只认这组相对结构，不限总层数。</summary>
    private static string? TencentRootFromShortcut(string shortcut)
    {
        var norm = shortcut.Replace('/', '\\').Trim().TrimEnd('\\');
        var segs = norm.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length < 4) return null;
        if (!segs[^1].EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
        if (!string.Equals(segs[^2], "下载剧集快捷方式", StringComparison.Ordinal)) return null;
        var rootName = segs[^4];
        if (rootName.Length != 32) return null;
        foreach (var ch in rootName)
            if (!Uri.IsHexDigit(ch)) return null;
        var prefix = norm.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\" : "";
        return prefix + string.Join("\\", segs.Take(segs.Length - 3));
    }

    // ---------------- 优酷：data.json ----------------

    /// <summary>从优酷新版客户端 data.json 反推下载根：download.taskList 里每条
    /// 任务的 filePath 必须是 .ykv 文件、且其祖先目录里有一级名叫 download；
    /// 取最近的 download 祖先为根，所有任务必须同根。带 filePath 的任务只要有
    /// 一条对不上就整体放弃；没有可用任务同样放弃。</summary>
    public static string? YoukuDownloadRoot(byte[]? jsonBytes)
    {
        if (jsonBytes == null || jsonBytes.Length == 0 || jsonBytes.Length > 8 * 1024 * 1024) return null;
        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            var rootEl = doc.RootElement;
            if (rootEl.ValueKind != JsonValueKind.Object) return null;
            if (!rootEl.TryGetProperty("download", out var dl) || dl.ValueKind != JsonValueKind.Object) return null;
            if (!dl.TryGetProperty("taskList", out var tasks) || tasks.ValueKind != JsonValueKind.Array) return null;
            string? root = null;
            int usable = 0;
            foreach (var task in tasks.EnumerateArray())
            {
                if (task.ValueKind != JsonValueKind.Object) continue;
                if (!task.TryGetProperty("filePath", out var fp) || fp.ValueKind != JsonValueKind.String) continue;
                var path = fp.GetString();
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (!path.EndsWith(".ykv", StringComparison.OrdinalIgnoreCase)) return null;
                var r = AncestorNamed(path, "download", includeSelfDir: false);
                if (r == null) return null;
                if (root == null) root = r;
                else if (!string.Equals(root, r, StringComparison.OrdinalIgnoreCase)) return null;
                usable++;
            }
            return usable > 0 ? root : null;
        }
        catch (Exception) { return null; }
    }

    // ---------------- 爱奇艺：PPSDownLoad.db → Downloaded.xml ----------------

    /// <summary>从爱奇艺下载库反推下载根：先用极简 SQLite 读取拿到 Downloaded.xml，
    /// 再逐个 &lt;Ch&gt; 元素取 SaveDir＋SaveFileName（必须是 .qsv 单文件名）拼全路径，
    /// 取最近的 download 祖先为根，所有条目必须同根。带齐两个属性的条目只要有
    /// 一条对不上就整体放弃。</summary>
    public static string? IqiyiDownloadRoot(byte[]? dbBytes)
    {
        var xmlBytes = SqliteReadBlob(dbBytes, "table_file", "Name", "Downloaded.xml", "Data");
        if (xmlBytes == null) return null;
        var xml = DecodeXmlBytes(xmlBytes);
        if (xml == null) return null;
        try
        {
            var doc = XDocument.Parse(xml);
            string? root = null;
            int usable = 0;
            foreach (var ch in doc.Descendants().Where(e => e.Name.LocalName == "Ch"))
            {
                var saveDir = ch.Attribute("SaveDir")?.Value;
                var fileName = ch.Attribute("SaveFileName")?.Value;
                if (string.IsNullOrWhiteSpace(saveDir) || string.IsNullOrWhiteSpace(fileName)) continue;
                if (fileName.Contains('\\') || fileName.Contains('/')) return null;
                if (!fileName.EndsWith(".qsv", StringComparison.OrdinalIgnoreCase)) return null;
                var full = saveDir.Trim().TrimEnd('\\', '/') + "\\" + fileName.Trim();
                var r = AncestorNamed(full, "download", includeSelfDir: false);
                if (r == null) return null;
                if (root == null) root = r;
                else if (!string.Equals(root, r, StringComparison.OrdinalIgnoreCase)) return null;
                usable++;
            }
            return usable > 0 ? root : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>XML 字节解码：先按严格 UTF-8（爱奇艺的声明写的是 UTF-8 但字节
    /// 常是 GBK，严格模式能把这种冒牌声明挡下来），失败再按 GBK；都失败返回 null。
    /// 解出来的路径若是乱码，宿主的存在性校验会再挡一道。</summary>
    public static string? DecodeXmlBytes(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0) return null;
        try { return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { }
        catch (Exception) { return null; }
        try { return Encoding.GetEncoding(936).GetString(bytes); }
        catch (Exception) { return null; }
    }

    /// <summary>在 Windows 风格路径里找名为 name 的最近祖先目录，返回到那一级
    /// 为止的完整路径（保留盘符/UNC 前缀）。path 的最后一段视为文件名本身，
    /// 只在它的父链里找；找不到返回 null。</summary>
    public static string? AncestorNamed(string path, string name, bool includeSelfDir)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var norm = path.Trim().Replace('/', '\\').TrimEnd('\\');
        var segs = norm.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        int last = includeSelfDir ? segs.Length - 1 : segs.Length - 2;
        for (int i = last; i >= 0; i--)
        {
            if (string.Equals(segs[i], name, StringComparison.OrdinalIgnoreCase))
            {
                var prefix = norm.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\" : "";
                return prefix + string.Join("\\", segs.Take(i + 1));
            }
        }
        return null;
    }

    // ---------------- 极简 SQLite 只读解析（仅够读单行 BLOB） ----------------

    /// <summary>从 SQLite 数据库字节里读一张表里某个键对应行的一列 BLOB：
    /// 经 sqlite_master 找到表根页与建表语句里的列序，再沿表 B 树遍历活行，
    /// keyColumn 的文本值等于 keyValue 的第一行取 valueColumn（BLOB 原样返回，
    /// TEXT 按 UTF-8 编码返回）。任何结构异常/越界/对不上都返回 null——失败关闭。</summary>
    public static byte[]? SqliteReadBlob(byte[]? dbBytes, string table, string keyColumn, string keyValue, string valueColumn)
    {
        if (dbBytes == null) return null;
        try
        {
            var db = new SqliteFile(dbBytes);
            // sqlite_master 恒以 1 号页为根
            string? sql = null;
            long rootPage = -1;
            foreach (var row in db.ReadTableRows(1))
            {
                if (row.Length >= 5
                    && row[0] is string type && type == "table"
                    && row[1] is string name && string.Equals(name, table, StringComparison.OrdinalIgnoreCase)
                    && row[3] is long rp && row[4] is string s)
                {
                    rootPage = rp;
                    sql = s;
                    break;
                }
            }
            if (sql == null || rootPage < 1 || rootPage > db.PageCount) return null;
            var columns = ParseColumnOrder(sql);
            if (!columns.TryGetValue(keyColumn, out var keyIdx)) return null;
            if (!columns.TryGetValue(valueColumn, out var valIdx)) return null;
            foreach (var row in db.ReadTableRows((int)rootPage))
            {
                if (keyIdx >= row.Length || valIdx >= row.Length) continue;
                if (row[keyIdx] is string k && string.Equals(k, keyValue, StringComparison.Ordinal))
                {
                    return row[valIdx] switch
                    {
                        byte[] blob => blob,
                        string text => Encoding.UTF8.GetBytes(text),
                        _ => null,
                    };
                }
            }
            return null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>解析 CREATE TABLE 语句的列序：取括号内按顶层逗号切分，每段第一
    /// 个标识符即列名（引号/方括号/反引号都剥）；表级约束段（PRIMARY KEY 等）跳过。</summary>
    private static Dictionary<string, int> ParseColumnOrder(string sql)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int open = sql.IndexOf('(');
        int close = sql.LastIndexOf(')');
        if (open < 0 || close <= open) return map;
        var inner = sql.Substring(open + 1, close - open - 1);
        var parts = new List<string>();
        int depth = 0;
        char quote = '\0';
        int start = 0;
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            switch (c)
            {
                case '\'': case '"': case '`': quote = c; break;
                case '[': quote = ']'; break;
                case '(': depth++; break;
                case ')': depth--; break;
                case ',' when depth == 0:
                    parts.Add(inner[start..i]);
                    start = i + 1;
                    break;
            }
        }
        parts.Add(inner[start..]);
        int idx = 0;
        foreach (var part in parts)
        {
            var t = part.Trim();
            if (t.Length == 0) continue;
            string ident;
            if (t[0] is '"' or '`' or '[')
            {
                char end = t[0] == '[' ? ']' : t[0];
                int j = t.IndexOf(end, 1);
                if (j < 0) continue;
                ident = t[1..j];
            }
            else
            {
                int j = 0;
                while (j < t.Length && (char.IsLetterOrDigit(t[j]) || t[j] == '_')) j++;
                if (j == 0) continue;
                ident = t[..j];
            }
            if (ident.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase)
                || ident.Equals("UNIQUE", StringComparison.OrdinalIgnoreCase)
                || ident.Equals("CHECK", StringComparison.OrdinalIgnoreCase)
                || ident.Equals("CONSTRAINT", StringComparison.OrdinalIgnoreCase)
                || ident.Equals("FOREIGN", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!map.ContainsKey(ident)) map[ident] = idx;
            idx++;
        }
        return map;
    }

    /// <summary>SQLite 文件格式的只读最小实现：只支持表 B 树（叶 0x0D/内 0x05）
    /// 与记录解析（含溢出页），全部边界都验，异常即抛（外层统一转 null）。</summary>
    private sealed class SqliteFile
    {
        private readonly byte[] _db;
        private readonly int _pageSize;
        private readonly int _usable;

        public int PageCount { get; }

        public SqliteFile(byte[] db)
        {
            if (db.Length < 100) throw new InvalidDataException("too small");
            if (Encoding.ASCII.GetString(db, 0, 16) != "SQLite format 3\0") throw new InvalidDataException("bad magic");
            int ps = (db[16] << 8) | db[17];
            if (ps == 1) ps = 65536;
            if (ps < 512 || ps > 65536 || (ps & (ps - 1)) != 0) throw new InvalidDataException("bad page size");
            if (db.Length % ps != 0) throw new InvalidDataException("length not page multiple");
            int reserved = db[20];
            _usable = ps - reserved;
            if (_usable < 64) throw new InvalidDataException("usable too small");
            _pageSize = ps;
            _db = db;
            PageCount = db.Length / ps;
            uint hdrPages = ReadBE32(db, 28);
            if (hdrPages != 0 && hdrPages != (uint)PageCount) throw new InvalidDataException("page count mismatch");
        }

        private int PageOffset(int page)
        {
            if (page < 1 || page > PageCount) throw new InvalidDataException("page out of range");
            return (page - 1) * _pageSize;
        }

        /// <summary>遍历一张表 B 树的全部活行（记录值数组：null/long/double/string/byte[]）。</summary>
        public IEnumerable<object?[]> ReadTableRows(int rootPage)
        {
            var rows = new List<object?[]>();
            var visited = new HashSet<int>();
            WalkPage(rootPage, 0, rows, visited);
            if (rows.Count > 200_000) throw new InvalidDataException("too many rows");
            return rows;
        }

        private void WalkPage(int page, int depth, List<object?[]> rows, HashSet<int> visited)
        {
            if (depth > 32) throw new InvalidDataException("btree too deep");
            if (!visited.Add(page)) throw new InvalidDataException("page revisited");
            int off = PageOffset(page);
            int hdr = page == 1 ? off + 100 : off;
            byte type = _db[hdr];
            int cells = (_db[hdr + 3] << 8) | _db[hdr + 4];
            if (cells > _usable) throw new InvalidDataException("cell count implausible");
            int ptrArray = hdr + (type == 0x05 ? 12 : 8);
            if (type == 0x0D)
            {
                for (int i = 0; i < cells; i++)
                {
                    int cellOff = off + ReadBE16(ptrArray + i * 2);
                    if (cellOff < off || cellOff >= off + _pageSize) throw new InvalidDataException("cell ptr out of page");
                    int p = cellOff;
                    long payloadLen = ReadVarint(ref p);
                    _ = ReadVarint(ref p); // rowid
                    var payload = ReadPayload(page, p, payloadLen);
                    rows.Add(ParseRecord(payload));
                }
            }
            else if (type == 0x05)
            {
                int rightmost = (int)ReadBE32(_db, hdr + 8);
                for (int i = 0; i < cells; i++)
                {
                    int cellOff = off + ReadBE16(ptrArray + i * 2);
                    if (cellOff < off || cellOff + 4 > off + _pageSize) throw new InvalidDataException("cell ptr out of page");
                    int child = (int)ReadBE32(_db, cellOff);
                    WalkPage(child, depth + 1, rows, visited);
                }
                WalkPage(rightmost, depth + 1, rows, visited);
            }
            else throw new InvalidDataException("not a table btree page");
        }

        /// <summary>读一条记录的完整载荷：本页放不下的部分顺溢出页链取齐。</summary>
        private byte[] ReadPayload(int page, int startInPage, long payloadLen)
        {
            if (payloadLen < 0 || payloadLen > 16 * 1024 * 1024) throw new InvalidDataException("payload size implausible");
            int off = PageOffset(page);
            long x = _usable - 35;
            if (payloadLen <= x)
            {
                if (startInPage + payloadLen > off + _pageSize) throw new InvalidDataException("payload overruns page");
                return _db.AsSpan(startInPage, (int)payloadLen).ToArray();
            }
            long m = ((_usable - 12) * 32 / 255) - 23;
            long k = m + ((payloadLen - m) % (_usable - 4));
            long local = k <= x ? k : m;
            if (local < 0 || startInPage + local + 4 > off + _pageSize) throw new InvalidDataException("local payload overruns page");
            var buf = new byte[payloadLen];
            Array.Copy(_db, startInPage, buf, 0, (int)local);
            int overflowPage = (int)ReadBE32(_db, startInPage + (int)local);
            long written = local;
            int guard = 0;
            while (written < payloadLen)
            {
                if (overflowPage == 0) throw new InvalidDataException("overflow chain ends early");
                if (++guard > PageCount) throw new InvalidDataException("overflow chain too long");
                int po = PageOffset(overflowPage);
                int next = (int)ReadBE32(_db, po);
                long take = Math.Min(payloadLen - written, _usable - 4);
                Array.Copy(_db, po + 4, buf, written, (int)take);
                written += take;
                overflowPage = next;
            }
            return buf;
        }

        private object?[] ParseRecord(byte[] payload)
        {
            int p = 0;
            long headerLen = ReadVarint(payload, ref p);
            if (headerLen < 1 || headerLen > payload.Length) throw new InvalidDataException("bad record header");
            int headerEnd = (int)headerLen;
            var serials = new List<long>();
            while (p < headerEnd)
            {
                serials.Add(ReadVarint(payload, ref p));
            }
            if (p != headerEnd) throw new InvalidDataException("record header overrun");
            var values = new object?[serials.Count];
            int v = headerEnd;
            for (int i = 0; i < serials.Count; i++)
            {
                long s = serials[i];
                switch (s)
                {
                    case 0: values[i] = null; break;
                    case 1: values[i] = ReadIntBE(payload, ref v, 1); break;
                    case 2: values[i] = ReadIntBE(payload, ref v, 2); break;
                    case 3: values[i] = ReadIntBE(payload, ref v, 3); break;
                    case 4: values[i] = ReadIntBE(payload, ref v, 4); break;
                    case 5: values[i] = ReadIntBE(payload, ref v, 6); break;
                    case 6: values[i] = ReadIntBE(payload, ref v, 8); break;
                    case 7:
                        if (v + 8 > payload.Length) throw new InvalidDataException("float overrun");
                        values[i] = BitConverter.ToDouble(payload, v);
                        v += 8;
                        break;
                    case 8: values[i] = 0L; break;
                    case 9: values[i] = 1L; break;
                    case 10: case 11: throw new InvalidDataException("reserved serial type");
                    default:
                        if (s >= 12 && s % 2 == 0)
                        {
                            int len = (int)((s - 12) / 2);
                            if (len < 0 || v + len > payload.Length) throw new InvalidDataException("blob overrun");
                            values[i] = payload.AsSpan(v, len).ToArray();
                            v += len;
                        }
                        else if (s >= 13)
                        {
                            int len = (int)((s - 13) / 2);
                            if (v + len > payload.Length) throw new InvalidDataException("text overrun");
                            values[i] = Encoding.UTF8.GetString(payload, v, len);
                            v += len;
                        }
                        else throw new InvalidDataException("bad serial type");
                        break;
                }
            }
            return values;
        }

        private long ReadVarint(ref int p)
        {
            if (p < 0 || p >= _db.Length) throw new InvalidDataException("varint out of range");
            long result = 0;
            for (int i = 0; i < 9; i++)
            {
                if (p >= _db.Length) throw new InvalidDataException("varint overrun");
                byte b = _db[p++];
                if (i == 8)
                {
                    result = (result << 8) | b;
                }
                else
                {
                    result = (result << 7) | (uint)(b & 0x7F);
                    if ((b & 0x80) == 0) return result;
                }
            }
            return result;
        }

        private static long ReadVarint(byte[] buf, ref int p)
        {
            long result = 0;
            for (int i = 0; i < 9; i++)
            {
                if (p >= buf.Length) throw new InvalidDataException("varint overrun");
                byte b = buf[p++];
                if (i == 8)
                {
                    result = (result << 8) | b;
                }
                else
                {
                    result = (result << 7) | (uint)(b & 0x7F);
                    if ((b & 0x80) == 0) return result;
                }
            }
            return result;
        }

        private static long ReadIntBE(byte[] buf, ref int p, int bytes)
        {
            if (p + bytes > buf.Length) throw new InvalidDataException("int overrun");
            long v = (sbyte)buf[p];
            for (int i = 1; i < bytes; i++) v = (v << 8) | buf[p + i];
            p += bytes;
            return v;
        }

        private int ReadBE16(int at)
        {
            if (at < 0 || at + 2 > _db.Length) throw new InvalidDataException("be16 out of range");
            return (_db[at] << 8) | _db[at + 1];
        }

        private static uint ReadBE32(byte[] buf, int at)
        {
            if (at < 0 || at + 4 > buf.Length) throw new InvalidDataException("be32 out of range");
            return ((uint)buf[at] << 24) | ((uint)buf[at + 1] << 16) | ((uint)buf[at + 2] << 8) | buf[at + 3];
        }
    }
}
