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
    public long TotalSize => Entries.Where(e => e.Status == "Quarantined").Sum(e => e.Size);
    public DateTime ExpiresUtc(int retentionDays) => CreatedUtc.AddDays(retentionDays);
}

public sealed class MoveOutcome
{
    public int Moved { get; set; }
    public int Failed { get; set; }
    public List<string> Errors { get; } = new();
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
    /// </summary>
    public MoveOutcome MoveIn(QuarantineBatch batch, IEnumerable<(string Path, string RuleId, string RuleName)> files, bool dryRun = false)
    {
        var outcome = new MoveOutcome();
        int sinceSave = 0;
        foreach (var (path, ruleId, ruleName) in files)
        {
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

    /// <summary>还原：原路径已被占用 → 停下询问（记 Conflict，不覆盖）；还原后校验大小与哈希。</summary>
    public RestoreOutcome Restore(QuarantineBatch batch, IEnumerable<string>? entryIds = null)
    {
        var msgs = new List<string>();
        int restored = 0, conflicts = 0, failed = 0;
        var idSet = entryIds == null ? null : new HashSet<string>(entryIds);
        foreach (var e in batch.Entries.Where(e => e.Status == "Quarantined" && (idSet == null || idSet.Contains(e.Id))))
        {
            var stored = Path.Combine(batch.Dir, "files", e.StoredRelativePath);
            try
            {
                if (File.Exists(e.OriginalPath) || Directory.Exists(e.OriginalPath))
                {
                    conflicts++; msgs.Add($"冲突（原路径已存在，未覆盖）：{e.OriginalPath}");
                    continue;
                }
                if (!File.Exists(stored)) { failed++; msgs.Add($"隔离文件丢失：{e.OriginalPath}"); continue; }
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
        Save(batch);
        return new RestoreOutcome(restored, conflicts, failed, msgs);
    }

    /// <summary>真正删除一个批次（到期或用户确认）。</summary>
    public void Purge(QuarantineBatch batch)
    {
        if (Directory.Exists(batch.Dir)) Directory.Delete(batch.Dir, recursive: true);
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
                // 没有 manifest 也没有 journal 的目录不是批次（杂目录/刚建一半），跳过
                if (!hasManifest && !File.Exists(JournalPath(new QuarantineBatch { Dir = dir }))) continue;
                b = new QuarantineBatch
                {
                    BatchId = Path.GetFileName(dir),
                    CreatedUtc = Directory.GetCreationTimeUtc(dir),
                    Source = "（清单缺失或损坏，已由隔离日志重建）"
                };
            }
            b.Dir = dir;
            MergeJournal(b); // F5：崩溃时只活在 journal 里的条目并回账上
            list.Add(b);
        }
        return list.OrderByDescending(b => b.CreatedUtc).ToList();
    }

    /// <summary>
    /// 按总量上限淘汰最旧批次（F7）：Quarantined 总量超过 capBytes 时，从最旧的
    /// 批次起整批删除，直到回到上限之内；返回被淘汰的批次（供上层记历史）。
    /// capBytes &lt;= 0 表示不设上限。由上层在启动与每次真实清理前调用——新批次
    /// 尚未创建，不会误伤进行中的批次。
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
            Purge(b);
            total -= b.TotalSize;
            purged.Add(b);
        }
        return purged;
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
