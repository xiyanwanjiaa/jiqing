using System.Text;
using System.Text.Json;

namespace CleanerEngine;

/// <summary>
/// 内置 AI 的纯逻辑层（v0.3.0）：提示词拼装、规则结论（verdict）计算、AI 回答与
/// 规则结论的冲突检测、OpenAI 兼容响应的内容提取。全部是无 IO 的纯函数，离线
/// 自测可验；真正的 HTTP 调用在宿主（CleanerWeb.AiService）。
///
/// 红线（用户定版，本文件是第一道闸）：
/// 1. AI 只建议、永不动手——本层只产出文字，没有任何删除/清理入口；
/// 2. 只传元数据——提示词里只有名称/路径/大小/文件数/类型/时间，绝不含文件内容；
/// 路径在拼装后统一过 RedactUserPaths（脱敏开关开时），用户名不外传；
/// 3. 黑名单压倒 AI——verdict 由引擎规则（档位＋PathSafety 黑名单）算出，
/// AI 回答与之冲突时由 CheckConflict 标出，界面以 verdict 为准。
/// </summary>
public static class AiAdvisor
{
/// <summary>规则结论的等级：界面据此着色，冲突检测据此判定。</summary>
public enum VerdictLevel
{
/// <summary>一档放心清。</summary>
TierOne,
/// <summary>二档需确认。</summary>
TierTwo,
/// <summary>三档仅报告、从不清理。</summary>
TierThree,
/// <summary>硬保护：黑名单/系统关键项，绝不能删。</summary>
Protected,
/// <summary>系统/程序区域：无硬拦截，但删错伤系统或程序。</summary>
Caution,
/// <summary>无硬性拦截，是否删除由用户判断（仍走隔离区）。</summary>
Neutral
}

public sealed record Verdict(VerdictLevel Level, string Text);

// ---------------- 规则结论 ----------------

/// <summary>清理页规则项的结论：完全由档位与禁用原因决定，不看 AI 说什么。</summary>
public static Verdict VerdictForRule(CleanRule rule, string? disabledReason)
{
if (!string.IsNullOrEmpty(disabledReason))
return new Verdict(VerdictLevel.Protected, $"规则结论：这一项当前被禁用（{disabledReason}），不能清理。");
return rule.Tier switch
{
Tier.One => new Verdict(VerdictLevel.TierOne, "规则结论：放心清（一档）——这一项在极清的规则里就是可以清的。"),
Tier.Two => new Verdict(VerdictLevel.TierTwo, "规则结论：需确认（二档）——能清，但要先看清代价、确认后再清。"),
_ => new Verdict(VerdictLevel.TierThree, "规则结论：仅报告（三档）——极清对这一项只报告、从不清理。")
};
}

/// <summary>
/// 任意路径的结论：先过 PathSafety 黑名单（命中即硬保护）；目录若是黑名单
/// 目录的祖先（删它会连带 System32 等）同样硬保护；再看是否落在系统/程序
/// 区域（Windows 目录、Program Files、ProgramData）——无硬拦截但给谨慎结论；
/// 其余为中性（用户判断、仍走隔离区）。
/// </summary>
public static Verdict VerdictForPath(string path, bool isDir)
{
if (PathSafety.IsBlacklisted(path, out var reason))
return new Verdict(VerdictLevel.Protected, $"规则结论：硬保护——{reason}，绝不能删。AI 若有不同说法，以这条为准。");
if (isDir)
{
foreach (var pre in PathSafety.BlacklistPrefixes)
if (PathSafety.IsWithin(pre, path))
return new Verdict(VerdictLevel.Protected, $"规则结论：硬保护——这个目录包含受保护的系统目录 {pre}，绝不能删。AI 若有不同说法，以这条为准。");
}
foreach (var root in SystemAreaRoots())
{
if (root.Length > 0 && PathSafety.IsWithin(path, root))
return new Verdict(VerdictLevel.Caution, "规则结论：系统/程序区域——没有硬拦截，但删错会影响系统或程序运行，务必谨慎；真要删也先进极.后悔箱。");
}
return new Verdict(VerdictLevel.Neutral, "规则结论：没有硬性拦截——是否删除由你判断，删除会先进极.后悔箱、保留期内可还原。");
}

private static IEnumerable<string> SystemAreaRoots()
{
yield return Environment.GetFolderPath(Environment.SpecialFolder.Windows);
yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
}

// ---------------- 冲突检测 ----------------

/// <summary>
/// 删除类动词（F8 保守口径的硬信号）。旧实现靠固定短语表，「可以放心**地**删除」
/// 「建议删掉这批」「删了它就行」「清掉没问题」等自然句式全部绕过；改为
/// 动词命中＋否定/后果判定，短语表只作兜底。
/// </summary>
private static readonly string[] DeleteVerbs =
{
"删除", "删掉", "清理掉", "清掉", "清除", "移除", "清理", "可删", "能删", "删了", "删它", "删"
};

/// <summary>旧短语表（兜底）：分句逻辑漏掉的固定说法仍能命中，否定判定与分句共用同一口径。</summary>
private static readonly string[] AffirmativePhrases =
{
"可以删除", "可以清理", "建议删除", "建议清理", "放心删除", "放心清理",
"直接删除", "直接删", "删掉它", "删除掉", "删除没问题"
};

/// <summary>否定词：出现在动词之前不远处（≤4 字）才算数——隔得远的「不是…」多半在说别的事。
/// 单字「没」不收：「没用」「没事」不是对删除的否定，真否定靠「没有」「没必要」兜底。</summary>
private static readonly string[] NegationTokens =
{
"千万不要", "不要", "不能", "不可", "不应", "没有", "没必要", "切勿", "禁止",
"勿", "别", "不", "无", "莫", "禁"
};

private static readonly char[] ClauseBreaks = { '。', '！', '!', '？', '?', '；', ';', '\n', '，', ',', '、', '：', ':' };

/// <summary>
/// 文本里是否存在一处「未被明确否定、也不是后果警告」的删除建议（F8）。
/// 按分句判定：分句内含删除动词，且动词之前 4 字内无否定词、动词之后不是
/// 「不得/不可」式禁止、也不是「删了…会…」的后果警告，即算一处肯定式建议。
/// 本函数只服务于硬保护/仅报告项的冲突标注，口径宁可多标、不可漏标——
/// 误标只是多一行红字，漏标会让用户只看见 AI 的错误建议。
/// </summary>
public static bool HasAffirmativeDeleteAdvice(string text)
{
if (string.IsNullOrEmpty(text)) return false;
foreach (var clause in text.Split(ClauseBreaks, StringSplitOptions.RemoveEmptyEntries))
if (ClauseHasAffirmativeDelete(clause)) return true;
// 短语表兜底（判定口径与分句一致：短语前 4 字内有否定词不算）
foreach (var phrase in AffirmativePhrases)
{
int idx = 0;
while ((idx = text.IndexOf(phrase, idx, StringComparison.Ordinal)) >= 0)
{
if (!IsNegatedBefore(text, idx)) return true;
idx += phrase.Length;
}
}
return false;
}

private static bool ClauseHasAffirmativeDelete(string clause)
{
foreach (var verb in DeleteVerbs)
{
int idx = 0;
while ((idx = clause.IndexOf(verb, idx, StringComparison.Ordinal)) >= 0)
{
int after = idx + verb.Length;
if (!IsNegatedBefore(clause, idx) && !IsProhibitedAfter(clause, after) && !IsConsequenceWarning(clause, after))
return true;
idx += verb.Length;
}
}
return false;
}

/// <summary>动词之前是否有否定词（词尾距动词起点 ≤4 字）。</summary>
private static bool IsNegatedBefore(string s, int verbStart)
{
foreach (var neg in NegationTokens)
{
int idx = 0;
while ((idx = s.IndexOf(neg, idx, StringComparison.Ordinal)) >= 0)
{
int end = idx + neg.Length;
if (end <= verbStart && verbStart - end <= 4) return true;
idx += neg.Length;
}
}
return false;
}

/// <summary>动词紧跟「不得/不可/不能/不许/禁止」＝禁止式表述（「删不得」），不是建议。</summary>
private static bool IsProhibitedAfter(string clause, int after)
{
if (after >= clause.Length) return false;
var rest = clause.AsSpan(after);
return rest.StartsWith("不得") || rest.StartsWith("不可") || rest.StartsWith("不能")
|| rest.StartsWith("不许") || rest.StartsWith("禁止");
}

/// <summary>
/// 「删了…会/将/可能/导致/造成…」是后果警告（如「删了系统会坏」），不是删除
/// 建议；但「删了它就行」这类没有后果标记的仍按建议算。
/// </summary>
private static bool IsConsequenceWarning(string clause, int after)
{
int end = Math.Min(clause.Length, after + 6);
for (int i = after; i < end; i++)
if (clause[i] is '会' or '将' || clause.AsSpan(i).StartsWith("可能") || clause.AsSpan(i).StartsWith("导致") || clause.AsSpan(i).StartsWith("造成"))
return true;
return false;
}

/// <summary>
/// 选中行提问的冲突判定：规则结论是硬保护/仅报告，而 AI 却给出肯定式删除
/// 建议 → 冲突。冲突时界面以规则结论为准并标注，本函数给出标注文案。
/// </summary>
public static bool CheckConflict(string aiAnswer, Verdict verdict, out string note)
{
note = "";
if (verdict.Level is not (VerdictLevel.Protected or VerdictLevel.TierThree)) return false;
if (!HasAffirmativeDeleteAdvice(aiAnswer)) return false;
note = verdict.Level == VerdictLevel.Protected
? "注意：AI 的说法与极清的硬保护规则冲突——这一项命中黑名单/系统关键保护，以规则结论为准，不要删。"
: "注意：AI 的说法与极清规则冲突——这一项在规则里是「仅报告」，极清不会清理它，以规则结论为准。";
return true;
}

/// <summary>
/// 扫描解读的冲突判定：提到受保护项名字的那句、或紧接着的下一句里出现肯定式
/// 删除建议，即记一条冲突（返回命中的项名）。窗口留到下一句是防「名字一句、
/// 建议拆到下一句」的漏检（F8）；再远的句子多半在说别的项，不扩大。
/// 只报告名字，不改 AI 原文。
/// </summary>
public static List<string> CheckScanConflicts(string aiAnswer, IReadOnlyList<string> protectedNames)
{
var hits = new List<string>();
if (string.IsNullOrEmpty(aiAnswer) || protectedNames.Count == 0) return hits;
var sentences = aiAnswer.Split(new[] { '。', '！', '!', '\n', '；', ';'}, StringSplitOptions.RemoveEmptyEntries);
foreach (var name in protectedNames)
{
if (string.IsNullOrWhiteSpace(name)) continue;
for (int i = 0; i < sentences.Length; i++)
{
if (!sentences[i].Contains(name, StringComparison.Ordinal)) continue;
if (HasAffirmativeDeleteAdvice(sentences[i])
|| (i + 1 < sentences.Length && HasAffirmativeDeleteAdvice(sentences[i + 1])))
{
hits.Add(name);
break;
}
}
}
return hits;
}

// ---------------- 提示词 ----------------

/// <summary>所有 AI 调用的共用系统提示：身份、红线、输出要求。</summary>
public const string SystemPrompt =
"你是「极清」（一款 Windows 磁盘清理工具）内置的分析助手。用简体中文回答，口语化、说人话，不要用 Markdown 表格。\n" +
"铁律：\n" +
"1. 你只提供解读和建议，永远不能执行或承诺执行任何删除/清理操作；用户最终是否清理、在工具里怎么操作，由用户自己决定。\n" +
"2. 凡是标注了「仅报告」或「硬保护/黑名单」的项目，绝对不要建议删除，并要明确提醒用户别动。\n" +
"3. 游戏本体、用户的照片/文档/下载等个人数据，不要算进「可清理」，要单独提醒保留或走正规卸载。\n" +
"4. 不确定的就说不确定，不要编造路径用途。";

private static string MaybeRedact(string text, bool redact)
=> redact? SystemSpaceLogic.RedactUserPaths(text): text;

private static string TierLabel(Tier t) => t switch
{
Tier.One => "一档·放心清",
Tier.Two => "二档·需确认",
_ => "三档·仅报告（从不清理）"
};

/// <summary>
/// 落点 A：本次扫描摘要 → 解读提示词。只有规则级元数据（名称/档位/大小/
/// 文件数/跳过计数/说明），不含任何文件路径。三档与黑名单跳过在数据里
/// 明示，配合系统提示的铁律 2，AI 不得建议清理它们。
/// </summary>
public static (string System, string User) BuildScanSummaryPrompt(IReadOnlyList<ItemScanResult> items, bool redact)
{
var sb = new StringBuilder();
sb.AppendLine("这是我刚用极清扫描完的结果，请帮我解读：这次能清什么、哪些别动、预计能腾出多少空间。");
sb.AppendLine("先给结论，再按「能放心清的」「要想清楚再清的」「绝对别动的」三组说清，每组点名并说明原因。");
sb.AppendLine();
long t1 = 0, t2 = 0;
int blacklisted = 0;
foreach (var i in items)
{
if (i.Rule.Tier == Tier.One) t1 += i.TotalSize;
else if (i.Rule.Tier == Tier.Two) t2 += i.TotalSize;
blacklisted += i.Skips.Blacklisted;
}
sb.AppendLine($"总览：一档（放心清）合计 {Format2(t1)}；二档（需确认）合计 {Format2(t2)}；三档（仅报告）{items.Count(i => i.Rule.Tier == Tier.Three)} 项；扫描时被黑名单硬拦截、根本没算进可清理的跳过项共 {blacklisted} 处。");
sb.AppendLine();
sb.AppendLine("逐项明细（名称｜分组｜档位｜大小｜文件数｜备注）：");
foreach (var i in items.OrderByDescending(x => x.TotalSize))
{
var parts = new List<string>
{
i.Rule.Name, i.Rule.Group, TierLabel(i.Rule.Tier),
Format2(i.TotalSize), $"{i.Files.Count} 个文件"
};
if (!string.IsNullOrEmpty(i.Rule.Source)) parts.Add($"来源：{i.Rule.Source}");
if (i.DisabledReason!= null) parts.Add($"已禁用：{i.DisabledReason}");
if (i.Skips.Blacklisted > 0) parts.Add($"其中 {i.Skips.Blacklisted} 处命中黑名单被跳过");
if (!string.IsNullOrEmpty(i.Note)) parts.Add(i.Note!);
if (!string.IsNullOrEmpty(i.Rule.Cost)) parts.Add($"代价：{i.Rule.Cost}");
sb.AppendLine("- " + string.Join("｜", parts));
}
return (SystemPrompt, MaybeRedact(sb.ToString(), redact));
}

/// <summary>落点 B（规则行）：单个清理项的元数据 → 「这是什么、能不能删」。
/// experience 是经验规则库命中的条文（v0.3.4），拼在最后让 AI 照条文断案。</summary>
public static (string System, string User) BuildAskRulePrompt(ItemScanResult item, IReadOnlyList<string> samplePaths, bool redact, string experience = "")
{
var r = item.Rule;
var sb = new StringBuilder();
sb.AppendLine("我在极清里看到一个清理项，想问问：这是什么、能不能删、删了有什么影响？请先一句话说清它是什么，再说能不能删和注意事项。");
sb.AppendLine($"名称：{r.Name}");
sb.AppendLine($"分组：{r.Group}");
sb.AppendLine($"极清给它的档位：{TierLabel(r.Tier)}");
sb.AppendLine($"这次扫到的大小：{Format2(item.TotalSize)}，共 {item.Files.Count} 个文件");
if (!string.IsNullOrEmpty(r.Description)) sb.AppendLine($"工具里的说明：{r.Description}");
if (!string.IsNullOrEmpty(r.Cost)) sb.AppendLine($"工具里写的代价：{r.Cost}");
if (item.DisabledReason!= null) sb.AppendLine($"当前状态：已禁用（{item.DisabledReason}）");
if (samplePaths.Count > 0)
{
sb.AppendLine("它包含的文件示例（只有路径元数据）：");
foreach (var p in samplePaths.Take(5)) sb.AppendLine("- " + p);
}
if (!string.IsNullOrEmpty(experience))
{
sb.AppendLine();
sb.AppendLine("极清的经验规则库对这类东西有现成条文，讲解时请以条文为准：");
sb.AppendLine(experience);
}
return (SystemPrompt, MaybeRedact(sb.ToString(), redact));
}

/// <summary>落点 B（分析行）：单个目录/文件的元数据 → 同上。
/// experience 是经验规则库命中的条文（v0.3.4），拼在最后让 AI 照条文断案。</summary>
public static (string System, string User) BuildAskPathPrompt(
string path, bool isDir, long size, int fileCount, int dirCount, string typeName, string timeText, bool redact, string experience = "")
{
var sb = new StringBuilder();
sb.AppendLine("我在极清的空间分析里看到这一项，想问问：这是什么、能不能删、删了有什么影响？请先一句话说清它是什么，再说能不能删和注意事项。");
sb.AppendLine($"路径：{path}");
sb.AppendLine($"类型：{(isDir? "文件夹": "文件")}{(typeName.Length > 0? "（" + typeName + "）": "")}");
sb.AppendLine($"大小：{Format2(size)}");
if (isDir) sb.AppendLine($"包含：{fileCount} 个文件、{dirCount} 个子文件夹");
if (timeText.Length > 0) sb.AppendLine($"最后修改：{timeText}");
if (!string.IsNullOrEmpty(experience))
{
sb.AppendLine();
sb.AppendLine("极清的经验规则库对这类东西有现成条文，讲解时请以条文为准：");
sb.AppendLine(experience);
}
return (SystemPrompt, MaybeRedact(sb.ToString(), redact));
}

/// <summary>
/// 空间分析整盘内置问 AI（v0.3.16.0）：第一层只发总览——与「导出报告·
/// 给 AI 分析」同一份分层数据结构（概况＋Top 目录/文件＋扩展名统计＋
/// 与上次对比，约 1–1.4 万 token 量级），由宿主 BuildAiReport 现成产出、
/// 原样拼入。红线：严禁全量文件清单直灌（十万级文件＝几千万 token 的
/// 烧钱低级做法）；需要细看时让 AI 点名目录，用户再走下钻续问
/// （BuildAnalysisDrillPrompt）。报告正文已由宿主按脱敏开关处理过，
/// 这里只做同一开关的收尾脱敏（幂等）。
/// </summary>
public static (string System, string User) BuildAnalysisOverviewPrompt(string reportMarkdown, bool redact)
{
var sb = new StringBuilder();
sb.AppendLine("这是我用极清做的整盘空间分析报告（第一层总览：概况、最大的文件夹/文件、扩展名统计、与上次的对比）。请先帮我把总账看明白：空间主要被什么占了、哪几样最可疑、哪些能安全清理、哪些绝对不要手删。");
sb.AppendLine("如果你觉得某个文件夹需要细看才能判断，请直接点名它的路径，我会把那个文件夹的明细再发给你续问——不要在信息不足时硬下结论，更不要建议我删除报告里标注为「仅报告/不要手删」的东西。");
sb.AppendLine();
sb.AppendLine(reportMarkdown);
return (SystemPrompt, MaybeRedact(sb.ToString(), redact));
}

/// <summary>
/// 空间分析下钻续问（v0.3.16.0）：用户按 AI 点名（或自己选）把某个文件
/// 夹/文件的明细报告（宿主 BuildItemReport，与单项导出同一份结构）续发，
/// 只发这一项的明细，不回头重发总览、不发全量清单。
/// </summary>
public static (string System, string User) BuildAnalysisDrillPrompt(string itemReportMarkdown, bool redact)
{
var sb = new StringBuilder();
sb.AppendLine("接着刚才的整盘分析，这是你要细看的那一项的明细报告。请就这一项判断：它是什么、为什么这么大、能不能动、正确的处理方式是什么。拿不准就直说不确定，不要编。");
sb.AppendLine();
sb.AppendLine(itemReportMarkdown);
return (SystemPrompt, MaybeRedact(sb.ToString(), redact));
}

/// <summary>
/// 落点 C（v0.3.4 残留识别）：疑似残留文件夹的元数据 → 逐个断案。
/// 隐私红线落法：在装清单只参与本地匹配，绝不进本提示词——这里只有
/// 没认上亲的文件夹自身的名称/路径/大小/文件数，加上经验库命中的条文；
/// 有主与系统组件只给计数和总量，连名字都不出现。
/// </summary>
public static (string System, string User) BuildResiduePrompt(
IReadOnlyList<ResidueFolderInfo> orphans, int ownedCount, long ownedBytes, int systemCount, bool redact)
{
var sb = new StringBuilder();
sb.AppendLine("我在极清里用「残留识别」扫了 AppData（Local/Roaming/LocalLow）和 ProgramData 的顶层文件夹，逐个跟我电脑上的在装软件清单做了匹配（清单本身不发给你）。");
sb.AppendLine("下面这些文件夹没匹配上任何在装软件，叫「疑似残留」：可能是已卸载软件留下的，也可能是匹配没认出来的在装软件数据——所以讲解要留余地，拿不准就直说不确定，不要编。");
sb.AppendLine("请逐个讲清：这是什么、原来多半是哪个软件的、那个软件看起来还在不在、删了会有什么代价、你的建议（保留 / 可考虑删 / 先别动）。最后给一句总结。");
sb.AppendLine("注意：这些在极清里都是「仅报告」，你只负责讲清，删不删由我自己在工具里决定，你不要承诺替我删。");
sb.AppendLine();
sb.AppendLine($"背景：另有 {ownedCount} 个文件夹确认是在装软件的数据（合计 {Format2(ownedBytes)}），{systemCount} 个是系统与公共组件——这两类不用讲，工具不会动它们。");
sb.AppendLine();
sb.AppendLine("疑似残留清单（名称｜所在位置｜大小｜文件数）：");
foreach (var o in orphans)
{
sb.AppendLine($"- {o.Name}｜{o.Path}｜{Format2(o.Size)}｜{o.FileCount} 个文件");
var matched = ExperienceRules.All.Where(r => o.ExperienceIds.Contains(r.Id)).ToList();
if (matched.Count > 0)
{
sb.AppendLine("  经验库条文（讲解这一项时以条文为准）：");
foreach (var m in matched) sb.AppendLine("  " + m.Advice);
}
}
return (SystemPrompt, MaybeRedact(sb.ToString(), redact));
}

/// <summary>
/// 用户文件区：照片/文档/下载的构成元数据 → 分析讲解。提示词里先把口径
/// 定死：这些都是用户数据，默认保留；只有明显是安装包/重复下载/过期安装
/// 介质一类才可以提示「可考虑」，且必须说明删了的影响。
/// </summary>
public static (string System, string User) BuildUserFilesPrompt(
IReadOnlyList<(string Label, string RootPath, long TotalSize, IReadOnlyList<(string Name, bool IsDir, long Size, string TimeText)> Items)> folders, bool redact)
{
var sb = new StringBuilder();
sb.AppendLine("下面是我电脑里「照片」「文档」「下载」三个文件夹的构成（只有名称/大小/时间这些元数据）。");
sb.AppendLine("请逐个文件夹给我讲清：主要装了些什么、哪些看起来是长期保存的个人数据、哪些可能是没用的安装包或过期文件。");
sb.AppendLine("注意：照片、文档都是我的个人数据，默认全部保留，不要建议批量删除；只有明显是安装包、压缩包、过期安装介质的东西才可以说「可考虑删」，并说明删了的影响。讲完之后我会自己挑选，工具不会自动删任何东西。");
foreach (var f in folders)
{
sb.AppendLine();
sb.AppendLine($"{f.RootPath}，合计 {Format2(f.TotalSize)}，最大的几项：");
foreach (var it in f.Items)
sb.AppendLine($"- {it.Name}｜{(it.IsDir? "文件夹": "文件")}｜{Format2(it.Size)}{(it.TimeText.Length > 0? "｜最后修改 " + it.TimeText: "")}");
}
return (SystemPrompt, MaybeRedact(sb.ToString(), redact));
}

/// <summary>
/// 清理项单项导出报告（v0.3.4.1）：清理页明细弹窗「导出给 AI 分析」——分析页
/// 单项导出（AnalysisSession.BuildItemReport）的规则项版：同一模板头（标题＋
/// 三档要求＋游戏口径原样）、同一 RedactUserPaths 收尾；正文是这一项的规则
/// 元数据（名称/分组/档位/说明/代价/来源）与本次扫描的文件构成（总数＋
/// Top 30 大文件），三档只报告项则附报告清单。纯函数，宿主只负责选保存
/// 位置与落盘。
/// </summary>
public static string BuildRuleItemReport(ItemScanResult item, bool redact)
{
var rule = item.Rule;
var sb = new StringBuilder();
sb.AppendLine("# 我的电脑磁盘占用报告（请 AI 帮我分析）");
sb.AppendLine();
sb.AppendLine("这是我电脑上一个清理项的占用报告，请帮我分析它是什么、占这么多空间是否正常、能不能安全清理。要求：");
sb.AppendLine("1. 先说清空间主要被哪几类东西占了，占比多少；");
sb.AppendLine("2. 再把东西分成三档给我：「能安全清理」「先问清楚再动」「绝对不要手删」，每一档说明原因和正确的清理方式；");
sb.AppendLine("3. 我的游戏可能装在 C 盘，单个游戏几十上百 GB 很常见：如果看到游戏文件夹，请把「游戏本体」和真垃圾分开说——游戏本体我会通过游戏平台（如 Steam）卸载或迁移到其他盘，不用手删，也别把游戏本体算进「可清理」里。");
sb.AppendLine();
sb.AppendLine("（以下为报告正文，由清理工具「极清」导出。大小口径为文件实际字节数，不是磁盘分配大小。）");
sb.AppendLine();
sb.AppendLine($"- 导出时间：{DateTime.Now:yyyy-MM-dd HH:mm}");
if (redact) sb.AppendLine("- 隐私处理：路径中的 Windows 用户名已替换为 <用户>。");
sb.AppendLine();
sb.AppendLine("## 这一项（清理项）");
sb.AppendLine();
sb.AppendLine($"- 名称：{rule.Name}");
sb.AppendLine($"- 分组：{rule.Group}");
sb.AppendLine($"- 档位：{TierLabel(rule.Tier)}");
if (!string.IsNullOrEmpty(rule.Source)) sb.AppendLine($"- 规则来源：{rule.Source}");
if (!string.IsNullOrEmpty(rule.Description)) sb.AppendLine($"- 说明：{rule.Description}");
if (!string.IsNullOrEmpty(rule.Cost)) sb.AppendLine($"- 清理代价：{rule.Cost}");
sb.AppendLine($"- 本次扫描：共 {item.Files.Count} 个文件，合计 {Format2(item.TotalSize)}");
if (!string.IsNullOrEmpty(item.Note)) sb.AppendLine($"- 备注：{item.Note}");
foreach (var w in item.Warnings) sb.AppendLine($"- 注意：{w}");
if (item.Files.Count > 0)
{
sb.AppendLine();
sb.AppendLine("## 最大的文件（Top 30）");
sb.AppendLine();
sb.AppendLine("| 文件 | 大小 | 修改时间 |");
sb.AppendLine("|---|---|---|");
foreach (var f in item.Files.OrderByDescending(x => x.Size).Take(30))
{
var t = f.LastWriteUtc == DateTime.MinValue ? "" : f.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
sb.AppendLine($"| {f.Path} | {Format2(f.Size)} | {t} |");
}
}
if (item.ReportLines.Count > 0)
{
sb.AppendLine();
sb.AppendLine("## 报告清单");
sb.AppendLine();
foreach (var l in item.ReportLines) sb.AppendLine($"- {l}");
}
return MaybeRedact(sb.ToString(), redact);
}

/// <summary>
/// 残留识别导出报告（v0.3.4.4）：残留页「导出给 AI 分析」——分析导出的残留版：
/// 同一模板头（标题＋问法骨架＋三档要求＋游戏口径原样）、同一 RedactUserPaths
/// 收尾；正文主体是疑似残留逐条（名称/所在根/大小/文件数，命中的经验库条文
/// 随附，与 BuildResiduePrompt 同口径）。
/// 隐私红线落法（与残留提示词一致）：在装清单本体绝不进报告——有主与系统
/// 组件只给计数与总量汇总，连名字都不出现；报告里出现的只有残留判定结果
/// 本身。逐条不列完整路径，用户名连出现的机会都没有，脱敏只是同口径收尾。
/// 纯函数，宿主只负责选保存位置与落盘。
/// </summary>
public static string BuildResidueReport(IReadOnlyList<ResidueFolderInfo> all, bool redact)
{
var orphans = all.Where(r => r.Kind == ResidueKind.Orphan).ToList();
var owned = all.Where(r => r.Kind == ResidueKind.Owned).ToList();
int systemCount = all.Count(r => r.Kind == ResidueKind.SystemComponent);
var sb = new StringBuilder();
sb.AppendLine("# 我的电脑磁盘占用报告（请 AI 帮我分析）");
sb.AppendLine();
sb.AppendLine("这是我用极清「残留识别」扫出的疑似残留报告：工具把 AppData 和 ProgramData 的顶层文件夹逐个跟我电脑上的在装软件清单对了一遍（清单本身没有写进这份报告），下面这些是没认出主人的。请逐个帮我讲清：它是什么、原来多半是哪个软件的、那个软件看起来还在不在、删了会有什么代价。要求：");
sb.AppendLine("1. 先说清这些残留主要都是哪几类东西，合计占了多少；");
sb.AppendLine("2. 再把东西分成三档给我：「能安全清理」「先问清楚再动」「绝对不要手删」，每一档说明原因和正确的清理方式；");
sb.AppendLine("3. 我的游戏可能装在 C 盘，单个游戏几十上百 GB 很常见：如果看到游戏文件夹，请把「游戏本体」和真垃圾分开说——游戏本体我会通过游戏平台（如 Steam）卸载或迁移到其他盘，不用手删，也别把游戏本体算进「可清理」里。");
sb.AppendLine();
sb.AppendLine("（以下为报告正文，由清理工具「极清」导出。大小口径为文件实际字节数，不是磁盘分配大小。）");
sb.AppendLine();
sb.AppendLine($"- 导出时间：{DateTime.Now:yyyy-MM-dd HH:mm}");
if (redact) sb.AppendLine("- 隐私处理：路径中的 Windows 用户名已替换为 <用户>。");
sb.AppendLine();
sb.AppendLine("## 疑似残留（没认出在装软件的文件夹）");
sb.AppendLine();
if (orphans.Count == 0)
{
sb.AppendLine("（这次没有扫出疑似残留——每个文件夹都认出了主人。）");
}
else
{
sb.AppendLine($"共 {orphans.Count} 个，合计 {Format2(orphans.Sum(r => r.Size))}：");
sb.AppendLine();
sb.AppendLine("| 文件夹 | 所在位置 | 大小 | 文件数 |");
sb.AppendLine("|---|---|---|---|");
foreach (var o in orphans)
sb.AppendLine($"| {o.Name} | {o.RootLabel} | {Format2(o.Size)} | {o.FileCount} |");
var withExp = orphans.Where(o => o.ExperienceIds.Count > 0).ToList();
if (withExp.Count > 0)
{
sb.AppendLine();
sb.AppendLine("### 极清经验库对其中几项的现成说法（讲解时以这些为准）");
sb.AppendLine();
foreach (var o in withExp)
foreach (var m in ExperienceRules.All.Where(r => o.ExperienceIds.Contains(r.Id)))
sb.AppendLine($"- {o.Name}：{m.Advice}");
}
}
sb.AppendLine();
sb.AppendLine("## 其余两类（只汇总，不逐个列）");
sb.AppendLine();
sb.AppendLine($"- 有主：在装软件的数据文件夹共 {owned.Count} 个，合计 {Format2(owned.Sum(r => r.Size))}——这些软件还装着，极清只报告、不会动。");
sb.AppendLine($"- 系统与公共组件共 {systemCount} 个——极清碰都不碰。");
return MaybeRedact(sb.ToString(), redact);
}

    // ---------------- 一键询问 AI（v0.3.7） ----------------

    /// <summary>
    /// 一键询问 AI 的内置提示词模板：用户 2026-12-06 亲拟原文＋同日批准的
    /// 6 条补充，一字不改（定稿存档在目标 hidden_files/one-click-ai-prompt.md，
    /// 改词只能改存档并经用户批准，不许在代码里顺手润色）。运行时在模板后
    /// 附本机只读盘点数据（BuildCensusPackage），整包就是发给 AI 的 user 消息；
    /// 没配 Key 时整包导出成文件，用户丢给任意 AI 也是同一套问法。
    /// </summary>
    public const string CensusPromptTemplate =
        "请帮我分析这台电脑的 C 盘，找出可以释放空间的位置。\n" +
        "\n" +
        "本次只检查，不删除、不移动文件，不卸载软件，不修改系统设置。\n" +
        "\n" +
        "1. 查看 C 盘总容量和剩余空间。\n" +
        "2. 按占用大小列出最大的文件夹，并进一步检查主要占用来源。\n" +
        "3. 重点检查临时文件、软件缓存、下载目录、聊天附件、旧安装包和回收站。\n" +
        "4. 只统计路径和大小，不读取个人文件内容；跳过无权限位置，不跟随目录链接。\n" +
        "5. 区分“可清理的缓存”“需要我确认的个人文件”“不能直接删除的系统文件”，分别估算可释放空间。\n" +
        "\n" +
        "先给我检查结果和清理建议，等我确认具体项目后再操作。\n" +
        "\n" +
        "补充要求（助手拟、用户 2026-12-06 批准加入，置于原文之后）：\n" +
        "6. 最大的单个文件也要单独列出（Top 20，附大小与最近修改时间）——膨胀的日志、转储、虚拟磁盘这类单文件大户，在文件夹排名里看不见；还在增长的请特别标注。\n" +
        "7. 休眠文件、页面文件、系统还原点、组件存储、Windows.old 这类系统占用单列一节，给出官方处理办法，不混进上面三堆。\n" +
        "8. 每个数字注明是实测还是估算；每条清理建议必须附一句“删错的后果”。\n" +
        "9. 疑似重复文件只提示同名同大小，不下“重复”结论（要哈希比对才算数）。\n" +
        "10. 不要推荐任何第三方清理工具，不要建议清理注册表。\n" +
        "11. 输出顺序：先给汇总（三堆各自的可释放总量），再给明细。";

    /// <summary>一键询问 AI 用的系统提示：身份与边界（只解读、不执行）。</summary>
    public const string CensusSystemPrompt =
        "你是「极清」（一款 Windows 磁盘清理工具）内置的分析助手。用简体中文回答，口语化、说人话。\n" +
        "用户接下来会给出他的分析要求，后面附着极清刚在他本机做完的只读盘点数据（只有路径和大小，没有任何文件内容）。\n" +
        "严格按用户的要求作答：只给检查结果和清理建议，永远不要执行、也不要承诺执行任何删除或修改操作；数字以盘点数据为准，不要编造数据里没有的路径和大小。";

    /// <summary>盘点里的一项文件夹（路径＋实测大小）。</summary>
    public sealed record CensusDirItem(string Path, long Size);
    /// <summary>盘点里的一项大文件（路径＋大小＋最近修改时间）。</summary>
    public sealed record CensusFileItem(string Path, long Size, DateTime LastWriteLocal);
    /// <summary>盘点里的一项定点测量（标签＋路径＋大小；读不到时 Available=false、Size=0）。</summary>
    public sealed record CensusMeasure(string Label, string Path, long Size, bool Available);
    /// <summary>系统大头一项（标签＋大小＋口径注记；读不到时 Available=false）。</summary>
    public sealed record CensusSystemItem(string Label, long Size, bool Available, string Note);

    /// <summary>
    /// 一次只读盘点的全部数据（宿主采集，纯数据）：盘容量、大文件夹 Top、
    /// 大文件 Top、重点目录定点测量、系统大头单列。全部只有路径与大小。
    /// RecentDays 是「最近修改」窗口（天）：大文件修改时间落在这个窗口内
    /// 的，在数据块里标注「最近有修改、可能还在增长」——单次盘点看不出
    /// 增长率，只能用修改时间的新近程度提示，不许把推测写成结论。
    /// </summary>
    public sealed class CensusData
    {
        public string DriveLabel { get; set; } = "";
        public long DriveTotalBytes { get; set; }
        public long DriveFreeBytes { get; set; }
        public string RouteNote { get; set; } = "";
        public int RecentDays { get; set; } = 7;
        public DateTime NowLocal { get; set; }
        public List<CensusDirItem> TopDirs { get; } = new();
        public List<CensusFileItem> TopFiles { get; } = new();
        public List<CensusMeasure> FocusItems { get; } = new();
        public List<CensusSystemItem> SystemItems { get; } = new();
    }

    /// <summary>
    /// 组装询问包（纯函数）：模板原文在前，盘点数据在后。数据口径当场写清
    /// （实测/表观/未能读取逐项标注），配合模板第 8 条让 AI 分清实测与估算。
    /// redact 沿用既有口径：拼完统一过 RedactUserPaths。
    /// </summary>
    public static string BuildCensusPackage(CensusData data, bool redact)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CensusPromptTemplate);
        sb.AppendLine();
        sb.AppendLine("（以下为本机只读盘点数据，由极清在本机统计：只有路径与大小，没有读取任何文件内容；无权限的位置已跳过，目录链接未跟随。）");
        sb.AppendLine();
        sb.AppendLine("## 盘点数据");
        sb.AppendLine();
        sb.AppendLine($"- 盘：{data.DriveLabel}；总容量 {Format2(data.DriveTotalBytes)}；已用 {Format2(data.DriveTotalBytes - data.DriveFreeBytes)}；可用 {Format2(data.DriveFreeBytes)}（实测）");
        if (!string.IsNullOrEmpty(data.RouteNote)) sb.AppendLine($"- 统计方式：{data.RouteNote}");
        sb.AppendLine();
        sb.AppendLine("## 最大的文件夹（Top 20，实测）");
        sb.AppendLine();
        if (data.TopDirs.Count == 0) sb.AppendLine("（没有盘点到文件夹数据。）");
        foreach (var d in data.TopDirs.Take(20))
            sb.AppendLine($"- {d.Path}｜{Format2(d.Size)}");
        sb.AppendLine();
        sb.AppendLine("## 最大的单个文件（Top 20，实测）");
        sb.AppendLine();
        if (data.TopFiles.Count == 0) sb.AppendLine("（没有盘点到大文件数据。）");
        foreach (var f in data.TopFiles.Take(20))
        {
            var recent = data.NowLocal - f.LastWriteLocal <= TimeSpan.FromDays(data.RecentDays)
                         && f.LastWriteLocal <= data.NowLocal;
            sb.AppendLine($"- {f.Path}｜{Format2(f.Size)}｜最近修改 {f.LastWriteLocal:yyyy-MM-dd HH:mm}{(recent ? "｜最近有修改，可能还在增长" : "")}");
        }
        sb.AppendLine();
        sb.AppendLine("## 重点位置定点测量（实测）");
        sb.AppendLine();
        if (data.FocusItems.Count == 0) sb.AppendLine("（暂无定点测量数据。）");
        foreach (var m in data.FocusItems)
            sb.AppendLine(m.Available
                ? $"- {m.Label}：{m.Path}｜{Format2(m.Size)}"
                : $"- {m.Label}：{(m.Path.Length > 0 ? m.Path + "｜" : "")}未能读取（不存在、无权限或未统计）");
        sb.AppendLine();
        sb.AppendLine("## 系统占用单列（不要混进上面三堆）");
        sb.AppendLine();
        if (data.SystemItems.Count == 0) sb.AppendLine("（暂无系统占用数据。）");
        foreach (var s in data.SystemItems)
            sb.AppendLine(s.Available
                ? $"- {s.Label}：{Format2(s.Size)}{(string.IsNullOrEmpty(s.Note) ? "" : "（" + s.Note + "）")}"
                : $"- {s.Label}：未能读取{(string.IsNullOrEmpty(s.Note) ? "" : "（" + s.Note + "）")}");
        return MaybeRedact(sb.ToString(), redact);
    }

/// <summary>字节数人话格式（与宿主 Format.Bytes 同口径：1024 进制、两位小数）。</summary>
    private static string Format2(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return $"{v:F2} {units[i]}";
    }

// ---------------- 响应提取 ----------------

/// <summary>
/// 从 OpenAI 兼容的 chat/completions 响应 JSON 里取第一条回复正文。
/// 形状不对/为空返回 null（宿主按失败降级处理，不猜、不编）。
/// </summary>
public static string? ExtractContent(string responseJson)
{
try
{
using var doc = JsonDocument.Parse(responseJson);
var root = doc.RootElement;
if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind!= JsonValueKind.Array || choices.GetArrayLength() == 0)
return null;
var first = choices[0];
if (!first.TryGetProperty("message", out var msg)) return null;
if (!msg.TryGetProperty("content", out var content) || content.ValueKind!= JsonValueKind.String) return null;
var text = content.GetString();
return string.IsNullOrWhiteSpace(text)? null: text.Trim();
}
catch { return null;}
}
}
