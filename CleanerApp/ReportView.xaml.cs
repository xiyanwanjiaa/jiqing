using System.Windows;
using System.Windows.Controls;

namespace CleanerApp;

public partial class ReportView : UserControl
{
    public ReportView()
    {
        InitializeComponent();
        var r = AppState.LastReport;
        if (r == null) { SummaryText.Text = "暂无报告。"; return; }
        SummaryText.Text = r.DryRun
            ? $"模拟运行完成：共 {r.ProcessedFiles} 个文件本应被移入隔离区（实际未动任何文件）。"
            : $"实际释放空间（清理前后可用空间差）：{Format.Bytes(r.MeasuredFreedBytes ?? 0)}";
        var lines = new List<string>
        {
            $"处理文件 {r.ProcessedFiles} 个，跳过 {r.SkippedFiles} 个。",
            $"预计可释放（文件字节口径）：{Format.Bytes(r.EstimatedBytes)}。隔离区位于系统盘时，空间在隔离到期删除后才真正释放，两个数字不一致以实测差为准。",
        };
        if (!string.IsNullOrEmpty(r.BatchId)) lines.Add($"隔离批次：{r.BatchId}（保留 {AppState.Settings.RetentionDays} 天，可在隔离区还原）");
        foreach (var n in r.Notes) lines.Add(n);
        DetailSummary.Text = string.Join("\n", lines);
        foreach (var f in r.Failures) FailureList.Items.Add(f);
        EmptyFailures.Visibility = r.Failures.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void GoQuarantine_Click(object sender, RoutedEventArgs e) => (Window.GetWindow(this) as MainWindow)?.Navigate(new QuarantineView());
    private void GoHome_Click(object sender, RoutedEventArgs e) => (Window.GetWindow(this) as MainWindow)?.Navigate(new HomeView());
}
