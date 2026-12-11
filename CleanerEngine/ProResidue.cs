namespace CleanerEngine;

/// <summary>
/// 专业软件卸载残留会诊（v0.3.8，B7）：CAD/Keil/SolidWorks/Veeam 这类软件
/// 「卸不干净、重装提示已安装」，用户捣鼓十小时最后只能重装系统。残留分
/// 两半：文件夹残留（极清残留识别的射程，可走现行解锁清理流程）＋安装器/
/// 注册侧残留（红线，极清不动）。会诊只做一件事：把扫到的疑似残留按家族
/// 认出来，告诉用户哪半归极清管、哪半走官方出路（微软疑难解答/厂商官方
/// 卸载工具），把「只能重装」变成「先清文件夹侧，再走官方工具」。
/// 本文件只有家族表与匹配（纯逻辑、可测）；报告里可以**指出**注册侧残留
/// 存在，绝不提供删除——与 C2 红线的界线钉死在这里。
/// </summary>
public sealed class ProSoftwareFamily
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    /// <summary>文件夹名规范化（ResidueMatcher.NormalizeKey 同口径）后包含任一键即认。</summary>
    public required string[] MatchKeys { get; init; }
    /// <summary>这个家族的官方出路（人话，含官方工具名）。</summary>
    public required string OfficialRoute { get; init; }
}

public static class ProSoftwareFamilies
{
    public static readonly IReadOnlyList<ProSoftwareFamily> All = new[]
    {
        new ProSoftwareFamily
        {
            Id = "autodesk",
            DisplayName = "Autodesk（AutoCAD 等）",
            MatchKeys = new[] { "autodesk", "autocad" },
            OfficialRoute = "Autodesk 官方有专门的卸载工具（Autodesk Uninstall Tool）和「干净卸载」官方文档；注册侧残留先用它处理，再不行用微软的 Program Install and Uninstall 疑难解答。"
        },
        new ProSoftwareFamily
        {
            Id = "solidworks",
            DisplayName = "SOLIDWORKS",
            MatchKeys = new[] { "solidworks", "dassault" },
            OfficialRoute = "SOLIDWORKS 用它自己的安装管理程序（Installation Manager）做「完全卸载」；残留的注册侧问题走微软的 Program Install and Uninstall 疑难解答，或 SOLIDWORKS 官方支持的 Rx 诊断。"
        },
        new ProSoftwareFamily
        {
            Id = "keil",
            DisplayName = "Keil µVision",
            MatchKeys = new[] { "keil" },
            OfficialRoute = "Keil 本体用它自带的卸载程序；重装提示已安装时，先用微软的 Program Install and Uninstall 疑难解答清掉安装器侧的登记，再装新版。"
        },
        new ProSoftwareFamily
        {
            Id = "veeam",
            DisplayName = "Veeam",
            MatchKeys = new[] { "veeam" },
            OfficialRoute = "Veeam 组件多、服务多，官方口径是按 KB 文章的顺序逐个在控制面板卸载组件；卸完还提示已安装时，走微软的 Program Install and Uninstall 疑难解答处理安装器侧残留。"
        },
    };

    /// <summary>按文件夹名认家族（规范化后子串匹配）；认不出返回 null。</summary>
    public static ProSoftwareFamily? MatchFamily(string folderName)
    {
        var key = ResidueMatcher.NormalizeKey(folderName ?? "");
        if (key.Length < 3) return null;
        foreach (var fam in All)
            foreach (var k in fam.MatchKeys)
                if (key.Contains(k)) return fam;
        return null;
    }
}

/// <summary>一个家族的会诊命中：家族＋它名下的疑似残留文件夹。</summary>
public sealed class ProClinicMatch
{
    public required ProSoftwareFamily Family { get; init; }
    public List<ResidueFolderInfo> Folders { get; } = new();
    public long TotalSize => Folders.Sum(f => f.Size);
}

public static class ProResidueClinic
{
    /// <summary>
    /// 从疑似残留里挑出专业软件家族的会诊清单：只认 Orphan（有主的不是残留，
    /// 不进会诊），按家族分组、按体积降序。文件夹侧的处置仍走残留识别的
    /// 解锁清理流程，本清单只负责「认出来＋指官方路」。
    /// </summary>
    public static List<ProClinicMatch> Build(IReadOnlyList<ResidueFolderInfo> residue)
    {
        var byFamily = new Dictionary<string, ProClinicMatch>(StringComparer.Ordinal);
        foreach (var r in residue)
        {
            if (r.Kind != ResidueKind.Orphan) continue;
            var fam = ProSoftwareFamilies.MatchFamily(r.Name);
            if (fam == null) continue;
            if (!byFamily.TryGetValue(fam.Id, out var m))
                byFamily[fam.Id] = m = new ProClinicMatch { Family = fam };
            m.Folders.Add(r);
        }
        return byFamily.Values.OrderByDescending(m => m.TotalSize).ToList();
    }

    /// <summary>会诊结尾的统一口径：文件夹侧归极清，注册侧只指路不动手。</summary>
    public const string BoundaryNote =
        "会诊口径：上面这些文件夹是残留的「文件夹侧」，解锁后可以走极清的清理流程（先进极.后悔箱）。" +
        "但这类软件重装失败，多半还有「安装器/注册侧」的残留登记——那一半极清按红线不碰，" +
        "请按各家族的官方出路处理。两半都清完再重装，一般就不用重装系统了。";
}
