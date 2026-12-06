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

/// <summary>VolumeCache 处理器的查询与执行：COM（IEmptyVolumeCache/2）＋STA 线程。</summary>
public static class VolumeCacheCleaner
{
    [ComImport, Guid("8FCE5227-04DA-11d1-A004-00805F8ABE06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEmptyVolumeCache
    {
        [PreserveSig] int Initialize(IntPtr hwnd, IntPtr hkey, [MarshalAs(UnmanagedType.LPWStr)] string? pcwszVolume, out uint pdwFlags);
        [PreserveSig] int GetSpaceUsed(out long pdwlSpaceUsed, IntPtr picb);
        [PreserveSig] int Purge(long dwlSpaceToFree, IntPtr picb);
        [PreserveSig] int ShowProperties(IntPtr hwnd);
        [PreserveSig] int Deactivate(out uint piDeactivateFlags);
    }

    [ComImport, Guid("02b7e3ba-4db3-11d2-b2d9-00c04f8eec8c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEmptyVolumeCache2
    {
        [PreserveSig] int Initialize(IntPtr hwnd, IntPtr hkey, [MarshalAs(UnmanagedType.LPWStr)] string? pcwszVolume, out uint pdwFlags);
        [PreserveSig] int GetSpaceUsed(out long pdwlSpaceUsed, IntPtr picb);
        [PreserveSig] int Purge(long dwlSpaceToFree, IntPtr picb);
        [PreserveSig] int ShowProperties(IntPtr hwnd);
        [PreserveSig] int Deactivate(out uint piDeactivateFlags);
        [PreserveSig] int InitializeEx(IntPtr hwnd, IntPtr hkey, [MarshalAs(UnmanagedType.LPWStr)] string? pcwszVolume, [MarshalAs(UnmanagedType.LPWStr)] string? pcwszKey, out uint pdwFlags);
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
        try
        {
            var hkey = key.Handle.DangerousGetHandle();
            int hr;
            if (obj is IEmptyVolumeCache2 cache2)
            {
                // 新接口初始化带处理器名；个别处理器只认旧初始化，失败回落
                hr = cache2.InitializeEx(IntPtr.Zero, hkey, volumeRoot, handlerName, out _);
                if (hr < 0) hr = cache2.Initialize(IntPtr.Zero, hkey, volumeRoot, out _);
            }
            else
            {
                hr = cache.Initialize(IntPtr.Zero, hkey, volumeRoot, out _);
            }
            if (hr < 0) throw new InvalidOperationException($"处理器初始化失败（0x{hr:X8}）");
            return work(cache);
        }
        finally
        {
            try { cache.Deactivate(out _); } catch { }
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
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
