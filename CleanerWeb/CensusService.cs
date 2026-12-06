using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// 一键询问 AI 的本机只读盘点（v0.3.7）：复用空间分析层对系统盘做一次
/// 只读统计（大文件夹/大文件 Top），再对重点位置定点量取、系统大头
/// 单列，组装成引擎 AiAdvisor 的盘点数据。全程只采路径＋大小——不读
/// 文件内容、跳过无权限、不跟随链接（都是分析层的既有口径）。AI 在
/// 这里只有解读权：本服务没有任何清理执行入口，问完看完，用户回到
/// 清理页自己勾选。
/// </summary>
public static class CensusService
{
    public static async Task<AiAdvisor.CensusData> CollectAsync(CancellationToken ct)
    {
        var driveRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var data = new AiAdvisor.CensusData
        {
            NowLocal = DateTime.Now,
            DriveLabel = driveRoot.TrimEnd('\\'),
        };
        // 容量走探活缓存（v0.3.7.8；.7.7 是同步直读＋try 包裹）：盘点是
        // 后台长任务，但冷探活的 21 秒同样不该由它垫付——缓存有结算用
        // 结算，没有就按未知（0）继续盘点并在后台补一轮探活。
        var facts = DriveProbeHub.Facts(driveRoot);
        if (facts is { HasFacts: true } && facts.Facts.IsReady && facts.Facts.TotalBytes > 0)
        {
            data.DriveTotalBytes = facts.Facts.TotalBytes;
            data.DriveFreeBytes = facts.Facts.FreeBytes;
        }
        DriveProbeHub.RequestRefresh();

        var outcome = await WebCleanerService.AnalyzeAsync(driveRoot, ct);
        var result = outcome.Result;
        data.RouteNote = outcome.RouteNote;
        foreach (var d in result.Root.AllDirs()
                     .Where(d => !ReferenceEquals(d, result.Root))
                     .OrderByDescending(d => d.TotalSize).Take(20))
            data.TopDirs.Add(new AiAdvisor.CensusDirItem(d.FullPath, d.TotalSize));
        foreach (var f in result.TopFiles.Take(20))
            data.TopFiles.Add(new AiAdvisor.CensusFileItem(f.FullPath, f.Size, f.LastWriteUtc.ToLocalTime()));

        // 分析树按规范化路径建索引，定点测量直接查树（不为几个目录再遍历一遍）
        var dirByPath = new Dictionary<string, DirNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in result.Root.AllDirs())
            dirByPath[PathSafety.Normalize(d.FullPath)] = d;
        DirNode? FindDir(string path) => dirByPath.TryGetValue(PathSafety.Normalize(path), out var n) ? n : null;
        void Measure(string label, string path)
        {
            var node = FindDir(path);
            data.FocusItems.Add(node != null
                ? new AiAdvisor.CensusMeasure(label, path, node.TotalSize, true)
                : new AiAdvisor.CensusMeasure(label, path, 0, false));
        }

        // ---- 重点位置逐项量（模板第 3 条点名的六类） ----
        Measure("临时文件（当前用户）", Path.GetTempPath().TrimEnd('\\'));
        Measure("临时文件（系统）", Path.Combine(winDir, "Temp"));
        var downloads = AiService.UserFolderRoots().FirstOrDefault(r => r.Label == "下载").Path;
        if (downloads != null)
        {
            Measure("下载目录", downloads);
            // 下载目录里的旧安装包：从树里筛安装包后缀单列一项
            var dlNode = FindDir(downloads);
            if (dlNode != null)
            {
                long installers = dlNode.AllFiles()
                    .Where(f => f.Extension is ".exe" or ".msi" or ".msix" or ".appx" or ".appxbundle" or ".msixbundle")
                    .Sum(f => f.Size);
                data.FocusItems.Add(new AiAdvisor.CensusMeasure("下载目录里的安装包", downloads, installers, true));
            }
        }
        Measure("回收站", Path.Combine(driveRoot, "$Recycle.Bin"));
        Measure("安装包缓存（Package Cache）", Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Package Cache"));

        // 软件缓存与聊天附件没有单一目录口径：有上次清理扫描就报其分类
        // 合计（注明出处），没扫过就如实标未统计，绝不现编一个数
        var lastScan = WebState.LastScan;
        if (lastScan.Count > 0)
        {
            long caches = lastScan.Where(i => i.Rule.Group is "应用缓存" or "浏览器" or "显卡缓存").Sum(i => i.TotalSize);
            data.FocusItems.Add(new AiAdvisor.CensusMeasure("软件缓存（上次清理扫描合计）", "上次扫描结果汇总", caches, true));
            long chat = lastScan.Where(i => i.Rule.Id is "wechat.media" or "wechat.files" or "qq.media" or "qq.files" or "qq.group").Sum(i => i.TotalSize);
            data.FocusItems.Add(new AiAdvisor.CensusMeasure("聊天附件（上次清理扫描合计）", "上次扫描结果汇总", chat, true));
        }
        else
        {
            data.FocusItems.Add(new AiAdvisor.CensusMeasure("软件缓存（尚未做过清理扫描，本次未统计）", "", 0, false));
            data.FocusItems.Add(new AiAdvisor.CensusMeasure("聊天附件（尚未做过清理扫描，本次未统计）", "", 0, false));
        }

        // ---- 系统大头单列（模板第 7 条，不混进三堆） ----
        void RootFile(string label, string fileName, string note)
        {
            long size = -1;
            try
            {
                var fi = new FileInfo(Path.Combine(driveRoot, fileName));
                if (fi.Exists) size = fi.Length;
            }
            catch { }
            if (size < 0)
            {
                var node = result.Root.Files.FirstOrDefault(f =>
                    string.Equals(f.Name, fileName, StringComparison.OrdinalIgnoreCase));
                if (node != null) size = node.Size;
            }
            data.SystemItems.Add(size >= 0
                ? new AiAdvisor.CensusSystemItem(label, size, true, note)
                : new AiAdvisor.CensusSystemItem(label, 0, false, "未在系统盘根发现此文件（可能已关闭，或无权限读取）"));
        }
        RootFile("休眠文件 hiberfil.sys", "hiberfil.sys", "关休眠用 powercfg /h off，不要手工删");
        RootFile("页面文件 pagefile.sys", "pagefile.sys", "仅系统盘根这一个；由系统管理，不要手工删");
        var shadow = SystemSpace.GetShadowState();
        data.SystemItems.Add(shadow.Available
            ? new AiAdvisor.CensusSystemItem("系统还原点（卷影存储已用）", shadow.UsedBytes, true, "在极清「系统空间」里管理，或系统属性里关/调上限")
            : new AiAdvisor.CensusSystemItem("系统还原点（卷影存储已用）", 0, false, "卷影用量这次没读到"));
        var winsxs = FindDir(Path.Combine(winDir, "WinSxS"));
        data.SystemItems.Add(winsxs != null
            ? new AiAdvisor.CensusSystemItem("组件存储 WinSxS", winsxs.TotalSize, true, "目录表观大小、含硬链接重复计数，实际占用以 DISM 分析为准；清理走 DISM StartComponentCleanup，不要手工删")
            : new AiAdvisor.CensusSystemItem("组件存储 WinSxS", 0, false, ""));
        var winOld = FindDir(Path.Combine(driveRoot, "Windows.old"));
        data.SystemItems.Add(winOld != null
            ? new AiAdvisor.CensusSystemItem("Windows.old（旧系统）", winOld.TotalSize, true, "删了就不能回滚到旧版本；极清清理页有单独确认项")
            : new AiAdvisor.CensusSystemItem("Windows.old（旧系统）", 0, true, "未发现，没有升级残留"));
        return data;
    }

    /// <summary>盘点 → 组装询问包 → 送内置 AI 解读。AI 只回文字，无任何执行路径。</summary>
    public static async Task<AiService.CallResult> AskAsync(bool redact, CancellationToken ct)
    {
        var data = await CollectAsync(ct);
        var package = AiAdvisor.BuildCensusPackage(data, redact);
        return await AiService.ChatAsync(AiAdvisor.CensusSystemPrompt, package);
    }
}
