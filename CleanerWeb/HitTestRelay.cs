namespace CleanerWeb;

/// <summary>
/// WebView2 子 HWND 的命中测试穿透子类：WebView2 覆盖整个客户区，WM_NCHITTEST 先落到
/// 它的子 HWND 链上，宿主窗体的 WndProc 根本收不到。这里在每个子 HWND 上把消息先看
/// 一眼，按 MainForm.HitTest 的判定与当前拖拽路径决定是否回 HTTRANSPARENT 穿透：
///
/// - 缩放边带（角/边代码）：两条路径都穿透——宿主 WndProc 返回原生缩放代码，
///   这是 v0.2.0.1 起的既有行为，未被报障，保持不动。
/// - 标题栏拖拽区（HTCAPTION）：仅降级路径（AppRegionDragEnabled=false，即
///   v0.2.0.1 的宿主 NCHITTEST 方案）穿透；官方 app-region 路径下**不穿透**，
///   消息照常进 WebView2，由运行时按前端 CSS app-region 自行处理拖动。
/// - 其余落点（含窗口按钮区）：不干预，消息照常进页面。
///
/// 沿革：v0.2.0.1 时本类对拖拽区也穿透、指望宿主回 HTCAPTION 走系统拖动，真机
/// 穿透挂满 4/4 仍拖不动——子窗口层级上这条链实机不成立，v0.2.0.2 起拖拽改走
/// WebView2 官方 app-region，本类只保留缩放穿透＋降级保底。
/// </summary>
internal sealed class HitTestRelay : NativeWindow
{
    private readonly MainForm _form;

    public HitTestRelay(MainForm form, IntPtr handle)
    {
        _form = form;
        AssignHandle(handle);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == MainForm.WM_NCHITTEST)
        {
            var screen = new Point(
                (short)(m.LParam.ToInt64() & 0xFFFF),
                (short)((m.LParam.ToInt64() >> 16) & 0xFFFF));
            int ht = _form.HitTest(_form.PointToClient(screen));
            // 官方路径下拖拽区不穿透：交给 WebView2 运行时按 app-region 处理。
            bool officialOwnsDrag = _form.AppRegionDragEnabled && ht == MainForm.HTCAPTION;
            if (ht != MainForm.HTCLIENT && !officialOwnsDrag)
            {
                m.Result = (IntPtr)MainForm.HTTRANSPARENT;
                return;
            }
        }
        base.WndProc(ref m);
    }
}
