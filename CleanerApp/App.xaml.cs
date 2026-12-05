using System.Windows;
using System.Windows.Threading;
using CleanerEngine;

namespace CleanerApp;

public partial class App : Application
{
    private bool _mainWindowShown;

    public App()
    {
        // 注：不在此处调 InitializeComponent——生成的 Main 会在构造后调用，重复加载资源字典没必要
        // 全局未处理异常捕获：任何一条线崩掉都要在 startup-crash.log 里留尸首，不许静默死
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        StartupLog.Stage($"=== 极清 {typeof(App).Assembly.GetName().Version} 启动 ===");
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            StartupLog.Stage("配置与规则加载（AppState.Init）");
            AppState.Init();

            StartupLog.Stage("隔离区到期清理");
            PurgeExpiredQuarantine();

            StartupLog.Stage("主窗口构造");
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
            _mainWindowShown = true;
            StartupLog.Stage("启动完成");
        }
        catch (Exception ex)
        {
            StartupFail("启动流程", ex);
        }
    }

    /// <summary>隔离区到期处理：超过保留期的批次在启动时真正删除，并留一条历史（规格第 7 页）。</summary>
    private static void PurgeExpiredQuarantine()
    {
        try
        {
            foreach (var batch in AppState.Quarantine.ExpiredBatches(AppState.Settings.RetentionDays))
            {
                var size = batch.TotalSize;
                AppState.Quarantine.Purge(batch);
                AppState.History.Append(new HistoryStore.Record
                {
                    Kind = "purge",
                    Summary = $"隔离批次 {batch.BatchId} 已到期删除（保留期 {AppState.Settings.RetentionDays} 天）",
                    Bytes = size,
                    BatchId = batch.BatchId
                });
            }
        }
        catch (Exception ex)
        {
            // 到期处理失败不阻断启动，下次启动重试；但要在日志里留据，不再静默吞掉
            StartupLog.LogException("隔离区到期清理失败（已跳过，下次启动重试）", ex);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var path = StartupLog.LogCrash(_mainWindowShown ? "运行期（UI 线程）" : "启动期（UI 线程）", e.Exception);
        ShowCrashBox(e.Exception, path);
        if (_mainWindowShown)
        {
            e.Handled = true; // 主窗口已在，保命继续跑
        }
        else
        {
            Shutdown(-1);
        }
    }

    private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        // 此事件无法阻止进程终止，只能尽力落盘
        if (e.ExceptionObject is Exception ex)
            StartupLog.LogCrash(e.IsTerminating ? "未处理异常（进程即将退出）" : "未处理异常", ex);
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        StartupLog.LogException("未观察的 Task 异常（已标记观察，不终止进程）", e.Exception);
        e.SetObserved();
    }

    private void StartupFail(string phase, Exception ex)
    {
        var path = StartupLog.LogCrash(phase, ex);
        ShowCrashBox(ex, path);
        Shutdown(-1);
    }

    private static void ShowCrashBox(Exception ex, string logPath)
    {
        try
        {
            MessageBox.Show(
                $"极清启动/运行出错了：\r\n{ex.GetType().Name}：{ex.Message}\r\n\r\n" +
                $"详细错误已记录到日志文件：\r\n{logPath}\r\n\r\n" +
                "把这个日志文件发给开发者，就能定位问题出在哪一步。",
                "极清 — 出错了",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch { /* 连错误框都弹不出来时，日志已落盘，静默退出 */ }
    }
}
