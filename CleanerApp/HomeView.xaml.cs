using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Path = System.IO.Path;
using CleanerEngine;

namespace CleanerApp;

public partial class HomeView : UserControl
{
    private CancellationTokenSource? _cts;
    private List<CardModel> _cards = new();

    public HomeView()
    {
        InitializeComponent();
        Refresh();
    }

    public void Refresh()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var di = new DriveInfo(root);
        long total = di.TotalSize, free = di.AvailableFreeSpace, used = total - free;
        DriveText.Text = $"{root} 盘空间";
        DriveDetail.Text = $"总量 {Format.Bytes(total)} · 已用 {Format.Bytes(used)} · 可用 {Format.Bytes(free)}";
        DrawDonut(used, total);

        var warns = new List<string>();
        if (AppState.QuarantineOnSystemDrive)
            warns.Add("提示：隔离区位于系统盘——文件移入隔离区不会立即腾出空间，到期删除（或在隔离区手动删除）后才释放。");
        if (AppState.Settings.DryRun)
            warns.Add("模拟运行（Dry Run）已开启：扫描与清理只写日志，不动任何文件。");
        var expired = AppState.Quarantine.ExpiredBatches(AppState.Settings.RetentionDays);
        if (expired.Count > 0)
            warns.Add($"有 {expired.Count} 个隔离批次已超过保留期，将在下次启动时删除；想保留请去隔离区还原。");
        WarnCard.Visibility = warns.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        WarnText.Text = string.Join("\n", warns);

        var last = AppState.History.ReadAll().FirstOrDefault(h => h.Kind is "clean" or "clean-dryrun");
        LastCleanText.Text = last == null ? "暂无清理记录。" : $"{last.TimeUtc.ToLocalTime():yyyy-MM-dd HH:mm} — {last.Summary}";
        var q = AppState.Quarantine;
        QuarantineText.Text = $"隔离区：共 {Format.Bytes(q.TotalQuarantinedBytes())}，位于 {AppState.Settings.QuarantineRoot}（保留 {AppState.Settings.RetentionDays} 天，上限 {AppState.Settings.QuarantineCapGB:F0} GB）";

        BuildCards();
        UpdateTotals();
    }

    /// <summary>系统盘用量环形图：轨道（与卡面融合）+ 青→蓝渐变已用弧（圆头端点）+ 中心百分比/总量。</summary>
    private void DrawDonut(long used, long total)
    {
        DonutCanvas.Children.Clear();
        const double size = 132, c = size / 2, r = 54, stroke = 15;
        var trackBrush = (Brush)FindResource("TrackBrush");
        var accentBrush = new LinearGradientBrush(
            Color.FromRgb(0x00, 0xD9, 0xC9), Color.FromRgb(0x2B, 0x7C, 0xD3),
            new Point(0, 0), new Point(1, 1));
        var track = new Ellipse { Width = 2 * r, Height = 2 * r, Stroke = trackBrush, StrokeThickness = stroke };
        Canvas.SetLeft(track, c - r); Canvas.SetTop(track, c - r);
        DonutCanvas.Children.Add(track);
        if (total > 0 && used > 0)
        {
            double frac = Math.Min(1.0, (double)used / total);
            if (frac >= 0.999)
            {
                var full = new Ellipse { Width = 2 * r, Height = 2 * r, Stroke = accentBrush, StrokeThickness = stroke };
                Canvas.SetLeft(full, c - r); Canvas.SetTop(full, c - r);
                DonutCanvas.Children.Add(full);
            }
            else
            {
                double ang = frac * 2 * Math.PI;
                var start = new Point(c, c - r);
                var end = new Point(c + r * Math.Sin(ang), c - r * Math.Cos(ang));
                var fig = new PathFigure { StartPoint = start };
                fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, frac > 0.5, SweepDirection.Clockwise, true));
                var geo = new PathGeometry();
                geo.Figures.Add(fig);
                DonutCanvas.Children.Add(new System.Windows.Shapes.Path { Data = geo, Stroke = accentBrush, StrokeThickness = stroke, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            }
        }
        DonutPct.Text = total > 0 ? $"{used * 100.0 / total:F0}%" : "—";
        DonutTotal.Text = total > 0 ? $"共 {Format.Bytes(total)}" : "";
    }

    // ---------------- 卡片网格 ----------------

    private void BuildCards()
    {
        _cards = CardCatalog.Build(AppState.LastScan);
        CardsPanel.Children.Clear();
        foreach (var card in _cards.Where(c => c.Visible))
            CardsPanel.Children.Add(CreateCard(card));
        EmptyText.Visibility = _cards.Any(c => c.Visible) ? Visibility.Collapsed : Visibility.Visible;
    }

    private Border CreateCard(CardModel card)
    {
        var border = new Border
        {
            Style = (Style)FindResource("Card"),
            Width = 252,
            Margin = new Thickness(0, 0, 12, 12),
            Padding = new Thickness(14)
        };
        var sp = new StackPanel();

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new Image { Source = card.Icon, Width = 30, Height = 30, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(icon, 0);
        head.Children.Add(icon);
        var title = new TextBlock
        {
            Text = card.Title, FontSize = 15, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(title, 1);
        head.Children.Add(title);
        var check = new CheckBox { IsChecked = card.AnyChecked, IsEnabled = card.AnyCheckable, VerticalAlignment = VerticalAlignment.Center };
        check.Click += (_, _) =>
        {
            bool v = check.IsChecked == true;
            foreach (var r in card.Rows) if (r.CanCheck) r.IsChecked = v;
            UpdateTotals();
        };
        Grid.SetColumn(check, 2);
        head.Children.Add(check);
        sp.Children.Add(head);

        var sizeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        sizeRow.Children.Add(new TextBlock { Text = card.SizeText, FontSize = 22, FontWeight = FontWeights.Bold, FontFamily = (FontFamily)FindResource("NumFont"), VerticalAlignment = VerticalAlignment.Center });
        var (badgeStyle, badgeFg) = card.WorstTier switch
        {
            Tier.One => ("BadgeSafe", Color.FromRgb(0x35, 0xE0, 0xC8)),
            Tier.Two => ("BadgeWarn", Color.FromRgb(0xF5, 0xB5, 0x44)),
            _ => ("BadgeInfo", Color.FromRgb(0xC7, 0xD2, 0xE0))
        };
        var badge = new Border { Style = (Style)FindResource(badgeStyle), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        badge.Child = new TextBlock { Text = card.BadgeText, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(badgeFg) };
        sizeRow.Children.Add(badge);
        sp.Children.Add(sizeRow);

        sp.Children.Add(new TextBlock
        {
            Text = card.Desc,
            Style = (Style)FindResource("Muted"),
            MaxHeight = 36,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 6, 0, 0)
        });

        var foot = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        foot.Children.Add(new TextBlock
        {
            Text = card.FileCount > 0 ? $"{card.FileCount} 个文件" : "",
            Style = (Style)FindResource("Muted"),
            VerticalAlignment = VerticalAlignment.Center
        });
        var detailBtn = new Button { Content = "明细 ›", Style = (Style)FindResource("PlainButton"), Padding = new Thickness(10, 4, 10, 4), HorizontalAlignment = HorizontalAlignment.Right };
        detailBtn.Click += (_, _) =>
        {
            var dlg = new CardDetailDialog(card) { Owner = Window.GetWindow(this) };
            dlg.ShowDialog();
            BuildCards();
            UpdateTotals();
        };
        foot.Children.Add(detailBtn);
        sp.Children.Add(foot);

        border.Child = sp;
        return border;
    }

    private void UpdateTotals()
    {
        long t1 = AppState.LastScan.Where(i => i.Rule.Tier == Tier.One).Sum(i => i.TotalSize);
        long t12 = AppState.LastScan.Where(i => i.Rule.Tier != Tier.Three).Sum(i => i.TotalSize);
        BigNum.Text = AppState.LastScan.Count == 0 ? "—" : Format.Bytes(t12);
        TotalsText.Text = AppState.LastScan.Count == 0 ? "" : $"可清理：一档 {Format.Bytes(t1)}；含二档共 {Format.Bytes(t12)}（口径为实际文件字节数）";
        var sel = _cards.SelectMany(c => c.Rows).Where(r => r.IsChecked && r.CanCheck).ToList();
        SelectedText.Text = AppState.LastScan.Count == 0
            ? "尚未扫描"
            : $"已选 {sel.Count} 项，约 {Format.Bytes(sel.Sum(r => r.Item.TotalSize))}";
        CleanButton.Content = AppState.Settings.DryRun ? "模拟清理已选" : "一键清理";
        ScanButton.Content = AppState.LastScan.Count > 0 ? "重新扫描" : "开始扫描";
    }

    // ---------------- 扫描 / 清理（流程语义与旧结果页完全一致，只换呈现） ----------------

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        ScanButton.IsEnabled = false;
        ScanProgress.Visibility = Visibility.Visible;
        CancelButton.Visibility = Visibility.Visible;
        _cts = new CancellationTokenSource();
        var progress = new Progress<string>(s => ScanStatus.Text = s);
        try
        {
            var results = await CleanerService.ScanAllAsync(_cts.Token, progress);
            AppState.LastScan = results;
            ScanStatus.Text = "扫描完成";
            Refresh();
        }
        catch (OperationCanceledException) { ScanStatus.Text = "扫描已取消，已扫结果未保存"; }
        catch (Exception ex) { ScanStatus.Text = $"扫描出错：{ex.Message}"; }
        finally
        {
            ScanButton.IsEnabled = true;
            ScanProgress.Visibility = Visibility.Collapsed;
            CancelButton.Visibility = Visibility.Collapsed;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private async void Clean_Click(object sender, RoutedEventArgs e)
    {
        var selected = _cards.SelectMany(c => c.Rows).Where(r => r.IsChecked && r.CanCheck).Select(r => r.Item).ToList();
        if (selected.Count == 0) { MessageBox.Show("还没有勾选任何可清理项。", "极清"); return; }

        // M1 永远单独确认
        var m1 = selected.FirstOrDefault(i => i.Rule.SeparateConfirm);
        if (m1 != null)
        {
            var r = MessageBox.Show(
                $"即将清理「{m1.Rule.Name}」（约 {Format.Bytes(m1.TotalSize)}）。\n\n删除旧系统目录等于放弃回滚到上一个 Windows 版本，这个操作不可恢复。确认要清理这一项吗？",
                "单独确认：旧系统目录", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (r != MessageBoxResult.OK) return;
        }
        // 二档单独再确认一次
        var tier2 = selected.Where(i => i.Rule.Tier == Tier.Two && !i.Rule.SeparateConfirm).ToList();
        if (tier2.Count > 0)
        {
            var list = string.Join("\n", tier2.Select(i => $"· {i.Rule.Name}（{Format.Bytes(i.TotalSize)}）——{i.Rule.Cost}"));
            var r = MessageBox.Show($"以下二档项将被清理，请逐项看清代价：\n\n{list}\n\n文件先进隔离区保留 {AppState.Settings.RetentionDays} 天（回收站与官方通道项除外），期间可还原。继续吗？",
                "二档确认", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (r != MessageBoxResult.OK) return;
        }
        // 需管理员但未提权：先告知
        var needAdmin = selected.Where(i => i.Rule.NeedsAdmin).ToList();
        if (needAdmin.Count > 0 && !CleanerService.IsElevated())
        {
            var names = string.Join("、", needAdmin.Select(i => i.Rule.Name));
            var r = MessageBox.Show($"以下项目需要管理员权限：{names}。\n\n点「确定」以管理员身份重启程序后再清理；点「取消」则本次跳过这些项、其余照常。",
                "需要管理员权限", MessageBoxButton.OKCancel, MessageBoxImage.Information);
            if (r == MessageBoxResult.OK)
            {
                try { CleanerService.RelaunchAsAdmin(); Application.Current.MainWindow?.Close(); } catch (Exception ex) { MessageBox.Show($"提权失败：{ex.Message}"); }
                return;
            }
        }
        var confirm = MessageBox.Show(
            $"将清理 {selected.Count} 项，约 {Format.Bytes(selected.Sum(i => i.TotalSize))}。\n删除先进隔离区（{AppState.Settings.QuarantineRoot}），保留 {AppState.Settings.RetentionDays} 天可还原。\n\n确认开始清理吗？",
            AppState.Settings.DryRun ? "确认模拟清理" : "确认清理", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK) return;

        CleanButton.IsEnabled = false;
        var progress = new Progress<string>(s => CleanStatus.Text = s);
        try
        {
            var report = await CleanerService.CleanAsync(selected, AppState.Settings.DryRun, CancellationToken.None, progress);
            AppState.LastReport = report;
            (Window.GetWindow(this) as MainWindow)?.ShowReport();
        }
        catch (Exception ex) { MessageBox.Show($"清理出错：{ex.Message}", "极清"); }
        finally { CleanButton.IsEnabled = true; CleanStatus.Text = ""; }
    }

    private void GoAnalysis_Click(object sender, RoutedEventArgs e) => (Window.GetWindow(this) as MainWindow)?.ShowAnalysis();
    private void GoQuarantine_Click(object sender, RoutedEventArgs e) { var v = new QuarantineView(); v.Refresh(); (Window.GetWindow(this) as MainWindow)?.Navigate(v); }
    private void GoHistory_Click(object sender, RoutedEventArgs e) { var v = new HistoryView(); v.Refresh(); (Window.GetWindow(this) as MainWindow)?.Navigate(v); }
}
