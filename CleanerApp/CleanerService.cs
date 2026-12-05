using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using CleanerEngine;
using Microsoft.Win32;

namespace CleanerApp;

public static class CleanerService
{
    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static void RelaunchAsAdmin()
    {
        var exe = Environment.ProcessPath!;
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" });
    }

    // ---------------- 扫描 ----------------

    public static async Task<List<ItemScanResult>> ScanAllAsync(CancellationToken ct, IProgress<string>? progress = null)
    {
        return await Task.Run(() =>
        {
            var safety = new PathSafety();
            var scanner = new Scanner(safety, runningProcesses: Scanner.CurrentProcessNames());
            var results = new List<ItemScanResult>();
            foreach (var rawRule in AppState.Rules)
            {
                ct.ThrowIfCancellationRequested();
                var rule = AppState.WithAgeOverrides(rawRule);
                progress?.Report($"正在扫描：{rule.Name}");
                ItemScanResult item;
                try
                {
                    item = rule.Special switch
                    {
                        "recyclebin" => ScanRecycleBin(rule),
                        "deliveryopt" => ScanDeliveryOpt(rule),
                        "shortcuts" => ScanShortcuts(rule),
                        "uninstall-orphans" => ScanUninstallOrphans(rule, out _),
                        "app-versions" => ScanAppVersions(rule, scanner),
                        "empty-dirs" => ScanEmptyDirs(rule),
                        _ => scanner.ScanRule(rule, ct)
                    };
                }
                catch (Exception ex)
                {
                    item = new ItemScanResult { Rule = rule };
                    item.Warnings.Add($"扫描失败：{ex.Message}");
                }
                if (rule.Id == "wu.download")
                {
                    var procs = Scanner.CurrentProcessNames();
                    if (procs.Contains("TiWorker") || procs.Contains("MoUsoCoreWorker"))
                    {
                        item.DisabledReason = "Windows Update 正在工作（系统更新组件运行中），本项已禁用，待更新空闲后可再扫";
                        item.Files.Clear();
                    }
                }
                results.Add(item);
            }
            AppState.History.Append(new HistoryStore.Record
            {
                Kind = "scan",
                Summary = $"扫描完成：{results.Count} 项，可清理 {Format.Bytes(results.Where(r => r.Rule.Tier != Tier.Three).Sum(r => r.TotalSize))}",
                Bytes = results.Where(r => r.Rule.Tier != Tier.Three).Sum(r => r.TotalSize)
            });
            return results;
        }, ct);
    }

    private static ItemScanResult ScanRecycleBin(CleanRule rule)
    {
        var item = new ItemScanResult { Rule = rule };
        var root = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "$Recycle.Bin");
        long size = 0; int count = 0;
        try
        {
            if (Directory.Exists(root))
                foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    try { size += new FileInfo(f).Length; count++; } catch { }
                }
        }
        catch { item.Warnings.Add("回收站目录无权限读取，大小可能不准"); }
        if (count > 0)
        {
            item.Note = $"共 {count} 个文件（清空走系统接口，不进隔离区）";
            // 用一个虚拟命中承载大小显示（不参与隔离）
            item.Files.Add(new FileHit { Path = root, Size = size, LastWriteUtc = DateTime.UtcNow });
        }
        return item;
    }

    private static ItemScanResult ScanDeliveryOpt(CleanRule rule)
    {
        var item = new ItemScanResult { Rule = rule };
        item.Note = "大小由系统统计；清理时调用系统命令 Delete-DeliveryOptimizationCache，不进隔离区。";
        return item;
    }

    // ---------------- 快捷方式 ----------------

    private static ItemScanResult ScanShortcuts(CleanRule rule)
    {
        var item = new ItemScanResult { Rule = rule };
        var dirs = new List<string>();
        void AddDir(string? p) { if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) dirs.Add(p); }
        AddDir(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddDir(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        AddDir(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu));
        AddDir(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu));
        AddDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Internet Explorer\Quick Launch"));
        AddDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs)
        {
            IEnumerable<string> lnks;
            try { lnks = Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories); } catch { continue; }
            foreach (var lnk in lnks)
            {
                if (!seen.Add(lnk)) continue;
                string? target;
                try { target = ResolveShortcutTarget(lnk); } catch { continue; }
                var verdict = SpecialJudges.JudgeShortcut(target,
                    p => File.Exists(p) || Directory.Exists(p),
                    root =>
                    {
                        try
                        {
                            var di = new DriveInfo(root);
                            if (!di.IsReady) return SpecialJudges.DriveKind.Missing;
                            return di.DriveType switch
                            {
                                DriveType.Fixed => SpecialJudges.DriveKind.Fixed,
                                DriveType.Removable => SpecialJudges.DriveKind.Removable,
                                DriveType.Network => SpecialJudges.DriveKind.Network,
                                _ => SpecialJudges.DriveKind.Unknown
                            };
                        }
                        catch { return SpecialJudges.DriveKind.Missing; }
                    });
                if (verdict == SpecialJudges.ShortcutVerdict.Invalid)
                {
                    try
                    {
                        var fi = new FileInfo(lnk);
                        item.Files.Add(new FileHit { Path = lnk, Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc });
                        item.ReportLines.Add($"{lnk} → {target}");
                    }
                    catch { }
                }
            }
        }
        return item;
    }

    /// <summary>用 WScript.Shell COM 解析 .lnk 目标（仅 Windows）。</summary>
    private static string? ResolveShortcutTarget(string lnkPath)
    {
        object? shell = null, shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return null;
            shell = Activator.CreateInstance(shellType);
            shortcut = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
            var target = shortcut!.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, shortcut, null) as string;
            return string.IsNullOrWhiteSpace(target) ? null : Environment.ExpandEnvironmentVariables(target);
        }
        finally
        {
            if (shortcut != null) Marshal.FinalReleaseComObject(shortcut);
            if (shell != null) Marshal.FinalReleaseComObject(shell);
        }
    }

    // ---------------- 卸载残留 ----------------

    public static List<SpecialJudges.UninstallEntryInfo> ReadUninstallEntries()
    {
        var entries = new List<SpecialJudges.UninstallEntryInfo>();
        var views = new[] { RegistryView.Registry64, RegistryView.Registry32 };
        foreach (var view in views)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall == null) continue;
                foreach (var subName in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = uninstall.OpenSubKey(subName);
                        if (sub == null) continue;
                        var name = sub.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        entries.Add(new SpecialJudges.UninstallEntryInfo
                        {
                            DisplayName = name,
                            UninstallString = sub.GetValue("UninstallString") as string ?? "",
                            InstallLocation = sub.GetValue("InstallLocation") as string ?? "",
                            SystemComponent = (sub.GetValue("SystemComponent") as int? ?? 0) == 1,
                            RegistryPath = $@"HKLM\{view}\...\Uninstall\{subName}"
                        });
                    }
                    catch { }
                }
            }
            catch { }
        }
        try
        {
            using var hkcu = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (hkcu != null)
                foreach (var subName in hkcu.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = hkcu.OpenSubKey(subName);
                        if (sub == null) continue;
                        var name = sub.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        entries.Add(new SpecialJudges.UninstallEntryInfo
                        {
                            DisplayName = name,
                            UninstallString = sub.GetValue("UninstallString") as string ?? "",
                            InstallLocation = sub.GetValue("InstallLocation") as string ?? "",
                            SystemComponent = (sub.GetValue("SystemComponent") as int? ?? 0) == 1,
                            RegistryPath = $@"HKCU\...\Uninstall\{subName}"
                        });
                    }
                    catch { }
                }
        }
        catch { }
        return entries;
    }

    private static ItemScanResult ScanUninstallOrphans(CleanRule rule, out List<SpecialJudges.UninstallEntryInfo> orphans)
    {
        var item = new ItemScanResult { Rule = rule };
        orphans = new List<SpecialJudges.UninstallEntryInfo>();
        foreach (var e in ReadUninstallEntries())
        {
            if (SpecialJudges.IsOrphanedUninstallEntry(e, p => File.Exists(p) || Directory.Exists(p)))
            {
                orphans.Add(e);
                item.ReportLines.Add($"{e.DisplayName}（卸载程序：{e.UninstallString}）");
            }
        }
        if (orphans.Count > 0) item.Note = $"发现 {orphans.Count} 条孤立卸载条目，只报告不删除（v0.1）";
        return item;
    }

    private static ItemScanResult ScanAppVersions(CleanRule rule, Scanner scanner)
    {
        var item = new ItemScanResult { Rule = rule };
        var running = Scanner.CurrentProcessNames();
        var apps = new[]
        {
            (Name: "Edge", Dir: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application"), Exe: "msedge.exe"),
            (Name: "Edge", Dir: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\Edge\Application"), Exe: "msedge.exe"),
            (Name: "Chrome", Dir: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application"), Exe: "chrome.exe"),
            (Name: "Chrome", Dir: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application"), Exe: "chrome.exe"),
        };
        foreach (var app in apps)
        {
            if (!Directory.Exists(app.Dir)) continue;
            if (running.Contains(app.Exe)) { item.Warnings.Add($"{app.Name} 正在运行，其旧版本目录已跳过"); continue; }
            var subdirs = new List<(string, bool)>();
            try
            {
                foreach (var d in Directory.EnumerateDirectories(app.Dir))
                    subdirs.Add((Path.GetFileName(d), File.Exists(Path.Combine(d, app.Exe))));
            }
            catch { continue; }
            foreach (var old in SpecialJudges.JudgeOldVersionDirs(subdirs))
            {
                var full = Path.Combine(app.Dir, old);
                var (files, skips) = Scanner.CollectTreeFiles(full);
                item.Files.AddRange(files);
                item.Skips.Merge(skips);
                item.ReportLines.Add($"{app.Name} 旧版本目录：{full}");
            }
        }
        return item;
    }

    private static ItemScanResult ScanEmptyDirs(CleanRule rule)
    {
        var item = new ItemScanResult { Rule = rule };
        var installed = ReadUninstallEntries().Select(e => e.DisplayName).ToList();
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        };
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            IEnumerable<string> subs;
            try { subs = Directory.EnumerateDirectories(root); } catch { continue; }
            foreach (var sub in subs)
            {
                try
                {
                    if (Scanner.IsReparse(sub)) continue;
                    if (Directory.EnumerateFileSystemEntries(sub).Any()) continue; // 非空
                    var name = Path.GetFileName(sub);
                    if (SpecialJudges.IsLeftoverEmptyDir(name, installed))
                        item.ReportLines.Add(sub);
                }
                catch { }
            }
        }
        if (item.ReportLines.Count > 0) item.Note = $"发现 {item.ReportLines.Count} 个疑似残留空目录，只报告不删除（v0.1）";
        return item;
    }

    // ---------------- 清理执行 ----------------

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);
    private const uint SHERB_NOCONFIRMATION = 0x1, SHERB_NOPROGRESSUI = 0x2, SHERB_NOSOUND = 0x4;

    public static async Task<CleanReport> CleanAsync(List<ItemScanResult> selected, bool dryRun, CancellationToken ct, IProgress<string>? progress = null)
    {
        return await Task.Run(() =>
        {
            var report = new CleanReport { TimeUtc = DateTime.UtcNow, DryRun = dryRun };
            var sysDrive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\");
            long freeBefore = sysDrive.AvailableFreeSpace;
            report.EstimatedBytes = selected.Where(s => !s.Rule.NoQuarantine).Sum(s => s.TotalSize);

            var elevated = IsElevated();
            var batch = AppState.Quarantine.CreateBatch(dryRun ? "模拟运行" : "清理");
            report.BatchId = batch.BatchId;
            bool batchUsed = false;

            foreach (var item in selected)
            {
                ct.ThrowIfCancellationRequested();
                var rule = item.Rule;
                progress?.Report($"正在处理：{rule.Name}");

                if (rule.Tier == Tier.Three) { report.Notes.Add($"{rule.Name}：只报告项，已跳过"); continue; }
                if (rule.NeedsAdmin && !elevated)
                {
                    report.SkippedFiles += item.Files.Count;
                    report.Failures.Add($"{rule.Name}：需要管理员权限，当前未提权，已跳过");
                    continue;
                }

                if (rule.Special == "recyclebin")
                {
                    if (!dryRun)
                    {
                        var hr = SHEmptyRecycleBin(IntPtr.Zero, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
                        if (hr != 0) report.Failures.Add($"回收站：系统接口返回 {hr}");
                        else report.ProcessedFiles += 1;
                    }
                    else report.Notes.Add("回收站：模拟运行，未执行");
                    continue;
                }
                if (rule.Special == "deliveryopt")
                {
                    if (!dryRun)
                    {
                        var (ok, msg) = RunDeliveryOptClean();
                        if (ok) report.ProcessedFiles += 1; else report.Failures.Add($"传递优化：{msg}");
                    }
                    else report.Notes.Add("传递优化：模拟运行，未执行");
                    continue;
                }

                // 文件类：进隔离区
                var files = item.Files.Select(f => (f.Path, rule.Id, rule.Name)).ToList();
                if (files.Count == 0) continue;
                var outcome = AppState.Quarantine.MoveIn(batch, files, dryRun);
                batchUsed = true;
                report.ProcessedFiles += outcome.Moved;
                report.SkippedFiles += outcome.Failed;
                foreach (var e in outcome.Errors) report.Failures.Add($"{rule.Name}：{e}");
            }

            if (!batchUsed && !dryRun)
            {
                // 没有任何文件进隔离区：删掉空批次目录，保持隔离区干净
                try { AppState.Quarantine.Purge(batch); report.BatchId = ""; } catch { }
            }

            long freeAfter = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\").AvailableFreeSpace;
            // 隔离在同盘时空间不会立即释放；实测差只在隔离位于其他盘或直清项时有意义，仍如实记录
            report.MeasuredFreedBytes = Math.Max(0, freeAfter - freeBefore);
            AppState.History.Append(new HistoryStore.Record
            {
                Kind = dryRun ? "clean-dryrun" : "clean",
                Summary = $"清理完成：处理 {report.ProcessedFiles} 个文件，跳过 {report.SkippedFiles}，实测释放 {Format.Bytes(report.MeasuredFreedBytes.Value)}",
                Bytes = report.EstimatedBytes,
                MeasuredFreeDelta = report.MeasuredFreedBytes,
                BatchId = report.BatchId,
                Details = report.Failures.Take(200).ToList()
            });
            return report;
        }, ct);
    }

    private static (bool Ok, string Message) RunDeliveryOptClean()
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command \"Delete-DeliveryOptimizationCache -Force\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit(60000);
            return p.ExitCode == 0 ? (true, "") : (false, string.IsNullOrWhiteSpace(err) ? $"退出码 {p.ExitCode}" : err.Trim());
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    // ---------------- 空间分析 ----------------

    public sealed class AnalysisOutcome
    {
        public required AnalysisResult Result { get; init; }
        public string RouteNote { get; init; } = "";
    }

    public static async Task<AnalysisOutcome> AnalyzeAsync(string driveRoot, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            AnalysisRoute route;
            string note;
            List<RawEntry> raw;
            MftScanStats? mftStats = null;
            var fs = new DriveInfo(driveRoot).DriveFormat;
            if (string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase) && IsElevated())
            {
                try
                {
                    mftStats = new MftScanStats();
                    raw = NtfsMftVolumeReader.ReadDrive(driveRoot, mftStats);
                    route = AnalysisRoute.Mft;
                    note = "本次路线：直读 NTFS MFT";
                }
                catch (Exception ex)
                {
                    raw = DirectoryWalker.Walk(driveRoot, GetClusterSize(driveRoot), ct);
                    route = AnalysisRoute.Walk;
                    note = $"本次路线：目录遍历（MFT 读取失败：{ex.Message}）";
                }
            }
            else
            {
                raw = DirectoryWalker.Walk(driveRoot, GetClusterSize(driveRoot), ct);
                route = AnalysisRoute.Walk;
                note = string.Equals(fs, "NTFS", StringComparison.OrdinalIgnoreCase)
                    ? "本次路线：目录遍历（MFT 需管理员权限，当前未提权）"
                    : $"本次路线：目录遍历（分区格式 {fs}，非 NTFS）";
            }
            sw.Stop();
            var rootNode = SpaceAnalyzer.BuildTree(driveRoot, raw);
            var result = new AnalysisResult { Root = rootNode, Route = route, Elapsed = sw.Elapsed };
            if (mftStats != null)
            {
                result.ScanDiagnostics = mftStats.Summary();
                StartupLog.Stage(result.ScanDiagnostics);
            }
            result.Extensions.AddRange(SpaceAnalyzer.BuildExtensionStats(rootNode));
            result.TopFiles.AddRange(rootNode.AllFiles().OrderByDescending(f => f.Size).Take(1000));
            AppState.History.Append(new HistoryStore.Record
            {
                Kind = "analyze",
                Summary = $"空间分析 {driveRoot}：{note}，耗时 {sw.Elapsed.TotalSeconds:F2} 秒",
                Bytes = rootNode.TotalSize
            });
            return new AnalysisOutcome { Result = result, RouteNote = note };
        }, ct);
    }

    private static long GetClusterSize(string driveRoot)
    {
        // 通过卷上临时文件无法可靠得知簇大小；用 4096 作为 NTFS 常见默认值（仅影响「分配」估算）
        return 4096;
    }

    public static void OpenInExplorer(string path, bool selectFile)
    {
        try
        {
            if (selectFile && File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else
            {
                var dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
                if (dir != null) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }
}

public static class Format
{
    public static string Bytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes; int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return $"{v:F2} {units[i]}";
    }
}
