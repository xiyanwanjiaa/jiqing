using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace CleanerEngine;

/// <summary>
/// 系统项委托清理（v0.3.6）：Windows 自带一类「磁盘清理」处理器
/// （VolumeCaches），语言包、ESD 安装文件、旧驱动包这类东西该清多少、
/// 怎么清，系统自己最清楚——和传递优化缓存同一口径：极清只负责在
/// 扫描时问系统「这类占多少」、清理时请系统自己动手，绝不手工碰
/// 系统目录里的文件。处理器清单是 Windows 公开的注册表结构
/// （HKLM\...\Explorer\VolumeCaches 下的子键名即处理器名，键的默认值
/// 是其 COM 类 ID），这里只收与现有规则不重复、且属于「缓存/日志/
/// 残留」性质的处理器；系统更新清理（与系统空间 DISM 项重复）、
/// 以前安装的 Windows（与 windows.old 规则重复）等不收。
/// </summary>
public static class VolumeCacheHandlers
{
    /// <summary>规则 Id → VolumeCaches 处理器名（系统注册的原名，不可改写）。</summary>
    public static readonly IReadOnlyDictionary<string, string> ByRuleId =
        new Dictionary<string, string>
        {
            ["sys.vc.driverpackages"] = "Device Driver Packages",
            ["sys.vc.esd"] = "Windows ESD installation files",
            ["sys.vc.languagepack"] = "Language Pack",
            ["sys.vc.branchcache"] = "BranchCache",
            ["sys.vc.tempsetup"] = "Temporary Setup Files",
            ["sys.vc.upgradediscarded"] = "Upgrade Discarded Files",
            ["sys.vc.chkdisk"] = "Old ChkDsk Files",
            ["sys.vc.tempsync"] = "Temporary Sync Files",
            ["sys.vc.feedbackhub"] = "Feedback Hub Archive log files",
            ["sys.vc.diagdata"] = "Diagnostic Data Viewer database files",
            ["sys.vc.resetlogs"] = "Windows Reset Log Files",
        };

    public const string RegistryRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches";
}

/// <summary>
/// VolumeCache 处理器的查询与执行：COM（IEmptyVolumeCache/2）＋STA 线程。
/// 注意：本类的 COM 调用只许在隔离子进程里跑（宿主 Program 的 --volcache
/// 隐藏 CLI 模式），主进程一律走进程隔离（宿主 VolumeCacheHost 拉子进程、
/// 结果经标准输出回传）。v0.3.6 曾在主进程内直接调用，且 Initialize/
/// InitializeEx 的互操作声明写错（多了一个不存在的首参 hwnd、缺了
/// LPWSTR* 输出参数、pdwFlags 误写 out），参数整体错位一格，处理器把
/// 注册表句柄值当字符串指针解引用，真机 AccessViolation 把主进程打死
/// （v0.3.7 修复，根因见构建记录）。下面的声明已按 emptyvc.h 原型
/// 逐参数核对（Microsoft Learn 的 IEmptyVolumeCache::Initialize 与
/// IEmptyVolumeCache2::InitializeEx 文档页，2026-12-06 核）：
///   Initialize(  HKEY, LPCWSTR volume, LPWSTR* displayName,
///                LPWSTR* description, DWORD* flags[in,out])         —— 5 参，无 keyName
///   InitializeEx(HKEY, LPCWSTR volume, LPCWSTR keyName,
///                LPWSTR* displayName, LPWSTR* description,
///                LPWSTR* btnText, DWORD* flags[in,out])            —— 7 参
/// 三个字符串输出都是处理器用 CoTaskMemAlloc 分配、调用方负责
/// CoTaskMemFree 释放——这里用 out IntPtr 接、拿到就释放，不经字符串
/// 封送再绕一道。两个 IID 经真机崩溃栈反证无误（QI 成功才调得进
/// InitializeEx），不在本次改动范围。
/// </summary>
public static class VolumeCacheCleaner
{
    [ComImport, Guid("8FCE5227-04DA-11d1-A004-00805F8ABE06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEmptyVolumeCache
    {
        [PreserveSig] int Initialize(IntPtr hkey, [MarshalAs(UnmanagedType.LPWStr)] string? pcwszVolume, out IntPtr ppwszDisplayName, out IntPtr ppwszDescription, ref uint pdwFlags);
        [PreserveSig] int GetSpaceUsed(out long pdwlSpaceUsed, IntPtr picb);
        [PreserveSig] int Purge(long dwlSpaceToFree, IntPtr picb);
        [PreserveSig] int ShowProperties(IntPtr hwnd);
        [PreserveSig] int Deactivate(out uint piDeactivateFlags);
    }

    [ComImport, Guid("02b7e3ba-4db3-11d2-b2d9-00c04f8eec8c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEmptyVolumeCache2 : IEmptyVolumeCache
    {
        [PreserveSig] int InitializeEx(IntPtr hkey, [MarshalAs(UnmanagedType.LPWStr)] string? pcwszVolume, [MarshalAs(UnmanagedType.LPWStr)] string? pcwszKeyName, out IntPtr ppwszDisplayName, out IntPtr ppwszDescription, out IntPtr ppwszBtnText, ref uint pdwFlags);
    }

    /// <summary>问系统这类占多少字节；问不到（处理器不存在/未提权/接口失败）返回 -1，由上层如实标注。</summary>
    public static long QuerySpaceUsed(string handlerName, string volumeRoot)
    {
        if (!OperatingSystem.IsWindows()) return -1;
        try
        {
            return RunSta(() => WithHandler(handlerName, volumeRoot, cache =>
            {
                int hr = cache.GetSpaceUsed(out long used, IntPtr.Zero);
                return hr >= 0 ? used : -1;
            }), timeoutMs: 60_000, fallback: -1L);
        }
        catch { return -1; }
    }

    /// <summary>请系统执行清理。返回是否成功与失败原因（成功时原因串为空）。</summary>
    public static (bool Ok, string Note) Purge(string handlerName, string volumeRoot)
    {
        if (!OperatingSystem.IsWindows()) return (false, "仅支持 Windows");
        try
        {
            return RunSta(() => WithHandler(handlerName, volumeRoot, cache =>
            {
                long used = -1;
                int hrQ = cache.GetSpaceUsed(out long q, IntPtr.Zero);
                if (hrQ >= 0) used = q;
                int hr = cache.Purge(used, IntPtr.Zero);
                return hr >= 0 ? (true, "") : (false, $"系统接口返回 0x{hr:X8}");
            }), timeoutMs: 600_000, fallback: (false, "系统接口超时未返回"));
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    /// <summary>打开处理器注册表键 → 按其 CLSID 建 COM 对象 → 初始化 → 干活 → 收尾。</summary>
    private static T WithHandler<T>(string handlerName, string volumeRoot, Func<IEmptyVolumeCache, T> work)
    {
        using var root = Registry.LocalMachine.OpenSubKey(VolumeCacheHandlers.RegistryRoot, writable: false)
            ?? throw new InvalidOperationException("系统未注册 VolumeCaches 处理器目录");
        using var key = root.OpenSubKey(handlerName, writable: false)
            ?? throw new InvalidOperationException($"系统没有「{handlerName}」这个处理器");
        if (key.GetValue("") is not string clsidText || !Guid.TryParse(clsidText, out var clsid))
            throw new InvalidOperationException($"「{handlerName}」处理器注册信息不完整");
        var type = Type.GetTypeFromCLSID(clsid, throwOnError: true)!;
        var obj = Activator.CreateInstance(type)!;
        if (obj is not IEmptyVolumeCache cache)
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
            throw new InvalidOperationException("处理器未实现 IEmptyVolumeCache 接口");
        }
        IntPtr displayName = IntPtr.Zero, description = IntPtr.Zero, btnText = IntPtr.Zero;
        try
        {
            var hkey = key.Handle.DangerousGetHandle();
            uint flags = 0;
            int hr;
            if (obj is IEmptyVolumeCache2 cache2)
            {
                // 新接口初始化带处理器名；个别处理器只认旧初始化，失败回落
                hr = cache2.InitializeEx(hkey, volumeRoot, handlerName, out displayName, out description, out btnText, ref flags);
                if (hr < 0)
                {
                    FreeCoTask(ref displayName); FreeCoTask(ref description); FreeCoTask(ref btnText);
                    hr = cache2.Initialize(hkey, volumeRoot, out displayName, out description, ref flags);
                }
            }
            else
            {
                hr = cache.Initialize(hkey, volumeRoot, out displayName, out description, ref flags);
            }
            if (hr < 0) throw new InvalidOperationException($"处理器初始化失败（0x{hr:X8}）");
            return work(cache);
        }
        finally
        {
            // 处理器回填的展示字符串是 CoTaskMemAlloc 分配的，归调用方释放；
            // 我们不用这些字符串（名字从注册表键名来），拿到即放
            FreeCoTask(ref displayName); FreeCoTask(ref description); FreeCoTask(ref btnText);
            try { cache.Deactivate(out _); } catch { }
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }

    /// <summary>释放处理器经 LPWSTR* 回填的 CoTaskMem 字符串（空指针跳过，释放后清零防重复释放）。</summary>
    private static void FreeCoTask(ref IntPtr p)
    {
        if (p == IntPtr.Zero) return;
        try { Marshal.FreeCoTaskMem(p); } catch { }
        p = IntPtr.Zero;
    }

    /// <summary>在 STA 线程上跑 COM 活计并等结果；超时按 fallback 如实返回（后台线程自行收尾，不阻塞进程）。</summary>
    private static T RunSta<T>(Func<T> work, int timeoutMs, T fallback)
    {
        T result = fallback;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { error = ex; }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(timeoutMs)) return fallback;
        if (error != null) throw error;
        return result;
    }
}
