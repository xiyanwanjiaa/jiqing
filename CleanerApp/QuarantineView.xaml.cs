using System.Windows;
using System.Windows.Controls;
using CleanerEngine;

namespace CleanerApp;

public sealed class BatchRow
{
    public required QuarantineBatch Batch { get; init; }
    public string BatchId => Batch.BatchId;
    public string CreatedText => Batch.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string Source => Batch.Source;
    public int Count => Batch.Entries.Count(e => e.Status == "Quarantined");
    public string SizeText => Format.Bytes(Batch.TotalSize);
    public string ExpireText => Batch.ExpiresUtc(AppState.Settings.RetentionDays).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

public partial class QuarantineView : UserControl
{
    private List<QuarantineBatch> _batches = new();

    public QuarantineView()
    {
        InitializeComponent();
        Refresh();
    }

    public void Refresh()
    {
        _batches = AppState.Quarantine.ListBatches();
        BatchGrid.ItemsSource = _batches.Select(b => new BatchRow { Batch = b }).ToList();
        var total = AppState.Quarantine.TotalQuarantinedBytes();
        TopText.Text = $"隔离区总量 {Format.Bytes(total)} / 上限 {AppState.Settings.QuarantineCapGB:F0} GB · 位置 {AppState.Settings.QuarantineRoot} · 保留 {AppState.Settings.RetentionDays} 天" +
                       (total > AppState.Settings.QuarantineCapGB * 1024 * 1024 * 1024 ? " · 已超上限，建议提前删除最旧批次" : "");
        EntryList.Items.Clear();
    }

    private QuarantineBatch? SelectedBatch => (BatchGrid.SelectedItem as BatchRow)?.Batch;

    private void BatchGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        EntryList.Items.Clear();
        var b = SelectedBatch;
        if (b == null) return;
        foreach (var entry in b.Entries)
            EntryList.Items.Add($"[{entry.Status}] {entry.OriginalPath} · {Format.Bytes(entry.Size)} · {entry.RuleName}");
    }

    private void RestoreAll_Click(object sender, RoutedEventArgs e)
    {
        var b = SelectedBatch; if (b == null) return;
        var outcome = AppState.Quarantine.Restore(b);
        AppState.History.Append(new HistoryStore.Record { Kind = "restore", Summary = $"还原批次 {b.BatchId}：成功 {outcome.Restored}，冲突 {outcome.Conflicts}，失败 {outcome.Failed}", BatchId = b.BatchId, Details = outcome.Messages });
        MessageBox.Show($"还原完成：成功 {outcome.Restored} 个，冲突 {outcome.Conflicts} 个（原路径已存在、未覆盖），失败 {outcome.Failed} 个。", "隔离区");
        Refresh();
    }

    private void RestoreSelected_Click(object sender, RoutedEventArgs e)
    {
        var b = SelectedBatch; if (b == null) return;
        if (EntryList.SelectedIndex < 0) { MessageBox.Show("先在下面列表里选中一个文件。"); return; }
        var entry = b.Entries[EntryList.SelectedIndex];
        var outcome = AppState.Quarantine.Restore(b, new[] { entry.Id });
        MessageBox.Show($"还原结果：成功 {outcome.Restored}，冲突 {outcome.Conflicts}，失败 {outcome.Failed}。\n{string.Join("\n", outcome.Messages)}", "隔离区");
        Refresh();
    }

    private void Purge_Click(object sender, RoutedEventArgs e)
    {
        var b = SelectedBatch; if (b == null) return;
        var r = MessageBox.Show($"立即删除批次 {b.BatchId}（{Format.Bytes(b.TotalSize)}）？删除后不可恢复。", "确认删除", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (r != MessageBoxResult.OK) return;
        AppState.Quarantine.Purge(b);
        AppState.History.Append(new HistoryStore.Record { Kind = "purge", Summary = $"手动删除隔离批次 {b.BatchId}", BatchId = b.BatchId, Bytes = b.TotalSize });
        Refresh();
    }

    private void OpenDir_Click(object sender, RoutedEventArgs e) => CleanerService.OpenInExplorer(AppState.Settings.QuarantineRoot, false);
    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();
}
