using CleanerEngine;
using Microsoft.Web.WebView2.Core;

namespace CleanerWeb;

/// <summary>
/// 入口：与 WPF 版 App.OnStartup 等价的阶段化启动——全局异常捕获、启动日志分段、
/// 配置加载、隔离区到期清理、WebView2 运行时检查、主窗口。
/// 运行时缺失不许静默闪退：WebView2 缺失走程序内人话引导窗；.NET 8 缺失由 apphost
/// 系统对话框拦截（带官方下载链接，框架依赖发布的固有行为，无法由程序代码接管）。
/// </summary>
internal static class Program
{
    public static string AppVersion =>
        typeof(Program).Assembly.GetName().Version is { } v
            ? (v.Revision > 0 ? v.ToString(4) : v.ToString(3))
            : "0.2.1";

    private static bool _mainWindowShown;

    [STAThread]
    private static void Main(string[] args)
    {
        // v0.3.7：VolumeCache 处理器的进程隔离子模式必须在一切 UI/配置
        // 初始化之前分流——子进程只跑一个系统 COM 处理器、打一行结果
        // 就退出，不建窗口、不加载配置（详见 VolumeCacheCli）。
        if (VolumeCacheCli.IsVolumeCacheArgs(args))
        {
            Environment.Exit(VolumeCacheCli.Run(args));
        }

        ApplicationConfiguration.Initialize();
        WebState.LaunchedElevated = args.Contains("/elevated");

        Application.ThreadException += (_, e) =>
        {
            // 与 WPF 版 DispatcherUnhandledException 同语义：主窗口已显示则记账继续，没显示则按启动失败处理
            if (_mainWindowShown) StartupLog.LogException("UI 线程异常（已拦截，程序继续）", e.Exception);
            else StartupFail("UI 线程异常", e.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) StartupLog.LogCrash("AppDomain 未处理异常", ex);
        };
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        StartupLog.Stage($"=== 极清 {AppVersion} 启动 ===");
        try
        {
            StartupLog.Stage("配置与规则加载（WebState.Init）");
            WebState.Init();

            // 探活预热（v0.3.7.8）：Init 已按零同步探活口径走完，这里才
            // 把后台探活轮转起来——用户点开任何页面时缓存多半已热；
            // 隔离区位置若是本轮默认选的，再挂一个只记日志的选盘复核。
            DriveProbeHub.WarmUp(WebState.Settings.QuarantineRoot, WebState.QuarantineRootWasDefaulted);

            // F17（v0.3.8.1）：隔离区到期清理改到主窗口显示后异步执行——旧口径在
            // 窗口出现前同步删，隔离区攒到上限附近时（20GB 量级）启动先删很久、
            // 用户对着无窗口的进程干等。清理本身挪到 Shown 后的后台任务里，
            // 删得再久也不挡窗口。

            StartupLog.Stage("WebView2 运行时检查");
            string? browserVersion = null;
            try { browserVersion = CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch (Exception ex) { StartupLog.LogException("WebView2 运行时探测", ex); }
            if (string.IsNullOrEmpty(browserVersion))
            {
                StartupLog.Stage("WebView2 运行时缺失，显示引导窗");
                Application.Run(new RuntimeGuideForm());
                return;
            }
            // v0.2.0.2：运行时版本号落盘——官方 app-region 拖拽（NonClientRegionSupport）
            // 要求运行时够新，版本行是判断真机走了官方路还是降级路的第一证据。
            StartupLog.Stage($"WebView2 运行时版本：{browserVersion}");

            StartupLog.Stage("主窗口构造");
            var form = new MainForm();
            form.Shown += (_, _) =>
            {
                _mainWindowShown = true;
                StartupLog.Stage("极.后悔箱到期清理（窗口已显示，后台执行）");
                _ = Task.Run(PurgeExpiredQuarantine);
                // 轻量更新提醒（v0.3.8.2）：窗口立住之后才发，全程后台线程、
                // 约 5 秒超时、失败静默——绝不挡启动、绝不拖界面，每次启动只查一次。
                UpdateService.StartCheck();
            };
            Application.Run(form);
        }
        catch (Exception ex)
        {
            StartupFail("启动流程", ex);
        }
    }

    /// <summary>隔离区到期处理：与 WPF 版 App.PurgeExpiredQuarantine 等价（补 TimeUtc，历史时间不再是 0001 年）。
    /// F17（v0.3.8.1）：逐批次 try——旧口径一把 try 包整个循环，任一批次删除抛错
    /// （文件被占用最常见），后面所有到期批次本轮全部陪绑跳过。现在一批失败只
    /// 记日志、其余照删，下轮再试失败的那批。本方法现由主窗口 Shown 后异步调用。</summary>
    private static void PurgeExpiredQuarantine()
    {
        List<QuarantineBatch> expired;
        try { expired = WebState.Quarantine.ExpiredBatches(WebState.Settings.RetentionDays); }
        catch (Exception ex)
        {
            StartupLog.LogException("极.后悔箱到期清理：枚举到期批次失败（已跳过，下次启动重试）", ex);
            return;
        }
        foreach (var batch in expired)
        {
            try
            {
                var size = batch.TotalSize;
                WebState.Quarantine.Purge(batch);
                WebState.History.Append(new HistoryStore.Record
                {
                    TimeUtc = DateTime.UtcNow,
                    Kind = "purge",
                    Summary = $"极.后悔箱批次 {batch.BatchId} 已到期删除（保留期 {WebState.Settings.RetentionDays} 天）",
                    Bytes = size,
                    BatchId = batch.BatchId
                });
            }
            catch (Exception ex)
            {
                // 一批失败不连累其余批次：记日志，下次启动再试这一批
                StartupLog.LogException($"极.后悔箱到期清理：批次 {batch.BatchId} 删除失败（已跳过，下次启动重试）", ex);
            }
        }
        try { WebCleanerService.EnforceQuarantineCap(); } // F7：到期之后再按总量上限淘汰最旧批次
        catch (Exception ex) { StartupLog.LogException("极.后悔箱上限淘汰失败（已跳过）", ex); }
    }

    private static void StartupFail(string stage, Exception ex)
    {
        var logPath = StartupLog.LogCrash(stage, ex);
        MessageBox.Show(
            $"极清 在「{stage}」阶段出错，无法启动。\n\n{HumanError.ForException(ex)}\n\n诊断日志：{logPath}\n把这个文件发给开发者就能定位问题。",
            "极清 启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        Environment.Exit(1);
    }
}
