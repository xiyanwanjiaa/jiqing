using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CleanerWeb;

/// <summary>
/// 无边框宿主窗：WinForms（体积最小、无 XAML 依赖面）+ WebView2 全幅承载前端。
/// 拖拽（v0.2.0.2 起双路径，主路径为 WebView2 官方机制）：
/// ① 官方 app-region：开启 CoreWebView2Settings.IsNonClientRegionSupportEnabled 后，
///    前端标题栏 CSS `-webkit-app-region: drag` 的区域被运行时当作窗口标题栏——拖动、
///    右键系统菜单、双击最大化/还原全由运行时＋系统完成，不经过宿主命中测试。这是微软
///    为无边框 WebView2 应用提供的正道。（任务书写的 EnvironmentOptions.
///    EnableNonClientRegionSupport 在 .NET SDK 1.0.4314.35 里不存在；同机制的 .NET
///    落点就是 Settings.IsNonClientRegionSupportEnabled，无需升 SDK。）
/// ② 降级（运行时过老、设置开关抛异常时自动回落，日志注明）：v0.2.0.1 的宿主
///    WM_NCHITTEST 方案——窗体 WndProc 对标题栏拖拽区返回 HTCAPTION、HitTestRelay 对
///    WebView2 子 HWND 链回 HTTRANSPARENT 穿透；拖拽区矩形由前端经桥接
///    window.setDragRect 上报。v0.2.0.1 真机证伪过这条链（穿透挂满 4/4 仍拖不动），
///    只作保底，不再作主路径。
/// 缩放：两条路径共用宿主 NCHITTEST 的边缘判定——HitTestRelay 仅对缩放边带（角/边
/// 代码）在两条路径下都回 HTTRANSPARENT，宿主 WndProc 返回 HTLEFT/HTTOP 等原生缩放
/// 代码；官方路径下拖拽区（HTCAPTION）不穿透，交给运行时。
/// 更旧的方案（JS mousedown → 桥接 → ReleaseCapture+SendMessage 伪造标题栏按下，
/// v0.2.0）已废弃：物理按下被 WebView2 子窗口消费、从未进入本窗体的输入流，伪造的
/// WM_NCLBUTTONDOWN 拿不到属于本窗体的输入，移动循环进入即退出（v0.2.0 真机实证）。
/// 圆角：Win11 走 DWM 圆角属性，Win10 用 Region 回落；阴影走 DwmExtendFrameIntoClientArea。
/// 前端资源全部内嵌，经 https://app.local/* 提供；字体走 https://fonts.local/* 映射 exe 旁
/// fonts 文件夹（大体积字体不进 exe，缺失时前端回落字体栈）。导航只许这两个源。
/// </summary>
public sealed class MainForm : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly Bridge _bridge;
    private FormWindowState _lastState;
    private bool _stageLogged;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly bool IsWin11 = Environment.OSVersion.Version.Build >= 22000;

    public MainForm()
    {
        _bridge = new Bridge(this);
        Text = "极清";
        FormBorderStyle = FormBorderStyle.None;
        MinimumSize = new Size(920, 580);
        SetThemeDark(WebState.ResolvedDark());
        // 跟随系统（v0.2.4）：订阅系统外观变更——用户在 Windows 设置里切深/浅时
        // UserPreferenceChanged（General 类）会触发，重读注册表、变了才推前端
        // theme.system 事件，前端在「跟随系统」模式下即时重应用。PostToWeb 自带
        // 线程封送，这里在系统事件线程上调用安全。订阅失败不许拖死启动。
        _lastSystemDark = WebState.SystemDark();
        try { Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged; }
        catch { }
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        Controls.Add(_web);
        RestoreGeometry();
        _lastState = WindowState;
        Shown += async (_, _) => await InitWebAsync();
        SizeChanged += (_, _) =>
        {
            ApplyCorners();
            UpdateWebInset();
            if (WindowState != _lastState)
            {
                _lastState = WindowState;
                PostToWeb(new { @event = "window.state", data = new { isMaximized = WindowState == FormWindowState.Maximized } });
            }
        };
        DpiChanged += (_, _) => UpdateWebInset();
        FormClosing += (_, _) => SaveGeometry();
    }

    // ---------------- 窗口几何：缩放边带 / 尺寸位置记忆（v0.2.0.4） ----------------
    //
    // 缩放为什么改：v0.2.0.1/0.2.0.2 的边缘缩放靠 HitTestRelay 把 WebView2 子 HWND 的
    // WM_NCHITTEST 回 HTTRANSPARENT「穿透」给宿主——这条链已被真机证明不成立（拖拽
    // 同病，穿透挂满 4/4 仍无反应），用户实报「窗口没办法手动改大」正是缩放同病。
    // 本版换成构造上可证的方案：WebView2 不再铺满客户区，四周留一条宿主自有边带
    // （Form.Padding），边带像素上**没有任何子窗口**，鼠标在边带上时 WM_NCHITTEST
    // 由系统直接投递给本窗体（普通 Win32 命中规则，不经任何子类化/穿透），WndProc
    // 返回 HTLEFT/HTTOP 等原生代码，缩放由系统完成。边带内侧（页面里靠近边缘的几像素）
    // 仍由既有 HitTestRelay 兜底，但缩放不再依赖它。
    // 边带颜色＝窗体 BackColor，随主题同步（window.setTheme），视觉上就是一圈细窗框。

    /// <summary>缩放边带宽度（设备像素，随 DPI 缩放，下限 6）。</summary>
    private int ResizeBand => Math.Max(6, (int)Math.Round(6 * (DeviceDpi / 96.0)));

    private void UpdateWebInset()
    {
        var want = WindowState == FormWindowState.Maximized ? Padding.Empty : new Padding(ResizeBand);
        if (Padding != want) Padding = want;
    }

    /// <summary>主题底色：边带与 WebView2 加载前的底色都用它，前端切换主题时经桥接同步。</summary>
    public void SetThemeDark(bool dark)
        => BackColor = dark ? Color.FromArgb(0x0A, 0x16, 0x28) : Color.FromArgb(0xF2, 0xF5, 0xF9);

    /// <summary>多主题版（v0.2.4）：前端把当前配色的 --bg 原色（#RRGGBB）一并传来，
    /// 边带直接用它——宿主不需要认识每套配色的色值，新增配色零宿主改动。
    /// bg 缺失/格式不对时回落藏青深/浅的老口径（SetThemeDark）。</summary>
    public void SetTheme(bool dark, string bg)
    {
        if (!string.IsNullOrWhiteSpace(bg) && bg.TrimStart().StartsWith("#"))
        {
            try { BackColor = ColorTranslator.FromHtml(bg.Trim()); return; }
            catch { }
        }
        SetThemeDark(dark);
    }

    private bool _lastSystemDark;

    private void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category != Microsoft.Win32.UserPreferenceCategory.General) return;
        var now = WebState.SystemDark();
        if (now == _lastSystemDark) return;
        _lastSystemDark = now;
        PostToWeb(new { @event = "theme.system", data = new { systemDark = now } });
    }

    /// <summary>启动时恢复上次窗口位置/大小；没存过或存的位置已不在任何屏幕上时用默认。</summary>
    private void RestoreGeometry()
    {
        var s = WebState.Settings;
        if (s.WindowWidth >= MinimumSize.Width && s.WindowHeight >= MinimumSize.Height)
        {
            var rect = new Rectangle(s.WindowX, s.WindowY, s.WindowWidth, s.WindowHeight);
            // 至少留 120×80 像素落在某个屏幕工作区内才认（换显示器/拔副屏后不至于飞出屏幕）
            bool visible = false;
            foreach (var scr in Screen.AllScreens)
            {
                var inter = Rectangle.Intersect(scr.WorkingArea, rect);
                if (inter.Width >= 120 && inter.Height >= 80) { visible = true; break; }
            }
            if (visible)
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = rect;
                if (s.WindowMaximized) WindowState = FormWindowState.Maximized;
                UpdateWebInset();
                return;
            }
        }
        // 默认尺寸：主屏工作区的约六成（4K 大屏不再是小窗，1080p 也不会溢出），居中
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1600, 900);
        int w = Math.Clamp((int)(wa.Width * 0.62), MinimumSize.Width, 1600);
        int h = Math.Clamp((int)(wa.Height * 0.68), MinimumSize.Height, 1000);
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - h) / 2, w, h);
        UpdateWebInset();
    }

    /// <summary>关闭时记住窗口位置/大小（最大化时记还原尺寸＋最大化标志）。存盘失败绝不拦关闭。</summary>
    private void SaveGeometry()
    {
        try
        {
            var s = WebState.Settings;
            var b = WindowState == FormWindowState.Maximized ? RestoreBounds : Bounds;
            s.WindowWidth = b.Width; s.WindowHeight = b.Height;
            s.WindowX = b.X; s.WindowY = b.Y;
            s.WindowMaximized = WindowState == FormWindowState.Maximized;
            WebState.SaveSettings();
        }
        catch { }
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style |= 0x00020000 /* WS_MINIMIZEBOX */ | 0x00010000 /* WS_MAXIMIZEBOX */;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyDwm();
    }

    // ---------------- WebView2 初始化 ----------------

    private async Task InitWebAsync()
    {
        try
        {
            var userData = Path.Combine(WebState.DataDir, "webview2");
            Directory.CreateDirectory(userData);
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            var settings = core.Settings;
            settings.AreDefaultContextMenusEnabled = false;    // 右键菜单由前端自绘（分析页）/全局禁用
            settings.AreBrowserAcceleratorKeysEnabled = false; // F5/Ctrl+R 等浏览器快捷键不生效
            settings.IsZoomControlEnabled = false;
            settings.IsStatusBarEnabled = false;
            // 窗口拖拽主路径：WebView2 官方 NonClientRegionSupport（app-region CSS）。
            // 该开关在导航后才生效，故必须在首次 Navigate 之前设置。运行时过老不支持
            // 底层 ICoreWebView2Settings 新接口时，setter 会抛 InvalidCast/COM 异常——
            // 捕获后降级到 v0.2.0.1 的宿主 NCHITTEST 路径，绝不因此启动失败。
            try
            {
                settings.IsNonClientRegionSupportEnabled = true;
                AppRegionDragEnabled = true;
                StartupLog.Stage($"窗口拖拽路径：官方 app-region（NonClientRegionSupport 已开启，运行时 {core.Environment.BrowserVersionString}）");
            }
            catch (Exception ex)
            {
                AppRegionDragEnabled = false;
                StartupLog.Stage($"窗口拖拽路径：降级宿主 NCHITTEST（官方 app-region 开启失败：{ex.GetType().Name}）");
                StartupLog.LogException("NonClientRegionSupport 开启失败，已降级", ex);
            }
#if DEBUG
            settings.AreDevToolsEnabled = true;
#else
            settings.AreDevToolsEnabled = false;
#endif
            core.AddWebResourceRequestedFilter("https://app.local/*", CoreWebView2WebResourceContext.All);
            core.AddWebResourceRequestedFilter("https://fonts.local/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.NavigationStarting += (_, e) =>
            {
                if (!e.Uri.StartsWith("https://app.local/", StringComparison.OrdinalIgnoreCase) &&
                    !e.Uri.StartsWith("https://fonts.local/", StringComparison.OrdinalIgnoreCase))
                    e.Cancel = true; // 导航只许本地源，任何外链一律拦下
            };
            core.NewWindowRequested += (_, e) => e.Handled = true;
            AttachHitTestRelays();
            core.WebMessageReceived += (_, e) => _ = _bridge.HandleAsync(ReadWebMessage(e));
            core.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess && !_stageLogged)
                {
                    _stageLogged = true;
                    StartupLog.Stage("启动完成（前端已加载）");
                }
            };
            core.Navigate("https://app.local/index.html");
        }
        catch (Exception ex)
        {
            StartupLog.LogException("WebView2 初始化", ex);
            ShowRuntimeFallback(ex);
        }
    }

    /// <summary>
    /// 取前端 postMessage 的原文。前端 bridge.js 发的是「字符串」消息（JSON.stringify 的
    /// 结果），按 SDK 文档这种消息要用 TryGetWebMessageAsString 取原文；WebMessageAsJson
    /// 面向「JS 对象」消息，对字符串会再 JSON 编码一层（双层编码），解析出来根节点是
    /// String 而非 Object——v0.2.0 起宿主误用它，导致每条桥接请求都解不出 id/method、
    /// 回复发往不存在的 0 号，前端 app.init 的 Promise 永不落定、首页整体空白（v0.2.0.3
    /// 根因修复）。这里以字符串 API 为主取，遇到对象消息（抛 ArgumentException）回落
    /// WebMessageAsJson；Bridge.HandleAsync 另有解包兜底，两边谁单独出问题都不再全灭。
    /// </summary>
    private static string ReadWebMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        try { return e.TryGetWebMessageAsString(); }
        catch (ArgumentException) { return e.WebMessageAsJson; }
    }

    /// <summary>WebView2 初始化失败时的人话兜底面板（不许静默闪退）。</summary>
    private void ShowRuntimeFallback(Exception ex)
    {
        StartupLog.LogException("WebView2 初始化失败（已显示运行时兜底面板）", ex);
        _web.Visible = false;
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(0x0A, 0x16, 0x28) };
        var label = new Label
        {
            Dock = DockStyle.Top,
            Height = 260,
            ForeColor = Color.FromArgb(0xE8, 0xF0, 0xFA),
            Font = new Font("Microsoft YaHei UI", 11),
            Padding = new Padding(36),
            Text = "极清 的界面没能启动起来。\r\n\r\n" +
                   "多半是这台电脑缺了微软的 WebView2 运行时（Windows 11 自带；Windows 10 一般随 Microsoft Edge 一起装好）。\r\n" +
                   "点下面的按钮去微软官网下载安装，装好后重新打开极清 就行。\r\n\r\n" +
                   "（技术细节已记入诊断日志，开发者看日志即可定位。）"
        };
        var download = new Button
        {
            Text = "下载 WebView2 运行时", AutoSize = true, Location = new Point(36, 280),
            BackColor = Color.FromArgb(0x00, 0xD9, 0xC9), ForeColor = Color.FromArgb(0x0A, 0x16, 0x28),
            FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei UI", 10)
        };
        download.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("https://go.microsoft.com/fwlink/p/?LinkId=2124703") { UseShellExecute = true }); }
            catch { }
        };
        var exit = new Button
        {
            Text = "退出", AutoSize = true, Location = new Point(250, 280),
            BackColor = Color.FromArgb(0x10, 0x20, 0x3A), ForeColor = Color.FromArgb(0xE8, 0xF0, 0xFA),
            FlatStyle = FlatStyle.Flat, Font = new Font("Microsoft YaHei UI", 10)
        };
        exit.Click += (_, _) => Close();
        panel.Controls.Add(label);
        panel.Controls.Add(download);
        panel.Controls.Add(exit);
        Controls.Add(panel);
        panel.BringToFront();
    }

    // ---------------- 资源服务 ----------------

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var env = _web.CoreWebView2.Environment;
        var uri = e.Request.Uri;
        try
        {
            if (uri.StartsWith("https://app.local/", StringComparison.OrdinalIgnoreCase))
            {
                var rel = Uri.UnescapeDataString(uri["https://app.local/".Length..]).Split('?')[0];
                if (rel.Length == 0) rel = "index.html";
                var stream = typeof(MainForm).Assembly.GetManifestResourceStream("CleanerWeb.wwwroot." + rel.Replace('/', '.'));
                if (stream == null) { e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", ""); return; }
                // 禁缓存（v0.2.0.4）：WebView2 用户数据目录跨版本持久存在，不给 no-store
                // 时升级后可能继续跑旧版缓存的前端 JS/CSS，出现「exe 是新的、界面是旧的」
                e.Response = env.CreateWebResourceResponse(stream, 200, "OK", $"Content-Type: {MimeOf(rel)}\r\nCache-Control: no-store");
                return;
            }
            if (uri.StartsWith("https://fonts.local/", StringComparison.OrdinalIgnoreCase))
            {
                var file = Path.GetFileName(Uri.UnescapeDataString(uri["https://fonts.local/".Length..]).Split('?')[0]);
                var full = Path.Combine(AppContext.BaseDirectory, "fonts", file);
                if (file.Length == 0 || !File.Exists(full)) { e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", ""); return; }
                var fs = File.OpenRead(full);
                e.Response = env.CreateWebResourceResponse(fs, 200, "OK",
                    "Content-Type: font/ttf\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: no-store");
                return;
            }
            e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", "");
        }
        catch (Exception ex)
        {
            StartupLog.LogException("资源服务", ex);
            try { e.Response = env.CreateWebResourceResponse(null, 500, "Error", ""); } catch { }
        }
    }

    private static string MimeOf(string rel) => Path.GetExtension(rel).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".ico" => "image/x-icon",
        ".json" => "application/json; charset=utf-8",
        _ => "application/octet-stream"
    };

    // ---------------- 桥接回推 ----------------

    public void PostToWeb(object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOpts);
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => PostCore(json))); } catch { }
        }
        else PostCore(json);
    }

    private void PostCore(string json)
    {
        try { _web.CoreWebView2?.PostWebMessageAsJson(json); } catch { }
    }

    // ---------------- 窗口行为：原生命中测试（拖拽/缩放） ----------------

    internal const int WM_NCHITTEST = 0x0084;
    internal const int HTCLIENT = 1;
    internal const int HTCAPTION = 2;
    internal const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13,
        HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
    internal const int HTTRANSPARENT = -1;

    /// <summary>
    /// 拖拽路径标志（v0.2.0.2）：true＝官方 app-region 生效中（标题栏拖动由 WebView2
    /// 运行时处理，HitTestRelay 不穿透 HTCAPTION）；false＝降级 v0.2.0.1 宿主命中测试。
    /// InitWebAsync 里设置开关成功/失败后落定，启动日志有对应阶段行可核对。
    /// </summary>
    internal bool AppRegionDragEnabled { get; private set; }

    // 前端上报的拖拽区（CSS px，相对 viewport）：标题栏矩形 + 窗口按钮区左界 X。
    // 仅降级路径（AppRegionDragEnabled=false）的 HitTest 消费；官方路径下前端照常
    // 上报、宿主照常存着，不参与判定。未上报时用兜底值（标题栏高 38、三枚 46 宽
    // 按钮），保证降级时上报丢失也能拖。
    private double _dragCssY, _dragCssH = 38, _dragBtnCssX = double.MaxValue;
    private readonly List<HitTestRelay> _hitTestRelays = new();

    /// <summary>桥接 window.setDragRect：前端在加载/尺寸变化时上报标题栏几何（CSS px），供降级路径命中测试用。</summary>
    public void SetDragRect(double y, double h, double btnX)
    {
        if (h > 0) { _dragCssY = y; _dragCssH = h; }
        if (btnX > 0) _dragBtnCssX = btnX;
    }

    private double DpiScale => DeviceDpi / 96.0;

    /// <summary>
    /// 客户区坐标 → 命中代码。判定顺序与旧前端 .rz 几何一致（边 5px、角 9px，按 DPI 缩放）：
    /// 角 > 边 > 标题栏拖拽区（扣除右侧按钮区）> HTCLIENT。最大化时一律 HTCLIENT
    /// （页面照常收事件，双击还原走前端 toggleMax，与旧行为一致）。
    /// </summary>
    internal int HitTest(Point p)
    {
        if (WindowState == FormWindowState.Maximized) return HTCLIENT;
        var size = ClientSize;
        if (p.X < 0 || p.Y < 0 || p.X >= size.Width || p.Y >= size.Height) return HTCLIENT;
        double s = DpiScale;
        int edge = Math.Max(4, (int)Math.Round(5 * s));
        int corner = Math.Max(edge, (int)Math.Round(9 * s));
        if (p.Y < edge)
        {
            if (p.X < corner) return HTTOPLEFT;
            if (p.X >= size.Width - corner) return HTTOPRIGHT;
            return HTTOP;
        }
        if (p.Y >= size.Height - edge)
        {
            if (p.X < corner) return HTBOTTOMLEFT;
            if (p.X >= size.Width - corner) return HTBOTTOMRIGHT;
            return HTBOTTOM;
        }
        if (p.X < edge) return HTLEFT;
        if (p.X >= size.Width - edge) return HTRIGHT;
        // 拖拽区矩形是前端按 WebView 视口（CSS px）上报的：视口原点被缩放边带内移了
        // Padding 个设备像素，换算时把偏移加上（v0.2.0.4 边带引入后必须对齐）
        int dragTop = Padding.Top + (int)Math.Round(_dragCssY * s);
        int dragBottom = Padding.Top + (int)Math.Round((_dragCssY + _dragCssH) * s);
        int btnLeft = _dragBtnCssX == double.MaxValue
            ? size.Width - (int)Math.Round(138 * s)
            : Padding.Left + (int)Math.Round(_dragBtnCssX * s);
        if (p.Y >= dragTop && p.Y < dragBottom && p.X < btnLeft) return HTCAPTION;
        return HTCLIENT;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_NCHITTEST)
        {
            var screen = new Point(
                (short)(m.LParam.ToInt64() & 0xFFFF),
                (short)((m.LParam.ToInt64() >> 16) & 0xFFFF));
            int ht = HitTest(PointToClient(screen));
            if (ht != HTCLIENT) { m.Result = (IntPtr)ht; return; }
        }
        base.WndProc(ref m);
    }

    /// <summary>
    /// 给 WebView2 控件及其全部子 HWND 挂命中穿透（两条拖拽路径都挂，职责不同）：
    /// 缩放边带在两条路径下都靠它回 HTTRANSPARENT 穿透到本窗体给原生缩放代码；
    /// 拖拽区仅降级路径靠它穿透，官方路径下不穿透（见 HitTestRelay）。
    /// 须在 EnsureCoreWebView2Async 之后调用（控制器子 HWND 那时已建好）。
    /// </summary>
    private void AttachHitTestRelays()
    {
        try
        {
            var handles = new List<IntPtr>();
            if (_web.IsHandleCreated) handles.Add(_web.Handle);
            EnumChildWindows(_web.Handle, (h, _) => { handles.Add(h); return true; }, IntPtr.Zero);
            int attached = 0;
            foreach (var h in handles)
            {
                if (_hitTestRelays.Any(r => r.Handle == h)) { attached++; continue; }
                try { _hitTestRelays.Add(new HitTestRelay(this, h)); attached++; }
                catch { /* 个别子 HWND 挂不上不阻断启动，下方计数会如实记录 */ }
            }
            StartupLog.Stage($"命中测试穿透已挂接（{attached}/{handles.Count} 个 HWND）");
        }
        catch (Exception ex) { StartupLog.LogException("命中测试穿透挂接", ex); }
    }

    private delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

    // ---------------- 圆角与阴影 ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int cx, int cy);

    private void ApplyDwm()
    {
        try
        {
            var margins = new MARGINS { Left = 1, Right = 1, Top = 1, Bottom = 1 };
            DwmExtendFrameIntoClientArea(Handle, ref margins); // 1px 帧扩展换 DWM 阴影
            if (IsWin11)
            {
                int round = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));
            }
            ApplyCorners();
        }
        catch { }
    }

    private void ApplyCorners()
    {
        if (IsWin11) return;
        try
        {
            if (WindowState == FormWindowState.Maximized || Width <= 0 || Height <= 0) { Region = null; return; }
            Region = Region.FromHrgn(CreateRoundRectRgn(0, 0, Width + 1, Height + 1, 16, 16));
        }
        catch { }
    }
}
