using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CleanerEngine;

public sealed class QuarantineEntry
{
    // F6：Id 用全长 GUID——旧版只取前 8 位（32 位空间），上万条的批次碰撞概率
    // 不可忽视，碰撞时按 Id 还原会误伤同 Id 的另一条。
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string OriginalPath { get; set; } = "";
    public string StoredRelativePath { get; set; } = "";
    public long Size { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public string Sha256 { get; set; } = "";
    public string RuleId { get; set; } = "";
    public string RuleName { get; set; } = "";
    public string Status { get; set; } = "Quarantined"; // Quarantined / Restored / Purged / Failed
    public string? Error { get; set; }
}

public sealed class QuarantineBatch
{
    public string BatchId { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string Source { get; set; } = "";
    public List<QuarantineEntry> Entries { get; set; } = new();
    [JsonIgnore] public string Dir { get; set; } = "";
    /// <summary>无清单无 journal 的残存目录合成出的记录（v0.3.24.0 孤儿
    /// 批次显形）：只在内存里标，不落盘。</summary>
    [JsonIgnore] public bool IsOrphan { get; set; }
    public long TotalSize => Entries.Where(e => e.Status == "Quarantined").Sum(e => e.Size);
    public DateTime ExpiresUtc(int retentionDays) => CreatedUtc.AddDays(retentionDays);
}

public sealed class MoveOutcome
{
    public int Moved { get; set; }
    public int Failed { get; set; }
    public List<string> Errors { get; } = new();
}

/// <summary>彻底删除结果（v0.3.24.0）：Completed=false 时批次登记保留、
/// manifest 已按实况重写（删掉的标 Purged、没删的仍 Quarantined），
/// Errors 逐条指名是哪个文件、什么原因，用户可直接重试或改走还原。</summary>
public sealed record PurgeOutcome(bool Completed, int DeletedFiles, List<string> Errors);

/// <summary>隔离区改址迁移结果（v0.3.8.6）：Success=false 时保证源原样、
/// 设置未切换（细节在 Error）；Success=true 时 Warnings 是非致命提示
/// （校验后删源个别失败、源文件本就缺失等，数据在新位置完整）。</summary>
public sealed class QuarantineMigrationOutcome
{
    public bool Success { get; set; }
    public bool SameVolume { get; set; }
    public int BatchCount { get; set; }
    public int FileCount { get; set; }
    public long TotalBytes { get; set; }
    public List<string> Warnings { get; } = new();
    public string? Error { get; set; }
}

/// <summary>
/// 隔离区：删除先进这里。批次目录 + manifest 清单；还原遇占用停下不覆盖；还原后校验大小与哈希。
/// </summary>
public sealed class QuarantineStore
{
    public string Root { get; }
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public QuarantineStore(string root) { Root = root; }

    private string BatchesDir => Path.Combine(Root, "batches");

    public QuarantineBatch CreateBatch(string source)
    {
        var id = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
        var dir = Path.Combine(BatchesDir, id);
        Directory.CreateDirectory(Path.Combine(dir, "files"));
        var batch = new QuarantineBatch { BatchId = id, CreatedUtc = DateTime.UtcNow, Source = source, Dir = dir };
        Save(batch);
        return batch;
    }

    /// <summary>
    /// 把一批文件移入隔离区。
    /// F5：每个文件移动前先把条目追加进 journal.jsonl、移动后定期增量保存
    /// manifest——进程中途崩溃/断电时，已移走的文件靠 journal 在 ListBatches
    /// 时恢复入账，不再成为不可见、不可还原、永不到期的孤儿。
    /// F4：dryRun 只在内存里组条目，绝不落盘（不写 journal/manifest），
    /// 隔离区里不会出现磁盘上不存在的幽灵批次。
    /// A7（v0.3.23.0）：接 CancellationToken 逐文件检查——旧签名无取消
    /// 通道，专清几十万文件点取消要等整批搬完。取消时先把已移入条目
    /// Save 落账再抛 OCE：已移入的按已移入记账、没轮到的不在账上，
    /// 账实一致，半成品批次可还原可到期。
    /// </summary>
    public MoveOutcome MoveIn(QuarantineBatch batch, IEnumerable<(string Path, string RuleId, string RuleName)> files, bool dryRun = false, CancellationToken ct = default)
    {
        var outcome = new MoveOutcome();
        int sinceSave = 0;
        try
        {
        foreach (var (path, ruleId, ruleName) in files)
        {
            ct.ThrowIfCancellationRequested();
            var entry = new QuarantineEntry { OriginalPath = path, RuleId = ruleId, RuleName = ruleName };
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) { entry.Status = "Failed"; entry.Error = "源文件不存在"; outcome.Failed++; outcome.Errors.Add($"{path}: 不存在"); batch.Entries.Add(entry); continue; }
                entry.Size = fi.Length;
                entry.LastWriteUtc = fi.LastWriteTimeUtc;
                entry.Sha256 = HashFile(path);
                entry.StoredRelativePath = ToStoredRelative(path);
                entry.Status = "Quarantined";
                if (!dryRun)
                {
                    var dest = Path.Combine(batch.Dir, "files", entry.StoredRelativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    AppendJournal(batch, entry); // 先写 journal 再执行移动：崩溃窗口里账先于文件落地
                    File.Move(path, dest, overwrite: false);
                    File.SetLastWriteTimeUtc(dest, entry.LastWriteUtc);
                }
                outcome.Moved++;
            }
            catch (Exception ex)
            {
                entry.Status = "Failed"; entry.Error = ex.Message;
                outcome.Failed++; outcome.Errors.Add($"{path}: {ex.Message}");
            }
            batch.Entries.Add(entry);
            if (!dryRun && ++sinceSave >= 200) { Save(batch); sinceSave = 0; } // 增量落盘（journal 兜住两次保存之间）
        }
        }
        catch (OperationCanceledException)
        {
            if (!dryRun) Save(batch); // A7：取消先落账再抛，半成品批次账实一致
            throw;
        }
        if (!dryRun) Save(batch);
        return outcome;
    }

    private static string JournalPath(QuarantineBatch batch) => Path.Combine(batch.Dir, "journal.jsonl");

    // journal 必须逐行一条紧凑 JSON（MergeJournal 逐行读回）；manifest 用的
    // WriteIndented 选项写出来是多行块，逐行解析全灭——两者不可共用选项。
    private static readonly JsonSerializerOptions JournalOpts = new();

    private static void AppendJournal(QuarantineBatch batch, QuarantineEntry entry)
    {
        Directory.CreateDirectory(batch.Dir);
        File.AppendAllText(JournalPath(batch), JsonSerializer.Serialize(entry, JournalOpts) + Environment.NewLine);
    }

    /// <summary>
    /// 把 journal 里有账、manifest 里没有的条目并回批次（F5 崩溃恢复）：以存储
    /// 副本是否真实存在为准——副本不在的记 Failed（移动未完成时中断），在的
    /// 恢复为 Quarantined、可还原、可到期。
    /// </summary>
    private static void MergeJournal(QuarantineBatch batch)
    {
        var jf = JournalPath(batch);
        if (!File.Exists(jf)) return;
        var known = new HashSet<string>(batch.Entries.Select(e => e.Id));
        string[] lines;
        try { lines = File.ReadAllLines(jf); } catch { return; }
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            QuarantineEntry? e;
            try { e = JsonSerializer.Deserialize<QuarantineEntry>(line, JournalOpts); } catch { continue; }
            if (e == null || !known.Add(e.Id)) continue;
            if (e.Status == "Quarantined" && !File.Exists(Path.Combine(batch.Dir, "files", e.StoredRelativePath)))
            {
                e.Status = "Failed";
                e.Error = "隔离日志有记录，但存储文件不存在（移动未完成时进程中断）";
            }
            batch.Entries.Add(e);
        }
    }

    public sealed record RestoreOutcome(int Restored, int Conflicts, int Failed, List<string> Messages);

    /// <summary>还原：原路径已被占用 → 停下询问（记 Conflict，不覆盖）；还原后校验大小与哈希。
    /// A7（v0.3.23.0）：接 CancellationToken 逐条检查，取消时先 Save 已
    /// 还原条目的状态再抛 OCE——已还原的记 Restored、没轮到的仍是
    /// Quarantined，账实一致。</summary>
    public RestoreOutcome Restore(QuarantineBatch batch, IEnumerable<string>? entryIds = null, CancellationToken ct = default)
    {
        var msgs = new List<string>();
        int restored = 0, conflicts = 0, failed = 0;
        var idSet = entryIds == null ? null : new HashSet<string>(entryIds);
        try
        {
        foreach (var e in batch.Entries.Where(e => e.Status == "Quarantined" && (idSet == null || idSet.Contains(e.Id))))
        {
            ct.ThrowIfCancellationRequested();
            // 孤儿批次的合成条目没有真实原路径（v0.3.24.0）：不许拿标记
            // 文本当路径去建目录/搬文件，明确告知只能人工处理或彻底删除。
            if (!Path.IsPathFullyQualified(e.OriginalPath))
            { failed++; msgs.Add($"原路径无记录，无法还原（可打开极.后悔箱目录人工处理，或彻底删除）：{e.OriginalPath}"); continue; }
            var stored = Path.Combine(batch.Dir, "files", e.StoredRelativePath);
            try
            {
                if (File.Exists(e.OriginalPath) || Directory.Exists(e.OriginalPath))
                {
                    conflicts++; msgs.Add($"冲突（原路径已存在，未覆盖）：{e.OriginalPath}");
                    continue;
                }
                if (!File.Exists(stored)) { failed++; msgs.Add($"极.后悔箱文件丢失：{e.OriginalPath}"); continue; }
                // F14（v0.3.8.1）：先验后移——旧顺序是先 Move 落地再验哈希，副本已损坏时
                // 坏文件先占住原路径、副本还从隔离区消失，再还原只会报「丢失」。
                // 现在移动前先对存储副本验大小与哈希，不一致就停下：条目保持
                // Quarantined、副本原样保留，用户还能改走「打开隔离区目录」人工处置。
                if (new FileInfo(stored).Length != e.Size)
                { failed++; msgs.Add($"隔离副本大小与记录不一致（已保留副本、未还原）：{e.OriginalPath}"); continue; }
                if (!string.IsNullOrEmpty(e.Sha256) && HashFile(stored) != e.Sha256)
                { failed++; msgs.Add($"隔离副本哈希与记录不一致（已保留副本、未还原）：{e.OriginalPath}"); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(e.OriginalPath)!);
                File.Move(stored, e.OriginalPath);
                var fi = new FileInfo(e.OriginalPath);
                if (fi.Length != e.Size) { failed++; msgs.Add($"还原后大小不一致：{e.OriginalPath}"); continue; }
                if (!string.IsNullOrEmpty(e.Sha256) && HashFile(e.OriginalPath) != e.Sha256)
                {
                    failed++; msgs.Add($"还原后哈希不一致：{e.OriginalPath}"); continue;
                }
                e.Status = "Restored"; restored++;
            }
            catch (Exception ex) { failed++; msgs.Add($"还原失败 {e.OriginalPath}：{ex.Message}"); }
        }
        }
        catch (OperationCanceledException)
        {
            Save(batch); // A7：取消先落账再抛
            throw;
        }
        Save(batch);
        return new RestoreOutcome(restored, conflicts, failed, msgs);
    }

    /// <summary>真正删除一个批次（到期或用户确认）。
    /// v0.3.24.0 原子性重修（真机病案：旧实现一句递归删，删到某个只读
    /// 文件时 Access denied 中途抛错，而 manifest 已在失败前被删掉——
    /// 批次从账上消失、重试只报「批次不存在」、没删掉的残余文件成了
    /// 应用看不见的孤儿）：改逐文件删——①删单个文件前先清只读属性；
    /// ②中途失败不抛、能删的先删完，再把 manifest 按实况重写（存储
    /// 副本还在的条目保留 Quarantined、已删的标 Purged），批次登记
    /// 保留、Errors 指名道姓（哪个文件、什么原因），可直接重试或改
    /// 走还原；③全部删净才删空目录、Completed=true。
    /// beforeDeleteFile 仅供自测注入删除失败（模拟文件被占用/拒绝访问，
    /// 与 MigrateTo 的 forceCopyPath 同款先例）：生产调用恒为 null。</summary>
    public PurgeOutcome Purge(QuarantineBatch batch, Action<string>? beforeDeleteFile = null)
    {
        var errors = new List<string>();
        if (!Directory.Exists(batch.Dir)) return new PurgeOutcome(true, 0, errors);
        var manifestPath = Path.Combine(batch.Dir, "manifest.json");
        List<string> files;
        try { files = Directory.EnumerateFiles(batch.Dir, "*", SearchOption.AllDirectories).ToList(); }
        catch (Exception ex) { return new PurgeOutcome(false, 0, new List<string> { $"读取批次目录失败：{ex.Message}" }); }
        // manifest 最后删：失败收尾还要靠重写它对账
        files.Sort((a, b) => string.Equals(a, manifestPath, StringComparison.OrdinalIgnoreCase) ? 1
                           : string.Equals(b, manifestPath, StringComparison.OrdinalIgnoreCase) ? -1 : 0);
        int deleted = 0;
        foreach (var f in files)
        {
            try
            {
                beforeDeleteFile?.Invoke(f);
                ClearReadOnly(f);
                File.Delete(f);
                deleted++;
            }
            catch (Exception ex)
            {
                errors.Add($"删除被拒：{DisplayNameFor(batch, f)}（{ex.Message}）");
            }
        }
        if (errors.Count == 0)
        {
            try
            {
                foreach (var d in Directory.EnumerateDirectories(batch.Dir, "*", SearchOption.AllDirectories).OrderByDescending(s => s.Length))
                    ClearReadOnly(d);
                ClearReadOnly(batch.Dir);
                Directory.Delete(batch.Dir, recursive: true);
            }
            catch (Exception ex) { errors.Add($"删除批次目录失败：{ex.Message}"); }
            if (!Directory.Exists(batch.Dir)) return new PurgeOutcome(true, deleted, errors);
        }
        // 失败收尾：按实况对账后原子重写 manifest，批次继续在账上
        foreach (var e in batch.Entries)
        {
            if (e.Status != "Quarantined") continue;
            if (!StoredExists(batch, e)) e.Status = "Purged";
        }
        try { Save(batch); } catch { /* 写不回也已尽力：目录还在，下轮 ListBatches 仍按磁盘对账 */ }
        return new PurgeOutcome(false, deleted, errors);
    }

    /// <summary>存储副本是否还在（正式批次在 files 子目录下；孤儿批次的
    /// 合成条目可能以批次目录为根，两处都查；存储路径被同名目录占住也
    /// 算还在——没删掉就是没删掉）。</summary>
    private static bool StoredExists(QuarantineBatch batch, QuarantineEntry e)
        => File.Exists(Path.Combine(batch.Dir, "files", e.StoredRelativePath))
           || File.Exists(Path.Combine(batch.Dir, e.StoredRelativePath))
           || Directory.Exists(Path.Combine(batch.Dir, "files", e.StoredRelativePath));

    private static void ClearReadOnly(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            var cleared = attrs & ~FileAttributes.ReadOnly;
            if (cleared != attrs) File.SetAttributes(path, cleared);
        }
        catch { /* 清不动就让删除自己报错，错误会指名 */ }
    }

    /// <summary>报错里的文件称呼：对得上条目的报原路径（用户认得出），
    /// 对不上的报隔离区内的相对位置。</summary>
    private static string DisplayNameFor(QuarantineBatch batch, string storedFullPath)
    {
        var filesRoot = Path.Combine(batch.Dir, "files");
        string rel = "";
        try { rel = Path.GetRelativePath(filesRoot, storedFullPath); } catch { }
        if (!string.IsNullOrEmpty(rel) && !rel.StartsWith(".."))
        {
            var entry = batch.Entries.FirstOrDefault(e => string.Equals(e.StoredRelativePath, rel, StringComparison.OrdinalIgnoreCase));
            if (entry != null) return entry.OriginalPath;
            return rel;
        }
        try { return Path.GetRelativePath(batch.Dir, storedFullPath); } catch { return storedFullPath; }
    }

    public List<QuarantineBatch> ListBatches()
    {
        var list = new List<QuarantineBatch>();
        if (!Directory.Exists(BatchesDir)) return list;
        foreach (var dir in Directory.EnumerateDirectories(BatchesDir))
        {
            var mf = Path.Combine(dir, "manifest.json");
            bool hasManifest = File.Exists(mf);
            QuarantineBatch? b = null;
            if (hasManifest)
            {
                try { b = JsonSerializer.Deserialize<QuarantineBatch>(File.ReadAllText(mf), JsonOpts); }
                catch { b = null; /* manifest 损坏：下面靠 journal 重建，不整批丢弃 */ }
            }
            if (b == null)
            {
                if (!hasManifest && !File.Exists(JournalPath(new QuarantineBatch { Dir = dir })))
                {
                    // v0.3.24.0：没有 manifest 也没有 journal 的残存目录＝
                    // 孤儿批次（旧版彻底删除中途失败留下的残余、或清单被
                    // 外部删掉）。旧口径直接跳过＝应用看不见、用户删不掉；
                    // 改按磁盘实况合成一条可操作记录显形（见 SynthesizeOrphan）。
                    b = SynthesizeOrphan(dir);
                }
                else
                {
                    b = new QuarantineBatch
                    {
                        BatchId = Path.GetFileName(dir),
                        CreatedUtc = Directory.GetCreationTimeUtc(dir),
                        Source = "（清单缺失或损坏，已由隔离日志重建）"
                    };
                }
            }
            b.Dir = dir;
            MergeJournal(b); // F5：崩溃时只活在 journal 里的条目并回账上
            list.Add(b);
        }
        return list.OrderByDescending(b => b.CreatedUtc).ToList();
    }

    /// <summary>按磁盘实况合成孤儿批次（v0.3.24.0）：files 子目录（没有
    /// 就整个批次目录）下的每个文件合成一条 Quarantined 条目，原路径无从
    /// 得知、OriginalPath 标「（原路径无记录）＋相对位置」。合成结果只在
    /// 内存里——除非一次失败的 Purge 在收尾时 Save 把它落成正式 manifest。
    /// 读不到目录也照样显形一个空批次：至少能被彻底删除、不再隐形。</summary>
    private static QuarantineBatch SynthesizeOrphan(string dir)
    {
        var b = new QuarantineBatch
        {
            BatchId = Path.GetFileName(dir),
            Source = "（无清单记录的残留批次）",
            Dir = dir,
            IsOrphan = true
        };
        try { b.CreatedUtc = Directory.GetCreationTimeUtc(dir); } catch { b.CreatedUtc = DateTime.UtcNow; }
        var filesRoot = Path.Combine(dir, "files");
        var scanRoot = Directory.Exists(filesRoot) ? filesRoot : dir;
        try
        {
            foreach (var f in Directory.EnumerateFiles(scanRoot, "*", SearchOption.AllDirectories))
            {
                if (string.Equals(f, Path.Combine(dir, "manifest.json"), StringComparison.OrdinalIgnoreCase)) continue;
                var rel = Path.GetRelativePath(filesRoot, f);
                if (rel.StartsWith("..")) rel = Path.GetRelativePath(dir, f);
                FileInfo fi;
                try { fi = new FileInfo(f); } catch { continue; }
                b.Entries.Add(new QuarantineEntry
                {
                    OriginalPath = "（原路径无记录）" + rel,
                    StoredRelativePath = rel,
                    Size = fi.Length,
                    LastWriteUtc = fi.LastWriteTimeUtc,
                    Status = "Quarantined",
                    RuleName = "残留批次"
                });
            }
        }
        catch { /* 读不到就只显形空批次 */ }
        return b;
    }

    /// <summary>
    /// 按总量上限淘汰最旧批次（F7）：Quarantined 总量超过 capBytes 时，从最旧的
    /// 批次起整批删除，直到回到上限之内；返回被淘汰的批次（供上层记历史）。
    /// capBytes &lt;= 0 表示不设上限。由上层在启动与每次真实清理前调用——新批次
    /// 尚未创建，不会误伤进行中的批次。
    /// v0.3.24.0：Purge 改逐文件删后可能部分失败——按 Purge 后的实况账
    /// 只扣真删掉的量，部分失败的批次不进 purged 名单（它还在账上）。
    /// </summary>
    public List<QuarantineBatch> EnforceCap(long capBytes)
    {
        var purged = new List<QuarantineBatch>();
        if (capBytes <= 0) return purged;
        var batches = ListBatches().OrderBy(b => b.CreatedUtc).ToList(); // 最旧在前
        long total = batches.Sum(b => b.TotalSize);
        foreach (var b in batches)
        {
            if (total <= capBytes) break;
            if (b.TotalSize <= 0) continue;
            long before = b.TotalSize;
            var outcome = Purge(b);
            // 成功时整批已消失（内存条目未改账，按整批扣）；部分失败时
            // Purge 已按实况改账，只扣真删掉的差值。
            total -= outcome.Completed ? before : before - b.TotalSize;
            if (outcome.Completed) purged.Add(b);
        }
        return purged;
    }

    // ---------------- 改址迁移（v0.3.8.6） ----------------

    /// <summary>两条路径是否同一卷（盘符根相同）。迁移分流口径：同卷改名、跨卷复制＋校验。</summary>
    public static bool SameVolume(string pathA, string pathB)
    {
        try
        {
            return string.Equals(Path.GetPathRoot(Path.GetFullPath(pathA)),
                                 Path.GetPathRoot(Path.GetFullPath(pathB)),
                                 StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// 把整个隔离区（batches 下全部批次目录）搬到新根目录。定版口径（用户拍板，
    /// 不许改）：同卷＝逐批 Directory.Move 改名（瞬时）；跨卷＝逐文件复制 →
    /// 按 manifest 已有的 SHA256 逐个校验（条目没记哈希的比大小；manifest 本体
    /// 另做源/目标哈希比对）→ 全部校验通过后才删源。任一文件校验失败或复制
    /// 出错＝整批停下：已复制的目标副本清掉、源原样不动、返回失败——调用方
    /// 据此不切换设置指向。校验全过之后删源个别失败（文件被占用等）只记
    /// Warnings 不算失败：数据在新位置完整无误，旧副本用户可事后手动删。
    /// forceCopyPath 仅供自测在同卷环境里强制走跨卷路径。
    /// </summary>
    public QuarantineMigrationOutcome MigrateTo(string newRoot, IProgress<string>? progress = null,
        CancellationToken ct = default, bool forceCopyPath = false)
    {
        var outcome = new QuarantineMigrationOutcome();
        // 尾分隔符归一（比较/拼接用），但不许把盘符根 D:\ 修成 D:（语义会变）
        static string TrimTail(string p)
        {
            var t = p.TrimEnd('\\', '/');
            var rootLen = Path.GetPathRoot(p)?.Length ?? 0;
            return t.Length >= rootLen ? t : p;
        }
        string fullNew;
        try { fullNew = TrimTail(Path.GetFullPath(newRoot.Trim())); }
        catch (Exception ex) { outcome.Error = $"新位置路径不对：{ex.Message}"; return outcome; }
        if (fullNew.Length == 0) { outcome.Error = "新位置是空的。"; return outcome; }
        string fullOld;
        try { fullOld = TrimTail(Path.GetFullPath(Root)); }
        catch { fullOld = Root; }
        if (string.Equals(fullOld, fullNew, StringComparison.OrdinalIgnoreCase))
        { outcome.Success = true; return outcome; } // 没变：无操作成功
        // 新旧互为父子会把搬迁变递归灾难（往自己肚子里搬/把自己搬进子目录），先拦
        if (PathSafety.IsWithin(fullNew, fullOld) || PathSafety.IsWithin(fullOld, fullNew))
        { outcome.Error = "新位置不能在旧极.后悔箱里面、旧极.后悔箱也不能在新位置里面，换个互不包含的位置。"; return outcome; }

        var srcBatches = Path.Combine(fullOld, "batches");
        if (!Directory.Exists(srcBatches)) { outcome.Success = true; return outcome; }
        string[] batchDirs;
        try { batchDirs = Directory.GetDirectories(srcBatches); }
        catch (Exception ex) { outcome.Error = $"读不到旧极.后悔箱：{ex.Message}"; return outcome; }
        if (batchDirs.Length == 0) { outcome.Success = true; return outcome; }

        var batches = ListBatches();
        var byDir = new Dictionary<string, QuarantineBatch>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in batches) byDir[Path.GetFullPath(b.Dir).TrimEnd('\\', '/')] = b;
        outcome.BatchCount = batchDirs.Length;
        outcome.FileCount = batches.Sum(b => b.Entries.Count(e => e.Status == "Quarantined"));
        outcome.TotalBytes = batches.Sum(b => b.TotalSize);
        outcome.SameVolume = !forceCopyPath && SameVolume(fullOld, fullNew);

        var dstBatches = Path.Combine(fullNew, "batches");
        // 预检：目标已有同名批次一律停——批次名带时间戳＋随机尾，同名只可能是
        // 以前搬过一半/同一位置用过，覆盖或合并都可能串账，宁可让用户先处理。
        foreach (var src in batchDirs)
        {
            var dst = Path.Combine(dstBatches, Path.GetFileName(src));
            if (Directory.Exists(dst) || File.Exists(dst))
            { outcome.Error = $"新位置已经有一个同名批次 {Path.GetFileName(src)}，为防串账已停止，什么都没动。先处理掉新位置的那个批次再搬。"; return outcome; }
        }
        bool createdDstBatches = !Directory.Exists(dstBatches);
        try { Directory.CreateDirectory(dstBatches); }
        catch (Exception ex) { outcome.Error = $"新位置建不了目录：{ex.Message}"; return outcome; }

        void CleanupCopies()
        {
            // 回滚只清本轮自己复制/移动过去的批次目录，目标原有内容一概不碰
            foreach (var src in batchDirs)
            {
                var dst = Path.Combine(dstBatches, Path.GetFileName(src));
                try { if (Directory.Exists(dst)) Directory.Delete(dst, recursive: true); } catch { }
            }
            if (createdDstBatches) { try { Directory.Delete(dstBatches); } catch { } }
        }

        progress?.Report($"开始搬迁极.后悔箱：共 {outcome.BatchCount} 批、{outcome.FileCount} 个文件，{(outcome.SameVolume ? "同盘改名，很快" : "跨盘复制＋逐个校验，要花一点时间")}。");
        if (outcome.SameVolume)
        {
            var moved = new List<string>();
            try
            {
                int i = 0;
                foreach (var src in batchDirs)
                {
                    ct.ThrowIfCancellationRequested();
                    Directory.Move(src, Path.Combine(dstBatches, Path.GetFileName(src)));
                    moved.Add(src);
                    progress?.Report($"已搬 {++i}/{outcome.BatchCount} 批。");
                }
            }
            catch (Exception ex)
            {
                // 改名是瞬时操作：搬回已搬的，恢复原状
                foreach (var src in moved.AsEnumerable().Reverse())
                {
                    try { Directory.Move(Path.Combine(dstBatches, Path.GetFileName(src)), src); } catch { }
                }
                if (createdDstBatches) { try { Directory.Delete(dstBatches); } catch { } }
                outcome.Error = ex is OperationCanceledException
                    ? "搬迁已取消，已搬的都搬回去了，什么都没变。"
                    : $"搬迁中途出错，已搬的都搬回去了，什么都没变：{ex.Message}";
                return outcome;
            }
            try { Directory.Delete(srcBatches); } catch { /* 里面还有非批次的杂物就留着 */ }
        }
        else
        {
            // 跨卷：先全量复制，再全量校验，两关都过才动源文件
            try
            {
                int i = 0;
                foreach (var src in batchDirs)
                {
                    CopyTree(src, Path.Combine(dstBatches, Path.GetFileName(src)), ct);
                    progress?.Report($"已复制 {++i}/{outcome.BatchCount} 批，正在继续。");
                }
            }
            catch (Exception ex)
            {
                CleanupCopies();
                outcome.Error = ex is OperationCanceledException
                    ? "搬迁已取消：复制到一半的副本已清掉，旧位置原样未动。"
                    : $"复制中途出错，已把复制到一半的副本清掉，旧位置原样未动：{ex.Message}";
                return outcome;
            }
            progress?.Report("复制完成，正在逐个校验（按隔离清单里的哈希对账）。");
            foreach (var src in batchDirs)
            {
                var dst = Path.Combine(dstBatches, Path.GetFileName(src));
                var fail = VerifyCopiedBatch(src, dst,
                    byDir.TryGetValue(Path.GetFullPath(src).TrimEnd('\\', '/'), out var bb) ? bb : null,
                    outcome.Warnings);
                if (fail != null)
                {
                    CleanupCopies();
                    outcome.Error = $"校验没通过：{fail}。已把新位置的副本清掉，旧位置原样未动、设置也没有切换。";
                    return outcome;
                }
            }
            progress?.Report("校验全部通过，正在清掉旧位置的原件。");
            foreach (var src in batchDirs)
            {
                try { Directory.Delete(src, recursive: true); }
                catch (Exception ex)
                {
                    outcome.Warnings.Add($"旧位置的批次 {Path.GetFileName(src)} 没能删干净（{ex.Message}）——新位置的副本是完整校验过的，旧的那份你可以之后手动删：{src}");
                }
            }
            try { Directory.Delete(srcBatches); } catch { /* 还有没删净的批次就留着，用户手动处理 */ }
        }
        outcome.Success = true;
        progress?.Report("搬迁完成。");
        return outcome;
    }

    private static void CopyTree(string srcDir, string dstDir, CancellationToken ct)
    {
        Directory.CreateDirectory(dstDir);
        foreach (var f in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(srcDir, f);
            var dst = Path.Combine(dstDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(f, dst, overwrite: false);
            try { File.SetLastWriteTimeUtc(dst, File.GetLastWriteTimeUtc(f)); } catch { }
        }
    }

    /// <summary>校验一批的副本：源里每个文件目标都要在且等长；manifest 里
    /// Quarantined 条目逐个按记录的 SHA256 对账（没记哈希的比大小）；manifest
    /// 本体与源做哈希比对。源文件本身就缺失的条目只记警告（两边一样缺，
    /// 不是搬丢的）。返回 null＝通过，否则返回人话失败原因。</summary>
    private static string? VerifyCopiedBatch(string srcDir, string dstDir, QuarantineBatch? batch, List<string> warnings)
    {
        foreach (var f in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(srcDir, f);
            var dst = Path.Combine(dstDir, rel);
            if (!File.Exists(dst)) return $"批次 {Path.GetFileName(srcDir)} 的文件 {rel} 没复制过去";
            if (new FileInfo(dst).Length != new FileInfo(f).Length) return $"批次 {Path.GetFileName(srcDir)} 的文件 {rel} 大小对不上";
        }
        var srcManifest = Path.Combine(srcDir, "manifest.json");
        var dstManifest = Path.Combine(dstDir, "manifest.json");
        if (File.Exists(srcManifest))
        {
            if (!File.Exists(dstManifest)) return $"批次 {Path.GetFileName(srcDir)} 的清单（manifest）没复制过去";
            if (HashFile(srcManifest) != HashFile(dstManifest)) return $"批次 {Path.GetFileName(srcDir)} 的清单（manifest）内容对不上";
        }
        if (batch != null)
        {
            foreach (var e in batch.Entries.Where(e => e.Status == "Quarantined"))
            {
                var srcFile = Path.Combine(srcDir, "files", e.StoredRelativePath);
                var dstFile = Path.Combine(dstDir, "files", e.StoredRelativePath);
                if (!File.Exists(srcFile))
                {
                    warnings.Add($"批次 {batch.BatchId} 的 {e.OriginalPath}：在旧位置就已经缺失（不是搬丢的），还原时它本来也找不回来。");
                    continue;
                }
                if (!File.Exists(dstFile)) return $"批次 {batch.BatchId} 的 {e.OriginalPath} 没复制过去";
                if (!string.IsNullOrEmpty(e.Sha256))
                {
                    if (!string.Equals(HashFile(dstFile), e.Sha256, StringComparison.OrdinalIgnoreCase))
                        return $"批次 {batch.BatchId} 的 {e.OriginalPath} 哈希与清单记录对不上";
                }
                else if (new FileInfo(dstFile).Length != e.Size)
                    return $"批次 {batch.BatchId} 的 {e.OriginalPath} 大小与清单记录对不上";
            }
        }
        return null;
    }

    public List<QuarantineBatch> ExpiredBatches(int retentionDays)
        => ListBatches().Where(b => b.ExpiresUtc(retentionDays) <= DateTime.UtcNow && b.Entries.Any(e => e.Status == "Quarantined")).ToList();

    public long TotalQuarantinedBytes() => ListBatches().Sum(b => b.TotalSize);

    private void Save(QuarantineBatch batch)
    {
        Directory.CreateDirectory(batch.Dir);
        // F22-a（v0.3.8.1）：原子替换（tmp＋Move），与快照模块同一写法——直写中途
        // 崩溃会把 manifest 写成半截坏文件，整批条目随之从账上消失（与 F5 的
        // journal 兜底是两条不同的丢账路径，这条堵的是「清单写坏」）。
        var mf = Path.Combine(batch.Dir, "manifest.json");
        var tmp = mf + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(batch, JsonOpts));
        File.Move(tmp, mf, overwrite: true);
        // manifest 已含全部条目，journal 的兜底使命结束（F5）
        try { var jf = JournalPath(batch); if (File.Exists(jf)) File.Delete(jf); } catch { }
    }

    /// <summary>原路径 → 隔离区内相对路径：去掉盘符冒号、保留层级。</summary>
    public static string ToStoredRelative(string originalPath)
    {
        var p = PathSafety.Normalize(originalPath).Replace(":", "");
        return p.TrimStart('\\');
    }

    public static string HashFile(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs));
    }
}

/// <summary>历史记录：JSON Lines，一行一条。</summary>
public sealed class HistoryStore
{
    public string FilePath { get; }
    public HistoryStore(string dataDir) { FilePath = Path.Combine(dataDir, "history.jsonl"); }

    public sealed class Record
    {
        public DateTime TimeUtc { get; set; }
        public string Kind { get; set; } = ""; // scan / clean / restore / purge
        public string Summary { get; set; } = "";
        public long Bytes { get; set; }
        public long? MeasuredFreeDelta { get; set; }
        public string BatchId { get; set; } = "";
        public List<string> Details { get; set; } = new();
    }

    public void Append(Record r)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.AppendAllText(FilePath, JsonSerializer.Serialize(r) + Environment.NewLine);
    }

    public List<Record> ReadAll()
    {
        var list = new List<Record>();
        if (!File.Exists(FilePath)) return list;
        foreach (var line in File.ReadLines(FilePath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try { var r = JsonSerializer.Deserialize<Record>(line); if (r != null) list.Add(r); } catch { }
        }
        list.Reverse();
        return list;
    }
}
