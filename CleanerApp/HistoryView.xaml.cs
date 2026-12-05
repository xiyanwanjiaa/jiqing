using System.Windows;
using System.Windows.Controls;
using CleanerEngine;

namespace CleanerApp;

public sealed class HistoryRow
{
    public required HistoryStore.Record Record { get; init; }
    public string TimeText => Record.TimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string Kind => Record.Kind switch { "scan" => "扫描", "clean" => "清理", "clean-dryrun" => "模拟清理", "restore" => "还原", "purge" => "删隔离", "analyze" => "空间分析", _ => Record.Kind };
    public string Summary => Record.Summary;
    public string BatchId => Record.BatchId;
}

public partial class HistoryView : UserControl
{
    public HistoryView() { InitializeComponent(); Refresh(); }
    public void Refresh() => Grid.ItemsSource = AppState.History.ReadAll().Select(r => new HistoryRow { Record = r }).ToList();
    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();
    private void OpenLog_Click(object sender, RoutedEventArgs e) => CleanerService.OpenInExplorer(AppState.DataDir, false);
}
