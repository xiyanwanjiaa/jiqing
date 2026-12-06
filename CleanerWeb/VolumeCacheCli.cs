using System.Text;
using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// 极清的隐藏 CLI 模式（v0.3.7，仅供主进程以子进程方式自调用）：
/// --volcache probe|purge &lt;处理器名&gt; &lt;卷根&gt;。子进程里才真正执行
/// VolumeCache COM 处理器（VolumeCacheCleaner），结果以一行 JSON 打到
/// 标准输出后立即退出——系统处理器再出访问违规这类硬故障，死的也只是
/// 这个子进程。本模式不加载配置、不建窗口、不写启动日志。
/// </summary>
internal static class VolumeCacheCli
{
    public static bool IsVolumeCacheArgs(string[] args)
        => args.Length >= 1 && args[0] == VolumeCacheProtocol.CliSwitch;

    /// <summary>返回进程退出码：0=已打出结果行（成败都在行里）；2=参数不对；3=子进程自身异常。</summary>
    public static int Run(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            if (args.Length < 4) return 2;
            var mode = args[1];
            var handler = args[2];
            var volume = args[3];
            if (mode == VolumeCacheProtocol.ModeProbe)
            {
                long used = VolumeCacheCleaner.QuerySpaceUsed(handler, volume);
                Console.Out.WriteLine(VolumeCacheProtocol.FormatProbeResult(used));
            }
            else if (mode == VolumeCacheProtocol.ModePurge)
            {
                var (ok, note) = VolumeCacheCleaner.Purge(handler, volume);
                Console.Out.WriteLine(VolumeCacheProtocol.FormatPurgeResult(ok, note));
            }
            else return 2;
            Console.Out.Flush();
            return 0;
        }
        catch { return 3; }
    }
}
