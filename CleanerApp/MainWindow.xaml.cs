using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace CleanerApp;

public partial class MainWindow : Window
{
    private readonly HomeView _home = new();
    private readonly AnalysisView _analysis = new();
    private readonly QuarantineView _quarantine = new();
    private readonly HistoryView _history = new();
    private readonly SettingsView _settings = new();

    public MainWindow()
    {
        InitializeComponent();
        var elevated = CleanerService.IsElevated();
        ElevationText.Text = elevated ? "当前权限：管理员" : "当前权限：普通用户（需管理员的项目会逐项标明）";
        ElevateButton.Visibility = elevated ? Visibility.Collapsed : Visibility.Visible;
        Navigate(_home);
    }

    public void Navigate(UserControl view) => ContentHost.Content = view;

    /// <summary>首页即扫描结果（v0.1.4 合并）：刷新首页卡片并切过去。</summary>
    public void ShowHome()
    {
        _home.Refresh();
        Navigate(_home);
    }

    public void ShowAnalysis() => Navigate(_analysis);

    public void ShowReport()
    {
        Navigate(new ReportView());
    }

    private void Nav_Home(object sender, RoutedEventArgs e) { _home.Refresh(); Navigate(_home); }
    private void Nav_Analysis(object sender, RoutedEventArgs e) => Navigate(_analysis);
    private void Nav_Quarantine(object sender, RoutedEventArgs e) { _quarantine.Refresh(); Navigate(_quarantine); }
    private void Nav_History(object sender, RoutedEventArgs e) { _history.Refresh(); Navigate(_history); }
    private void Nav_Settings(object sender, RoutedEventArgs e) => Navigate(_settings);

    private void Elevate_Click(object sender, RoutedEventArgs e)
    {
        try { CleanerService.RelaunchAsAdmin(); Close(); }
        catch (Exception ex) { MessageBox.Show($"提权失败：{ex.Message}", "极清"); }
    }

    // ---------- 无边框窗口行为（纯呈现层：拖拽 / 缩放 / 最大化贴边 / 圆角裁剪） ----------

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource src)
            src.AddHook(WndProc);
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 点在窗口按钮上时不拖拽（按钮自己处理 Click）
        if (e.OriginalSource is DependencyObject src && FindAncestor<Button>(src) != null) return;
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T hit) return hit;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Max_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        // 最大化时去掉阴影留位与圆角，贴满屏幕；还原时恢复
        bool max = WindowState == WindowState.Maximized;
        RootBorder.Margin = max ? new Thickness(0) : new Thickness(10);
        RootBorder.CornerRadius = max ? new CornerRadius(0) : new CornerRadius(10);
        UpdateRootClip();
    }

    private void RootBorder_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateRootClip();

    /// <summary>把根边框（含全部子内容）裁进圆角矩形，免得内容方角戳出圆角。</summary>
    private void UpdateRootClip()
    {
        double w = RootBorder.ActualWidth, h = RootBorder.ActualHeight;
        if (w <= 0 || h <= 0) return;
        double r = WindowState == WindowState.Maximized ? 0 : 9;
        RootBorder.Clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
    }

    // 边缘缩放命中：无边框 + AllowsTransparency 没有系统缩放边，靠 WM_NCHITTEST 自己报
    private const int WM_NCHITTEST = 0x0084;
    private const int HTCLIENT = 1, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13,
        HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;

    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out WinPoint pt);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_NCHITTEST || WindowState == WindowState.Maximized)
            return IntPtr.Zero;
        if (!GetCursorPos(out var cur)) return IntPtr.Zero;
        var pos = PointFromScreen(new Point(cur.X, cur.Y)); // 窗口内 DIP 坐标
        double grip = 8, m = RootBorder.Margin.Left;         // 阴影留位也算可抓区
        double w = ActualWidth, h = ActualHeight;
        // 标题栏按钮条（右侧 132px × 标题栏高）永远归客户区，保证按钮可点
        if (pos.X > w - m - 132 && pos.Y < m + 36)
            return IntPtr.Zero;
        bool left = pos.X < m + grip, right = pos.X > w - m - grip;
        bool top = pos.Y < m + grip, bottom = pos.Y > h - m - grip;
        int hit = (top, bottom, left, right) switch
        {
            (true, _, true, _) => HTTOPLEFT,
            (true, _, _, true) => HTTOPRIGHT,
            (_, true, true, _) => HTBOTTOMLEFT,
            (_, true, _, true) => HTBOTTOMRIGHT,
            (true, _, _, _) => HTTOP,
            (_, true, _, _) => HTBOTTOM,
            (_, _, true, _) => HTLEFT,
            (_, _, _, true) => HTRIGHT,
            _ => HTCLIENT
        };
        if (hit == HTCLIENT) return IntPtr.Zero;
        handled = true;
        return new IntPtr(hit);
    }
}
