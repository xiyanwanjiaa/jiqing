using System.Diagnostics;

namespace CleanerWeb;

/// <summary>
/// WebView2 运行时缺失时的人话引导窗：说明缺什么、为什么、去哪装，装完重开即可。
/// 不静默闪退、不甩技术黑话（技术细节收在最后一行小字）。
/// </summary>
public sealed class RuntimeGuideForm : Form
{
    public RuntimeGuideForm()
    {
        Text = "极清";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 380);
        BackColor = Color.FromArgb(0x0A, 0x16, 0x28);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        var title = new Label
        {
            Text = "还差一个系统组件就能用了",
            ForeColor = Color.FromArgb(0xE8, 0xF0, 0xFA),
            Font = new Font("Microsoft YaHei UI", 15, FontStyle.Bold),
            Location = new Point(32, 28),
            AutoSize = true
        };
        var body = new Label
        {
            Text = "极清 的界面需要微软的 WebView2 运行时，你的电脑上暂时没找到它。\n\n" +
                   "· Windows 11 自带这个组件，一般不会缺；\n" +
                   "· Windows 10 一般随 Microsoft Edge 一起装好，如果你精简过系统或卸载过 Edge，就可能缺它。\n\n" +
                   "点下面的按钮去微软官网下载（很小，装的时候不用关其它程序），装好后重新打开极清 就行。你的设置和极.后悔箱数据都不会受影响。",
            ForeColor = Color.FromArgb(0xC7, 0xD5, 0xEA),
            Font = new Font("Microsoft YaHei UI", 10),
            Location = new Point(32, 76),
            Size = new Size(496, 170)
        };
        var download = new Button
        {
            Text = "下载 WebView2 运行时",
            Location = new Point(32, 262),
            Size = new Size(200, 40),
            BackColor = Color.FromArgb(0x00, 0xD9, 0xC9),
            ForeColor = Color.FromArgb(0x0A, 0x16, 0x28),
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Microsoft YaHei UI", 10, FontStyle.Bold)
        };
        download.FlatAppearance.BorderSize = 0;
        download.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("https://go.microsoft.com/fwlink/p/?LinkId=2124703") { UseShellExecute = true }); }
            catch { }
        };
        var exit = new Button
        {
            Text = "退出",
            Location = new Point(248, 262),
            Size = new Size(96, 40),
            BackColor = Color.FromArgb(0x10, 0x20, 0x3A),
            ForeColor = Color.FromArgb(0xE8, 0xF0, 0xFA),
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Microsoft YaHei UI", 10)
        };
        exit.FlatAppearance.BorderColor = Color.FromArgb(0x2B, 0x4D, 0x75);
        exit.Click += (_, _) => Close();
        var note = new Label
        {
            Text = "另：本程序还需要 .NET 8 运行时；如果双击时系统弹出缺少 .NET 的提示，照提示去下载安装即可。",
            ForeColor = Color.FromArgb(0x8C, 0xA3, 0xC3),
            Font = new Font("Microsoft YaHei UI", 8.5f),
            Location = new Point(32, 322),
            Size = new Size(496, 40)
        };
        Controls.Add(title);
        Controls.Add(body);
        Controls.Add(download);
        Controls.Add(exit);
        Controls.Add(note);
    }
}
