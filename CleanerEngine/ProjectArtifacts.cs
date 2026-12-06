namespace CleanerEngine;

/// <summary>
/// 项目构建产物识别（v0.3.8.5，三档仅报告）：纯判定部分——给一个目录的顶层
/// 文件名/子目录名集合，按项目标记推导它可能有哪些构建产物目录；产物该不该
/// 报由 git 闸门判定收口。文件遍历与 git 进程调用在宿主，这里只管算。
/// 标记→产物对照参考开源项目 MangoDisk 的同类规则（口径可用、实现自研）：
/// 产物目录全是「删了能重新装/重新编译」的东西，但源码工程里误删代价高，
/// 所以本项只报告、永不给删除入口，且在 git 仓库里被跟踪的一律不报。
/// </summary>
public static class ProjectArtifacts
{
    /// <summary>按项目标记推导产物目录（相对项目根，Windows 分隔符），去重后返回。
    /// 没有任何标记命中时返回空表。</summary>
    public static List<string> ArtifactDirsFor(IReadOnlyCollection<string> fileNames, IReadOnlyCollection<string> dirNames)
    {
        var files = new HashSet<string>(fileNames, StringComparer.OrdinalIgnoreCase);
        var dirs = new HashSet<string>(dirNames, StringComparer.OrdinalIgnoreCase);
        var found = new List<string>();
        void Add(params string[] rels)
        {
            foreach (var r in rels)
                if (!found.Contains(r, StringComparer.OrdinalIgnoreCase)) found.Add(r);
        }

        // Node 系：依赖目录整报；框架缓存只报 cache 子目录（.next/.nuxt 本体
        // 里混着构建清单与服务端产物，按 MangoDisk 口径收窄到缓存层）
        if (files.Contains("package.json"))
            Add("node_modules", @".angular\cache", @".next\cache", ".nuxt", ".turbo");
        if (files.Contains("Cargo.toml"))
            Add("target");
        if (files.Any(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                        || f.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)))
            Add("bin", "obj");
        if (files.Contains("build.gradle") || files.Contains("build.gradle.kts"))
            Add("build", ".gradle");
        if (files.Contains("pom.xml"))
            Add("target");
        if (files.Contains("CMakeLists.txt"))
            Add("build", "cmake-build-debug", "cmake-build-release");
        if (files.Contains("pubspec.yaml"))
            Add("build", ".dart_tool");
        // Unity：三个特征同时在场才认（Assembly-CSharp.csproj＋Assets＋ProjectSettings）
        if (files.Contains("Assembly-CSharp.csproj") && dirs.Contains("Assets") && dirs.Contains("ProjectSettings"))
            Add("Library", "Temp", "Obj", "Logs");
        // Python 工具缓存（项目内）
        if (files.Contains("pyproject.toml") || files.Contains("setup.py") || files.Contains("setup.cfg")
            || files.Contains("requirements.txt") || files.Contains("Pipfile"))
            Add(".pytest_cache", ".mypy_cache", ".ruff_cache", ".tox", ".nox", "__pypackages__");
        return found;
    }

    /// <summary>git 闸门结论：产物目录自身是个 git 仓库 → 不报（那是源码不是产物）；
    /// 不在任何仓库里 → 报； 在仓库里且 git 核实过、无被跟踪文件 → 报；
    /// 在仓库里但 git 核实失败（没装 git/超时/报错）→ 保守不报；
    /// 在仓库里且确有被跟踪文件 → 不报（用户把产物提交进仓了，动它就是动资产）。</summary>
    public enum GateVerdict { Report, SkipTracked, SkipOwnGitRepo, SkipUnverified }

    public static GateVerdict JudgeGate(bool artifactHasOwnGit, bool insideRepo, bool gitProbeOk, int trackedCount)
    {
        if (artifactHasOwnGit) return GateVerdict.SkipOwnGitRepo;
        if (!insideRepo) return GateVerdict.Report;
        if (!gitProbeOk) return GateVerdict.SkipUnverified;
        return trackedCount > 0 ? GateVerdict.SkipTracked : GateVerdict.Report;
    }
}
