using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CleanerLauncher
{
    /// <summary>
    /// 极清启动器：查 .NET 8 桌面运行时 → 在就拉起同目录极清.exe；
    /// 不在就中文提示＋一键去微软官网下载页。只干这一件事，不联网、
    /// 不写任何文件。
    /// </summary>
    internal static class Program
    {
        private const string DownloadUrl = "https://dotnet.microsoft.com/zh-cn/download/dotnet/8.0";

        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (HasDesktopRuntime8())
            {
                LaunchMain(args);
                return;
            }
            ShowMissingRuntime();
        }

        /// <summary>查 .NET 8 桌面运行时（x64）：注册表已装版本表优先，
        /// 文件目录兜底——任一命中就算在。</summary>
        private static bool HasDesktopRuntime8()
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App"))
                {
                    if (key != null && key.GetSubKeyNames().Any(n => n.StartsWith("8.", StringComparison.Ordinal)))
                        return true;
                }
            }
            catch { }
            try
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "dotnet", "shared", "Microsoft.WindowsDesktop.App");
                if (Directory.Exists(dir) &&
                    Directory.GetDirectories(dir).Any(d => Path.GetFileName(d).StartsWith("8.", StringComparison.Ordinal)))
                    return true;
            }
            catch { }
            return false;
        }

        private static void LaunchMain(string[] args)
        {
            var dir = AppDomain.CurrentDomain.BaseDirectory;
            var exe = Path.Combine(dir, "极清.exe");
            if (!File.Exists(exe))
            {
                MessageBox.Show("没找到极清.exe。\n\n请把「极清启动器」和「极清.exe」放在同一个文件夹里，再双击启动器。",
                    "极清启动器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = string.Join(" ", args.Select(a => a.Contains(" ") ? "\"" + a + "\"" : a)),
                    WorkingDirectory = dir,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show("启动极清失败：" + ex.Message, "极清启动器",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static void ShowMissingRuntime()
        {
            var form = new Form
            {
                Text = "极清启动器",
                ClientSize = new Size(460, 218),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                StartPosition = FormStartPosition.CenterScreen,
                Font = new Font("Microsoft YaHei UI", 10f)
            };
            var label = new Label
            {
                Location = new Point(22, 18),
                Size = new Size(416, 108),
                Text = "这台电脑还没装 .NET 8 桌面运行时，极清暂时打不开。\n\n" +
                       "点下面的按钮去微软官网下载（装的是「.NET 桌面运行时 8」x64 版），" +
                       "装好之后重新双击本启动器就行。只需要装这一次。"
            };
            var btnGo = new Button
            {
                Location = new Point(22, 140),
                Size = new Size(240, 42),
                Text = "去微软官网下载运行时"
            };
            btnGo.Click += (s, e) =>
            {
                try { Process.Start(new ProcessStartInfo { FileName = DownloadUrl, UseShellExecute = true }); }
                catch { }
            };
            var btnClose = new Button
            {
                Location = new Point(298, 140),
                Size = new Size(140, 42),
                Text = "关闭"
            };
            btnClose.Click += (s, e) => form.Close();
            form.Controls.Add(label);
            form.Controls.Add(btnGo);
            form.Controls.Add(btnClose);
            Application.Run(form);
        }
    }
}
