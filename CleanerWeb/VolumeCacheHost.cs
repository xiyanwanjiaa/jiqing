using System.Diagnostics;
using System.Text;
using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// VolumeCache 处理器的进程隔离宿主（v0.3.7）：主进程绝不直接加载系统
/// COM 处理器——v0.3.6 在主进程内调用，互操作签名错误引发的访问违规
/// 直接把整个程序打死。这里改为拉起自身副本的隐藏 CLI 模式逐个
/// 处理器执行：探测超时 60 秒、清理超时 600 秒（与原进程内口径
/// 一致），超时强杀整棵进程树；子进程崩溃、无输出、输出不可解析，
/// 一律判该处理器「不可用」并跳过，主程序纹丝不动。子进程继承
/// 主进程的令牌（提权状态一致），处理器要管理员时口径与原来相同。
/// </summary>
internal static class VolumeCacheHost
{
    /// <summary>问系统这类占多少字节；子进程没跑成/处理器没报数返回 -1，由上层如实标注。</summary>
    public static long QuerySpaceUsed(string handlerName, string volumeRoot)
    {
        var (ran, stdout) = RunChild(VolumeCacheProtocol.ModeProbe, handlerName, volumeRoot, timeoutMs: 60_000);
        if (!ran) return -1;
        return VolumeCacheProtocol.TryParseProbe(stdout, out var used) ? used : -1;
    }

    /// <summary>请系统执行清理；子进程异常一律回「已跳过」口径，不许把失败伪装成成功。</summary>
    public static (bool Ok, string Note) Purge(string handlerName, string volumeRoot)
    {
        var (ran, stdout) = RunChild(VolumeCacheProtocol.ModePurge, handlerName, volumeRoot, timeoutMs: 600_000);
        if (!ran) return (false, "系统处理器未能在子进程里跑完（超时或异常），已跳过这一项，主程序不受影响");
        if (VolumeCacheProtocol.TryParsePurge(stdout, out var ok, out var note)) return (ok, note);
        return (false, "系统处理器子进程异常退出，已跳过这一项，主程序不受影响");
    }

    /// <summary>拉起自身副本跑一个处理器；Ran=false 表示进程层面就没跑成（启动失败/超时被杀）。</summary>
    private static (bool Ran, string Stdout) RunChild(string mode, string handlerName, string volumeRoot, int timeoutMs)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return (false, "");
            // 开发期经 dotnet 宿主跑时 ProcessPath 是 dotnet 本身，拉副本没有意义，直接判不可用
            if (Path.GetFileName(exe).StartsWith("dotnet", StringComparison.OrdinalIgnoreCase)) return (false, "");
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = VolumeCacheProtocol.BuildArguments(mode, handlerName, volumeRoot),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var proc = new Process { StartInfo = psi };
            if (!proc.Start()) return (false, "");
            var readTask = proc.StandardOutput.ReadToEndAsync();
            _ = proc.StandardError.ReadToEndAsync(); // 排空错误管道防写满阻塞，内容不消费
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, "");
            }
            return (true, readTask.GetAwaiter().GetResult());
        }
        catch { return (false, ""); }
    }
}
