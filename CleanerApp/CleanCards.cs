using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CleanerEngine;

namespace CleanerApp;

/// <summary>扫描结果的一行（一条规则的扫描结论）。自旧结果页迁入，语义不变。</summary>
public sealed class ResultRow
{
public required ItemScanResult Item { get; init;}
public bool IsChecked { get; set;}
public CleanRule Rule => Item.Rule;
public ImageSource Icon => Rule.Tier == Tier.Three? NodeIcons.ForFile(".txt"): NodeIcons.ForFile(".exe");
public string SizeText => Item.TotalSize > 0? Format.Bytes(Item.TotalSize): "干净";
public string CountText => Item.Files.Count > 0? $"{Item.Files.Count} 个文件": "";
public string TierBadge => Item.Rule.Tier switch { Tier.One => "安全清理", Tier.Two => "需要确认", _ => "仅报告"};
public string? Note => Item.DisabledReason?? Item.Note;
public bool CanCheck => Item.Rule.Tier != Tier.Three && Item.DisabledReason == null && (Item.Files.Count > 0 || Item.Note != null);
/// <summary>该规则有内容可展示（明细里要有东西看）。</summary>
public bool HasContent => Item.Files.Count > 0 || Item.ReportLines.Count > 0 || Item.Note!= null || Item.DisabledReason!= null || Item.Warnings.Count > 0;
}

/// <summary>卡片网格里的一张卡：可由一条或多条规则合并而成（微信专项、显卡着色器缓存等）。</summary>
public sealed class CardModel
{
public required string Title { get; init;}
public required string Desc { get; init;}
public required ImageSource Icon { get; init;}
public required List<ResultRow> Rows { get; init;}

public bool Visible => Rows.Any(r => r.HasContent);
public long TotalSize => Rows.Sum(r => r.Item.TotalSize);
public int FileCount => Rows.Sum(r => r.Item.Files.Count);
/// <summary>卡面徽标取成员里最高档（有二档成员 → 显示「需要确认」）。</summary>
public Tier WorstTier => Rows.Where(r => r.HasContent).Select(r => r.Rule.Tier).DefaultIfEmpty(Tier.One).Max();
public string BadgeText => WorstTier switch { Tier.One => "安全清理", Tier.Two => "需要确认", _ => "仅报告"};
public string SizeText => TotalSize > 0? Format.Bytes(TotalSize): "干净";
public long CheckedSize => Rows.Where(r => r.IsChecked && r.CanCheck).Sum(r => r.Item.TotalSize);
public int CheckedCount => Rows.Where(r => r.IsChecked && r.CanCheck).Sum(r => r.Item.Files.Count);
public bool AnyChecked => Rows.Any(r => r.IsChecked && r.CanCheck);
public bool AnyCheckable => Rows.Any(r => r.CanCheck);
}

public static class CardCatalog
{
private static readonly string[] GroupOrder =
{ "微信", "QQ", "影音娱乐", "显卡缓存", "系统", "系统更新", "浏览器", "应用缓存", "应用", "开发缓存", "残留", "手动清理"};

public static List<CardModel> Build(List<ItemScanResult> scan)
{
var rows = scan.Select(item => new ResultRow
{
Item = item,
IsChecked = item.Rule.DefaultChecked && item.Rule.Tier != Tier.Three && item.DisabledReason == null && (item.Files.Count > 0 || item.Note != null)
}).ToList();
var byId = rows.ToDictionary(r => r.Rule.Id, r => r);
var used = new HashSet<ResultRow>();
var cards = new List<CardModel>();

void Special(string title, string desc, ImageSource icon, params string[] ids)
{
var members = ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
if (members.Count == 0) return;
foreach (var m in members) used.Add(m);
cards.Add(new CardModel { Title = title, Desc = desc, Icon = icon, Rows = members});
}

Special("微信专项", "聊天缓存一档清，接收文件二档单独确认；聊天记录永不碰。",
NodeIcons.Chat, "wechat.cache", "wechat.files");
Special("QQ专项", "聊天图片视频缓存一档清，接收文件二档单独确认；聊天记录永不碰。",
NodeIcons.Chat, "qq.cache", "qq.files");
Special("显卡着色器缓存", "NVIDIA、Intel、AMD 与 DirectX 的着色器缓存，删后自动重建。",
NodeIcons.ForFile(".exe"), "gpu.nvidia.cache", "gpu.intel.cache", "gpu.d3d.cache", "gpu.amd.cache");
Special("驱动安装残留", "驱动安装程序解压在系统盘根目录的残留文件夹，不是驱动本体。",
NodeIcons.FolderSystem, "drivers.residue", "gpu.nvidia.downloader");
Special("网易云音乐", "在线播放缓存；你下载的歌曲不在这里。",
NodeIcons.Music, "media.cloudmusic");

foreach (var r in rows.Where(r =>!used.Contains(r)))
{
cards.Add(new CardModel
{
Title = r.Rule.Name,
Desc = r.Rule.Description,
Icon = IconForGroup(r.Rule.Group),
Rows = new List<ResultRow> { r}
});
}

int GroupRank(CardModel c)
{
var g = c.Rows[0].Rule.Group;
int i = Array.IndexOf(GroupOrder, g);
return i < 0? 99: i;
}
// 专项卡（多成员）在前，其余按组序 + 大小
return cards
.OrderByDescending(c => c.Rows.Count > 1)
.ThenBy(GroupRank)
.ThenByDescending(c => c.TotalSize)
.ToList();
}

private static ImageSource IconForGroup(string group) => group switch
{
"系统" or "系统更新" => NodeIcons.FolderSystem,
"浏览器" => NodeIcons.ForFile(".txt"),
"开发缓存" => NodeIcons.ForFile(".zip"),
"影音娱乐" => NodeIcons.Music,
"残留" => NodeIcons.FolderHidden,
_ => NodeIcons.Folder
};
}

/// <summary>卡片明细对话框：成员规则分列（各自勾选/徽标/说明/代价）＋选中成员的文件清单
/// （定位/复制路径在这里，不再有孤零零的底部明细框）。</summary>
public sealed class CardDetailDialog: Window
{
private readonly CardModel _card;
private readonly ListBox _memberList = new();
private readonly ListBox _fileList = new();
private readonly TextBlock _descText = new();
private readonly TextBlock _noteText = new();

public CardDetailDialog(CardModel card)
{
_card = card;
Title = card.Title;
Width = 720; Height = 540;
WindowStartupLocation = WindowStartupLocation.CenterOwner;
// 窗口样式走 App 的 Window 默认样式
var root = new Grid { Margin = new Thickness(18)};
root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto});
root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star)});
root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto});

var header = new TextBlock
{
Text = $"{card.Title} · 共 {Format.Bytes(card.TotalSize)} · {card.FileCount} 个文件",
Style = (Style)FindResource("H2"),
Margin = new Thickness(0, 0, 0, 12)
};
Grid.SetRow(header, 0);
root.Children.Add(header);

var body = new Grid();
body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250)});
body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12)});
body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star)});
Grid.SetRow(body, 1);

_memberList.ItemsSource = card.Rows.Where(r => r.HasContent).ToList();
_memberList.DisplayMemberPath = "Rule.Name";
_memberList.SelectionChanged += (_, _) => RefreshDetail();
Grid.SetColumn(_memberList, 0);
body.Children.Add(_memberList);

var right = new StackPanel();
_descText.Style = (Style)FindResource("Muted");
_descText.TextWrapping = TextWrapping.Wrap;
right.Children.Add(_descText);
_noteText.Style = (Style)FindResource("Muted");
_noteText.TextWrapping = TextWrapping.Wrap;
_noteText.Margin = new Thickness(0, 6, 0, 0);
right.Children.Add(_noteText);
var fileLabel = new TextBlock { Text = "文件清单（前 200 个）", Style = (Style)FindResource("H2"), Margin = new Thickness(0, 12, 0, 6)};
right.Children.Add(fileLabel);
_fileList.Height = 240;
right.Children.Add(_fileList);
var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0)};
var locateBtn = new Button { Content = "定位选中文件", Style = (Style)FindResource("PlainButton")};
locateBtn.Click += (_, _) =>
{
if (SelectedFile() is {} p) CleanerService.OpenInExplorer(p, selectFile: true);
};
btnRow.Children.Add(locateBtn);
var copyBtn = new Button { Content = "复制路径", Style = (Style)FindResource("PlainButton"), Margin = new Thickness(8, 0, 0, 0)};
copyBtn.Click += (_, _) =>
{
if (SelectedFile() is {} p) NodeMenu.TryClipboard(p);
};
btnRow.Children.Add(copyBtn);
right.Children.Add(btnRow);
Grid.SetColumn(right, 2);
body.Children.Add(right);
root.Children.Add(body);

var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0)};
var checkAll = new CheckBox { Content = "勾选本卡可清理项", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0)};
checkAll.IsChecked = card.AnyChecked;
checkAll.Click += (_, _) =>
{
bool v = checkAll.IsChecked == true;
foreach (var r in card.Rows) if (r.CanCheck) r.IsChecked = v;
};
footer.Children.Add(checkAll);
var closeBtn = new Button { Content = "关闭", Style = (Style)FindResource("PrimaryButton"), MinWidth = 96};
closeBtn.Click += (_, _) => Close();
footer.Children.Add(closeBtn);
Grid.SetRow(footer, 2);
root.Children.Add(footer);

Content = root;
if (_memberList.Items.Count > 0) _memberList.SelectedIndex = 0;
else RefreshDetail();
}

private string? SelectedFile()
{
if (_fileList.SelectedItem is string s)
{
var idx = s.IndexOf(" · ", StringComparison.Ordinal);
return idx > 0? s[..idx]: s;
}
return null;
}

private void RefreshDetail()
{
var row = _memberList.SelectedItem as ResultRow;
if (row == null)
{
_descText.Text = _card.Desc;
_noteText.Text = "";
_fileList.ItemsSource = null;
return;
}
var item = row.Item;
var parts = new List<string> { $"{item.Rule.Description}"};
if (!string.IsNullOrWhiteSpace(item.Rule.Cost)) parts.Add($"代价：{item.Rule.Cost}");
if (item.Rule.NeedsAdmin) parts.Add("需要管理员权限。");
if (item.Rule.SkipIfProcessRunning.Count > 0) parts.Add($"相关程序运行中时会整条跳过（{string.Join("、", item.Rule.SkipIfProcessRunning)}）。");
if (item.Rule.SeparateConfirm) parts.Add("该项清理前会单独弹确认。");
_descText.Text = string.Join("\n", parts);

var notes = new List<string>();
if (row.Note!= null) notes.Add(row.Note);
notes.AddRange(item.Warnings.Select(w => "⚠ " + w));
if (item.Files.Count > 0)
notes.Add($"隔离区：清理后进隔离区保留 {AppState.Settings.RetentionDays} 天，可还原。");
_noteText.Text = string.Join("\n", notes);

var list = new List<string>();
if (item.Files.Count > 0)
list.AddRange(item.Files.Take(200).Select(f => $"{f.Path} · {Format.Bytes(f.Size)}"));
else
list.AddRange(item.ReportLines.Take(200));
_fileList.ItemsSource = list;
}
}
