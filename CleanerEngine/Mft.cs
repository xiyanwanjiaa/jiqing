using System.Runtime.InteropServices;
using System.Text;

namespace CleanerEngine;

/// <summary>一条 MFT 记录解析出的文件/目录条目。</summary>
public sealed class MftEntry
{
    public long RecordNumber { get; set; }
    public string Name { get; set; } = "";
    public long ParentRecord { get; set; }
    public bool IsDirectory { get; set; }
    /// <summary>reparse 点（符号链接/junction）：取自 $FILE_NAME 属性位 0x400
    /// （v0.3.24.0 新增）。属性串 Attributes 不含这一位（分析侧在用、不动），
    /// 扫描层靠这个布尔与遍历路径的 FileAttributes.ReparsePoint 判定等价。</summary>
    public bool IsReparse { get; set; }
    public long Size { get; set; }
    public long Allocated { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public string Attributes { get; set; } = "";
}

/// <summary>记录被拒的原因（分段对账用：读到的每一槽都要能说清去向）。</summary>
public enum MftReject { None, TooShort, BadSignature, UsaMismatch, NotInUse, NoFileName }

/// <summary>
/// 一次 MFT 扫描的分段计数：记录槽总数 → 各拒绝原因 → 成功解析数。
/// 2026-12-05 漏扫事故的教训：以前解析失败一律静默 return null，
/// $MFT 第二区段起整片记录消失也没人看得见——计数必须落盘可查。
/// </summary>
public sealed class MftScanStats
{
    public long TotalSlots { get; set; }
    public long Parsed { get; set; }
    public long Files { get; set; }
    public long Dirs { get; set; }
    public long BadSignature { get; set; }
    public long UsaMismatch { get; set; }
    public long NotInUse { get; set; }
    public long NoFileName { get; set; }
    public long SparseSlots { get; set; }
    /// <summary>USA 头不可用、未做扇区尾校验就放行的记录数（F29）：非 0 时这批记录的可信度打折。</summary>
    public long UsaSkipped { get; set; }
    /// <summary>父链超过深度上限、被挂到根下的条目数（F28）：非 0 时这些条目的位置归属不准。</summary>
    public long PathsHungToRoot { get; set; }
    public int ExtentCount { get; set; }
    public bool UsedAttributeList { get; set; }
    public int AttrListSegmentsMissed { get; set; }
    // ---- 大小口径诊断（v0.3.2）：计数对齐但大小偏低事故的留痕量 ----
    /// <summary>被拼合消费的扩展记录数（无 $FILE_NAME、段被并入基础记录的槽）。</summary>
    public long MergedExtensionRecords { get; set; }
    /// <summary>$DATA 由多段/多记录拼合而成的文件数。</summary>
    public long DataMergedFiles { get; set; }
    /// <summary>拼合后比「仅基础记录旧口径」多找回的逻辑字节总数（与外部工具的大小差对账用）。</summary>
    public long MergeGainBytes { get; set; }
    /// <summary>带多个 Win32 名字的记录数（硬链接文件）：本引擎按记录只计一次。</summary>
    public long MultiLinkFiles { get; set; }
    /// <summary>若按 WizTree 逐链接口径重复计，硬链接会多出的逻辑字节（口径差的量化上限）。</summary>
    public long MultiLinkExtraBytes { get; set; }
    /// <summary>非目录且最终逻辑大小为 0 的文件数（真空文件与异常缺段都在内，靠下一项区分）。</summary>
    public long ZeroSizeFiles { get; set; }
    /// <summary>非目录且全卷找不到任何未命名 $DATA 段的文件数（异常信号，健康卷上应≈真空文件数）。</summary>
    public long FilesWithoutData { get; set; }

    internal void Tally(MftReject reject, MftEntry? entry)
    {
        TotalSlots++;
        switch (reject)
        {
            case MftReject.None when entry != null:
                Parsed++;
                if (entry.IsDirectory) Dirs++; else Files++;
                break;
            case MftReject.BadSignature: BadSignature++; break;
            case MftReject.UsaMismatch: UsaMismatch++; break;
            case MftReject.NotInUse: NotInUse++; break;
            case MftReject.NoFileName: NoFileName++; break;
            default: BadSignature++; break; // TooShort 等按签名不符归类（整槽读不全）
        }
    }

    /// <summary>组装产出一条条目时的结算（与 Tally(None, entry) 等价，供拼合流程在组装后统一调用）。</summary>
    internal void CountAssembled(MftEntry entry)
    {
        Parsed++;
        if (entry.IsDirectory) Dirs++; else Files++;
    }

    /// <summary>一条扩展记录被拼合消费时的结算：占一个槽、记 MergedExtensionRecords，不记 NoFileName。</summary>
    internal void CountMergedExtension()
    {
        TotalSlots++;
        MergedExtensionRecords++;
    }

    public string Summary()
        => $"MFT 扫描计数：区段 {ExtentCount}，记录槽 {TotalSlots}，解析成功 {Parsed}（文件 {Files} / 目录 {Dirs}），"
           + $"未使用 {NotInUse}，签名不符 {BadSignature}，USA 校验失败 {UsaMismatch}，无文件名 {NoFileName}，稀疏槽 {SparseSlots}"
           + (UsaSkipped > 0 ? $"，USA 未校验放行 {UsaSkipped}" : "")
           + (PathsHungToRoot > 0 ? $"，父链超深挂根 {PathsHungToRoot}" : "")
           + (UsedAttributeList ? "，区段表经 $ATTRIBUTE_LIST 拼合" : "")
           + (AttrListSegmentsMissed > 0 ? $"，属性列表区段未能定位 {AttrListSegmentsMissed} 段" : "")
           + $"；大小拼合 {DataMergedFiles} 个文件（比旧单记录口径多找回 {MergeGainBytes} 字节，拼合扩展记录 {MergedExtensionRecords} 条），"
           + $"硬链接 {MultiLinkFiles} 个（逐链接口径差 {MultiLinkExtraBytes} 字节），零大小文件 {ZeroSizeFiles} 个（无 $DATA 段 {FilesWithoutData} 个）";
}

/// <summary>$MFT $DATA 的一个区段（run）：从虚拟簇号 StartVcn 起、LengthClusters 个簇，落在物理簇 StartLcn；StartLcn=-1 为稀疏段。</summary>
public readonly record struct MftRun(long StartVcn, long LengthClusters, long StartLcn);

/// <summary>
/// NTFS $MFT 的 FILE 记录解析（纯逻辑：输入字节，输出条目；可离线用合成记录单测）。
/// 处理 Update Sequence Array 修正、$FILE_NAME（0x30）与 $DATA（0x80）属性。
/// </summary>
public static class MftParser
{
    /// <summary>未命名 $DATA 的一段（一段头只描述自己那一段：分配是本段的、DataSize 是累计口径）。</summary>
    internal sealed class DataSegment
    {
        public long LowestVcn;
        /// <summary>段头 DataSize：VCN-0 段写文件总量，其余段写「截至本段末尾的累计值」——各段取 max 即总量。</summary>
        public long DataSize;
        public long HeaderAllocated;
        public bool Resident;
        public long ResidentSize;
        /// <summary>runlist 解出的非稀疏簇数（多段聚合分配时按簇实算，绕开段头分配的语义分歧）；-1 = 无 runlist。</summary>
        public long RunClusters = -1;
        public long SourceRecord;
    }

    /// <summary>
    /// 一条 MFT 记录的解析片段。v0.3.2 起解析分两步：先逐记录出片段，再按
    /// $ATTRIBUTE_LIST / 基础记录引用把扩展记录的 $DATA 段拼回基础记录——
    /// 旧实现只看单条记录，多段文件的尾段在扩展记录里看不见，大小被读小甚至读成 0
    /// （计数却不少，正是「计数对齐、大小偏低 15%」事故的成因）。
    /// </summary>
    internal sealed class RecordFragment
    {
        public long RecordNumber;
        /// <summary>记录头 +32 的基础记录引用（低 48 位）；0 或指向自身 = 本记录即基础记录。</summary>
        public long BaseRecordRef;
        public bool IsDirectory;
        /// <summary>记录头未使用标志（v0.3.6 残留全景）：仅 allowDeleted 解析路径置位，
        /// 活记录流程永不产出这种片段（未使用记录在主流程按 NotInUse 拒绝）。</summary>
        public bool IsDeleted;
        /// <summary>USA 头不可用、未做扇区尾校验就放行的记录（F29）：解析照常，可信度打折，组装时计数。</summary>
        public bool UsaSkipped;
        public bool HasFileName;
        /// <summary>$FILE_NAME 属性位 0x400（reparse 点）：任一 Win32/DOS 名带此位即记。</summary>
        public bool IsReparse;
        public string BestName = "";
        public long ParentRecord = -1;
        public DateTime LastWriteUtc;
        public string Attributes = "";
        /// <summary>Win32 系（ns 1/3）$FILE_NAME 条数：&gt;1 即硬链接（本引擎按记录只计一次）。</summary>
        public int Win32NameCount;
        public List<DataSegment> DataSegments { get; } = new();
        /// <summary>$ATTRIBUTE_LIST 里未命名 $DATA 的条目：（起始 VCN → 所在记录号）。</summary>
        public List<(long LowestVcn, long RecordNumber)> DataAttrRefs { get; } = new();
        /// <summary>非驻留 $ATTRIBUTE_LIST 的区段表与内容总长（F10）：内容不在记录里，
        /// 本层只记下去向，由 ReadViaRuns 按段从卷上读回内容再解析出 DataAttrRefs。</summary>
        public List<MftRun> AttrListRuns { get; } = new();
        public long AttrListDataSize;
        /// <summary>旧单记录口径的大小：本记录内最后一个未命名 $DATA 段头的 DataSize（拼合增益对账用）。</summary>
        public long LegacySize;
    }

    /// <summary>$ATTRIBUTE_LIST 的一条条目（类型、属性名长度、起始 VCN、所在记录号）。</summary>
    internal readonly record struct AttrListEntry(uint Type, int NameLength, long LowestVcn, long RecordNumber);

    /// <summary>走一遍 $ATTRIBUTE_LIST 内容区 [start, end)，逐条产出条目（条目头至少 26 字节，长度字段自带步进）。</summary>
    internal static List<AttrListEntry> ParseAttrListEntries(byte[] buf, int start, int end)
    {
        var list = new List<AttrListEntry>();
        int p = start;
        while (p + 26 <= end)
        {
            uint atype = BitConverter.ToUInt32(buf, p);
            int entryLen = BitConverter.ToUInt16(buf, p + 4);
            if (entryLen < 26 || p + entryLen > end) break;
            list.Add(new AttrListEntry(atype, buf[p + 6],
                BitConverter.ToInt64(buf, p + 8),
                BitConverter.ToInt64(buf, p + 16) & 0x0000FFFFFFFFFFFFL));
            p += entryLen;
        }
        return list;
    }

    public static MftEntry? ParseRecord(ReadOnlySpan<byte> record, long recordNumber)
        => ParseRecord(record, recordNumber, out _);

    public static MftEntry? ParseRecord(ReadOnlySpan<byte> record, long recordNumber, out MftReject reject)
    {
        var frag = ParseFragment(record, recordNumber, out reject);
        if (frag == null || reject != MftReject.None) return null;
        var (size, alloc) = AggregateSegments(frag.DataSegments, 4096);
        return new MftEntry
        {
            RecordNumber = frag.RecordNumber,
            Name = frag.BestName,
            ParentRecord = frag.ParentRecord,
            IsDirectory = frag.IsDirectory,
            IsReparse = frag.IsReparse,
            Size = size,
            Allocated = alloc,
            LastWriteUtc = frag.LastWriteUtc,
            Attributes = frag.Attributes
        };
    }

    /// <summary>
    /// 逐记录解析出片段：签名/USA/未使用按 reject 报明；无 $FILE_NAME 的记录
    /// （扩展记录等）reject=NoFileName 但片段照常返回，供组装阶段拼合消费。
    /// allowDeleted（v0.3.6 残留全景，只读统计专用）：未使用记录不再按
    /// NotInUse 拒绝、照常解析属性并在片段上标 IsDeleted；签名/USA 校验
    /// 不放宽（撕裂/损坏的记录宁可不收）。默认 false，活记录流程行为不变。
    /// </summary>
    internal static RecordFragment? ParseFragment(ReadOnlySpan<byte> record, long recordNumber, out MftReject reject, bool allowDeleted = false)
    {
        var buf = FixupCopy(record, out reject, out var usaSkipped);
        if (buf == null) return null;

        ushort flags = BitConverter.ToUInt16(buf, 22);
        bool inUse = (flags & 0x01) != 0;
        bool isDir = (flags & 0x02) != 0;
        if (!inUse && !allowDeleted) { reject = MftReject.NotInUse; return null; }

        var frag = new RecordFragment { RecordNumber = recordNumber, IsDirectory = isDir, IsDeleted = !inUse, UsaSkipped = usaSkipped };
        if (buf.Length >= 40)
            frag.BaseRecordRef = BitConverter.ToInt64(buf, 32) & 0x0000FFFFFFFFFFFFL;
        string? bestName = null; int bestNsRank = int.MaxValue; long parent = -1;
        DateTime lastWrite = DateTime.MinValue;
        string attrs = "";

        int pos = BitConverter.ToUInt16(buf, 20);
        while (pos + 16 <= buf.Length)
        {
            uint type = BitConverter.ToUInt32(buf, pos);
            if (type == 0xFFFFFFFF) break;
            int attrLen = BitConverter.ToInt32(buf, pos + 4);
            if (attrLen <= 0 || pos + attrLen > buf.Length) break;
            byte nonResident = buf[pos + 8];

            if (type == 0x30) // $FILE_NAME
            {
                if (nonResident == 0)
                {
                    int contentLen = BitConverter.ToInt32(buf, pos + 16);
                    int contentOff = pos + BitConverter.ToUInt16(buf, pos + 20);
                    if (contentOff + contentLen <= buf.Length && contentLen >= 66)
                    {
                        long p = BitConverter.ToInt64(buf, contentOff) & 0x0000FFFFFFFFFFFFL;
                        int nameLen = buf[contentOff + 64];
                        int ns = buf[contentOff + 65];
                        if (contentOff + 66 + nameLen * 2 <= buf.Length)
                        {
                            var name = Encoding.Unicode.GetString(buf, contentOff + 66, nameLen * 2);
                            int rank = ns switch { 1 => 0, 3 => 1, 0 => 2, _ => 3 }; // Win32 优先，DOS 名最后
                            if (rank < bestNsRank) { bestNsRank = rank; bestName = name; parent = p; }
                            if (ns is 1 or 3) frag.Win32NameCount++;
                            long ft = BitConverter.ToInt64(buf, contentOff + 16); // $FILE_NAME 修改时间：父引用(8) 之后依次为创建(8)、修改(16)
                            if (ft > 0) { try { var t = DateTime.FromFileTimeUtc(ft); if (t > lastWrite) lastWrite = t; } catch { } }
                            uint fileAttrs = BitConverter.ToUInt32(buf, contentOff + 56);
                            if ((fileAttrs & 0x10000000) != 0) frag.IsDirectory = true;
                            if ((fileAttrs & 0x400) != 0) frag.IsReparse = true;
                            var at = (frag.IsDirectory ? "D" : "")
                                + ((fileAttrs & 0x01) != 0 ? "R" : "")
                                + ((fileAttrs & 0x02) != 0 ? "H" : "")
                                + ((fileAttrs & 0x04) != 0 ? "S" : "")
                                + ((fileAttrs & 0x20) != 0 ? "A" : "");
                            if (at.Length > attrs.Length) attrs = at;
                        }
                    }
                }
            }
            else if (type == 0x80) // $DATA（只取未命名主数据流的段头）
            {
                int nameLen = buf[pos + 9];
                if (nameLen == 0)
                {
                    var seg = new DataSegment { SourceRecord = recordNumber };
                    if (nonResident != 0)
                    {
                        seg.LowestVcn = BitConverter.ToInt64(buf, pos + 16);
                        seg.HeaderAllocated = BitConverter.ToInt64(buf, pos + 40);
                        seg.DataSize = BitConverter.ToInt64(buf, pos + 48);
                        int runsOff = BitConverter.ToUInt16(buf, pos + 32);
                        if (runsOff > 0 && runsOff < attrLen)
                        {
                            var runs = DecodeRunlist(new ReadOnlySpan<byte>(buf, pos + runsOff, attrLen - runsOff), seg.LowestVcn, 0, out _);
                            seg.RunClusters = runs.Where(r => r.StartLcn >= 0).Sum(r => r.LengthClusters);
                        }
                    }
                    else
                    {
                        seg.Resident = true;
                        seg.ResidentSize = BitConverter.ToInt32(buf, pos + 16);
                        seg.DataSize = seg.ResidentSize;
                        seg.HeaderAllocated = seg.ResidentSize;
                    }
                    frag.DataSegments.Add(seg);
                    frag.LegacySize = seg.DataSize; // 旧口径：最后一个段头的值（多段时正是被读小的那个）
                }
            }
            else if (type == 0x20 && nonResident == 0) // $ATTRIBUTE_LIST（驻留）：收未命名 $DATA 的去向
            {
                int contentLen = BitConverter.ToInt32(buf, pos + 16);
                int contentOff = pos + BitConverter.ToUInt16(buf, pos + 20);
                int end = Math.Min(contentOff + contentLen, buf.Length);
                foreach (var e in ParseAttrListEntries(buf, contentOff, end))
                    if (e.Type == 0x80 && e.NameLength == 0)
                        frag.DataAttrRefs.Add((e.LowestVcn, e.RecordNumber));
            }
            else if (type == 0x20) // $ATTRIBUTE_LIST（非驻留，F10）：内容在盘上，只记区段表与总长，读回解析在 ReadViaRuns
            {
                long dataSize = BitConverter.ToInt64(buf, pos + 48);
                int runsOff = BitConverter.ToUInt16(buf, pos + 32);
                if (runsOff > 0 && runsOff < attrLen && dataSize > 0)
                {
                    var runs = DecodeRunlist(new ReadOnlySpan<byte>(buf, pos + runsOff, attrLen - runsOff),
                        BitConverter.ToInt64(buf, pos + 16), 0, out _);
                    frag.AttrListRuns.AddRange(runs);
                    frag.AttrListDataSize += dataSize;
                }
            }
            pos += attrLen;
        }

        frag.LastWriteUtc = lastWrite;
        frag.Attributes = attrs;
        if (bestName == null) { reject = MftReject.NoFileName; return frag; }
        frag.HasFileName = true;
        frag.BestName = bestName;
        frag.ParentRecord = parent;
        reject = MftReject.None;
        return frag;
    }

    /// <summary>
    /// 段集合 → 文件大小/分配。大小 = 各段 DataSize 取 max（VCN-0 段是总量、
    /// 其余段是累计值，max 在两种口径下都是总量）。分配：单段用段头值（与旧
    /// 口径逐字一致）；多段按 runlist 非稀疏簇数 × 簇大小实算（段头分配是
    /// per-extent 口径、实现间有分歧，实算绕开分歧），无 runlist 的段回落段头值。
    /// </summary>
    internal static (long Size, long Allocated) AggregateSegments(IReadOnlyList<DataSegment> segments, long clusterSize)
    {
        if (segments.Count == 0) return (0, 0);
        long size = segments.Max(s => s.DataSize);
        long alloc;
        if (segments.Count == 1)
        {
            var s = segments[0];
            alloc = s.Resident ? s.ResidentSize : s.HeaderAllocated;
        }
        else
        {
            alloc = 0;
            foreach (var s in segments)
                alloc += s.Resident ? s.ResidentSize : (s.RunClusters >= 0 ? s.RunClusters * clusterSize : s.HeaderAllocated);
        }
        return (size, alloc);
    }

    /// <summary>
    /// 把逐记录片段组装成条目：基础记录（有 $FILE_NAME 且不寄生于他人）产出条目，
    /// 其 $DATA 段集合 = 自身段 + 属性列表指明的扩展记录段 + 以基础引用指回本
    /// 记录的扩展片段段（按 LowestVcn 去重）。扩展片段不单独产出条目。
    /// stats 在此统一结算（产出计数、拼合消费、未被消费的无名记录仍按 NoFileName 记）。
    /// </summary>
    internal static List<MftEntry> AssembleEntries(IReadOnlyList<RecordFragment> fragments, long clusterSize, MftScanStats? stats)
    {
        // F29：USA 未校验放行的片段计数（片段层是唯一能看见这个标记的地方）
        if (stats != null)
            foreach (var f in fragments)
                if (f.UsaSkipped) stats.UsaSkipped++;
        var byRec = new Dictionary<long, RecordFragment>();
        foreach (var f in fragments) byRec[f.RecordNumber] = f;
        var consumed = new HashSet<long>();
        var entries = new List<MftEntry>();
        // 兜底拼合的索引：以基础记录引用指回「他人」的片段按所指记录分组
        // （避免逐基础记录全表扫描）。F10 起不再要求无名——带 $FILE_NAME 的扩展
        // 记录在 NTFS 上同样常见，旧口径把它们挡在兜底之外、其 $DATA 段只能靠
        // 属性列表 refs 命中，refs 失效时尾段照样丢失。名字归属仍以基础记录为准，
        // 扩展片段只贡献段、永不单独产出条目。
        var extensionsByBaseRef = new Dictionary<long, List<RecordFragment>>();
        foreach (var g in fragments)
        {
            if (g.BaseRecordRef == 0 || g.BaseRecordRef == g.RecordNumber) continue;
            if (!byRec.ContainsKey(g.BaseRecordRef)) continue;
            if (!extensionsByBaseRef.TryGetValue(g.BaseRecordRef, out var lst)) extensionsByBaseRef[g.BaseRecordRef] = lst = new List<RecordFragment>();
            lst.Add(g);
        }

        bool IsBase(RecordFragment f)
            => f.HasFileName && (f.BaseRecordRef == 0 || f.BaseRecordRef == f.RecordNumber || !byRec.ContainsKey(f.BaseRecordRef));

        foreach (var f in fragments)
        {
            if (!IsBase(f)) continue;
            var segs = new List<DataSegment>();
            var seenVcn = new HashSet<long>();
            foreach (var s in f.DataSegments) if (seenVcn.Add(s.LowestVcn)) segs.Add(s);
            foreach (var (vcn, recNo) in f.DataAttrRefs)
            {
                if (recNo == f.RecordNumber || !seenVcn.Add(vcn)) continue;
                if (byRec.TryGetValue(recNo, out var ext))
                {
                    var seg = ext.DataSegments.FirstOrDefault(s => s.LowestVcn == vcn);
                    if (seg != null) { segs.Add(seg); consumed.Add(recNo); }
                }
            }
            if (extensionsByBaseRef.TryGetValue(f.RecordNumber, out var pointing)) // 兜底：指回本记录的扩展片段，未被 refs 消费的段一并拼入
            {
                foreach (var g in pointing)
                {
                    if (consumed.Contains(g.RecordNumber)) continue;
                    bool any = false;
                    foreach (var s in g.DataSegments) if (seenVcn.Add(s.LowestVcn)) { segs.Add(s); any = true; }
                    if (any) consumed.Add(g.RecordNumber);
                }
            }

            var (size, alloc) = AggregateSegments(segs, clusterSize);
            var entry = new MftEntry
            {
                RecordNumber = f.RecordNumber,
                Name = f.BestName,
                ParentRecord = f.ParentRecord,
                IsDirectory = f.IsDirectory,
                IsReparse = f.IsReparse,
                Size = size,
                Allocated = alloc,
                LastWriteUtc = f.LastWriteUtc,
                Attributes = f.Attributes
            };
            entries.Add(entry);
            if (stats != null)
            {
                stats.CountAssembled(entry);
                if (!f.IsDirectory)
                {
                    int fromOther = segs.Count(s => s.SourceRecord != f.RecordNumber);
                    if (segs.Count > 1 || fromOther > 0) stats.DataMergedFiles++;
                    long gain = size - f.LegacySize;
                    if (gain > 0) stats.MergeGainBytes += gain;
                    if (size == 0)
                    {
                        stats.ZeroSizeFiles++;
                        if (segs.Count == 0) stats.FilesWithoutData++;
                    }
                    if (f.Win32NameCount > 1)
                    {
                        stats.MultiLinkFiles++;
                        stats.MultiLinkExtraBytes += size * (f.Win32NameCount - 1);
                    }
                }
            }
        }
        if (stats != null)
        {
            // 槽位结算：产出条目的槽已由 CountAssembled 记 Parsed（但 TotalSlots 要在这里补齐）；
            // 被拼合消费的扩展槽记 MergedExtensionRecords；其余无名片段槽仍按旧口径记 NoFileName。
            foreach (var e in entries) stats.TotalSlots++;
            foreach (var recNo in consumed) stats.CountMergedExtension();
            var producedRecs = new HashSet<long>(entries.Select(e => e.RecordNumber));
            foreach (var f in fragments)
            {
                if (producedRecs.Contains(f.RecordNumber)) continue;
                if (consumed.Contains(f.RecordNumber)) continue;
                stats.Tally(MftReject.NoFileName, null); // 没产出也没被消费的片段槽（无名孤儿/寄生记录），按旧口径归无文件名
            }
        }
        return entries;
    }

    /// <summary>签名校验＋USA 修正，返回可解析的记录副本；失败时 reject 说明原因。
    /// usaSkipped（F29，v0.3.8.1）：USA 头不可用（usaCount&lt;2 或越界）时旧口径是
    /// 静默放行——记录带着未修复的扇区尾字节进解析，撕裂记录可能蒙混过关且账上
    /// 无痕。新口径照常放行（不扩大拒绝面），但把「没做成 USA 校验」标出来，
    /// 由组装阶段计入 stats.UsaSkipped，对账时看得见这批记录的可信度打了折。</summary>
    private static byte[]? FixupCopy(ReadOnlySpan<byte> record, out MftReject reject, out bool usaSkipped)
    {
        reject = MftReject.None;
        usaSkipped = false;
        if (record.Length < 512) { reject = MftReject.TooShort; return null; }
        if (record[0] != (byte)'F' || record[1] != (byte)'I' || record[2] != (byte)'L' || record[3] != (byte)'E')
        { reject = MftReject.BadSignature; return null; }

        var buf = record.ToArray();
        int usaOffset = BitConverter.ToUInt16(buf, 4);
        int usaCount = BitConverter.ToUInt16(buf, 6); // 含序列号本身
        if (usaCount < 2 || usaOffset + usaCount * 2 > buf.Length) usaSkipped = true;
        if (usaCount >= 2 && usaOffset + usaCount * 2 <= buf.Length)
        {
            ushort seq = BitConverter.ToUInt16(buf, usaOffset);
            for (int i = 1; i < usaCount; i++)
            {
                int sectorEnd = i * 512 - 2;
                if (sectorEnd + 2 > buf.Length) break;
                if (BitConverter.ToUInt16(buf, sectorEnd) != seq) { reject = MftReject.UsaMismatch; return null; } // 扇区校验失败：记录损坏/撕裂
                ushort orig = BitConverter.ToUInt16(buf, usaOffset + i * 2);
                buf[sectorEnd] = (byte)(orig & 0xFF);
                buf[sectorEnd + 1] = (byte)(orig >> 8);
            }
        }
        return buf;
    }

    /// <summary>
    /// 解码一段 $DATA 的数据运行表（runlist）：每项 = 长度字段字节数/偏移字段字节数 + 长度 + 有符号相对 LCN 偏移。
    /// LCN 偏移是相对上一段末尾 LCN 的增量链：runlist 被 $ATTRIBUTE_LIST 拆到多个记录时，
    /// 后段的增量接着前段的 endLcn 继续累加，故调用方须把 startLcn 穿进来、把 endLcn 穿回去。
    /// </summary>
    public static List<MftRun> DecodeRunlist(ReadOnlySpan<byte> runlist, long startVcn, long startLcn, out long endLcn)
    {
        var runs = new List<MftRun>();
        long vcn = startVcn, lcn = startLcn;
        int pos = 0;
        while (pos < runlist.Length)
        {
            byte header = runlist[pos++];
            if (header == 0) break;
            int lenSize = header & 0x0F, offSize = (header >> 4) & 0x0F;
            if (lenSize == 0 || pos + lenSize + offSize > runlist.Length) break;
            long length = 0;
            for (int i = 0; i < lenSize; i++) length |= (long)runlist[pos + i] << (8 * i);
            pos += lenSize;
            long runLcn = -1;
            if (offSize > 0)
            {
                long delta = 0;
                for (int i = 0; i < offSize; i++) delta |= (long)runlist[pos + i] << (8 * i);
                if ((runlist[pos + offSize - 1] & 0x80) != 0) delta |= -1L << (8 * offSize); // 符号扩展
                lcn += delta;
                runLcn = lcn;
                pos += offSize;
            }
            if (length <= 0) break;
            runs.Add(new MftRun(vcn, length, runLcn));
            vcn += length;
        }
        endLcn = lcn;
        return runs;
    }

    /// <summary>
    /// 读一条记录里未命名 $DATA 的区段表；若属性溢出到扩展记录，$ATTRIBUTE_LIST 里
    /// type=0x80 的条目会给出（起始 VCN → 所在记录号），一并回传供调用方拼段。
    /// 专为 $MFT 自身（0 号记录）设计，一般文件不需要。
    /// </summary>
    public static bool TryReadDataLayout(ReadOnlySpan<byte> record, long startLcn, out List<MftRun> runs, out List<(long LowestVcn, long RecordNumber)> segments, out long endLcn,
        out List<MftRun> attrListRuns, out long attrListDataSize)
    {
        runs = new List<MftRun>();
        segments = new List<(long, long)>();
        attrListRuns = new List<MftRun>();
        attrListDataSize = 0;
        endLcn = startLcn;
        var buf = FixupCopy(record, out _, out _);
        if (buf == null) return false;
        long lcnCursor = startLcn;

        int pos = BitConverter.ToUInt16(buf, 20);
        while (pos + 16 <= buf.Length)
        {
            uint type = BitConverter.ToUInt32(buf, pos);
            if (type == 0xFFFFFFFF) break;
            int attrLen = BitConverter.ToInt32(buf, pos + 4);
            if (attrLen <= 0 || pos + attrLen > buf.Length) break;
            byte nonResident = buf[pos + 8];

            if (type == 0x80 && buf[pos + 9] == 0 && nonResident != 0) // 未命名 $DATA（非驻留）
            {
                long startVcn = BitConverter.ToInt64(buf, pos + 16);
                int runsOff = BitConverter.ToUInt16(buf, pos + 32);
                if (runsOff > 0 && pos + runsOff < pos + attrLen)
                {
                    runs.AddRange(DecodeRunlist(new ReadOnlySpan<byte>(buf, pos + runsOff, attrLen - runsOff), startVcn, lcnCursor, out var segEnd));
                    lcnCursor = segEnd;
                    endLcn = segEnd;
                }
            }
            else if (type == 0x20 && nonResident == 0) // $ATTRIBUTE_LIST（驻留）
            {
                int contentLen = BitConverter.ToInt32(buf, pos + 16);
                int contentOff = pos + BitConverter.ToUInt16(buf, pos + 20);
                int end = Math.Min(contentOff + contentLen, buf.Length);
                foreach (var e in ParseAttrListEntries(buf, contentOff, end))
                    if (e.Type == 0x80) segments.Add((e.LowestVcn, e.RecordNumber));
            }
            else if (type == 0x20) // $ATTRIBUTE_LIST（非驻留，F10）：只带回区段表与总长，内容由 ReadMftLayout 从卷上读回
            {
                long dataSize = BitConverter.ToInt64(buf, pos + 48);
                int runsOff = BitConverter.ToUInt16(buf, pos + 32);
                if (runsOff > 0 && runsOff < attrLen && dataSize > 0)
                {
                    attrListRuns.AddRange(DecodeRunlist(new ReadOnlySpan<byte>(buf, pos + runsOff, attrLen - runsOff),
                        BitConverter.ToInt64(buf, pos + 16), 0, out _));
                    attrListDataSize += dataSize;
                }
            }
            pos += attrLen;
        }
        return true;
    }

    /// <summary>
    /// 按区段表从卷上读回一段非驻留属性体（如溢出的 $ATTRIBUTE_LIST 内容）；
    /// 稀疏段按零填充跳过。总长异常（≤0 或 &gt;256MB）返回 null——属性列表
    /// 不可能那么大，宁可不读也不拿损坏字段去分配内存。
    /// </summary>
    private static byte[]? ReadRunsContent(Stream volume, IReadOnlyList<MftRun> runs, long dataSize, int bytesPerCluster)
    {
        if (dataSize <= 0 || dataSize > 256L * 1024 * 1024) return null;
        var content = new byte[dataSize];
        long filled = 0;
        foreach (var run in runs.OrderBy(r => r.StartVcn))
        {
            if (filled >= content.Length) break;
            long want = Math.Min(run.LengthClusters * (long)bytesPerCluster, content.Length - filled);
            if (want <= 0) continue;
            if (run.StartLcn >= 0)
            {
                volume.Seek(run.StartLcn * (long)bytesPerCluster, SeekOrigin.Begin);
                int got = 0;
                while (got < want)
                {
                    int n = volume.Read(content, (int)(filled + got), (int)(want - got));
                    if (n <= 0) break;
                    got += n;
                }
            }
            filled += want;
        }
        return content;
    }

    /// <summary>
    /// 残留全景的已删记录收集（v0.3.6）：主流程按 NotInUse 拒绝的槽，用
    /// allowDeleted 重解析一次——有 $FILE_NAME 且是基础记录形态（基础引用
    /// 为 0 或指向自身）才收；大小只认本记录自己的 $DATA 段（不跨记录拼合，
    /// 已删文件的扩展记录多半已被复用，拼了反而是编造数字），没有 $DATA 段
    /// 的如实标 HasSize=false。纯旁路：不影响主流程的任何计数与产出。
    /// </summary>
    private static void CollectDeleted(ReadOnlySpan<byte> record, long recordNumber, long clusterSize, List<DeletedMftRecord> sink)
    {
        var frag = ParseFragment(record, recordNumber, out _, allowDeleted: true);
        if (frag == null || !frag.HasFileName) return;
        if (frag.BaseRecordRef != 0 && frag.BaseRecordRef != frag.RecordNumber) return;
        var item = new DeletedMftRecord
        {
            RecordNumber = frag.RecordNumber,
            Name = frag.BestName,
            ParentRecord = frag.ParentRecord,
            IsDirectory = frag.IsDirectory
        };
        if (frag.DataSegments.Count > 0)
        {
            item.HasSize = true;
            item.Size = AggregateSegments(frag.DataSegments, clusterSize).Size;
        }
        sink.Add(item);
    }

    /// <summary>从 MFT 流顺序读出全部在用条目（连续流，仅供单测与小卷）。逐槽出片段后统一组装（v0.3.2 拼合）。</summary>
    public static List<MftEntry> ReadAll(Stream stream, int recordSize = 1024, MftScanStats? stats = null, int clusterSize = 4096, List<DeletedMftRecord>? deletedSink = null, CancellationToken ct = default)
    {
        var fragments = new List<RecordFragment>();
        var buffer = new byte[recordSize];
        long recNo = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = 0;
            while (read < recordSize)
            {
                int n = stream.Read(buffer, read, recordSize - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < recordSize) break;
            var frag = ParseFragment(buffer, recNo, out var reject);
            if (frag != null) fragments.Add(frag);
            else
            {
                stats?.Tally(reject, null); // 硬拒绝（签名/USA/未使用/过短）在收集点当场结算；其余槽由组装统一结算
                if (reject == MftReject.NotInUse && deletedSink != null)
                    CollectDeleted(buffer, recNo, clusterSize, deletedSink);
            }
            recNo++;
        }
        return AssembleEntries(fragments, clusterSize, stats);
    }

    /// <summary>
    /// 按区段表流式读完整 $MFT：逐区段 seek 到物理位置顺序解析，记录号按其在
    /// $MFT 内的字节偏移推算（与区段在盘上的位置无关）。这是修复漏扫的主通道：
    /// 旧实现把 $MFT 当连续字节线性读，第二区段起全是别的文件的数据、整片丢失。
    /// </summary>
    public static List<MftEntry> ReadViaRuns(Stream volume, IReadOnlyList<MftRun> runs, int bytesPerCluster, int recordSize, long validBytes, MftScanStats? stats = null, List<DeletedMftRecord>? deletedSink = null, CancellationToken ct = default)
    {
        // 取消口径（v0.3.7.7）：逐区段、逐块（64 条记录）查一次令牌——慢盘/
        // 坏盘（坏 U 盘、外置盘）上读 MFT 可能拖很久，用户点取消必须能在
        // 下一块就停，而不是等整盘读完；真卡死在单次内核 ReadFile 里仍救
        // 不回来，那种情况靠宿主的 [设备] 面包屑定位是哪块盘。
        ct.ThrowIfCancellationRequested();
        var fragments = new List<RecordFragment>();
        if (stats != null) stats.ExtentCount = runs.Count;
        var ordered = runs.OrderBy(r => r.StartVcn).ToList();
        var buffer = new byte[recordSize * 64];
        foreach (var run in ordered)
        {
            ct.ThrowIfCancellationRequested();
            long runMftBytes = run.LengthClusters * (long)bytesPerCluster;
            long mftStartByte = run.StartVcn * (long)bytesPerCluster;
            long toReadTotal = Math.Min(runMftBytes, Math.Max(0, validBytes - mftStartByte));
            if (toReadTotal <= 0) continue;
            if (run.StartLcn < 0) // 稀疏段：整段是洞，没有记录
            {
                if (stats != null) { long n = toReadTotal / recordSize; stats.TotalSlots += n; stats.SparseSlots += n; }
                continue;
            }
            volume.Seek(run.StartLcn * (long)bytesPerCluster, SeekOrigin.Begin);
            // F30（v0.3.8.1）：按记录对齐的结转读——旧口径拿「本块读到的字节数」直接
            // 推进，流一旦短读（got 不是 recordSize 整数倍），残尾被吞、后续记录
            // 全部错位成片 BadSignature，与漏扫同形难分辨。新口径：工作缓冲尾部
            // 不满一条记录的残尾结转到下一块头部拼齐，记录边界永远对齐；
            // 区段末尾不足一条的残数（本就不是完整记录）照旧丢弃。
            long readTotal = 0;   // 已从卷上读走的字节
            long parsedTotal = 0; // 已拼成整记录消费的字节
            int fill = 0;         // buffer 里待消费的字节（< recordSize 的残尾＋新读入）
            while (readTotal < toReadTotal)
            {
                ct.ThrowIfCancellationRequested();
                int want = (int)Math.Min(buffer.Length - fill, toReadTotal - readTotal);
                if (want <= 0) break;
                int got = 0;
                while (got < want)
                {
                    int n = volume.Read(buffer, fill + got, want - got);
                    if (n <= 0) break;
                    got += n;
                }
                if (got == 0) break;
                readTotal += got;
                fill += got;
                int full = fill / recordSize;
                for (int i = 0; i < full; i++)
                {
                    long recNo = (mftStartByte + parsedTotal + (long)i * recordSize) / recordSize;
                    var frag = ParseFragment(new ReadOnlySpan<byte>(buffer, i * recordSize, recordSize), recNo, out var reject);
                    if (frag != null) fragments.Add(frag);
                    else
                    {
                        stats?.Tally(reject, null); // 硬拒绝当场结算；可组装槽（None/NoFileName）由组装统一结算
                        if (reject == MftReject.NotInUse && deletedSink != null)
                            CollectDeleted(new ReadOnlySpan<byte>(buffer, i * recordSize, recordSize), recNo, bytesPerCluster, deletedSink);
                    }
                }
                int consumed = full * recordSize;
                parsedTotal += consumed;
                fill -= consumed;
                if (fill > 0) Array.Copy(buffer, consumed, buffer, 0, fill); // 残尾挪到头部，等下一块拼齐
            }
        }
        ResolveAttrLists(volume, fragments, bytesPerCluster);
        return AssembleEntries(fragments, bytesPerCluster, stats);
    }

    /// <summary>
    /// F10：把非驻留 $ATTRIBUTE_LIST 的内容按其区段表从卷上读回，解析出的
    /// $DATA 段去向并入片段的 DataAttrRefs。属性列表大到非驻留（极端碎片文件）
    /// 时基础记录里一条 refs 都收不到，不补这一步尾段照样丢失——与 v0.3.2
    /// 修掉的「大小读小」事故同形。ReadAll（只有 MFT 流、没有卷）无从读回，
    /// 该路径下保持未解析（产品路径走 ReadViaRuns，不受影响）。
    /// </summary>
    private static void ResolveAttrLists(Stream volume, List<RecordFragment> fragments, int bytesPerCluster)
    {
        foreach (var f in fragments)
        {
            if (f.AttrListRuns.Count == 0) continue;
            var content = ReadRunsContent(volume, f.AttrListRuns, f.AttrListDataSize, bytesPerCluster);
            if (content == null) continue;
            foreach (var e in ParseAttrListEntries(content, 0, content.Length))
                if (e.Type == 0x80 && e.NameLength == 0)
                    f.DataAttrRefs.Add((e.LowestVcn, e.RecordNumber));
        }
    }

    /// <summary>
    /// 解出 $MFT 自身的完整区段表：读 0 号记录 → 取其 $DATA 区段；若 $ATTRIBUTE_LIST
    /// 把后续区段放在扩展记录里，按已有区段定位那些记录逐个并段（扩展记录由 NTFS
    /// 在 $MFT 增长时分配，通常落在先行区段覆盖范围内）。
    /// </summary>
    public static List<MftRun> ReadMftLayout(Stream volume, long mftStartByte, int bytesPerCluster, int recordSize, MftScanStats? stats = null)
    {
        var rec0 = ReadRecordAt(volume, mftStartByte, recordSize);
        if (rec0 == null || !TryReadDataLayout(rec0, 0, out var runs, out var segments, out var lcnCursor, out var alRuns, out var alSize))
            throw new InvalidOperationException("$MFT 0 号记录解析失败");
        if (runs.Count == 0) throw new InvalidOperationException("$MFT 0 号记录没有 $DATA 区段表");

        // F10：0 号记录的 $ATTRIBUTE_LIST 本身非驻留时，内容按其区段表从卷上读回，
        // 段去向并入 segments（与驻留列表同口径：type=0x80 全收，$MFT 的 $DATA 无名）
        void MergeAttrListContent(List<MftRun> runsOfList, long sizeOfList)
        {
            var content = ReadRunsContent(volume, runsOfList, sizeOfList, bytesPerCluster);
            if (content == null) return;
            foreach (var e in ParseAttrListEntries(content, 0, content.Length))
                if (e.Type == 0x80 && !segments.Contains((e.LowestVcn, e.RecordNumber)))
                    segments.Add((e.LowestVcn, e.RecordNumber));
        }
        if (alRuns.Count > 0) MergeAttrListContent(alRuns, alSize);

        if (stats != null && (segments.Count > 0 || alRuns.Count > 0)) stats.UsedAttributeList = true;
        var extra = segments.Where(s => s.RecordNumber != 0).OrderBy(s => s.LowestVcn).ToList();
        var visited = new HashSet<long>();
        for (int i = 0; i < extra.Count; i++) // 列表可增长：扩展记录的列表里可能再给出新段
        {
            var seg = extra[i];
            if (!visited.Add(seg.RecordNumber)) continue;
            var rec = ReadRecordViaRuns(volume, runs, bytesPerCluster, recordSize, mftStartByte, seg.RecordNumber);
            if (rec != null && TryReadDataLayout(rec, lcnCursor, out var segRuns, out var segSegs, out var segEnd, out var segAlRuns, out var segAlSize)
                && (segRuns.Count > 0 || segAlRuns.Count > 0))
            {
                runs.AddRange(segRuns);
                if (segRuns.Count > 0) lcnCursor = segEnd; // LCN 增量链跨段连续，后段接着前段末尾累加
                foreach (var s2 in segSegs)
                    if (!segments.Contains(s2)) { segments.Add(s2); if (s2.RecordNumber != 0) extra.Add(s2); }
                if (segAlRuns.Count > 0)
                {
                    int before = segments.Count;
                    MergeAttrListContent(segAlRuns, segAlSize);
                    for (int k = before; k < segments.Count; k++)
                        if (segments[k].RecordNumber != 0) extra.Add(segments[k]);
                }
            }
            else if (stats != null) stats.AttrListSegmentsMissed++;
        }
        // 同一起始 VCN 只留一份（0 号记录自身的区段可能被属性列表重复引用）
        return runs.GroupBy(r => r.StartVcn).Select(g => g.First()).OrderBy(r => r.StartVcn).ToList();
    }

    private static byte[]? ReadRecordAt(Stream volume, long byteOffset, int recordSize)
    {
        var buf = new byte[recordSize];
        volume.Seek(byteOffset, SeekOrigin.Begin);
        int got = 0;
        while (got < recordSize)
        {
            int n = volume.Read(buf, got, recordSize - got);
            if (n <= 0) return null;
            got += n;
        }
        return buf;
    }

    /// <summary>用（尚不完整的）区段表定位第 recNo 号记录：算出它在 $MFT 内的字节偏移，再经区段映射到盘上位置。</summary>
    private static byte[]? ReadRecordViaRuns(Stream volume, IReadOnlyList<MftRun> runs, int bytesPerCluster, int recordSize, long mftStartByte, long recNo)
    {
        long mftByteOff = recNo * (long)recordSize;
        long vcn = mftByteOff / bytesPerCluster;
        foreach (var run in runs.OrderBy(r => r.StartVcn))
        {
            if (run.StartLcn < 0) continue;
            if (vcn >= run.StartVcn && vcn < run.StartVcn + run.LengthClusters)
            {
                long phys = run.StartLcn * (long)bytesPerCluster + (mftByteOff - run.StartVcn * (long)bytesPerCluster);
                return ReadRecordAt(volume, phys, recordSize);
            }
        }
        return null;
    }

    /// <summary>按父引用把条目拼成全路径原始记录（根记录 5 = 卷根）。
    /// F28（v0.3.8.1）：父链深度上限 64 → 512——深层 node_modules、嵌套备份目录
    /// 在 64 层就会被误挂到根下（位置与占比归属全错）；512 层仍兜得住病态父链
    /// 环，超限照旧挂根不丢数据，并计入 stats.PathsHungToRoot 让对账看得见。</summary>
    public static List<RawEntry> ToRawEntries(IReadOnlyList<MftEntry> entries, string rootPath, MftScanStats? stats = null)
    {
        var byRec = new Dictionary<long, MftEntry>();
        foreach (var e in entries) byRec[e.RecordNumber] = e;
        var pathCache = new Dictionary<long, string>();

        string BuildPath(MftEntry e, int depth)
        {
            if (e.RecordNumber == 5) return PathSafety.Normalize(rootPath);
            if (pathCache.TryGetValue(e.RecordNumber, out var cached)) return cached;
            if (depth > 512) { if (stats != null) stats.PathsHungToRoot++; return PathSafety.Normalize(rootPath) + "\\" + e.Name; }
            if (!byRec.TryGetValue(e.ParentRecord, out var parent))
                return PathSafety.Normalize(rootPath) + "\\" + e.Name; // 父链断裂：挂到根下，不丢数据
            var pp = BuildPath(parent, depth + 1);
            var full = pp.TrimEnd('\\') + "\\" + e.Name;
            pathCache[e.RecordNumber] = full;
            return full;
        }

        var raw = new List<RawEntry>();
        foreach (var e in entries)
        {
            if (e.RecordNumber == 5) continue;
            raw.Add(new RawEntry
            {
                FullPath = BuildPath(e, 0),
                IsDir = e.IsDirectory,
                IsReparse = e.IsReparse,
                Size = e.IsDirectory ? 0 : e.Size,
                Allocated = e.IsDirectory ? 0 : e.Allocated,
                LastWriteUtc = e.LastWriteUtc,
                Attributes = e.Attributes
            });
        }
        return raw;
    }
}

/// <summary>
/// Windows 原始卷读取：打开 \\.\X: → FSCTL_GET_NTFS_VOLUME_DATA 定位 $MFT 起点 →
/// 解析 0 号记录的区段表（$MFT 在盘上不保证连续！）→ 按区段流式读完。
/// 非 Windows / 非 NTFS / 无管理员权限时抛异常，由上层回落目录遍历并如实标注路线。
/// </summary>
public static class NtfsMftVolumeReader
{
    private const uint FSCTL_GET_NTFS_VOLUME_DATA = 0x00090064;
    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x1, FILE_SHARE_WRITE = 0x2, OPEN_EXISTING = 3;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(IntPtr h, uint code, IntPtr inBuf, uint inSize, byte[] outBuf, uint outSize, out uint returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(IntPtr h, byte[] buf, uint toRead, out uint read, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFilePointerEx(IntPtr h, long distance, out long newPos, uint method);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    /// <summary>把原始卷句柄包成可 seek 的只读流（供区段读取与离线单测共用同一条代码路径）。</summary>
    private sealed class VolumeStream : Stream
    {
        private readonly IntPtr _handle;
        private long _pos;
        public VolumeStream(IntPtr handle) { _handle = handle; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => Seek(value, SeekOrigin.Begin); }
        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _pos + offset,
                _ => throw new NotSupportedException("卷流不支持 End 定位")
            };
            if (!SetFilePointerEx(_handle, target, out long np, 0))
                throw new InvalidOperationException($"卷定位失败（错误 {Marshal.GetLastWin32Error()}）");
            _pos = np;
            return _pos;
        }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int total = 0;
            var tmp = new byte[Math.Min(count, 1 << 20)];
            while (total < count)
            {
                int want = Math.Min(tmp.Length, count - total);
                if (!ReadFile(_handle, tmp, (uint)want, out uint got, IntPtr.Zero) || got == 0) break;
                Array.Copy(tmp, 0, buffer, offset + total, (int)got);
                total += (int)got;
                _pos += got;
                if (got < (uint)want) break;
            }
            return total;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            CloseHandle(_handle);
            base.Dispose(disposing);
        }
    }

    public static List<RawEntry> ReadDrive(string driveRoot) => ReadDrive(driveRoot, null);

    public static List<RawEntry> ReadDrive(string driveRoot, MftScanStats? stats, CancellationToken ct = default)
        => ReadDrive(driveRoot, stats, null, null, ct);

    /// <summary>
    /// 带残留全景旁路的整盘读取（v0.3.6）：deletedSink 收已删记录（只读统计，
    /// 见 MftParser 的 CollectDeleted），liveSink 收组装后的活条目（供残留
    /// 汇总拼父链目录名）。两个 sink 都可为 null，旧调用方行为逐字不变。
    /// ct（v0.3.7.7）：一路穿到区段/块读取循环，慢盘/坏盘上可取消。
    /// </summary>
    public static List<RawEntry> ReadDrive(string driveRoot, MftScanStats? stats, List<DeletedMftRecord>? deletedSink, List<MftEntry>? liveSink, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("MFT 读取仅支持 Windows");
        var letter = char.ToUpperInvariant(PathSafety.Normalize(driveRoot)[0]);
        var handle = CreateFile($@"\\.\{letter}:", GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            throw new InvalidOperationException($"无法打开卷 {letter}:（错误 {Marshal.GetLastWin32Error()}，通常需要管理员权限）");
        using var volume = new VolumeStream(handle);
        var outBuf = new byte[128];
        if (!DeviceIoControl(handle, FSCTL_GET_NTFS_VOLUME_DATA, IntPtr.Zero, 0, outBuf, (uint)outBuf.Length, out _, IntPtr.Zero))
            throw new InvalidOperationException("FSCTL_GET_NTFS_VOLUME_DATA 失败（可能不是 NTFS 分区）");
        int bytesPerCluster = BitConverter.ToInt32(outBuf, 44);
        int recordSize = BitConverter.ToInt32(outBuf, 48);
        long mftValid = BitConverter.ToInt64(outBuf, 56);
        long mftStartLcn = BitConverter.ToInt64(outBuf, 64);
        if (bytesPerCluster <= 0 || mftValid <= 0) throw new InvalidOperationException("NTFS 卷数据异常");
        if (recordSize < 512) recordSize = 1024; // 负数编码（2 的幂）与异常值一律按常见 1024 兜底

        long mftStartByte = mftStartLcn * (long)bytesPerCluster;
        var runs = MftParser.ReadMftLayout(volume, mftStartByte, bytesPerCluster, recordSize, stats);
        var entries = MftParser.ReadViaRuns(volume, runs, bytesPerCluster, recordSize, mftValid, stats, deletedSink, ct);
        if (liveSink != null) liveSink.AddRange(entries);
        return MftParser.ToRawEntries(entries, driveRoot, stats);
    }
}
