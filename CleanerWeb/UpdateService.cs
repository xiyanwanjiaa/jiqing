using System.Net.Http;
using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// 轻量更新提醒（v0.3.8.2，用户定版口径）：每次启动异步查一次 GitHub latest，
/// 只查、只提醒——不自动下载、不自动安装、不弹窗、不常驻后台、不定时轮询。
/// 任何失败（没网/超时/被墙/返回怪数据）一律静默：只在诊断日志留一行，
/// 界面当没这回事，绝不报错、绝不阻塞启动。网络等待全程在后台线程，
/// 绝不上 UI 线程（Z 盘探活的教训：任何等待都不许堵界面）。
/// 纯比较逻辑在引擎 UpdateCheck，这里只管取数与状态缓存。
/// 取数口径（v0.3.8.5 改）：原先走 GitHub API 子域名的 releases/latest 接口，
/// 在用户机器上被未登录限额/风控返回 403（真机日志实证：两次启动均失败），
/// 改走 github.com 网页域名的 releases.atom 发布 feed——同为官方域名、
/// 不吃 API 限额，feed 第一条 entry 即最新发布。
/// </summary>
public static class UpdateService
{
    private const string ReleasesAtom = "https://github.com/xiyanwanjiaa/jiqing/releases.atom";

    private static readonly object Lock = new();
    private static int _started;
    private static string? _latestTag;

    /// <summary>检查完成（拿到一个可信的线上版本）时触发；Bridge 订阅后推 update.changed 给前端。</summary>
    public static event Action? Changed;

    /// <summary>启动检查：每次进程最多查一次，重复调用直接返回。</summary>
    public static void StartCheck()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        _ = Task.Run(CheckAsync);
    }

    private static async Task CheckAsync()
    {
        try
        {
            // 整体超时约 5 秒（连接+响应+读完都算在内）
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var req = new HttpRequestMessage(HttpMethod.Get, ReleasesAtom);
            req.Headers.UserAgent.ParseAdd($"Jiqing/{Program.AppVersion}");
            req.Headers.Accept.ParseAdd("application/atom+xml");
            using var resp = await http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                StartupLog.Note($"[更新检查] GitHub 返回 {(int)resp.StatusCode}，本轮不提示。");
                return;
            }
            var atom = await resp.Content.ReadAsStringAsync();
            var tag = UpdateCheck.ExtractLatestTag(atom);
            if (tag == null)
            {
                StartupLog.Note("[更新检查] 响应里没认出版本号，本轮不提示。");
                return;
            }
            lock (Lock) _latestTag = tag;
            StartupLog.Note($"[更新检查] 线上最新 {tag}，本机 {Program.AppVersion}，{(UpdateCheck.IsNewer(tag, Program.AppVersion) ? "有新版" : "已是最新")}。");
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            // 没网/超时/被墙都走这里：静默，只在日志留一行
            StartupLog.Note($"[更新检查] 没查成（{ex.GetType().Name}），本轮不提示。");
        }
    }

    /// <summary>当前状态快照（app.init 与 update.changed 共用同一份缓存，不额外发请求）：
    /// 还没查完或没查到时 hasUpdate=false；dismissed 表示这个版本用户已关掉过提示。</summary>
    public static object Snapshot()
    {
        string? tag;
        lock (Lock) tag = _latestTag;
        bool has = tag != null && UpdateCheck.IsNewer(tag, Program.AppVersion);
        bool dismissed = has && !UpdateCheck.ShouldPrompt(tag, Program.AppVersion, WebState.Settings.DismissedUpdateTag);
        return new
        {
            hasUpdate = has,
            latestTag = tag ?? "",
            current = Program.AppVersion,
            dismissed
        };
    }

    /// <summary>用户关掉某版本的提示：把 tag 记进设置落盘，同一版本不再重复提示；
    /// 出现更新的版本（比关掉的那个还新）才会再提示。tag 不合法就当没关，绝不写脏值。</summary>
    public static object Dismiss(string tag)
    {
        if (UpdateCheck.ParseVersion(tag) != null)
        {
            WebState.Settings.DismissedUpdateTag = tag;
            WebState.SaveSettings();
        }
        return Snapshot();
    }
}
