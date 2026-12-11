namespace CleanerEngine;

/// <summary>
/// 删不掉会诊（v0.3.8，B4）：「删不掉」是问题反馈里数量第一类（占用、资源
/// 管理器扩展锁、重装系统后旧 SID 权限异常三宗）。现成答案多是 Unlocker 式
/// 强杀，与极清的安全定位正相反——这里只做诊断＋分级处置建议：查占用进程
/// （宿主走 Restart Manager）、查所有者/ACL 异常（宿主读 ACL），判定与
/// 文案在本文件（纯逻辑、可测）。处置只到系统机制层：关程序、重启资源
/// 管理器、走隔离区、安全模式指引——不强杀进程、不夺权、不碰驱动级强删。
/// </summary>
public sealed class LockingProcessInfo
{
    public string Name { get; set; } = "";
    public int Id { get; set; }
    /// <summary>资源管理器（explorer.exe）：外壳扩展（右键菜单/预览/缩略图）锁文件的典型。</summary>
    public bool IsExplorer { get; set; }
    /// <summary>服务宿主或系统进程（会话 0）：多半是某个服务在占用。</summary>
    public bool IsServiceOrSystem { get; set; }
}

public sealed class LockProbeFacts
{
    public bool Exists { get; set; }
    public bool IsDir { get; set; }
    /// <summary>Restart Manager 查到的占用进程；空 = 没查到占用（或目标可直接删）。</summary>
    public List<LockingProcessInfo> Lockers { get; set; } = new();
    /// <summary>占用查询本身失败（RM 会话起不来等）：结论只能给「未知」，不许冒充没占用。</summary>
    public bool ProbeFailed { get; set; }
    /// <summary>文件所有者的 SID 串；读不到为 null。</summary>
    public string? OwnerSid { get; set; }
    /// <summary>所有者 SID 能否解析成账户名；重装系统后旧用户的 SID 解析不了。</summary>
    public bool OwnerResolvable { get; set; }
    public bool OwnerIsCurrentUser { get; set; }
    /// <summary>所有者是管理员组或 SYSTEM——正常系统文件的常态，不算异常。</summary>
    public bool OwnerIsAdminsOrSystem { get; set; }
}

public enum LockCategory
{
    NotFound,
    NotLocked,
    LockedByApp,
    LockedByExplorer,
    LockedByService,
    OwnerAnomaly,
    Unknown
}

public sealed class LockDiagnosis
{
    public required LockCategory Category { get; init; }
    public required string Title { get; init; }
    public required string Explanation { get; init; }
    /// <summary>分级处置步骤（从最温和到最后手段，人话）。</summary>
    public required List<string> Steps { get; init; }
    /// <summary>是否提供「移入隔离区」尝试入口：目标存在、且不是纯权限异常（那种移也移不动，先按步骤处理）。</summary>
    public bool CanTryQuarantine { get; init; }
}

/// <summary>会诊判定（纯函数）：占用优先于权限异常报告（占用是当下删不掉的直接原因，权限问题在说明里带一句）。</summary>
public static class LockClinic
{
    public static LockDiagnosis Diagnose(LockProbeFacts f)
    {
        if (!f.Exists)
        {
            return new LockDiagnosis
            {
                Category = LockCategory.NotFound,
                Title = "这个路径已经不存在了",
                Explanation = "目标不在磁盘上了——可能已经被删掉、移动或改名。你要处理的多半已经处理完了，刷新一下资源管理器确认。",
                Steps = new List<string> { "在资源管理器里刷新（F5）确认它确实没了，这件事就算结了。" },
                CanTryQuarantine = false
            };
        }

        bool ownerAnomaly = f.OwnerSid != null && !f.OwnerResolvable && !f.OwnerIsCurrentUser && !f.OwnerIsAdminsOrSystem;
        string ownerNote = ownerAnomaly
            ? "另外提醒：这个文件的所有者是一个解析不出来的旧账户（多半是重装系统前留下的），就算没人占用，权限也可能拦你——处置见下面的权限步骤。"
            : "";

        if (f.Lockers.Count > 0)
        {
            var names = string.Join("、", f.Lockers.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(5));
            if (f.Lockers.Any(p => p.IsExplorer))
            {
                return new LockDiagnosis
                {
                    Category = LockCategory.LockedByExplorer,
                    Title = "被资源管理器占着",
                    Explanation = $"占用者是资源管理器（explorer.exe）{namesSuffix(names)}。多半是右键菜单扩展、预览窗格或缩略图缓存正抓着它——你没开任何程序也会这样。" + ownerNote,
                    Steps = new List<string>
                    {
                        "先关掉资源管理器的预览窗格和详细信息窗格，再试着删一次。",
                        "还不行：在任务管理器里找到「Windows 资源管理器」，右键选「重新启动」（桌面和任务栏会闪一下，正常），再删。",
                        "仍删不掉：点下面「移入极.后悔箱」让极清试一次；再不行就重启电脑后、什么都不开先删它。"
                    },
                    CanTryQuarantine = true
                };
            }
            if (f.Lockers.Any(p => p.IsServiceOrSystem))
            {
                return new LockDiagnosis
                {
                    Category = LockCategory.LockedByService,
                    Title = "被系统服务占着",
                    Explanation = $"占用者里有系统服务进程{namesSuffix(names)}。服务占着的文件，关窗口关不掉，强杀进程还可能把系统搞不稳——极清不做这种事。" + ownerNote,
                    Steps = new List<string>
                    {
                        "先重启电脑，趁服务还没抓稳它，开机后第一时间删。",
                        "知道是哪个软件的服务的话，先退出那个软件（托盘图标右键退出），或在「服务」里把它的服务停掉再删。",
                        "还是不行：进安全模式删（设置 → 系统 → 恢复 → 高级启动，重启后选疑难解答 → 启动设置 → 安全模式）。"
                    },
                    CanTryQuarantine = true
                };
            }
            return new LockDiagnosis
            {
                Category = LockCategory.LockedByApp,
                Title = "被正在运行的程序占着",
                Explanation = $"占用者：{names}。文件正被这些程序打开着，Windows 不让删打开中的文件——这不是权限问题，等它放手就行。" + ownerNote,
                Steps = new List<string>
                {
                    "把上面这些程序正常关掉（注意托盘里可能还留着后台进程），再删一次。",
                    "程序关了还占着：在任务管理器里确认它的进程已经退出，再删。",
                    "急着处理：点下面「移入极.后悔箱」让极清试一次（程序还开着的话多半移不动，关了再试）。"
                },
                CanTryQuarantine = true
            };
        }

        if (ownerAnomaly)
        {
            return new LockDiagnosis
            {
                Category = LockCategory.OwnerAnomaly,
                Title = "所有者是重装系统前的旧账户",
                Explanation = "没查到程序占用它，但它的所有者是一个已经不存在的账户 SID（重装系统/换过账户的典型残留）。现在的你对它没有处置权，所以删不动——这不是文件坏了，是权限账对不上。",
                Steps = new List<string>
                {
                    "正规解法：右键它 → 属性 → 安全 → 高级，把所有者改成你现在的账户，再删。极清只指出问题，不替你改权限（改 ACL 不可逆，改错会连系统自己的访问都受影响）。",
                    "嫌麻烦：重启进安全模式，管理员账户通常能直接删掉这类文件。",
                    "也可以先点下面「移入极.后悔箱」试一次：能移走就结了，移不动再走上面两步。"
                },
                CanTryQuarantine = true
            };
        }

        if (f.ProbeFailed)
        {
            return new LockDiagnosis
            {
                Category = LockCategory.Unknown,
                Title = "这次没查清楚",
                Explanation = "占用查询（系统 Restart Manager）这次没能完成，所以极清不下结论——查不到不等于没人占用。你可以重试一次，或者直接试下面的动作。",
                Steps = new List<string>
                {
                    "重新诊断一次。",
                    "点「移入极.后悔箱」让极清实际试一次：移得动就是没占用，移不动错误里会写明被什么拦住。"
                },
                CanTryQuarantine = true
            };
        }

        return new LockDiagnosis
        {
            Category = LockCategory.NotLocked,
            Title = "现在没被占用，可以处理",
            Explanation = "没查到任何程序占用它，所有者也正常。之前删不掉可能是一阵子的占用（程序刚关、系统刚放手），现在已经松了。",
            Steps = new List<string>
            {
                "直接在资源管理器里删，或者点下面「移入极.后悔箱」（先进极.后悔箱，保留期内能还原，比直接删稳）。"
            },
            CanTryQuarantine = true
        };
    }

    private static string namesSuffix(string names) => names.Length == 0 ? "" : $"（{names}）";
}
