using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CleanerEngine;

var failures = new List<string>();
int passed = 0;
void Check(string name, bool cond, string detail = "")
{
    if (cond) { passed++; Console.WriteLine($"  PASS {name}"); }
    else { failures.Add(name); Console.WriteLine($"  FAIL {name} {detail}"); }
}

var fx = Path.Combine(Path.GetTempPath(), "cleaner-test-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(fx);
Console.WriteLine($"fixture: {fx}");

string MakeFile(string rel, int size, double ageHours)
{
    var p = Path.Combine(fx, rel);
    Directory.CreateDirectory(Path.GetDirectoryName(p)!);
    File.WriteAllBytes(p, new byte[size]);
    File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddHours(-ageHours));
    return p;
}

// ============ 1. PathSafety ============
Console.WriteLine("[PathSafety]");
var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    ["TEMP"] = Path.Combine(fx, "temp"),
    ["LocalAppData"] = Path.Combine(fx, "local"),
    ["SystemRoot"] = Path.Combine(fx, "win"),
};
var safety = new PathSafety(env);
Check("expand", safety.Expand("%TEMP%\\a\\b") == Path.Combine(fx, "temp", "a", "b"));
Check("expand-unknown-null", safety.Expand("%NOPE%\\x") == null);
Check("normalize-dotdot", PathSafety.Normalize(@"C:\a\b\..\c") == @"C:\a\c");
Check("within", PathSafety.IsWithin(@"C:\Windows\Temp\x", @"C:\Windows\Temp"));
Check("within-escape", !PathSafety.IsWithin(@"C:\Windows\Temp\..\..\etc", @"C:\Windows\Temp"));
Check("blacklist-winsxs", PathSafety.IsBlacklisted(@"C:\Windows\WinSxS\amd64\x.dll", out _));
Check("blacklist-pagefile", PathSafety.IsBlacklisted(@"C:\pagefile.sys", out _));
Check("blacklist-logindata", PathSafety.IsBlacklisted(@"C:\Users\a\AppData\Local\Google\Chrome\User Data\Default\Login Data", out _));
Check("blacklist-driverstore-seg", PathSafety.IsBlacklisted(@"D:\x\DriverStore\FileRepository\a.inf", out _));
Check("blacklist-clean-path", !PathSafety.IsBlacklisted(@"C:\Users\a\AppData\Local\Temp\x.tmp", out _));

// ============ 2. Scanner 夹具 ============
Console.WriteLine("[Scanner]");
Directory.CreateDirectory(Path.Combine(fx, "temp"));
MakeFile("temp/old.bin", 100, 72);
MakeFile("temp/new.bin", 50, 1);
MakeFile("temp/Login Data", 10, 72); // 黑名单文件名
Directory.CreateDirectory(Path.Combine(fx, "outside"));
MakeFile("outside/secret.bin", 999, 72);
try { File.CreateSymbolicLink(Path.Combine(fx, "temp", "linkdir"), Path.Combine(fx, "outside")); } catch { }
Directory.CreateDirectory(Path.Combine(fx, "temp", "DriverStore"));
MakeFile("temp/DriverStore/x.dll", 10, 72); // 黑名单目录段

var scanner = new Scanner(safety);
var tempRule = new CleanRule { Id = "t.temp", Tier = Tier.One, MinAgeHours = 48, Targets = { new RuleTarget { Root = "%TEMP%", Mode = TargetMode.Tree } } };
var r1 = scanner.ScanRule(tempRule);
Check("scan-old-hit", r1.Files.Any(f => f.Path.EndsWith("old.bin") && f.Size == 100));
Check("scan-new-skipped", !r1.Files.Any(f => f.Path.EndsWith("new.bin")) && r1.Skips.TooYoung >= 1);
Check("scan-blacklist-file", !r1.Files.Any(f => f.Path.EndsWith("Login Data")) && r1.Skips.Blacklisted >= 1);
Check("scan-blacklist-segment", !r1.Files.Any(f => f.Path.EndsWith("x.dll")));
Check("scan-symlink-not-followed", !r1.Files.Any(f => f.Path.Contains("secret.bin")) && r1.Skips.ReparseSkipped >= 1);

// 年龄门槛 + KeepNewest
Directory.CreateDirectory(Path.Combine(fx, "logs"));
MakeFile("logs/a.log", 10, 24 * 40);
MakeFile("logs/b.log", 10, 24 * 39);
MakeFile("logs/c.log", 10, 24 * 38);
var logRule = new CleanRule { Id = "t.logs", Tier = Tier.One, MinAgeHours = 720, Targets = { new RuleTarget { Root = Path.Combine(fx, "logs"), Mode = TargetMode.FilesOnly, KeepNewest = 1 } } };
var r2 = scanner.ScanRule(logRule);
Check("logs-keep-newest", r2.Files.Count == 2 && !r2.Files.Any(f => f.Path.EndsWith("c.log")), $"got {r2.Files.Count}");

// 根逃逸（Sub 含 ..）
MakeFile("escape.bin", 10, 72);
var escRule = new CleanRule { Id = "t.esc", Tier = Tier.One, MinAgeHours = 0, Targets = { new RuleTarget { Root = "%TEMP%", Sub = "..", Mode = TargetMode.Tree } } };
var r3 = scanner.ScanRule(escRule);
Check("root-escape-blocked", r3.Files.Count == 0 && r3.Skips.OutOfRoot >= 1, $"files={r3.Files.Count} oob={r3.Skips.OutOfRoot}");

// 浏览器配置通配
MakeFile("local/Browser/User Data/Profile 1/Cache/a.dat", 42, 1);
MakeFile("local/Browser/User Data/Default/Cache/b.dat", 43, 1);
var brRule = new CleanRule
{
    Id = "t.browser", Tier = Tier.One, MinAgeHours = 0,
    Targets = { new RuleTarget { Root = "%LocalAppData%\\Browser\\User Data", Sub = "*\\Cache", Mode = TargetMode.Tree } }
};
var r4 = scanner.ScanRule(brRule);
Check("browser-profile-wildcard", r4.Files.Count == 2 && r4.TotalSize == 85, $"count={r4.Files.Count} size={r4.TotalSize}");

// 进程守卫（v0.3.17.0 改判：看删分离——旧口径「进程在跑＝整项跳过、
// 清单消失」废除；扫描照常出清单，只把守卫进程记进 RunningGuards，
// 真跳过由清理侧在执行前复查）
var scanner2 = new Scanner(safety, runningProcesses: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "chrome.exe" });
var procRule = new CleanRule { Id = "t.proc", Tier = Tier.One, SkipIfProcessRunning = { "chrome.exe" }, Targets = { new RuleTarget { Root = "%TEMP%", Mode = TargetMode.Tree } } };
var r5 = scanner2.ScanRule(procRule);
Check("process-guard-scan-still-lists", r5.Files.Count > 0 && r5.RunningGuards.Contains("chrome.exe") && r5.Warnings.Count >= 1,
    $"files={r5.Files.Count} guards={r5.RunningGuards.Count}");

// ============ 3. 规则库与规格对账 ============
Console.WriteLine("[Rules vs Spec]");
var rules = RuleLoader.LoadEmbedded();
var expected = new Dictionary<string, (int Tier, bool Def)>
{
    ["temp.user"] = (1, true), ["temp.system"] = (1, true), ["logs.system"] = (1, true),
    ["prefetch"] = (2, false), ["wu.download"] = (2, false), ["deliveryopt"] = (2, false),
    ["browser.chrome.cache"] = (1, true), ["browser.edge.cache"] = (1, true), ["browser.brave.cache"] = (1, true),
    ["browser.vivaldi.cache"] = (1, true), ["browser.chromium.cache"] = (1, true), ["browser.firefox.cache"] = (1, true),
    ["browser.chrome.privacy"] = (2, false), ["browser.edge.privacy"] = (2, false), ["browser.firefox.privacy"] = (2, false),
    ["gpu.nvidia.cache"] = (2, false), ["gpu.nvidia.downloader"] = (1, true), ["gpu.intel.cache"] = (2, false), ["gpu.d3d.cache"] = (2, false),
    ["dev.npm"] = (1, true), ["dev.pnpm"] = (2, false), ["dev.yarn"] = (1, true), ["dev.nuget"] = (1, true),
    ["dev.gradle"] = (1, true), ["dev.vscode.ipch"] = (1, true),
    ["app.adobe.mediacache"] = (1, true), ["app.jianying.cache"] = (1, true), ["app.capcut.cache"] = (1, true),
    ["app.crash"] = (2, false), ["recyclebin"] = (1, true), ["thumbcache"] = (1, true),
    ["shortcuts.invalid"] = (2, false), ["uninstall.orphans"] = (3, false), ["versions.old"] = (2, false),
    ["empty.dirs"] = (3, false), ["windows.old"] = (2, false),
    // v0.1.4 新增：AMD 缓存、驱动残留、微信/QQ 专项、网易云、软媒对账补缺
    ["gpu.amd.cache"] = (2, false), ["drivers.residue"] = (2, false),
    ["wechat.cache"] = (1, true), ["wechat.files"] = (2, false),
    // v0.3.18.0：wechat.media 拆图片/视频两条（落点沿现行已实测目标）
    ["wechat.chat.images"] = (2, false), ["wechat.chat.videos"] = (2, false),
    ["qq.cache"] = (1, true),
    // v0.3.18.0 专项大改：qq.media 拆私聊图片（一档）/私聊视频（二档），缩略图
    // 缓存独立一档；qq.files 转三档仅报告，消息备份/聊天数据库新立三档仅报告
    ["qq.chat.images"] = (1, true), ["qq.chat.videos"] = (2, false), ["qq.thumbnails"] = (1, true),
    ["qq.files"] = (3, false), ["qq.msgbackup"] = (3, false), ["qq.databases"] = (3, false),
    // v0.3.17.0：QQ 群内容拆三挡（群图片一档/群视频二档/群文件三档仅报告），旧 qq.group 退役
    ["qq.group.images"] = (1, true), ["qq.group.videos"] = (2, false), ["qq.group.files"] = (3, false),
    // v0.3.21.0 结构补齐：QQ NT 图片（一档）/视频（二档）可清，NT 文件/语音/
    // 表情/数据库＋经典语音五项仅报告；微信迁移数据/备份两项仅报告
    ["qq.nt.images"] = (1, true), ["qq.nt.videos"] = (2, false),
    ["qq.nt.files"] = (3, false), ["qq.nt.voices"] = (3, false), ["qq.nt.emoji"] = (3, false),
    ["qq.nt.databases"] = (3, false), ["qq.audio"] = (3, false),
    ["wechat.migrate"] = (3, false), ["wechat.backup"] = (3, false),
    ["media.cloudmusic"] = (1, true), ["media.qqmusic"] = (1, true),
    ["social.telegram"] = (1, true), ["social.whatsapp"] = (1, true),
    // v0.2.1 规则包补齐：钉钉/飞书/企业微信/LINE 只收缓存（一档默认勾）
    ["social.dingtalk"] = (1, true), ["social.feishu"] = (1, true), ["social.wxwork"] = (1, true), ["social.line"] = (1, true),
    ["sys.dumps"] = (2, false), ["sys.fontcache"] = (1, true), ["sys.searchindex"] = (2, false),
    ["sys.rdpcache"] = (1, true), ["defender.history"] = (1, false), ["defender.sigbackup"] = (2, false),
    ["store.cache"] = (1, true), ["store.localcache"] = (2, false), ["sys.dlprogfiles"] = (1, true),
    // v0.3.4 新增：豆包更新残留、罗技 depots/cache、AMD 遥测、uv/pip、BITS 队列（后四条来源：肥鱼对照）
    ["app.doubao.update"] = (2, false), ["app.lghub.depots"] = (2, false), ["app.lghub.cache"] = (2, false),
    ["gpu.amd.ppc"] = (1, true), ["dev.uv"] = (1, true), ["dev.pip"] = (1, true), ["wu.bits"] = (2, false),
    // v0.3.4.3 新增：Apple 安装包残留、安全软件补丁残留（清理大师对照，补丁两条现行落点已核实）、
    // Teams/Slack/Discord 缓存与日志、Spotify 缓存、OneDrive 日志（JIEKE 对照）
    ["app.apple.installercache"] = (2, false), ["app.360safe.hotfix"] = (2, false), ["app.qqpcmgr.hotfix"] = (2, false),
    ["social.teams"] = (1, true), ["social.teams.logs"] = (1, true),
    ["social.slack"] = (1, true), ["social.slack.logs"] = (1, true),
    ["social.discord"] = (1, true), ["social.discord.logs"] = (1, true),
    ["media.spotify"] = (2, false), ["app.onedrive.logs"] = (1, true),
    // v0.3.4.5 新增：规则挖掘 A 组 16 条（winapp2/官方文档/公开实测对照）
    ["browser.opera.cache"] = (1, true), ["game.epic.cache"] = (2, false),
    ["game.steam.cache"] = (1, true), ["game.steam.shadercache"] = (2, false), ["game.steam.packages"] = (2, false),
    ["game.battlenet.cache"] = (2, false), ["dev.githubdesktop"] = (1, true), ["dev.vscode.cache"] = (1, true),
    ["dev.visualstudio"] = (1, true), ["dev.jetbrains.caches"] = (1, true), ["dev.docker.logs"] = (1, true),
    ["app.wps.webcache"] = (2, false), ["game.wegame.cache"] = (2, false), ["media.bilibili.cache"] = (1, true),
    ["media.tencentvideo.cache"] = (2, false), ["app.baidunetdisk.cache"] = (2, false),
    // v0.3.4.6 新增：飞书登录状态从飞书缓存拆出（二档默认不勾）
    ["social.feishu.login"] = (2, false),
    // v0.3.5.0 新增：开发缓存补齐（官方文档对照）；pnpm 共享 store 降二档、Gradle 放宽到整个 caches
    ["dev.cargo"] = (1, true), ["dev.go.modcache"] = (2, false), ["dev.maven"] = (2, false),
    ["dev.conda"] = (1, true), ["dev.composer"] = (1, true), ["dev.nuget.packages"] = (2, false),
    // v0.3.5.1 新增：异常膨胀日志（按大小兜底）＋网盘批（阿里/夸克×2/迅雷看看/坚果云日志）
    ["logs.oversized"] = (2, false),
    ["app.aliyundrive.cache"] = (1, true), ["app.quark.cache"] = (2, false), ["app.quark.profilecache"] = (1, true),
    ["app.thunder.vodcache"] = (1, true), ["app.nutstore.logs"] = (1, true),
    // v0.3.5.1 追加：NVIDIA App 更新包残留（与 Downloader 同口径一档；变体路径单源不收）
    ["gpu.nvidia.appupdates"] = (1, true),
    // v0.3.6.0 包二：FluentCleaner 吸收批 19 项（逐条双源互证，QQ/360 浏览器自研）
    ["app.powertoys.logs"] = (1, true), ["app.zoom.cache"] = (1, true), ["app.ea.cache"] = (1, true),
    ["app.gog.cache"] = (1, true), ["app.riot.logs"] = (1, true), ["app.obs.logs"] = (1, true),
    ["app.dropbox.logs"] = (1, true), ["app.googledrive.cache"] = (1, true), ["app.vlc.cache"] = (1, true),
    ["app.teamviewer.logs"] = (1, true), ["app.anydesk.logs"] = (1, true), ["app.sumatra.cache"] = (1, true),
    ["app.libreoffice.cache"] = (1, true), ["app.claudecode.cache"] = (1, true),
    ["browser.qq.cache"] = (1, true), ["browser.360.cache"] = (1, true), ["app.samsungmagician.cache"] = (1, true),
    ["app.ubisoft.cache"] = (2, false), ["app.foxit.cache"] = (2, false),
    // v0.3.6.0 包二：VolumeCache 系统委托 11 项（二档默认不勾、系统接口执行）
    ["sys.vc.driverpackages"] = (2, false), ["sys.vc.esd"] = (2, false), ["sys.vc.languagepack"] = (2, false),
    ["sys.vc.branchcache"] = (2, false), ["sys.vc.tempsetup"] = (2, false), ["sys.vc.upgradediscarded"] = (2, false),
    ["sys.vc.chkdisk"] = (2, false), ["sys.vc.tempsync"] = (2, false), ["sys.vc.feedbackhub"] = (2, false),
    ["sys.vc.diagdata"] = (2, false), ["sys.vc.resetlogs"] = (2, false),
    // v0.3.7.0 新增：异常膨胀转储（二档单独确认）、Dell 快照与模拟器数据（三档仅报告）
    ["dumps.oversized"] = (2, false), ["dell.saremediation"] = (3, false), ["emulators.data"] = (3, false),
    // v0.3.7.9 新增：B 站评论区狩猎 6 条（WeMeet/DaVinci/Filmora 日志二档；
    // MobileSync 备份/Ollama 模型/剪映草稿三档仅报告）
    ["social.wemeet.logs"] = (2, false), ["app.davinci.logs"] = (2, false), ["app.filmora.logs"] = (2, false),
    ["apple.mobilesync.backup"] = (3, false), ["dev.ollama.models"] = (3, false), ["app.jianying.drafts"] = (3, false),
    // v0.3.8 新增：WPS 云文档副本三档仅报告；QQ 拼音词库旧备份二档（时间戳名＋留最新 2 份）
    ["app.wps.cloudfiles"] = (3, false), ["app.qqpinyin.dictbackup"] = (2, false),
    // v0.3.8.1 新增：双源狩猎 8 条（B 站二轮 5＋GitHub 扫尾 3；传递优化不另立、商店 LocalCache 不重复立项）
    ["app.dropbox.cache"] = (2, false), ["app.teamviewer.cache"] = (1, true), ["app.riot.crashes"] = (1, true),
    ["app.photoshop.cache"] = (2, false), ["app.itunes.cache"] = (2, false), ["store.statecache"] = (2, false),
    ["app.office.otele"] = (2, false), ["sys.actioncenter.cache"] = (2, false),
    // v0.3.8.4 新增：录屏/录像堆积报告批 7 条（全部三档仅报告——录屏是用户成果，
    // 只报大小、永不给删除入口；大视频兜底与膨胀日志/转储同机制但定三档）
    ["steam.gamerecordings"] = (3, false), ["gamebar.captures"] = (3, false), ["amd.relive"] = (3, false),
    ["bandicam.output"] = (3, false), ["lol.replays"] = (3, false), ["lol.highlights"] = (3, false),
    ["videos.oversized"] = (3, false),
    // v0.3.8.5 新增：路径情报批 32 条（MangoDisk 拆解可学项，逐条互证后立规；
    // 浏览器/Electron 缓存一档、开发与工具缓存二档、模型/离线视频/下载残件/
    // 项目产物四条三档仅报告）
    ["browser.2345.cache"] = (1, true), ["browser.uc.cache"] = (1, true), ["browser.sogou.cache"] = (1, true),
    ["browser.arc.cache"] = (1, true), ["browser.helium.cache"] = (1, true), ["browser.zen.cache"] = (1, true),
    ["browser.gecko.cache"] = (1, true),
    ["dev.browser-automation"] = (2, false), ["dev.puppeteer"] = (2, false), ["dev.huggingface.xet"] = (2, false),
    ["dev.android.cache"] = (2, false), ["dev.ccache"] = (2, false), ["dev.jvm-tools"] = (2, false),
    ["dev.python-tools"] = (2, false), ["dev.node-tools"] = (2, false), ["dev.misc-tools"] = (2, false),
    ["dev.docker.cache"] = (1, true),
    ["app.codex.cache"] = (1, true), ["app.figma.cache"] = (1, true), ["app.obsidian.cache"] = (1, true),
    ["app.insomnia.cache"] = (1, true), ["app.notion.cache"] = (1, true), ["app.notion.swcache"] = (2, false),
    ["app.postman.cache"] = (1, true), ["app.signal.cache"] = (1, true), ["app.vesktop.cache"] = (1, true),
    ["app.sogouinput.cefcache"] = (2, false), ["app.webcastmate.updater"] = (2, false),
    ["ai.models.storage"] = (3, false), ["media.offlinevideos"] = (3, false),
    ["downloads.stale"] = (3, false), ["dev.project-artifacts"] = (3, false),
    // v0.3.9.0 新增：被遗忘的压缩包（三档仅报告，Special 按类型兜底）
    ["archives.forgotten"] = (3, false),
    // v0.3.14.0 新增：单源情报仅报告转正批 8 条（全部三档仅报告、默认不勾；
    // 模拟器与 Ollama 早在 v0.3.7.0/.7.9 已有，本批不重复立项）
    ["app.qianwen.report"] = (3, false), ["app.bcut.cache"] = (3, false),
    ["app.huya.residue"] = (3, false), ["app.foxit.addon"] = (3, false),
    ["gpu.nvidia.applogs"] = (3, false), ["dev.crashreportclient.logs"] = (3, false),
    ["game.wegame.recordings"] = (3, false), ["wechat.radium"] = (3, false),
    // v0.3.15.0 新增：立项批 5 条（Cursor 一档；QQ音乐 Local/新 Teams/ToDesk/
    // 虚幻 DDC 二档）＋大体量仅报告 4 件＋Discord Clips（三档仅报告）
    ["dev.cursor.cache"] = (1, true), ["media.qqmusic.localcache"] = (2, false),
    ["social.teams.new"] = (2, false), ["app.todesk.logs"] = (2, false),
    ["dev.unreal.ddc"] = (2, false), ["sys.wsl.vhdx"] = (3, false),
    ["dev.docker.vhdx"] = (3, false), ["sys.packagecache"] = (3, false),
    ["dev.vs.packages"] = (2, false), ["social.discord.clips"] = (3, false), // v0.3.29.0 改判：dev.vs.packages 三档仅报告升二档可删
    // v0.3.16.0 攒批：靠谱可清 7 条 + 仅报告 21 条（形状细验在第 22 节）
    ["social.whatsapp.new"] = (1, true), ["social.whatsapp.transfers"] = (2, false),
    ["dev.trae.cache"] = (1, true), ["media.douyin.cache"] = (2, false),
    ["app.baidunetdisk.updatepkgs"] = (2, false), ["dev.java.cache"] = (2, false),
    ["app.doubao.webcache"] = (2, false),
    ["sys.eventlogs.report"] = (3, false), ["sys.patchcache.report"] = (3, false),
    ["app.officectr.report"] = (3, false), ["sys.widgets.cache"] = (3, false),
    ["dev.ngen.report"] = (3, false), ["media.spotify.store.report"] = (3, false),
    ["ai.kimi.updater.report"] = (3, false), ["app.doubao.cache.report"] = (3, false),
    ["app.doubao.hotfix.report"] = (3, false), ["dev.codex.cache.report"] = (3, false),
    ["social.wemeet.recordings.report"] = (3, false), ["sys.java.installcache.report"] = (3, false),
    ["sys.diagtrack.etl"] = (3, false), ["sys.uso.logs"] = (3, false),
    // v0.3.26.0 新增：权限记录日志（CapabilityAccessManager.db-wal）异常膨胀仅报告
    ["sys.capabilityaccess.wal.report"] = (3, false),
    // v0.3.28.0 新增：Win11 时点还原占用仅报告
    ["sys.pointintime.restore.report"] = (3, false),
    // v0.3.28.2 新增：浏览器端侧 AI 模型仅报告 2 条（自学轮 r23 触线候选，用户批准入列）
    ["browser.chrome.ondemandmodel.report"] = (3, false), ["browser.edge.ondemandmodel.report"] = (3, false),
    ["app.office.filecache"] = (3, false), ["app.sunlogin.logs"] = (3, false),
    ["media.iqiyi.cache"] = (3, false), ["dev.jetbrains.logs.report"] = (3, false),
    ["browser.metrics.report"] = (3, false), ["app.kuwo.cache"] = (3, false),
    ["ai.yuanbao.report"] = (3, false),
    // v0.3.29.0 规则八件新增 6 条（VS 升档与 CapCut 并入 versions.old 不增条数）
    ["dev.codex.runtime.report"] = (3, false), ["app.kodi.thumbnails"] = (2, false),
    ["app.lightroom.previews.report"] = (3, false), ["app.cameraraw.cache"] = (2, false),
    ["sys.sandbox.containers.report"] = (3, false), ["app.autodesk.installer"] = (2, false)
};
Check("rules-count", rules.Count == expected.Count, $"actual={rules.Count} expected={expected.Count}");
foreach (var (id, (tier, def)) in expected)
{
    var rule = rules.FirstOrDefault(r => r.Id == id);
    Check($"rule-{id}", rule != null && (int)rule.Tier == tier && rule.DefaultChecked == def && rule.Description.Length > 0,
        rule == null ? "missing" : $"tier={(int)rule.Tier} def={rule.DefaultChecked}");
}
var wo = rules.First(r => r.Id == "windows.old");
Check("windows.old-separate-confirm", wo.SeparateConfirm && wo.NeedsAdmin);
var rb = rules.First(r => r.Id == "recyclebin");
Check("recyclebin-noquarantine", rb.NoQuarantine && rb.Special == "recyclebin");
Check("tier3-report-only-specials", rules.Where(r => r.Tier == Tier.Three).All(r => r.Targets.Count == 0));
// v0.3.5.0 开发规则边界：NuGet 下载缓存不许吞全局包目录、conda 只收 tarball/索引缓存、Cargo 不许碰 bin
var ngc = rules.First(r => r.Id == "dev.nuget");
Check("nuget-cache-not-packages", ngc.Targets.All(t => !t.Sub.Contains("packages")));
var conda = rules.First(r => r.Id == "dev.conda");
Check("conda-tarballs-only", conda.Targets.All(t =>
    (t.Mode == TargetMode.FilesOnly && (t.FilePattern == "*.tar.bz2" || t.FilePattern == "*.conda"))
    || (t.Mode == TargetMode.Tree && t.Sub == @"pkgs\cache")));
var cargo = rules.First(r => r.Id == "dev.cargo");
Check("cargo-no-bin", cargo.Targets.All(t => !t.Sub.Contains("bin")));
var gom = rules.First(r => r.Id == "dev.go.modcache");
Check("go-modcache-scope", gom.Targets.Count == 1 && gom.Targets[0].Sub == @"pkg\mod");

// v0.3.5.1 异常膨胀日志：规则形状（Special 处理器、无路径目标、二档单独确认）
var bol = rules.First(r => r.Id == "logs.oversized");
Check("biglogs-rule-shape", bol.Special == "big-logs" && bol.SeparateConfirm && bol.Targets.Count == 0 && bol.Group == "系统");
// 日志名判定：只收 .log 与 .log.<数字>/.log.old 轮转，备份/压缩/近似名一律不收
Check("biglogs-name-plain", SpecialJudges.IsOversizedLogName("a.log") && SpecialJudges.IsOversizedLogName("A.LOG"));
Check("biglogs-name-rot-num", SpecialJudges.IsOversizedLogName("a.log.1") && SpecialJudges.IsOversizedLogName("a.log.12"));
Check("biglogs-name-rot-old", SpecialJudges.IsOversizedLogName("a.log.old") && SpecialJudges.IsOversizedLogName("a.log.OLD"));
Check("biglogs-name-not-bak", !SpecialJudges.IsOversizedLogName("a.log.bak") && !SpecialJudges.IsOversizedLogName("a.log.gz"));
Check("biglogs-name-not-lookalike", !SpecialJudges.IsOversizedLogName("catalog") && !SpecialJudges.IsOversizedLogName("a.log1")
    && !SpecialJudges.IsOversizedLogName("a.txt") && !SpecialJudges.IsOversizedLogName("a.log.") && !SpecialJudges.IsOversizedLogName(""));
// 阈值边界：1 GiB 整（含）命中、差 1 字节不命中；名字不对再大也不命中
const long GiB = 1024L * 1024 * 1024;
Check("biglogs-threshold-below", !SpecialJudges.IsOversizedLog(GiB - 1, "a.log"));
Check("biglogs-threshold-exact", SpecialJudges.IsOversizedLog(GiB, "a.log") && SpecialJudges.IsOversizedLog(50 * GiB, "ace.log"));
Check("biglogs-threshold-name-gate", !SpecialJudges.IsOversizedLog(2 * GiB, "a.txt"));
// 分流判定：装得下进隔离区（含恰好装满）、装不下直删、无上限恒隔离、已用量超上限直删
Check("biglogs-disp-fits", SpecialJudges.DecideOversizedLogDisposal(500L * 1024 * 1024, 20 * GiB, 0) == SpecialJudges.OversizedLogDisposal.Quarantine);
Check("biglogs-disp-exact-fit", SpecialJudges.DecideOversizedLogDisposal(20 * GiB, 20 * GiB, 0) == SpecialJudges.OversizedLogDisposal.Quarantine);
Check("biglogs-disp-over-by-one", SpecialJudges.DecideOversizedLogDisposal(20 * GiB + 1, 20 * GiB, 0) == SpecialJudges.OversizedLogDisposal.DirectDelete);
Check("biglogs-disp-50g", SpecialJudges.DecideOversizedLogDisposal(50 * GiB, 20 * GiB, 0) == SpecialJudges.OversizedLogDisposal.DirectDelete);
Check("biglogs-disp-unlimited", SpecialJudges.DecideOversizedLogDisposal(50 * GiB, 0, 0) == SpecialJudges.OversizedLogDisposal.Quarantine);
Check("biglogs-disp-used-over", SpecialJudges.DecideOversizedLogDisposal(GiB, 20 * GiB, 25 * GiB) == SpecialJudges.OversizedLogDisposal.DirectDelete
    && SpecialJudges.DecideOversizedLogDisposal(15 * GiB, 20 * GiB, 10 * GiB) == SpecialJudges.OversizedLogDisposal.DirectDelete);
// 专清整批分流（v0.3.22.0）：装得下整批进隔离区（含恰好装满）、超上限整批直删、无上限恒隔离
Check("batch-disp-fits", SpecialJudges.DecideBatchDisposal(10 * GiB, 20 * GiB, 0) == SpecialJudges.BatchDisposal.Quarantine);
Check("batch-disp-exact-fit", SpecialJudges.DecideBatchDisposal(20 * GiB, 20 * GiB, 0) == SpecialJudges.BatchDisposal.Quarantine);
Check("batch-disp-over-by-one", SpecialJudges.DecideBatchDisposal(20 * GiB + 1, 20 * GiB, 0) == SpecialJudges.BatchDisposal.DirectDelete);
Check("batch-disp-112g", SpecialJudges.DecideBatchDisposal(112 * GiB, 20 * GiB, 0) == SpecialJudges.BatchDisposal.DirectDelete);
Check("batch-disp-unlimited", SpecialJudges.DecideBatchDisposal(112 * GiB, 0, 0) == SpecialJudges.BatchDisposal.Quarantine);
// 选择逻辑：合成全盘记录——命中/小文件漏/大非日志漏/黑名单计数/去重/降序/目录跳过
var synthetic = new List<RawEntry>
{
    new() { FullPath = @"C:\a\big.log", Size = 2 * GiB },
    new() { FullPath = @"C:\a\small.log", Size = 1024 * 1024 },
    new() { FullPath = @"C:\a\big.txt", Size = 5 * GiB },
    new() { FullPath = @"C:\Windows\WinSxS\x.log", Size = 3 * GiB },
    new() { FullPath = @"C:\a\big.log", Size = 2 * GiB },
    new() { FullPath = @"C:\b\huge.log.1", Size = 10 * GiB },
    new() { FullPath = @"C:\c\dir.log", Size = 9 * GiB, IsDir = true },
};
var (selHits, selBlack) = SpecialJudges.SelectOversizedLogs(synthetic);
Check("biglogs-select-count", selHits.Count == 2, $"hits={selHits.Count}");
Check("biglogs-select-order", selHits.Count == 2 && selHits[0].FullPath.EndsWith("huge.log.1") && selHits[1].FullPath.EndsWith("big.log"));
Check("biglogs-select-blacklisted", selBlack == 1, $"black={selBlack}");

// 恶意规则指向黑名单：引擎直接拦截（字符串层）
Check("malicious-rule-winsxs", PathSafety.IsBlacklisted(@"C:\Windows\WinSxS", out _));
// 聊天数据库硬保护：微信/QQ 的聊天库文件名在任意目录下都必须被黑名单拦住
Check("chatdb-blacklist", PathSafety.IsBlacklisted(@"C:\Users\x\Documents\WeChat Files\wxid_1\Msg\MicroMsg.db", out _)
    && PathSafety.IsBlacklisted(@"C:\Users\x\Documents\Tencent Files\12345\Msg3.0.db", out _));

// ============ 4. 隔离区闭环（1000 文件） ============
Console.WriteLine("[Ji Regret Box]");
var qroot = Path.Combine(fx, "Ji Regret Box");
var qsrc = Path.Combine(fx, "qsrc");
Directory.CreateDirectory(qsrc);
var hashes = new Dictionary<string, string>();
var rnd = new Random(42);
for (int i = 0; i < 1000; i++)
{
    var p = Path.Combine(qsrc, $"f{i:D4}.bin");
    var data = new byte[rnd.Next(1, 2000)];
    rnd.NextBytes(data);
    File.WriteAllBytes(p, data);
    hashes[p] = Convert.ToHexString(SHA256.HashData(data));
}
var store = new QuarantineStore(qroot);
var batch = store.CreateBatch("selftest");
var move = store.MoveIn(batch, hashes.Keys.Select(p => (p, "t.rule", "测试项")));
Check("Ji Regret Box-move-1000", move.Moved == 1000 && move.Failed == 0, $"moved={move.Moved} failed={move.Failed}");
Check("Ji Regret Box-sources-gone", hashes.Keys.All(p => !File.Exists(p)));
var listed = store.ListBatches();
Check("Ji Regret Box-manifest", listed.Count == 1 && listed[0].Entries.Count == 1000 && listed[0].TotalSize == hashes.Keys.Sum(p => new FileInfo(Path.Combine(batch.Dir, "files", QuarantineStore.ToStoredRelative(p))).Length));
// 冲突：先手动占位一个原路径
var victim = hashes.Keys.First();
File.WriteAllBytes(victim, new byte[] { 1, 2, 3 });
var restore = store.Restore(batch);
Check("Ji Regret Box-restore-conflict", restore.Conflicts == 1 && restore.Restored == 999, $"restored={restore.Restored} conflicts={restore.Conflicts} failed={restore.Failed}");
Check("Ji Regret Box-conflict-not-overwritten", File.ReadAllBytes(victim).SequenceEqual(new byte[] { 1, 2, 3 }));
bool hashOk = hashes.Where(kv => kv.Key != victim).All(kv => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(kv.Key))) == kv.Value);
Check("Ji Regret Box-restore-hash-match", hashOk);
File.Delete(victim);
var restore2 = store.Restore(batch);
Check("Ji Regret Box-restore-after-unblock", restore2.Restored == 1 && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(victim))) == hashes[victim]);
store.Purge(batch);
Check("Ji Regret Box-purge", !Directory.Exists(batch.Dir) && store.ListBatches().Count == 0);

// 历史
var hist = new HistoryStore(Path.Combine(fx, "data"));
hist.Append(new HistoryStore.Record { Kind = "clean", Summary = "测试", Bytes = 123 });
Check("history-roundtrip", hist.ReadAll().Count == 1 && hist.ReadAll()[0].Bytes == 123);

// ============ 5. 特殊判定 ============
Console.WriteLine("[SpecialJudges]");
Check("shortcut-invalid", SpecialJudges.JudgeShortcut(@"C:\Users\a\Desktop\x.lnk", _ => false, _ => SpecialJudges.DriveKind.Fixed) == SpecialJudges.ShortcutVerdict.Invalid);
Check("shortcut-valid", SpecialJudges.JudgeShortcut(@"C:\a\b.exe", _ => true, _ => SpecialJudges.DriveKind.Fixed) == SpecialJudges.ShortcutVerdict.Valid);
Check("shortcut-removable-exempt", SpecialJudges.JudgeShortcut(@"E:\a\b.exe", _ => false, _ => SpecialJudges.DriveKind.Removable) == SpecialJudges.ShortcutVerdict.Exempt);
Check("shortcut-missing-drive-exempt", SpecialJudges.JudgeShortcut(@"Z:\a\b.exe", _ => false, _ => SpecialJudges.DriveKind.Missing) == SpecialJudges.ShortcutVerdict.Exempt);
Check("shortcut-unc-exempt", SpecialJudges.JudgeShortcut(@"\\server\share\b.exe", _ => false, _ => SpecialJudges.DriveKind.Network) == SpecialJudges.ShortcutVerdict.Exempt);
var oldDirs = SpecialJudges.JudgeOldVersionDirs(new[] { ("120.0.0.1", true), ("119.0.0.2", false), ("118.0.0.3", false), ("SetupMetrics", false) });
Check("edge-old-versions", oldDirs.Count == 2 && oldDirs.Contains("119.0.0.2"));
Check("edge-versions-undetermined", SpecialJudges.JudgeOldVersionDirs(new[] { ("120.0.0.1", false) }).Count == 0);
// 剪映式（v0.3.4）：每代都是完整程序，版本号最高者为现行
var jyOld = SpecialJudges.JudgeOldVersionDirsByHighest(new[] { ("5.9.0", true), ("6.0.0", true), ("6.5.0", true), ("Service", false) });
Check("jianying-old-versions", jyOld.Count == 2 && jyOld.Contains("5.9.0") && jyOld.Contains("6.0.0"), $"got {string.Join(",", jyOld)}");
Check("jianying-numeric-order", SpecialJudges.JudgeOldVersionDirsByHighest(new[] { ("9.0.0", true), ("10.0.0", true) }).SequenceEqual(new[] { "9.0.0" }));
Check("jianying-single-gen", SpecialJudges.JudgeOldVersionDirsByHighest(new[] { ("6.5.0", true) }).Count == 0);
Check("jianying-incomplete-newest", SpecialJudges.JudgeOldVersionDirsByHighest(new[] { ("5.9.0", true), ("6.0.0", false) }).Count == 0);
Check("jianying-nonversion-ignored", SpecialJudges.JudgeOldVersionDirsByHighest(new[] { ("5.9.0", true), ("6.0.0", true), ("backup", true) }).SequenceEqual(new[] { "5.9.0" }));
var orphan = new SpecialJudges.UninstallEntryInfo { DisplayName = "Gone App", UninstallString = "\"C:\\Program Files\\Gone\\unins.exe\" /S", InstallLocation = @"C:\Program Files\Gone" };
Check("orphan-yes", SpecialJudges.IsOrphanedUninstallEntry(orphan, _ => false));
Check("orphan-no-exe-exists", !SpecialJudges.IsOrphanedUninstallEntry(orphan, p => p.EndsWith("unins.exe")));
var kb = new SpecialJudges.UninstallEntryInfo { DisplayName = "KB5034441 Update", UninstallString = "\"C:\\gone\\u.exe\"" };
Check("orphan-kb-skipped", !SpecialJudges.IsOrphanedUninstallEntry(kb, _ => false));
Check("leftover-dir", SpecialJudges.IsLeftoverEmptyDir("GoneApp", new[] { "Other App", "Chrome" }));
Check("leftover-dir-installed", !SpecialJudges.IsLeftoverEmptyDir("Chrome", new[] { "Google Chrome" }));

// ============ 6. 空间分析 ============
Console.WriteLine("[SpaceAnalysis]");
var raw = new List<RawEntry>
{
    new() { FullPath = @"C:\A", IsDir = true },
    new() { FullPath = @"C:\A\B", IsDir = true },
    new() { FullPath = @"C:\C", IsDir = true },
    new() { FullPath = @"C:\A\f1.bin", Size = 100, Allocated = 4096 },
    new() { FullPath = @"C:\A\B\f2.bin", Size = 300, Allocated = 4096 },
    new() { FullPath = @"C:\C\f3.txt", Size = 200, Allocated = 4096 },
    new() { FullPath = @"C:\r.dat", Size = 50, Allocated = 4096 },
};
var tree = SpaceAnalyzer.BuildTree(@"C:\", raw);
Check("tree-total", tree.TotalSize == 650 && tree.FileCount == 4 && tree.DirCount == 3, $"size={tree.TotalSize} files={tree.FileCount} dirs={tree.DirCount}");
var nodeA = tree.Children.First(c => c.Name == "A");
Check("tree-nodeA", nodeA.TotalSize == 400);
Check("tree-percent", Math.Abs(nodeA.Children.First(c => c.Name == "B").PercentOfParent - 75.0) < 0.01);
var ext = SpaceAnalyzer.BuildExtensionStats(tree);
Check("ext-stats", ext.Count == 3 && ext[0].Extension == ".bin" && ext[0].Size == 400 && ext[0].FileCount == 2);
Check("ext-colors-distinct", ext.Select(e => e.ColorHex).Distinct().Count() == ext.Count);
var top = tree.AllFiles().OrderByDescending(f => f.Size).ToList();
Check("top-files", top[0].Name == "f2.bin" && top[1].Name == "f3.txt");

// Walker 对账
var wroot = Path.Combine(fx, "wtree");
MakeFile("wtree/sub/a.bin", 100, 1);
MakeFile("wtree/b.bin", 200, 1);
var walked = DirectoryWalker.Walk(wroot);
var wtree = SpaceAnalyzer.BuildTree(wroot, walked);
Check("walker-total", wtree.TotalSize == 300 && wtree.FileCount == 2, $"size={wtree.TotalSize} files={wtree.FileCount}");

// Treemap
var items = new List<(string, long, object?)> { ("a", 500, null), ("b", 300, null), ("c", 200, null), ("d", 100, null), ("e", 50, null) };
var layout = Treemap.Layout(items, 0, 0, 100, 100);
double areaSum = layout.Sum(i => i.Rect.W * i.Rect.H);
Check("treemap-area", Math.Abs(areaSum - 10000) < 1.0, $"area={areaSum}");
bool overlap = false;
for (int i = 0; i < layout.Count; i++) for (int j = i + 1; j < layout.Count; j++)
{
    var a = layout[i].Rect; var b = layout[j].Rect;
    double ox = Math.Max(0, Math.Min(a.X + a.W, b.X + b.W) - Math.Max(a.X, b.X));
    double oy = Math.Max(0, Math.Min(a.Y + a.H, b.Y + b.H) - Math.Max(a.Y, b.Y));
    if (ox * oy > 0.01) overlap = true;
}
Check("treemap-no-overlap", !overlap);
Check("treemap-in-bounds", layout.All(i => i.Rect.X >= -0.001 && i.Rect.Y >= -0.001 && i.Rect.X + i.Rect.W <= 100.001 && i.Rect.Y + i.Rect.H <= 100.001));

// ============ 7. MFT 解析（合成记录） ============
Console.WriteLine("[MFT]");
byte[] MakeRecord(long parent, string name, bool isDir, long dataSize, long dataAlloc, byte ns = 1, bool inUse = true, bool corrupt = false)
{
    var rec = new byte[1024];
    Encoding.ASCII.GetBytes("FILE").CopyTo(rec, 0);
    BitConverter.GetBytes((ushort)48).CopyTo(rec, 4);   // USA offset
    BitConverter.GetBytes((ushort)3).CopyTo(rec, 6);    // USA count
    BitConverter.GetBytes((ushort)56).CopyTo(rec, 20);  // first attr offset
    BitConverter.GetBytes((ushort)((inUse ? 1 : 0) | (isDir ? 2 : 0))).CopyTo(rec, 22);
    ushort seq = 0x1234;
    BitConverter.GetBytes(seq).CopyTo(rec, 48);
    // 扇区尾原值 0，USA 里存 0；扇区尾写 seq
    BitConverter.GetBytes((ushort)0).CopyTo(rec, 50);
    BitConverter.GetBytes((ushort)0).CopyTo(rec, 52);
    BitConverter.GetBytes(seq).CopyTo(rec, 510);
    BitConverter.GetBytes(seq).CopyTo(rec, 1022);
    if (corrupt) BitConverter.GetBytes((ushort)0x9999).CopyTo(rec, 1022);

    int pos = 56;
    // $FILE_NAME
    var nameBytes = Encoding.Unicode.GetBytes(name);
    int fnContentLen = 66 + nameBytes.Length;
    int fnLen = 24 + fnContentLen;
    BitConverter.GetBytes((uint)0x30).CopyTo(rec, pos);
    BitConverter.GetBytes(fnLen).CopyTo(rec, pos + 4);
    rec[pos + 8] = 0; // resident
    BitConverter.GetBytes(fnContentLen).CopyTo(rec, pos + 16);
    BitConverter.GetBytes((ushort)24).CopyTo(rec, pos + 20);
    int c = pos + 24;
    BitConverter.GetBytes(parent).CopyTo(rec, c);
    BitConverter.GetBytes(DateTime.UtcNow.AddDays(-2).ToFileTimeUtc()).CopyTo(rec, c + 8);
    BitConverter.GetBytes(DateTime.UtcNow.AddDays(-1).ToFileTimeUtc()).CopyTo(rec, c + 16);
    BitConverter.GetBytes((uint)(isDir ? 0x10000000 : 0x20)).CopyTo(rec, c + 56);
    rec[c + 64] = (byte)name.Length;
    rec[c + 65] = ns;
    nameBytes.CopyTo(rec, c + 66);
    pos += fnLen;
    // $DATA（非驻留）
    if (!isDir)
    {
        BitConverter.GetBytes((uint)0x80).CopyTo(rec, pos);
        BitConverter.GetBytes(64).CopyTo(rec, pos + 4);
        rec[pos + 8] = 1; // non-resident
        BitConverter.GetBytes(dataAlloc).CopyTo(rec, pos + 40);
        BitConverter.GetBytes(dataSize).CopyTo(rec, pos + 48);
        BitConverter.GetBytes(dataSize).CopyTo(rec, pos + 56);
        pos += 64;
    }
    BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(rec, pos);
    return rec;
}
var ms = new MemoryStream();
ms.Write(MakeRecord(5, ".", true, 0, 0));            // rec 0 占位（实际根是 5，这里只测解析路径拼接用后面的序号）
ms.Write(MakeRecord(5, "pad1", true, 0, 0));
ms.Write(MakeRecord(5, "pad2", true, 0, 0));
ms.Write(MakeRecord(5, "pad3", true, 0, 0));
ms.Write(MakeRecord(5, "pad4", true, 0, 0));
ms.Write(MakeRecord(5, ".", true, 0, 0));            // rec 5 = 根
ms.Write(MakeRecord(5, "Docs", true, 0, 0));         // rec 6
ms.Write(MakeRecord(6, "hello.txt", false, 5000, 8192)); // rec 7
ms.Write(MakeRecord(5, "dead.bin", false, 1, 4096, inUse: false)); // rec 8 未使用
ms.Write(MakeRecord(5, "bad.bin", false, 1, 4096, corrupt: true)); // rec 9 损坏
ms.Position = 0;
var mftEntries = MftParser.ReadAll(ms, 1024);
var hello = mftEntries.FirstOrDefault(e => e.Name == "hello.txt");
Check("mft-parse-file", hello != null && hello.Size == 5000 && hello.Allocated == 8192 && hello.ParentRecord == 6 && !hello.IsDirectory);
Check("mft-parse-dir", mftEntries.Any(e => e.Name == "Docs" && e.IsDirectory));
Check("mft-skip-unused-corrupt", !mftEntries.Any(e => e.Name is "dead.bin" or "bad.bin"));
var mftRaw = MftParser.ToRawEntries(mftEntries, @"C:\");
Check("mft-path-join", mftRaw.Any(r => r.FullPath == @"C:\Docs\hello.txt"), string.Join(";", mftRaw.Select(r => r.FullPath).Take(10)));
var mftTree = SpaceAnalyzer.BuildTree(@"C:\", mftRaw);
Check("mft-tree-total", mftTree.TotalSize == 5000, $"size={mftTree.TotalSize}");

// ============ 7a2. 残留全景：已删记录旁路收集 + 汇总 + 缓存抠图 + VolumeCache 映射（v0.3.6） ============
Console.WriteLine("[DeletedResidue/CachePreview/VolumeCache]");
// 无 $DATA 的已删文件记录：照 MakeRecord 的骨架去掉 $DATA 属性（大小未知口径的测试素材）
byte[] MakeDeletedNoData(long parent, string name)
{
    var rec = MakeRecord(parent, name, true, 0, 0); // 先借目录版（本就无 $DATA）
    BitConverter.GetBytes((ushort)0).CopyTo(rec, 22); // 清记录头 inUse 与目录位 → 未使用记录
    BitConverter.GetBytes((uint)0x20).CopyTo(rec, 56 + 24 + 56); // $FILE_NAME 属性位改回普通文件（不然解析层按目录位判成目录）
    return rec;
}
var msDel = new MemoryStream();
for (int i = 0; i < 5; i++) msDel.Write(MakeRecord(5, "pad", true, 0, 0)); // rec 0-4 占位
msDel.Write(MakeRecord(5, ".", true, 0, 0));                                  // rec 5 根
msDel.Write(MakeRecord(5, "Docs", true, 0, 0));                               // rec 6 活目录
msDel.Write(MakeRecord(6, "hello.txt", false, 5000, 8192));                   // rec 7 活文件
msDel.Write(MakeRecord(5, "dead.bin", false, 4096, 8192, inUse: false));      // rec 8 已删·根下·有大小
msDel.Write(MakeRecord(6, "gone.txt", false, 2048, 4096, inUse: false));      // rec 9 已删·Docs 下·有大小
msDel.Write(MakeRecord(5, "OldDir", true, 0, 0, inUse: false));               // rec 10 已删目录
msDel.Write(MakeRecord(999, "orphan.bin", false, 100, 4096, inUse: false));   // rec 11 已删·父记录已不存在
msDel.Write(MakeDeletedNoData(5, "nodata.bin"));                              // rec 12 已删·无 $DATA（大小未知）
msDel.Write(MakeRecord(5, "bad.bin", false, 1, 4096, corrupt: true));         // rec 13 损坏（USA 失败，不许进残留）
msDel.Position = 0;
var delStats = new MftScanStats();
var deletedSink = new List<DeletedMftRecord>();
var liveFromDel = MftParser.ReadAll(msDel, 1024, delStats, 4096, deletedSink);
Check("residue-sink-count", deletedSink.Count == 5, $"sink={deletedSink.Count}");
Check("residue-sink-names", deletedSink.Select(d => d.Name).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(new[] { "OldDir", "dead.bin", "gone.txt", "nodata.bin", "orphan.bin" }),
    string.Join(",", deletedSink.Select(d => d.Name)));
Check("residue-live-untouched", liveFromDel.Any(e => e.Name == "hello.txt") && !liveFromDel.Any(e => e.Name == "dead.bin"));
// 主流程计数不许被旁路污染：未使用槽仍按 NotInUse 结算（5 条已删 + 0 其它），损坏槽仍是 UsaMismatch
Check("residue-stats-notinuse", delStats.NotInUse == 5, $"notinuse={delStats.NotInUse}");
Check("residue-stats-usa", delStats.UsaMismatch == 1, $"usa={delStats.UsaMismatch}");
var deadBin = deletedSink.First(d => d.Name == "dead.bin");
Check("residue-size-known", deadBin.HasSize && deadBin.Size == 4096);
var noData = deletedSink.First(d => d.Name == "nodata.bin");
Check("residue-size-unknown", !noData.HasSize && !noData.IsDirectory);
var residue = DeletedResidueAnalyzer.Summarize(liveFromDel, deletedSink, @"C:\");
Check("residue-total", residue.TotalEntries == 5 && residue.FileCount == 4 && residue.DirCount == 1,
    $"total={residue.TotalEntries} files={residue.FileCount} dirs={residue.DirCount}");
Check("residue-known-bytes", residue.KnownSizeBytes == 4096 + 2048 + 100, $"bytes={residue.KnownSizeBytes}");
Check("residue-unknown-count", residue.UnknownSizeCount == 1, $"unknown={residue.UnknownSizeCount}");
Check("residue-topdirs", residue.TopDirs.Count == 3
    && residue.TopDirs[0].DirPath == @"C:\" && residue.TopDirs[0].KnownSizeBytes == 4096
    && residue.TopDirs[1].DirPath == @"C:\Docs" && residue.TopDirs[1].KnownSizeBytes == 2048
    && residue.TopDirs[2].DirPath == DeletedResidueAnalyzer.UnknownDirLabel && residue.TopDirs[2].KnownSizeBytes == 100,
    string.Join(";", residue.TopDirs.Select(d => $"{d.DirPath}={d.KnownSizeBytes}")));
// 已删目录套已删文件：父链两边都是已删记录也要拼得出路径
var nested = DeletedResidueAnalyzer.Summarize(new List<MftEntry>(),
    new List<DeletedMftRecord>
    {
        new() { RecordNumber = 20, Name = "GoneDir", ParentRecord = 5, IsDirectory = true },
        new() { RecordNumber = 21, Name = "inner.txt", ParentRecord = 20, HasSize = true, Size = 7 },
    }, @"D:\");
Check("residue-nested-deleted-parent", nested.TopDirs.Count == 1 && nested.TopDirs[0].DirPath == @"D:\GoneDir",
    nested.TopDirs.Count > 0 ? nested.TopDirs[0].DirPath : "empty");

// 缓存抠图：合成 JPEG/PNG/BMP 各一张 + 噪声，验证魔数抠图与误报过滤
byte[] jpeg = { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 0xFF, 0xD9 };
var png = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
void PngChunk(string type, int payload)
{
    png.AddRange(new byte[] { 0, 0, 0, (byte)payload });
    png.AddRange(Encoding.ASCII.GetBytes(type));
    for (int i = 0; i < payload; i++) png.Add(0xAB);
    png.AddRange(new byte[] { 0, 0, 0, 0 }); // CRC 占位（抠图不验 CRC）
}
PngChunk("IHDR", 13); PngChunk("IEND", 0);
var bmp = new List<byte> { (byte)'B', (byte)'M' };
bmp.AddRange(BitConverter.GetBytes(26 + 4));           // 文件总长 30
bmp.AddRange(new byte[4]); bmp.AddRange(BitConverter.GetBytes(26)); // 保留 + 数据偏移
bmp.AddRange(BitConverter.GetBytes(40));               // DIB 头 = 40
for (int i = 0; i < 30 - 18; i++) bmp.Add(0x55);
var blob = new List<byte> { 9, 9, 9 };
blob.AddRange(jpeg); blob.AddRange(new byte[] { 0, 1, 2 });
blob.AddRange(png); blob.AddRange(new byte[] { 3, 4 });
blob.AddRange(bmp); blob.Add(7);
var carved = CachePreview.ExtractImages(blob.ToArray());
Check("carve-count", carved.Count == 3, $"count={carved.Count}");
Check("carve-order-mime", carved.Count == 3 && carved[0].Mime == "image/jpeg" && carved[1].Mime == "image/png" && carved[2].Mime == "image/bmp");
Check("carve-jpeg-exact", carved.Count > 0 && carved[0].Bytes.SequenceEqual(jpeg));
Check("carve-png-exact", carved.Count > 1 && carved[1].Bytes.SequenceEqual(png.ToArray()));
Check("carve-bmp-exact", carved.Count > 2 && carved[2].Bytes.SequenceEqual(bmp.ToArray()));
Check("carve-garbage-empty", CachePreview.ExtractImages(new byte[] { 1, 2, 3, 0xFF, 0xD8, 0x00, 5 }).Count == 0);
// PNG 首块不是 IHDR → 误报过滤；BMP 声明长度越界 → 不收
var fakePng = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 };
fakePng.AddRange(Encoding.ASCII.GetBytes("XXXX")); fakePng.AddRange(new byte[8]);
Check("carve-png-bad-first-chunk", CachePreview.ExtractImages(fakePng.ToArray()).Count == 0);
Check("carve-name-pattern", CachePreview.IsPreviewableCacheFile("thumbcache_256.db")
    && CachePreview.IsPreviewableCacheFile("iconcache_32.db") && CachePreview.IsPreviewableCacheFile("thumbcache.db")
    && !CachePreview.IsPreviewableCacheFile("photo.db") && !CachePreview.IsPreviewableCacheFile("thumbcache_256.dbx")
    && !CachePreview.IsPreviewableCacheFile("mythumbcache_256.db"));

// VolumeCache 映射：11 个处理器与规则一一对应；非 Windows 查询如实返回 -1
Check("vc-map-count", VolumeCacheHandlers.ByRuleId.Count == 11);
Check("vc-map-matches-rules", VolumeCacheHandlers.ByRuleId.Keys.All(id => rules.Any(r => r.Id == id && r.Special == "volumecache")));
Check("vc-rules-shape", rules.Where(r => r.Special == "volumecache").All(r =>
    r.Tier == Tier.Two && !r.DefaultChecked && r.NeedsAdmin && r.NoQuarantine && r.Targets.Count == 0));
Check("vc-query-nonwindows", OperatingSystem.IsWindows() || VolumeCacheCleaner.QuerySpaceUsed("BranchCache", @"C:\") == -1);
// 红线抽查：LibreOffice 规则绝不许指向 user\backup（文档备份本体）；QQ/360 浏览器只许 *Cache* 段收尾的缓存目录
var loRule = rules.First(r => r.Id == "app.libreoffice.cache");
Check("libreoffice-no-backup", loRule.Targets.All(t => !t.Sub.Contains("backup", StringComparison.OrdinalIgnoreCase)));
var qqRule = rules.First(r => r.Id == "browser.qq.cache");
Check("qq-cache-only", qqRule.Targets.All(t => t.Sub.EndsWith("Cache", StringComparison.OrdinalIgnoreCase) || t.Sub.EndsWith("GPUCache", StringComparison.OrdinalIgnoreCase)));
var zoomRule = rules.First(r => r.Id == "app.zoom.cache");
Check("zoom-no-db-targets", zoomRule.Targets.All(t => !t.Sub.Equals("data", StringComparison.OrdinalIgnoreCase)));

// ============ 7b. MFT 区段表与扫描完整性（v0.3.1 漏扫修复） ============
Console.WriteLine("[MFT-Extents]");
// runlist 编码器（测试侧）：长度用无符号最小字节数、偏移用有符号最小字节数
byte[] EncodeRuns(params (long Len, long Delta)[] runs)
{
    var outBytes = new List<byte>();
    foreach (var (len, delta) in runs)
    {
        int lenSize = 1; while (lenSize < 8 && (len >> (8 * lenSize)) != 0) lenSize++;
        int offSize = 1; while (offSize < 8 && (delta < -(1L << (8 * offSize - 1)) || delta >= (1L << (8 * offSize - 1)))) offSize++;
        outBytes.Add((byte)(lenSize | (offSize << 4)));
        for (int i = 0; i < lenSize; i++) outBytes.Add((byte)(len >> (8 * i)));
        for (int i = 0; i < offSize; i++) outBytes.Add((byte)(delta >> (8 * i)));
    }
    outBytes.Add(0);
    return outBytes.ToArray();
}
byte[] MakeFileNameAttr(long parent, string name)
{
    var nameBytes = Encoding.Unicode.GetBytes(name);
    int contentLen = 66 + nameBytes.Length;
    var attr = new byte[24 + contentLen];
    BitConverter.GetBytes((uint)0x30).CopyTo(attr, 0);
    BitConverter.GetBytes(attr.Length).CopyTo(attr, 4);
    BitConverter.GetBytes(contentLen).CopyTo(attr, 16);
    BitConverter.GetBytes((ushort)24).CopyTo(attr, 20);
    BitConverter.GetBytes(parent).CopyTo(attr, 24);
    BitConverter.GetBytes(DateTime.UtcNow.AddDays(-3).ToFileTimeUtc()).CopyTo(attr, 24 + 16);
    attr[24 + 64] = (byte)name.Length;
    attr[24 + 65] = 1;
    nameBytes.CopyTo(attr, 24 + 66);
    return attr;
}
byte[] MakeDataAttr(long startVcn, byte[] runlist, long totalBytes)
{
    int len = 64 + runlist.Length;
    var attr = new byte[len];
    BitConverter.GetBytes((uint)0x80).CopyTo(attr, 0);
    BitConverter.GetBytes(len).CopyTo(attr, 4);
    attr[8] = 1; // non-resident
    BitConverter.GetBytes(startVcn).CopyTo(attr, 16);
    BitConverter.GetBytes((ushort)64).CopyTo(attr, 32);
    BitConverter.GetBytes(totalBytes).CopyTo(attr, 40);
    BitConverter.GetBytes(totalBytes).CopyTo(attr, 48);
    BitConverter.GetBytes(totalBytes).CopyTo(attr, 56);
    runlist.CopyTo(attr, 64);
    return attr;
}
byte[] MakeAttrListAttr(params (long LowestVcn, long RecNo)[] segs)
{
    int contentLen = segs.Length * 26;
    var attr = new byte[24 + contentLen];
    BitConverter.GetBytes((uint)0x20).CopyTo(attr, 0);
    BitConverter.GetBytes(attr.Length).CopyTo(attr, 4);
    BitConverter.GetBytes(contentLen).CopyTo(attr, 16);
    BitConverter.GetBytes((ushort)24).CopyTo(attr, 20);
    for (int i = 0; i < segs.Length; i++)
    {
        int p = 24 + i * 26;
        BitConverter.GetBytes((uint)0x80).CopyTo(attr, p);
        BitConverter.GetBytes((ushort)26).CopyTo(attr, p + 4);
        BitConverter.GetBytes(segs[i].LowestVcn).CopyTo(attr, p + 8);
        BitConverter.GetBytes(segs[i].RecNo).CopyTo(attr, p + 16);
    }
    return attr;
}
byte[] AssembleRecord(bool isDir, params byte[][] attrs)
{
    var rec = new byte[1024];
    Encoding.ASCII.GetBytes("FILE").CopyTo(rec, 0);
    BitConverter.GetBytes((ushort)48).CopyTo(rec, 4);
    BitConverter.GetBytes((ushort)3).CopyTo(rec, 6);
    BitConverter.GetBytes((ushort)56).CopyTo(rec, 20);
    BitConverter.GetBytes((ushort)(1 | (isDir ? 2 : 0))).CopyTo(rec, 22);
    BitConverter.GetBytes((ushort)0x1234).CopyTo(rec, 48);
    BitConverter.GetBytes((ushort)0x1234).CopyTo(rec, 510);
    BitConverter.GetBytes((ushort)0x1234).CopyTo(rec, 1022);
    int pos = 56;
    foreach (var a in attrs) { a.CopyTo(rec, pos); pos += a.Length; }
    BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(rec, pos);
    return rec;
}

// runlist 解码：多字节字段 + 负偏移（LCN 回退）+ 稀疏段
var decoded = MftParser.DecodeRunlist(EncodeRuns((0x1234, 5000), (7, -2000)), 0, 0, out _);
Check("runlist-decode", decoded.Count == 2 && decoded[0].StartVcn == 0 && decoded[0].LengthClusters == 0x1234 && decoded[0].StartLcn == 5000
    && decoded[1].StartVcn == 0x1234 && decoded[1].StartLcn == 3000, string.Join(";", decoded));
var sparseDecoded = MftParser.DecodeRunlist(new byte[] { 0x02, 0x10, 0x00, 0x11, 0x05, 0x64, 0x00 }, 0, 0, out _); // 首段 offSize=0 → 稀疏
Check("runlist-sparse", sparseDecoded.Count == 2 && sparseDecoded[0].StartLcn == -1 && sparseDecoded[1].StartLcn == 100, string.Join(";", sparseDecoded));

// 假卷 A：$MFT 两区段（第一区段 12 簇 @LCN200 = 记录 0..5；第二区段 8 簇 @LCN1000 = 记录 6..9），中间全是垃圾字节
const int CS = 512, RS = 1024;
var volA = new byte[(1000 + 8) * CS];
Array.Fill(volA, (byte)0xEE);
void PutRec(byte[] vol, long byteOff, byte[] rec) => rec.CopyTo(vol, (int)byteOff);
var runsA = EncodeRuns((12, 200), (8, 800));
var rec0A = AssembleRecord(false, MakeFileNameAttr(5, "$MFT"), MakeDataAttr(0, runsA, 20L * CS));
PutRec(volA, 200L * CS, rec0A);                                            // 记录 0
PutRec(volA, 200L * CS + 5 * RS, MakeRecord(5, ".", true, 0, 0));          // 记录 5 = 根
PutRec(volA, 1000L * CS, MakeRecord(5, "Doubao", true, 0, 0));             // 记录 6（第二区段）
PutRec(volA, 1000L * CS + RS, MakeRecord(6, "chat.db", false, 12345, 16384)); // 记录 7
PutRec(volA, 1000L * CS + 2 * RS, MakeRecord(5, "dead.bin", false, 1, 4096, inUse: false)); // 记录 8
PutRec(volA, 1000L * CS + 3 * RS, MakeRecord(5, "bad.bin", false, 1, 4096, corrupt: true));  // 记录 9
var statsA = new MftScanStats();
using (var volStreamA = new MemoryStream(volA))
{
    var layoutA = MftParser.ReadMftLayout(volStreamA, 200L * CS, CS, RS, statsA);
    Check("mft-layout-two-runs", layoutA.Count == 2 && layoutA[0] == new MftRun(0, 12, 200) && layoutA[1] == new MftRun(12, 8, 1000), string.Join(";", layoutA));
    var entriesA = MftParser.ReadViaRuns(volStreamA, layoutA, CS, RS, 10L * RS, statsA);
    Check("mft-extent2-recovered", entriesA.Any(e => e.Name == "Doubao") && entriesA.Any(e => e.Name == "chat.db" && e.Size == 12345));
    var rawA = MftParser.ToRawEntries(entriesA, @"C:\");
    Check("mft-extent2-path", rawA.Any(r => r.FullPath == @"C:\Doubao\chat.db"), string.Join(";", rawA.Select(r => r.FullPath)));
    Check("mft-stats-stages", statsA.TotalSlots == 10 && statsA.Parsed == 4 && statsA.BadSignature == 4 && statsA.NotInUse == 1 && statsA.UsaMismatch == 1,
        $"slots={statsA.TotalSlots} parsed={statsA.Parsed} badsig={statsA.BadSignature} unused={statsA.NotInUse} usa={statsA.UsaMismatch}");
    // 对照旧线性读法（从 MFT 起点顺读 valid 字节）：第二区段处读到的是垃圾，Doubao 整棵丢失——事故根因的回归证据
    var linear = new MemoryStream(volA, 200 * CS, 10 * RS);
    var oldEntries = MftParser.ReadAll(linear, RS);
    Check("mft-linear-oldway-loses", !oldEntries.Any(e => e.Name == "Doubao") && oldEntries.Any(e => e.Name == "."));
}

// 假卷 B：$MFT 区段表经 $ATTRIBUTE_LIST 拼合（第二段的 $DATA 在扩展记录 24 里）
var volB = new byte[(2000 + 4) * CS];
Array.Fill(volB, (byte)0xEE);
var rec0B = AssembleRecord(false, MakeFileNameAttr(5, "$MFT"),
    MakeAttrListAttr((0, 0), (52, 24)),
    MakeDataAttr(0, EncodeRuns((52, 300)), 56L * CS));
PutRec(volB, 300L * CS, rec0B);                                            // 记录 0
PutRec(volB, 300L * CS + 5 * RS, MakeRecord(5, ".", true, 0, 0));           // 记录 5 = 根
PutRec(volB, 300L * CS + 24 * RS, AssembleRecord(false, MakeDataAttr(52, EncodeRuns((4, 1700)), 4L * CS))); // 记录 24 = 扩展段
PutRec(volB, 2000L * CS, MakeRecord(5, "LateDir", true, 0, 0));            // 记录 26（第二区段）
PutRec(volB, 2000L * CS + RS, MakeRecord(26, "late.bin", false, 777, 4096)); // 记录 27
var statsB = new MftScanStats();
using (var volStreamB = new MemoryStream(volB))
{
    var layoutB = MftParser.ReadMftLayout(volStreamB, 300L * CS, CS, RS, statsB);
    Check("mft-layout-attrlist", layoutB.Count == 2 && layoutB[1] == new MftRun(52, 4, 2000) && statsB.UsedAttributeList && statsB.AttrListSegmentsMissed == 0,
        string.Join(";", layoutB) + $" missed={statsB.AttrListSegmentsMissed}");
    var entriesB = MftParser.ReadViaRuns(volStreamB, layoutB, CS, RS, 28L * RS, statsB);
    var rawB = MftParser.ToRawEntries(entriesB, @"C:\");
    Check("mft-attrlist-recovered", rawB.Any(r => r.FullPath == @"C:\LateDir\late.bin" && r.Size == 777), string.Join(";", rawB.Select(r => r.FullPath)));
}

// 目录时间只取自身记录（v0.3.1）：子文件再新也不能把目录时间顶成「现在」
var tDir = new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc);
var tFile = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
var timeTree = SpaceAnalyzer.BuildTree(@"C:\", new List<RawEntry>
{
    new() { FullPath = @"C:\A", IsDir = true, LastWriteUtc = tDir },
    new() { FullPath = @"C:\A\new.txt", IsDir = false, Size = 10, Allocated = 4096, LastWriteUtc = tFile },
});
var timeNodeA = timeTree.Children.First(c => c.Name == "A");
Check("dir-time-own-record", timeNodeA.LastWriteUtc == tDir && timeNodeA.FileCount == 1 && timeNodeA.TotalSize == 10,
    $"time={timeNodeA.LastWriteUtc:O} files={timeNodeA.FileCount}");

// ============ 7c. MFT 大小口径定位（v0.3.2：计数对齐但大小系统性偏低约 15%） ============
Console.WriteLine("[MFT-Size]");
// 带大小字段的 $FILE_NAME（NTFS 不保证更新这两个字段，是经典陈旧值）：
// 内容 +40=分配、+48=真实大小，专供嫌疑①对照（解析必须取 $DATA、不能取这里）。
byte[] MakeFileNameAttrSized(long parent, string name, long fnAlloc, long fnReal)
{
    var attr = MakeFileNameAttr(parent, name);
    BitConverter.GetBytes(fnAlloc).CopyTo(attr, 24 + 40);
    BitConverter.GetBytes(fnReal).CopyTo(attr, 24 + 48);
    return attr;
}
// 分段 $DATA 头：每段自带 LowestVCN/HighestVCN、per-extent 分配、累计口径的 DataSize 与自己的 runlist。
// 编码语义（与 ntfs-3g 的多段属性口径一致）：段头 AllocatedSize 只算本段；DataSize 为
// 「截至本段末尾的累计值」，其中 VCN-0 段头写文件总量（各段取 max 即总量）。
byte[] MakeDataSegAttr(long startVcn, long highestVcn, byte[] runlist, long dataSize, long allocSize, ushort flags = 0)
{
    int len = 64 + runlist.Length;
    var attr = new byte[len];
    BitConverter.GetBytes((uint)0x80).CopyTo(attr, 0);
    BitConverter.GetBytes(len).CopyTo(attr, 4);
    attr[8] = 1; // non-resident
    BitConverter.GetBytes(flags).CopyTo(attr, 12);
    BitConverter.GetBytes(startVcn).CopyTo(attr, 16);
    BitConverter.GetBytes(highestVcn).CopyTo(attr, 24);
    BitConverter.GetBytes((ushort)64).CopyTo(attr, 32);
    BitConverter.GetBytes(allocSize).CopyTo(attr, 40);
    BitConverter.GetBytes(dataSize).CopyTo(attr, 48);
    BitConverter.GetBytes(dataSize).CopyTo(attr, 56);
    runlist.CopyTo(attr, 64);
    return attr;
}
// 带基础记录引用（头 +32）的记录组装：扩展记录靠这个字段指回基础记录。
byte[] AssembleRecordRef(long baseRef, bool isDir, params byte[][] attrs)
{
    var rec = AssembleRecord(isDir, attrs);
    BitConverter.GetBytes(baseRef).CopyTo(rec, 32);
    return rec;
}

// 嫌疑①：$FILE_NAME 大小是陈旧假值（111/222），$DATA 才是真值（5000/8192）→ 必须取 $DATA
var recFnStale = AssembleRecord(false,
    MakeFileNameAttrSized(5, "stale.bin", 111, 222),
    MakeDataSegAttr(0, 1, EncodeRuns((2, 300)), 5000, 8192));
var eFnStale = MftParser.ParseRecord(recFnStale, 40);
Check("size-not-from-filename", eFnStale != null && eFnStale.Size == 5000 && eFnStale.Allocated == 8192,
    eFnStale == null ? "null" : $"size={eFnStale.Size} alloc={eFnStale.Allocated}");

// 嫌疑②-a：同一记录内两个 $DATA 段头（段0 写总量、段1 是未到底的累计值）——
// 旧实现取「最后一个段头」→ Size/Alloc 都偏小；正确口径 Size=各段 DataSize 取 max、Alloc=各段合计。
var recTwoSeg = AssembleRecord(false,
    MakeFileNameAttr(5, "twoseg.bin"),
    MakeDataSegAttr(0, 127, EncodeRuns((128, 300)), 1000000, 524288),
    MakeDataSegAttr(128, 244, EncodeRuns((117, 900)), 700000, 479232));
var eTwoSeg = MftParser.ParseRecord(recTwoSeg, 41);
Check("size-multiseg-in-base", eTwoSeg != null && eTwoSeg.Size == 1000000 && eTwoSeg.Allocated == 524288 + 479232,
    eTwoSeg == null ? "null" : $"size={eTwoSeg.Size} alloc={eTwoSeg.Allocated}");

// 嫌疑②-b（Doubao 更新包形态）：基础记录只有名字＋属性列表，$DATA 整段在扩展记录里 →
// 旧实现基础记录读不到 $DATA（Size=0）、扩展记录无名被丢；组装后必须拼回全量。
var msSize = new MemoryStream();
for (int i = 0; i <= 31; i++)
{
    if (i == 5) msSize.Write(MakeRecord(5, ".", true, 0, 0));
    else if (i == 20) msSize.Write(AssembleRecord(false, MakeFileNameAttr(5, "big.iso"), MakeAttrListAttr((0, 30))));
    else if (i == 30) msSize.Write(AssembleRecordRef(20, false, MakeDataSegAttr(0, 207359, EncodeRuns((207360, 900)), 849346560, 849346560)));
    else msSize.Write(MakeRecord(5, "pad", true, 0, 0));
}
msSize.Position = 0;
var sizeStats = new MftScanStats();
var sizeEntries = MftParser.ReadAll(msSize, 1024, sizeStats);
var bigIso = sizeEntries.FirstOrDefault(e => e.Name == "big.iso");
Check("size-data-in-extension", bigIso != null && bigIso.Size == 849346560 && bigIso.Allocated == 849346560,
    bigIso == null ? "null" : $"size={bigIso.Size} alloc={bigIso.Allocated}");
Check("size-merge-diagnostics", sizeStats.DataMergedFiles >= 1 && sizeStats.MergeGainBytes == 849346560 && sizeStats.MergedExtensionRecords == 1,
    $"merged={sizeStats.DataMergedFiles} gain={sizeStats.MergeGainBytes} ext={sizeStats.MergedExtensionRecords}");

// 嫌疑②-c：段分居基础（段0）与扩展（段1）两条记录：Size 取总量、Alloc 按 runlist 实算 (256+233) 簇 × 4096
var msFrag = new MemoryStream();
for (int i = 0; i <= 31; i++)
{
    if (i == 5) msFrag.Write(MakeRecord(5, ".", true, 0, 0));
    else if (i == 21) msFrag.Write(AssembleRecord(false, MakeFileNameAttr(5, "frag.db"),
        MakeAttrListAttr((256, 31)),
        MakeDataSegAttr(0, 255, EncodeRuns((256, 400)), 2000000, 1048576)));
    else if (i == 31) msFrag.Write(AssembleRecordRef(21, false, MakeDataSegAttr(256, 488, EncodeRuns((233, 1500)), 2000000, 954368)));
    else msFrag.Write(MakeRecord(5, "pad", true, 0, 0));
}
msFrag.Position = 0;
var fragEntries = MftParser.ReadAll(msFrag, 1024);
var fragDb = fragEntries.FirstOrDefault(e => e.Name == "frag.db");
Check("size-split-base-plus-extension", fragDb != null && fragDb.Size == 2000000 && fragDb.Allocated == (256 + 233) * 4096L,
    fragDb == null ? "null" : $"size={fragDb.Size} alloc={fragDb.Allocated}");

// 嫌疑③：硬链接——一条记录两个 Win32 名（两个父目录各一个链接）：只产出一条条目、
// 大小只计一次（与 WizTree 逐链接重复计的差额由诊断量 MultiLinkExtraBytes 量化说明）。
var msLink = new MemoryStream();
for (int i = 0; i <= 22; i++)
{
    if (i == 5) msLink.Write(MakeRecord(5, ".", true, 0, 0));
    else if (i == 6) msLink.Write(MakeRecord(5, "DirB", true, 0, 0));
    else if (i == 22) msLink.Write(AssembleRecord(false,
        MakeFileNameAttr(5, "a.dll"), MakeFileNameAttr(6, "b.dll"),
        MakeDataSegAttr(0, 1, EncodeRuns((2, 700)), 5000, 8192)));
    else msLink.Write(MakeRecord(5, "pad", true, 0, 0));
}
msLink.Position = 0;
var linkStats = new MftScanStats();
var linkEntries = MftParser.ReadAll(msLink, 1024, linkStats);
var linkRaw = MftParser.ToRawEntries(linkEntries, @"C:\");
Check("size-hardlink-counted-once", linkRaw.Count(r => r.FullPath.EndsWith(".dll")) == 1
    && linkRaw.First(r => r.FullPath.EndsWith(".dll")).Size == 5000,
    string.Join(";", linkRaw.Where(r => r.FullPath.EndsWith(".dll")).Select(r => $"{r.FullPath}={r.Size}")));
Check("size-hardlink-diagnostics", linkStats.MultiLinkFiles == 1 && linkStats.MultiLinkExtraBytes == 5000,
    $"multi={linkStats.MultiLinkFiles} extra={linkStats.MultiLinkExtraBytes}");

// 嫌疑④-a：稀疏文件——runlist 首段是洞（offSize=0）、实段 100 簇；逻辑大小在头部 DataSize，必须原样读出
var sparseRuns = new byte[] { 0x02, 0x40, 0x00, 0x11, 0x64, 0x2C }; // 64 簇稀疏 + 100 簇 @+44
var recSparse = AssembleRecord(false,
    MakeFileNameAttr(5, "sparse.dat"),
    MakeDataSegAttr(0, 163, sparseRuns, 8000000, 409600, flags: 0x8000));
var eSparse = MftParser.ParseRecord(recSparse, 42);
Check("size-sparse-logical", eSparse != null && eSparse.Size == 8000000 && eSparse.Allocated == 409600,
    eSparse == null ? "null" : $"size={eSparse.Size} alloc={eSparse.Allocated}");

// 嫌疑④-b：压缩文件——头部 DataSize 是未压缩逻辑大小、Allocated 是压缩后占用，必须原样读出
var recComp = AssembleRecord(false,
    MakeFileNameAttr(5, "comp.dat"),
    MakeDataSegAttr(0, 244, EncodeRuns((245, 700)), 2000000, 1003520, flags: 0x0001));
var eComp = MftParser.ParseRecord(recComp, 43);
Check("size-compressed-logical", eComp != null && eComp.Size == 2000000 && eComp.Allocated == 1003520,
    eComp == null ? "null" : $"size={eComp.Size} alloc={eComp.Allocated}");

// 零大小诊断：非目录文件最终 Size=0 的计数（含真空文件与无 $DATA 段两种）
var msZero = new MemoryStream();
for (int i = 0; i <= 23; i++)
{
    if (i == 5) msZero.Write(MakeRecord(5, ".", true, 0, 0));
    else if (i == 23) msZero.Write(AssembleRecord(false, MakeFileNameAttr(5, "nodata.bin")));
    else msZero.Write(MakeRecord(5, "pad", true, 0, 0));
}
msZero.Position = 0;
var zeroStats = new MftScanStats();
var zeroEntries = MftParser.ReadAll(msZero, 1024, zeroStats);
Check("size-zero-diagnostics", zeroEntries.Any(e => e.Name == "nodata.bin" && e.Size == 0)
    && zeroStats.ZeroSizeFiles == 1 && zeroStats.FilesWithoutData == 1,
    $"zero={zeroStats.ZeroSizeFiles} nodata={zeroStats.FilesWithoutData}");

// ============ 8. 系统空间纯逻辑（v0.2.3） ============
Console.WriteLine("[SystemSpace]");
// 页面文件：解析（托管 0/0、自定义、缺数字按托管、坏行跳过）
var pf = SystemSpaceLogic.ParsePageFileEntries(new[]
{
    @"C:\pagefile.sys 0 0", @"D:\pagefile.sys 1024 4096", @"E:\pagefile.sys", "garbage-line", ""
});
Check("pf-parse-count", pf.Count == 3, $"count={pf.Count}");
Check("pf-parse-managed", pf[0].Drive == "C:" && pf[0].IsManaged);
Check("pf-parse-custom", pf[1].Drive == "D:" && pf[1].InitialMB == 1024 && pf[1].MaxMB == 4096 && !pf[1].IsManaged);
Check("pf-parse-naked-is-managed", pf[2].Drive == "E:" && pf[2].IsManaged);
Check("pf-format-roundtrip", SystemSpaceLogic.FormatPageFileEntry(pf[1]) == @"D:\pagefile.sys 1024 4096");
// 自定义大小校验
Check("pf-validate-ok", SystemSpaceLogic.ValidateCustomSize(1024, 4096, out _));
Check("pf-validate-zero", !SystemSpaceLogic.ValidateCustomSize(0, 100, out _));
Check("pf-validate-max-lt-init", !SystemSpaceLogic.ValidateCustomSize(4096, 1024, out _));
Check("pf-validate-huge", !SystemSpaceLogic.ValidateCustomSize(1024, 2 * 1024 * 1024, out _));
// 替换/移除（不改原列表）
var pf2 = SystemSpaceLogic.SetEntry(pf, new SystemSpaceLogic.PageFileEntry("D:", 2048, 2048));
Check("pf-set-replaces", pf2.Count == 3 && pf2.First(e => e.Drive == "D:").InitialMB == 2048 && pf.First(e => e.Drive == "D:").InitialMB == 1024);
var pf3 = SystemSpaceLogic.RemoveEntry(pf2, "C:");
Check("pf-remove", pf3.Count == 2 && pf3.All(e => e.Drive != "C:"));
// DISM 分析输出解析（英文为主、中文兜底、读不到留空不编造）
var dismEn = string.Join("\n",
    "Component Store (WinSxS) information:",
    "Actual Size of Component Store : 6.24 GB",
    "    Shared with Windows : 3.91 GB",
    "    Backups and Disabled Features : 2.33 GB",
    "    Cache and Temporary Data : 0 bytes",
    "Number of Reclaimable Packages : 5",
    "Component Store Cleanup Recommended : Yes");
var da = SystemSpaceLogic.ParseDismAnalyze(dismEn);
Check("dism-en-size", da.ActualSizeBytes == (long)(6.24 * 1024 * 1024 * 1024), $"actual={da.ActualSizeBytes}");
Check("dism-en-reclaimable", da.ReclaimablePackages == 5);
Check("dism-en-recommended", da.CleanupRecommended == true);
var dismZh = string.Join("\n", "组件存储的实际大小 : 5.50 GB", "可回收的程序包数 : 3", "建议清理组件存储 : 否");
var dz = SystemSpaceLogic.ParseDismAnalyze(dismZh);
Check("dism-zh", dz.ActualSizeBytes == (long)(5.5 * 1024 * 1024 * 1024) && dz.ReclaimablePackages == 3 && dz.CleanupRecommended == false);
var dn = SystemSpaceLogic.ParseDismAnalyze("unrelated output");
Check("dism-unparsed-null", dn.ActualSizeBytes == null && dn.ReclaimablePackages == null && dn.CleanupRecommended == null);
// 联网搜索：只搜名字——完整路径里的目录与用户名绝不进 URL
Check("search-nameonly", SystemSpaceLogic.NameOnly(@"C:\Users\SomeOne\AppData\WeChat.exe") == "WeChat.exe");
var su = SystemSpaceLogic.BuildSearchUrl("baidu", @"C:\Users\SomeOne\a b.log");
Check("search-url-baidu", su != null && su.StartsWith("https://www.baidu.com/s?wd=") && su.Contains("a%20b.log") && !su.Contains("SomeOne") && !su.Contains("%5C"), su ?? "null");
var sb = SystemSpaceLogic.BuildSearchUrl("bing", "pagefile.sys");
Check("search-url-bing", sb == "https://www.bing.com/search?q=pagefile.sys", sb ?? "null");
var sg = SystemSpaceLogic.BuildSearchUrl("google", @"C:\Users\SomeOne\a b.log");
Check("search-url-google", sg != null && sg.StartsWith("https://www.google.com/search?q=") && sg.Contains("a%20b.log") && !sg.Contains("SomeOne") && !sg.Contains("%5C"), sg ?? "null");
Check("search-url-bad-engine", SystemSpaceLogic.BuildSearchUrl("yandex", "x.log") == null);
Check("search-url-empty", SystemSpaceLogic.BuildSearchUrl("baidu", "  ") == null);
// 导出报告脱敏：Users 段一律换占位符，系统路径不误伤
Check("redact-basic", SystemSpaceLogic.RedactUserPaths(@"C:\Users\SomeOne\AppData\Local\Temp") == @"C:\Users\<用户>\AppData\Local\Temp");
Check("redact-case-insensitive", SystemSpaceLogic.RedactUserPaths(@"c:\users\someone\a") == @"c:\users\<用户>\a");
Check("redact-system-path-untouched", SystemSpaceLogic.RedactUserPaths(@"C:\Windows\System32\pagefile.sys") == @"C:\Windows\System32\pagefile.sys");
Check("redact-multi", SystemSpaceLogic.RedactUserPaths(@"C:\Users\A\x 与 C:\Users\B\y") == @"C:\Users\<用户>\x 与 C:\Users\<用户>\y");
// v0.3.7.1 回归钉：盘点导出行是「路径｜大小」同行排版，脱敏不许把全角竖线后的
// 数字吞进用户名段（真机实证一行只剩「C:\Users\<用户> GB」、大小数字丢失）
Check("redact-bar-keeps-size", SystemSpaceLogic.RedactUserPaths(@"C:\Users\SomeOne｜7.25 GB") == @"C:\Users\<用户>｜7.25 GB");
Check("redact-slash-bar-keeps-size", SystemSpaceLogic.RedactUserPaths("/Users/SomeOne｜7.25 GB") == "/Users/<用户>｜7.25 GB");
Check("redact-bar-deep-path", SystemSpaceLogic.RedactUserPaths(@"C:\Users\SomeOne\Downloads｜591.90 MB") == @"C:\Users\<用户>\Downloads｜591.90 MB");
// 还原点（v0.3.5.0）：新→旧排序（同刻按 ID 定序）、删旧留新的保留判定、时间格式
var scp = new[]
{
    new SystemSpaceLogic.ShadowCopyInfo("{B}", new DateTime(2026, 12, 1, 10, 0, 0)),
    new SystemSpaceLogic.ShadowCopyInfo("{A}", new DateTime(2026, 12, 5, 9, 30, 0)),
    new SystemSpaceLogic.ShadowCopyInfo("{C}", new DateTime(2026, 11, 20, 8, 0, 0))
};
var scSorted = SystemSpaceLogic.SortCopiesNewestFirst(scp);
Check("shadow-sort-newest-first", scSorted.Select(c => c.Id).SequenceEqual(new[] { "{A}", "{B}", "{C}" }));
var scDel = SystemSpaceLogic.SelectAllButNewestIds(scp);
Check("shadow-keep-newest", scDel.Count == 2 && !scDel.Contains("{A}") && scDel.Contains("{B}") && scDel.Contains("{C}"));
Check("shadow-single-kept", SystemSpaceLogic.SelectAllButNewestIds(new[] { scp[0] }).Count == 0);
Check("shadow-empty", SystemSpaceLogic.SelectAllButNewestIds(Array.Empty<SystemSpaceLogic.ShadowCopyInfo>()).Count == 0);
Check("shadow-time-format", SystemSpaceLogic.FormatShadowTime(new DateTime(2026, 12, 6, 7, 30, 0)) == "2026-12-06 07:30");

// ============ 9. 分析快照与对比（v0.2.5） ============
Console.WriteLine("[Snapshots]");
// 从合成分析结果摘快照：一级＋二级目录、Top 文件、扩展名
var snapResult = new AnalysisResult { Root = tree, Route = AnalysisRoute.Mft, Elapsed = TimeSpan.FromSeconds(1) };
snapResult.Extensions.AddRange(ext);
snapResult.TopFiles.AddRange(top);
var snap0 = AnalysisSnapshotBuilder.Build(snapResult, @"C:\", new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc));
Check("snap-dirs-l1l2", snap0.Dirs.Count == 3
    && snap0.Dirs.Any(d => d.Path == @"C:\A" && d.Size == 400)
    && snap0.Dirs.Any(d => d.Path == @"C:\A\B" && d.Size == 300)
    && snap0.Dirs.Any(d => d.Path == @"C:\C" && d.Size == 200), $"dirs={snap0.Dirs.Count}");
Check("snap-meta", snap0.Drive == @"C:\" && snap0.Route == "Mft" && snap0.TotalSize == 650 && snap0.FileCount == 4 && snap0.Version == AnalysisSnapshot.CurrentVersion);
Check("snap-topfiles", snap0.TopFiles.Count == 4 && snap0.TopFiles[0].Path == @"C:\A\B\f2.bin");
Check("snap-exts", snap0.Extensions.Count == 3 && snap0.Extensions.First(e => e.Ext == ".bin").Size == 400);

// 存取与滚动保留：C 盘存 13 份只剩最近 12、最旧被滚掉；D 盘独立不互扰
var snapDir = Path.Combine(fx, "snapshots");
var snapStore = new AnalysisSnapshotStore(snapDir);
var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
for (int i = 0; i < 13; i++)
    snapStore.Save(new AnalysisSnapshot { Drive = @"C:\", TimeUtc = t0.AddHours(i), Route = "Mft", TotalSize = i });
snapStore.Save(new AnalysisSnapshot { Drive = @"D:\", TimeUtc = t0, Route = "Walk", TotalSize = 99 });
var loadedC = snapStore.LoadForDrive(@"C:\");
Check("snap-store-prune12", loadedC.Count == AnalysisSnapshotStore.MaxPerDrive, $"count={loadedC.Count}");
Check("snap-store-newest-first", loadedC.Count > 0 && loadedC[0].TimeUtc == t0.AddHours(12) && loadedC[^1].TimeUtc == t0.AddHours(1));
Check("snap-store-drive-isolated", snapStore.LoadForDrive(@"D:\").Count == 1 && snapStore.LoadForDrive(@"D:\")[0].TotalSize == 99);
Check("snap-store-roundtrip", loadedC[0].Route == "Mft" && loadedC[0].Drive == @"C:\");
// Previous：取严格早于给定时刻的最近一份
var prev = snapStore.Previous(@"C:\", t0.AddHours(5));
Check("snap-previous", prev != null && prev.TimeUtc == t0.AddHours(4));
Check("snap-previous-none", snapStore.Previous(@"C:\", t0.AddHours(1)) == null);
Check("snap-drivekey", AnalysisSnapshotStore.DriveKeyOf(@"c:\") == "C" && AnalysisSnapshotStore.DriveKeyOf(@"D:\") == "D");
// 自定义文件夹根（v0.3.2）：键与盘键不同、大小写不敏感、不同文件夹不同键、与整盘快照互不混存
var custKey = AnalysisSnapshotStore.DriveKeyOf(@"C:\Users\TestUser\Downloads");
Check("snap-customkey-shape", custKey.StartsWith("F") && custKey.Length == 9 && custKey != "C", custKey);
Check("snap-customkey-stable", AnalysisSnapshotStore.DriveKeyOf(@"c:\users\testuser\downloads") == custKey
    && AnalysisSnapshotStore.DriveKeyOf(@"C:\Users\TestUser\Desktop") != custKey);
snapStore.Save(new AnalysisSnapshot { Drive = @"C:\Users\TestUser\Downloads", TimeUtc = t0, Route = "Mft", TotalSize = 7 });
Check("snap-customkey-isolated", snapStore.LoadForDrive(@"C:\Users\TestUser\Downloads").Count == 1
    && snapStore.LoadForDrive(@"C:\").All(s => s.Drive != @"C:\Users\TestUser\Downloads"));
// 损坏文件不拖死读取
File.WriteAllText(Path.Combine(snapDir, "C-19990101-000000-000.json"), "{broken json");
Check("snap-corrupt-skipped", snapStore.LoadForDrive(@"C:\").Count == AnalysisSnapshotStore.MaxPerDrive);

// 对比计算：涨/缩/新增/消失/不变剔除，净增量降序
var oldS = new AnalysisSnapshot
{
    Drive = @"C:\", Route = "Mft", TimeUtc = t0,
    Dirs = new()
    {
        new SnapDir { Path = @"C:\Grow", Size = 100 }, new SnapDir { Path = @"C:\Shrink", Size = 500 },
        new SnapDir { Path = @"C:\Same", Size = 42 }, new SnapDir { Path = @"C:\Gone", Size = 300 }
    },
    TopFiles = new() { new SnapFile { Path = @"C:\a.bin", Size = 100 }, new SnapFile { Path = @"C:\b.bin", Size = 200 } }
};
var newS = new AnalysisSnapshot
{
    Drive = @"C:\", Route = "Walk", TimeUtc = t0.AddDays(1),
    Dirs = new()
    {
        new SnapDir { Path = @"C:\Grow", Size = 900 }, new SnapDir { Path = @"C:\Shrink", Size = 100 },
        new SnapDir { Path = @"C:\Same", Size = 42 }, new SnapDir { Path = @"C:\New", Size = 50 }
    },
    TopFiles = new() { new SnapFile { Path = @"C:\a.bin", Size = 350 }, new SnapFile { Path = @"C:\c.bin", Size = 700 } }
};
var cmp = SnapshotDiff.Compare(oldS, newS);
Check("diff-dir-count", cmp.Dirs.Count == 4, $"count={cmp.Dirs.Count}");
Check("diff-order-grow-first", cmp.Dirs[0].Path == @"C:\Grow" && cmp.Dirs[0].Delta == 800 && cmp.Dirs[0].Kind == SnapChangeKind.Grew);
Check("diff-added", cmp.Dirs.Any(d => d.Path == @"C:\New" && d.Kind == SnapChangeKind.Added && d.OldSize == null && d.Delta == 50));
Check("diff-removed", cmp.Dirs[2].Path == @"C:\Gone" && cmp.Dirs[2].Kind == SnapChangeKind.Removed && cmp.Dirs[2].NewSize == null && cmp.Dirs[2].Delta == -300);
Check("diff-order-shrink-last", cmp.Dirs[^1].Path == @"C:\Shrink" && cmp.Dirs[^1].Delta == -400);
Check("diff-shrank", cmp.Dirs.Any(d => d.Path == @"C:\Shrink" && d.Kind == SnapChangeKind.Shrank && d.Delta == -400));
Check("diff-unchanged-excluded", cmp.Dirs.All(d => d.Path != @"C:\Same"));
Check("diff-files", cmp.Files.Count == 3 && cmp.Files[0].Path == @"C:\c.bin" && cmp.Files[0].Kind == SnapChangeKind.Added
    && cmp.Files.Any(f => f.Path == @"C:\a.bin" && f.Delta == 250)
    && cmp.Files.Any(f => f.Path == @"C:\b.bin" && f.Kind == SnapChangeKind.Removed && f.Delta == -200),
    $"files={cmp.Files.Count}");
Check("diff-route-changed", cmp.RouteChanged);
Check("diff-route-same", !SnapshotDiff.Compare(oldS, oldS).RouteChanged && SnapshotDiff.Compare(oldS, oldS).Dirs.Count == 0);

// ============ 10. 直属文件与代表 exe（v0.2.6 立项，v0.2.8 改直展口径） ============
Console.WriteLine("[LocalFiles]");
// X：子目录 Sub（600）＋直属四件（dll 300 / cab 100 / small.exe 50 / big.exe 150）＝1200
var rawLocal = new List<RawEntry>
{
    new() { FullPath = @"C:\X", IsDir = true },
    new() { FullPath = @"C:\X\Sub", IsDir = true },
    new() { FullPath = @"C:\X\a.dll", Size = 300, Allocated = 304 },
    new() { FullPath = @"C:\X\b.cab", Size = 100, Allocated = 104 },
    new() { FullPath = @"C:\X\small.exe", Size = 50, Allocated = 56 },
    new() { FullPath = @"C:\X\big.exe", Size = 150, Allocated = 152 },
    new() { FullPath = @"C:\X\Sub\c.exe", Size = 600, Allocated = 608 },
    new() { FullPath = @"C:\Y", IsDir = true },
    new() { FullPath = @"C:\Y\only.txt", Size = 10, Allocated = 16 },
};
var ltree = SpaceAnalyzer.BuildTree(@"C:\", rawLocal);
var lx = ltree.Children.First(c => c.Name == "X");
var ly = ltree.Children.First(c => c.Name == "Y");
var lt = SpaceAnalyzer.DirectFileTotals(lx);
Check("localfiles-totals", lt.Count == 4 && lt.Size == 600 && lt.Allocated == 616, $"count={lt.Count} size={lt.Size} alloc={lt.Allocated}");
// 直展对平账（v0.2.8）：树里不再有合计虚拟行，账面由每个直属文件行自身承担——
// 子目录 PercentOfParent 之和 ＋ 每个直属文件按 FileDto 口径（Size/父级 TotalSize）
// 算出的 Pct 之和，应当恰好 100。
Check("localfiles-balance", Math.Abs(lx.Children.Sum(c => c.PercentOfParent) + lx.Files.Sum(f => f.Size * 100.0 / lx.TotalSize) - 100.0) < 1e-9,
    $"children={lx.Children.Sum(c => c.PercentOfParent):F2} files={lx.Files.Sum(f => f.Size * 100.0 / lx.TotalSize):F2}");
var rt0 = SpaceAnalyzer.DirectFileTotals(ltree);
Check("localfiles-empty", rt0.Count == 0 && rt0.Size == 0 && rt0.LatestUtc == DateTime.MinValue);
var rep = SpaceAnalyzer.RepresentativeExe(lx);
Check("localfiles-rep-exe", rep != null && rep.Name == "big.exe", rep?.Name ?? "null");
Check("localfiles-rep-ignores-subdir", SpaceAnalyzer.RepresentativeExe(lx)?.FullPath == @"C:\X\big.exe");
Check("localfiles-rep-none", SpaceAnalyzer.RepresentativeExe(ly) == null);
Check("typename-cab", SpaceAnalyzer.TypeNameOf(".cab") == "压缩文件");

// ============ 11. 内置 AI 纯逻辑（v0.3.0） ============
Console.WriteLine("[AiAdvisor]");
// 规则结论：档位决定，不看 AI 说什么
var vT1 = AiAdvisor.VerdictForRule(new CleanRule { Id = "x", Tier = Tier.One }, null);
var vT2 = AiAdvisor.VerdictForRule(new CleanRule { Id = "x", Tier = Tier.Two }, null);
var vT3 = AiAdvisor.VerdictForRule(new CleanRule { Id = "x", Tier = Tier.Three }, null);
var vDis = AiAdvisor.VerdictForRule(new CleanRule { Id = "x", Tier = Tier.One }, "正在更新");
Check("ai-verdict-tiers", vT1.Level == AiAdvisor.VerdictLevel.TierOne && vT2.Level == AiAdvisor.VerdictLevel.TierTwo && vT3.Level == AiAdvisor.VerdictLevel.TierThree);
Check("ai-verdict-disabled-protected", vDis.Level == AiAdvisor.VerdictLevel.Protected);
// 路径结论：聊天库/WinSxS 硬保护；Windows 目录给谨慎；普通用户文件给中性
Check("ai-verdict-chatdb", AiAdvisor.VerdictForPath(@"C:\Users\a\Documents\WeChat Files\w\Msg\MicroMsg.db", false).Level == AiAdvisor.VerdictLevel.Protected);
Check("ai-verdict-winsxs", AiAdvisor.VerdictForPath(@"C:\Windows\WinSxS\amd64\x.dll", false).Level == AiAdvisor.VerdictLevel.Protected);
Check("ai-verdict-ancestor", AiAdvisor.VerdictForPath(@"C:\Windows", true).Level == AiAdvisor.VerdictLevel.Protected);
Check("ai-verdict-neutral", AiAdvisor.VerdictForPath(@"C:\Users\a\Downloads\big.zip", false).Level == AiAdvisor.VerdictLevel.Neutral);
// 肯定式删除建议识别：否定式不算
Check("ai-advice-affirmative", AiAdvisor.HasAffirmativeDeleteAdvice("这个缓存可以删除，没问题。"));
Check("ai-advice-negated", !AiAdvisor.HasAffirmativeDeleteAdvice("这个文件不可以删除，删了系统会坏。"));
Check("ai-advice-none", !AiAdvisor.HasAffirmativeDeleteAdvice("这是系统组件，建议保留。"));
// 冲突：硬保护/仅报告 + AI 建议删 → 冲突；一档 + 建议删 → 不冲突；硬保护 + AI 没建议删 → 不冲突
Check("ai-conflict-protected", AiAdvisor.CheckConflict("它就是个缓存，可以删除。", vDis, out var cn1) && cn1.Contains("硬保护"));
Check("ai-conflict-tier3", AiAdvisor.CheckConflict("这些条目建议清理掉。", vT3, out var cn2) && cn2.Contains("仅报告"));
Check("ai-conflict-tier1-ok", !AiAdvisor.CheckConflict("可以删除。", vT1, out _));
Check("ai-conflict-protected-safe-answer", !AiAdvisor.CheckConflict("这是聊天记录数据库，千万别动。", AiAdvisor.VerdictForPath(@"C:\Users\a\Msg3.0.db", false), out _));
// 扫描解读冲突：句子里同时出现受保护项名＋肯定式建议才算
var scanAns = "孤立卸载条目建议清理掉，能腾出不少空间。回收站里的东西建议保留。";
var scanHits = AiAdvisor.CheckScanConflicts(scanAns, new List<string> { "孤立卸载条目", "回收站" });
Check("ai-scan-conflict", scanHits.Count == 1 && scanHits[0] == "孤立卸载条目", string.Join(",", scanHits));
// 提示词：扫描摘要含档位总览与黑名单跳过、不含文件路径；脱敏开时用户名被抹
var fakeItems = new List<ItemScanResult>
{
    new() { Rule = new CleanRule { Id = "t1", Name = "临时文件", Group = "系统", Tier = Tier.One } },
    new() { Rule = new CleanRule { Id = "t3", Name = "孤立卸载条目", Group = "报告", Tier = Tier.Three } }
};
fakeItems[0].Files.Add(new FileHit { Path = @"C:\Users\SecretName\AppData\Local\Temp\a.tmp", Size = 2048 });
fakeItems[0].Skips.Blacklisted = 3;
var (sysP, userP) = AiAdvisor.BuildScanSummaryPrompt(fakeItems, redact: false);
Check("ai-prompt-scan-shape", userP.Contains("临时文件") && userP.Contains("一档") && userP.Contains("黑名单") && sysP.Contains("仅报告"));
var askItem = new ItemScanResult { Rule = new CleanRule { Id = "t1", Name = "临时文件", Tier = Tier.One } };
var (_, askP) = AiAdvisor.BuildAskRulePrompt(askItem, new List<string> { @"C:\Users\SecretName\AppData\Local\Temp\a.tmp" }, redact: true);
Check("ai-prompt-redact", askP.Contains("<用户>") && !askP.Contains("SecretName"), askP.Split('\n').LastOrDefault() ?? "");
var (_, askP2) = AiAdvisor.BuildAskRulePrompt(askItem, new List<string> { @"C:\Users\SecretName\AppData\Local\Temp\a.tmp" }, redact: false);
Check("ai-prompt-noredact-keeps", askP2.Contains("SecretName"));
// 响应提取：正常 JSON 取正文；坏形状/空正文回 null
Check("ai-extract-ok", AiAdvisor.ExtractContent("{\"choices\":[{\"message\":{\"content\":\" 你好 \"}}]}") == "你好");
Check("ai-extract-bad", AiAdvisor.ExtractContent("{\"error\":\"x\"}") == null && AiAdvisor.ExtractContent("not json") == null
    && AiAdvisor.ExtractContent("{\"choices\":[{\"message\":{\"content\":\"  \"}}]}") == null);

// ============ 8. v0.3.3 安全修复（F1–F10） ============
Console.WriteLine("== v0.3.3 安全修复 ==");

// ---- F2：规范化补 Windows 语义（尾随点/空格不再绕过黑名单） ----
Check("norm-trailing-dot-seg", PathSafety.Normalize(@"C:\Windows\System32.\drivers") == @"C:\Windows\System32\drivers");
Check("norm-trailing-space-seg", PathSafety.Normalize(@"C:\Windows\System32 \drivers") == @"C:\Windows\System32\drivers");
Check("norm-pure-dot-seg", PathSafety.Normalize(@"C:\a\...\b") == @"C:\a\b");
Check("norm-dotdot-trailing-space", PathSafety.Normalize(@"C:\a\b\.. \c") == @"C:\a\c");
Check("blacklist-trailing-dot", PathSafety.IsBlacklisted(@"C:\Windows\System32.\x.dll", out _));
Check("blacklist-file-trailing-dot", PathSafety.IsBlacklisted(@"C:\Users\a\WeChat\Msg3.0.db.", out _));
Check("blacklist-file-trailing-space", PathSafety.IsBlacklisted(@"C:\pagefile.sys ", out _));
Check("blacklist-dotted-sysroot", PathSafety.IsBlacklisted(@"C:\Windows.\System32\x", out _));

// ---- F3：黑名单前缀按系统盘生成 ----
var cPrefixes = PathSafety.BuildBlacklistPrefixes(@"C:\Windows");
Check("blacklist-prefixes-c-drive", cPrefixes.Contains(@"C:\Windows\WinSxS") && cPrefixes.Contains(@"C:\Windows\System32")
    && cPrefixes.Contains(@"C:\Windows\SysWOW64") && cPrefixes.Contains(@"C:\Windows\System32\DriverStore")
    && cPrefixes.Contains(@"C:\System Volume Information") && cPrefixes.Contains(@"C:\$Recycle.Bin"));
var dPrefixes = PathSafety.BuildBlacklistPrefixes(@"D:\Windows");
Check("blacklist-prefixes-d-drive", dPrefixes.Contains(@"D:\Windows\System32") && dPrefixes.Contains(@"D:\$Recycle.Bin")
    && dPrefixes.Contains(@"D:\System Volume Information") && !dPrefixes.Any(p => p.StartsWith("C:")));

// ---- F1：最终路径复检纯判定 ----
Check("finalpath-blacklisted", Scanner.EvaluateFinalPath(@"C:\Windows\System32", @"C:\Users\a\Cache", out _) == Scanner.FinalPathVerdict.Blacklisted);
Check("finalpath-allow", Scanner.EvaluateFinalPath(@"D:\Moved\Cache\sub", @"D:\Moved\Cache", out _) == Scanner.FinalPathVerdict.Allow);
Check("finalpath-outofroot", Scanner.EvaluateFinalPath(@"D:\Elsewhere", @"D:\Moved\Cache", out _) == Scanner.FinalPathVerdict.OutOfRoot);
Check("finalpath-unresolvable", Scanner.EvaluateFinalPath(null, @"D:\Moved\Cache", out _) == Scanner.FinalPathVerdict.Unresolvable);

// ---- F1：链接目标目录扫描闸（Linux 符号链接夹具；GetFinalPath 无平台实现时走保守跳过分支） ----
if (!OperatingSystem.IsWindows())
{
    var f1root = Path.Combine(Path.GetTempPath(), "cdct-f1-" + Guid.NewGuid().ToString("N")[..8]);
    var realDir = Path.Combine(f1root, "real", "DriverStore");
    Directory.CreateDirectory(realDir);
    File.WriteAllText(Path.Combine(realDir, "secret.sys"), "x");
    var appDir = Path.Combine(f1root, "app");
    Directory.CreateDirectory(appDir);
    Directory.CreateSymbolicLink(Path.Combine(appDir, "Cache"), realDir);
    var scannerF1 = new Scanner(new PathSafety(new Dictionary<string, string> { ["F1ROOT"] = f1root }));
    Check("chain-reparse-detected", Scanner.ChainContainsReparse(Path.Combine(appDir, "Cache")));
    Check("chain-reparse-clean", !Scanner.ChainContainsReparse(realDir));
    var ruleF1 = new CleanRule { Id = "f1.link", Tier = Tier.One, MinAgeHours = 0,
        Targets = { new RuleTarget { Root = "%F1ROOT%", Sub = @"app\Cache", Mode = TargetMode.Tree } } };
    var resF1 = scannerF1.ScanRule(ruleF1, CancellationToken.None);
    Check("scan-junction-target-blocked", resF1.Files.Count == 0 && resF1.Skips.ReparseSkipped >= 1,
        $"files={resF1.Files.Count} reparseSkips={resF1.Skips.ReparseSkipped}");
    try { Directory.Delete(f1root, true); } catch { }
}

// ---- F4：演习 MoveIn 零落盘 ----
{
    var qrootF4 = Path.Combine(Path.GetTempPath(), "cdct-f4-" + Guid.NewGuid().ToString("N")[..8]);
    var srcF4 = Path.Combine(Path.GetTempPath(), "cdct-f4-src-" + Guid.NewGuid().ToString("N")[..8] + ".bin");
    File.WriteAllText(srcF4, "dry");
    var memBatch = new QuarantineBatch { Source = "演习运行" };
    var storeF4 = new QuarantineStore(qrootF4);
    var dryOutcome = storeF4.MoveIn(memBatch, new[] { (srcF4, "r", "n") }, dryRun: true);
    Check("dryrun-moved-counted", dryOutcome.Moved == 1 && dryOutcome.Failed == 0, $"moved={dryOutcome.Moved} failed={dryOutcome.Failed}");
    Check("dryrun-source-untouched", File.Exists(srcF4));
    Check("dryrun-no-Ji Regret Box-write", !Directory.Exists(qrootF4));
    File.Delete(srcF4);
}

// ---- F5：journal 崩溃恢复（manifest 缺失，靠 journal 重建＋并回） ----
{
    var qrootF5 = Path.Combine(Path.GetTempPath(), "cdct-f5-" + Guid.NewGuid().ToString("N")[..8]);
    var storeF5 = new QuarantineStore(qrootF5);
    var batchF5 = storeF5.CreateBatch("崩溃模拟");
    var srcDirF5 = Path.Combine(Path.GetTempPath(), "cdct-f5-src-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(srcDirF5);
    long totalF5 = 0;
    for (int i = 0; i < 3; i++)
    {
        var src = Path.Combine(srcDirF5, $"f{i}.bin");
        File.WriteAllBytes(src, new byte[100 + i]);
        totalF5 += 100 + i;
        var entry = new QuarantineEntry { OriginalPath = src, StoredRelativePath = QuarantineStore.ToStoredRelative(src),
            Size = 100 + i, Sha256 = QuarantineStore.HashFile(src), Status = "Quarantined" };
        var dest = Path.Combine(batchF5.Dir, "files", entry.StoredRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Copy(src, dest);
        File.AppendAllText(Path.Combine(batchF5.Dir, "journal.jsonl"),
            System.Text.Json.JsonSerializer.Serialize(entry) + "\n");
        File.Delete(src); // 模拟「已移走」：原件不在原位，副本在隔离区
    }
    var manifestF5 = Path.Combine(batchF5.Dir, "manifest.json");
    if (File.Exists(manifestF5)) File.Delete(manifestF5); // 模拟崩溃在首次增量保存之前
    var listedF5 = storeF5.ListBatches();
    Check("journal-rebuild-batch", listedF5.Count == 1 && listedF5[0].Entries.Count(e => e.Status == "Quarantined") == 3
        && listedF5[0].TotalSize == totalF5,
        listedF5.Count == 1 ? $"entries={listedF5[0].Entries.Count} total={listedF5[0].TotalSize}" : $"batches={listedF5.Count}");
    var restoreF5 = storeF5.Restore(listedF5[0]);
    Check("journal-rebuilt-restorable", restoreF5.Restored == 3 && Directory.GetFiles(srcDirF5).Length == 3,
        $"restored={restoreF5.Restored} conflicts={restoreF5.Conflicts} failed={restoreF5.Failed}");
    try { Directory.Delete(qrootF5, true); Directory.Delete(srcDirF5, true); } catch { }
}
{
    // journal 有账但存储副本缺失 → 并回时改判 Failed、不计大小
    var qrootF5b = Path.Combine(Path.GetTempPath(), "cdct-f5b-" + Guid.NewGuid().ToString("N")[..8]);
    var storeF5b = new QuarantineStore(qrootF5b);
    var batchF5b = storeF5b.CreateBatch("崩溃模拟B");
    var ghost = new QuarantineEntry { OriginalPath = @"C:\gone\a.bin", StoredRelativePath = QuarantineStore.ToStoredRelative(@"C:\gone\a.bin"),
        Size = 123, Status = "Quarantined" };
    File.AppendAllText(Path.Combine(batchF5b.Dir, "journal.jsonl"),
        System.Text.Json.JsonSerializer.Serialize(ghost) + "\n");
    var manifestF5b = Path.Combine(batchF5b.Dir, "manifest.json");
    if (File.Exists(manifestF5b)) File.Delete(manifestF5b);
    var listedF5b = storeF5b.ListBatches();
    Check("journal-orphan-marked-failed", listedF5b.Count == 1 && listedF5b[0].Entries.Count == 1
        && listedF5b[0].Entries[0].Status == "Failed" && listedF5b[0].TotalSize == 0);
    try { Directory.Delete(qrootF5b, true); } catch { }
}
{
    // 正常 MoveIn 完成后 journal 必须已被清掉（manifest 接管账目）
    var qrootF5c = Path.Combine(Path.GetTempPath(), "cdct-f5c-" + Guid.NewGuid().ToString("N")[..8]);
    var storeF5c = new QuarantineStore(qrootF5c);
    var batchF5c = storeF5c.CreateBatch("正常");
    var srcF5c = Path.Combine(Path.GetTempPath(), "cdct-f5c-src-" + Guid.NewGuid().ToString("N")[..8] + ".bin");
    File.WriteAllText(srcF5c, "ok");
    storeF5c.MoveIn(batchF5c, new[] { (srcF5c, "r", "n") });
    Check("journal-cleared-after-save", !File.Exists(Path.Combine(batchF5c.Dir, "journal.jsonl"))
        && File.Exists(Path.Combine(batchF5c.Dir, "manifest.json")));
    try { Directory.Delete(qrootF5c, true); } catch { }
}

// ---- F6：条目 Id 全长唯一 ----
{
    var ids = new HashSet<string>();
    for (int i = 0; i < 2000; i++) ids.Add(new QuarantineEntry().Id);
    Check("entry-id-unique-long", ids.Count == 2000 && ids.All(id => id.Length == 32));
}

// ---- F7：隔离区上限真执行（最旧批次先淘汰） ----
{
    var qrootF7 = Path.Combine(Path.GetTempPath(), "cdct-f7-" + Guid.NewGuid().ToString("N")[..8]);
    var storeF7 = new QuarantineStore(qrootF7);
    QuarantineBatch MakeSizedBatch(int bytes)
    {
        var src = Path.Combine(Path.GetTempPath(), "cdct-f7-src-" + Guid.NewGuid().ToString("N")[..8] + ".bin");
        File.WriteAllBytes(src, new byte[bytes]);
        var b = storeF7.CreateBatch("cap");
        storeF7.MoveIn(b, new[] { (src, "r", "n") });
        System.Threading.Thread.Sleep(20); // 保证 CreatedUtc 严格递增，淘汰顺序可断言
        return b;
    }
    var b1 = MakeSizedBatch(500); var b2 = MakeSizedBatch(300); var b3 = MakeSizedBatch(100);
    var purged = storeF7.EnforceCap(400);
    Check("cap-enforced-oldest-first", purged.Count == 1 && purged[0].BatchId == b1.BatchId && storeF7.TotalQuarantinedBytes() == 400,
        $"purged={purged.Count} left={storeF7.TotalQuarantinedBytes()}");
    Check("cap-zero-noop", storeF7.EnforceCap(0).Count == 0);
    Check("cap-huge-noop", storeF7.EnforceCap(1L << 40).Count == 0);
    try { Directory.Delete(qrootF7, true); } catch { }
}

// ---- F8：AI 冲突检测自然句式 ----
Check("ai-advice-bypass-1", AiAdvisor.HasAffirmativeDeleteAdvice("这个缓存可以放心地删除。"));
Check("ai-advice-bypass-2", AiAdvisor.HasAffirmativeDeleteAdvice("建议删掉这批文件。"));
Check("ai-advice-bypass-3", AiAdvisor.HasAffirmativeDeleteAdvice("没用的话，删了它就行。"));
Check("ai-advice-bypass-4", AiAdvisor.HasAffirmativeDeleteAdvice("清掉没问题。"));
Check("ai-advice-none-1", !AiAdvisor.HasAffirmativeDeleteAdvice("这里无可删文件。"));
Check("ai-advice-none-2", !AiAdvisor.HasAffirmativeDeleteAdvice("删了系统会出问题。"));
Check("ai-advice-none-3", !AiAdvisor.HasAffirmativeDeleteAdvice("没有删除的必要。"));
Check("ai-conflict-bypass-phrasing", AiAdvisor.CheckConflict("可以放心地删除。",
    AiAdvisor.VerdictForRule(new CleanRule { Id = "x", Tier = Tier.Three }, null), out _));
var nextSentenceHits = AiAdvisor.CheckScanConflicts("孤立卸载条目在这里。建议清理掉。", new List<string> { "孤立卸载条目" });
Check("ai-scan-conflict-next-sentence", nextSentenceHits.Count == 1, string.Join(",", nextSentenceHits));

// ---- F9：外部规则字段合法域校验 ----
bool ThrowsInvalidRule(string json)
{
    try { RuleLoader.Parse(json); return false; }
    catch (InvalidOperationException) { return true; }
}
Check("rules-validate-tier", ThrowsInvalidRule("[{\"Id\":\"x\",\"Name\":\"n\",\"Tier\":9,\"Targets\":[]}]"));
Check("rules-validate-minage", ThrowsInvalidRule("[{\"Id\":\"x\",\"Name\":\"n\",\"Tier\":1,\"MinAgeHours\":-1,\"Targets\":[]}]"));
Check("rules-validate-empty-id", ThrowsInvalidRule("[{\"Id\":\"\",\"Name\":\"n\",\"Tier\":1,\"Targets\":[]}]"));
Check("rules-validate-keepnewest", ThrowsInvalidRule("[{\"Id\":\"x\",\"Name\":\"n\",\"Tier\":1,\"Targets\":[{\"Root\":\"C:\\\\a\",\"Mode\":\"Tree\",\"KeepNewest\":-1}]}]"));
Check("rules-validate-keepnewestdirs", ThrowsInvalidRule("[{\"Id\":\"x\",\"Name\":\"n\",\"Tier\":1,\"Targets\":[{\"Root\":\"C:\\\\a\",\"Mode\":\"ChildDirs\",\"KeepNewestDirs\":-1}]}]"));
Check("rules-validate-keepnewestdirs", ThrowsInvalidRule("[{\"Id\":\"x\",\"Name\":\"n\",\"Tier\":1,\"Targets\":[{\"Root\":\"C:\\\\a\",\"Mode\":\"ChildDirs\",\"KeepNewestDirs\":-1}]}]"));
Check("rules-validate-minimal-ok", RuleLoader.Parse("[{\"Id\":\"x\",\"Name\":\"n\",\"Tier\":1,\"Targets\":[{\"Root\":\"C:\\\\a\",\"Mode\":\"Tree\"}]}]").Count == 1);

// ---- F10：MFT 残余盲区 ----
// 夹具 helper：非驻留属性（$ATTRIBUTE_LIST 本体非驻留时用）与属性列表内容区
byte[] MakeNonResidentAttrListAttr(long startVcn, long highestVcn, byte[] runlist, long dataSize)
{
    int len = 64 + runlist.Length;
    var attr = new byte[len];
    BitConverter.GetBytes((uint)0x20).CopyTo(attr, 0);
    BitConverter.GetBytes(len).CopyTo(attr, 4);
    attr[8] = 1; // non-resident
    BitConverter.GetBytes(startVcn).CopyTo(attr, 16);
    BitConverter.GetBytes(highestVcn).CopyTo(attr, 24);
    BitConverter.GetBytes((ushort)64).CopyTo(attr, 32);
    BitConverter.GetBytes(dataSize).CopyTo(attr, 40);
    BitConverter.GetBytes(dataSize).CopyTo(attr, 48);
    BitConverter.GetBytes(dataSize).CopyTo(attr, 56);
    runlist.CopyTo(attr, 64);
    return attr;
}
byte[] AttrListContent(params (long LowestVcn, long RecNo)[] segs)
{
    var content = new byte[segs.Length * 26];
    for (int i = 0; i < segs.Length; i++)
    {
        int p = i * 26;
        BitConverter.GetBytes((uint)0x80).CopyTo(content, p);
        BitConverter.GetBytes((ushort)26).CopyTo(content, p + 4);
        BitConverter.GetBytes(segs[i].LowestVcn).CopyTo(content, p + 8);
        BitConverter.GetBytes(segs[i].RecNo).CopyTo(content, p + 16);
    }
    return content;
}
// F10-a：带 $FILE_NAME 的扩展记录进拼合兜底（旧口径只收无名片段，这类尾段会丢）
{
    var msNamed = new MemoryStream();
    for (int i = 0; i <= 31; i++)
    {
        if (i == 5) msNamed.Write(MakeRecord(5, ".", true, 0, 0));
        else if (i == 20) msNamed.Write(AssembleRecord(false, MakeFileNameAttr(5, "mix.dat")));
        else if (i == 30) msNamed.Write(AssembleRecordRef(20, false, MakeFileNameAttr(20, "shadow.dat"),
            MakeDataSegAttr(0, 9, EncodeRuns((10, 700)), 777, 5120)));
        else msNamed.Write(MakeRecord(5, "pad", true, 0, 0));
    }
    msNamed.Position = 0;
    var namedStats = new MftScanStats();
    var namedEntries = MftParser.ReadAll(msNamed, 1024, namedStats, 512);
    var mix = namedEntries.FirstOrDefault(e => e.Name == "mix.dat");
    Check("mft-named-extension-merged", mix != null && mix.Size == 777 && mix.Allocated == 5120
        && !namedEntries.Any(e => e.Name == "shadow.dat") && namedStats.MergedExtensionRecords == 1,
        mix == null ? "null" : $"size={mix.Size} alloc={mix.Allocated} merged={namedStats.MergedExtensionRecords}");
}
// F10-b：$ATTRIBUTE_LIST 本身非驻留（ReadViaRuns 读回内容再拼段；扩展记录故意不设基础引用，只能靠属性列表命中）
{
    var vol = new byte[1024 * 1024];
    const int mftLcn = 100, clusterB = 512;
    var baseRec = AssembleRecord(false, MakeFileNameAttr(5, "huge.dat"),
        MakeNonResidentAttrListAttr(0, 0, EncodeRuns((1, 900)), 52));
    var extRec = AssembleRecordRef(0, false, MakeDataSegAttr(0, 99, EncodeRuns((100, 700)), 51200, 51200));
    Array.Copy(baseRec, 0, vol, mftLcn * clusterB + 20 * 1024, 1024);
    Array.Copy(extRec, 0, vol, mftLcn * clusterB + 24 * 1024, 1024);
    AttrListContent((0, 20), (0, 24)).CopyTo(vol, 900 * clusterB);
    var entries = MftParser.ReadViaRuns(new MemoryStream(vol), new[] { new MftRun(0, 64, mftLcn) }, clusterB, 1024, 64L * clusterB, new MftScanStats());
    var huge = entries.FirstOrDefault(e => e.Name == "huge.dat");
    Check("mft-nonresident-attrlist", huge != null && huge.Size == 51200,
        huge == null ? "null" : $"size={huge.Size}");
}
// F10-c：$MFT 自身布局经非驻留属性列表（0 号记录的列表在盘上，段去向指向记录 8）
{
    var vol = new byte[2 * 1024 * 1024];
    const int mftLcn = 100, clusterB = 512;
    var rec0 = AssembleRecord(false,
        MakeDataSegAttr(0, 19, EncodeRuns((20, 100)), 10240, 10240),
        MakeNonResidentAttrListAttr(0, 0, EncodeRuns((1, 900)), 52));
    var rec8 = AssembleRecord(false, MakeDataSegAttr(40, 59, EncodeRuns((20, 100)), 10240, 10240)); // delta 相对上一段起始 LCN(100) 续链 → 本段 LCN 200
    Array.Copy(rec0, 0, vol, mftLcn * clusterB, 1024);
    Array.Copy(rec8, 0, vol, mftLcn * clusterB + 8 * 1024, 1024);
    AttrListContent((0, 0), (40, 8)).CopyTo(vol, 900 * clusterB);
    var layoutStats = new MftScanStats();
    var layoutC = MftParser.ReadMftLayout(new MemoryStream(vol), mftLcn * clusterB, clusterB, 1024, layoutStats);
    Check("mft-layout-nonresident-attrlist", layoutC.Count == 2 && layoutC[1].StartVcn == 40 && layoutC[1].StartLcn == 200
        && layoutStats.UsedAttributeList && layoutStats.AttrListSegmentsMissed == 0,
        $"runs={layoutC.Count} vcn1={(layoutC.Count > 1 ? layoutC[1].StartVcn : -1)} lcn1={(layoutC.Count > 1 ? layoutC[1].StartLcn : -1)} usedAL={layoutStats.UsedAttributeList} missed={layoutStats.AttrListSegmentsMissed}");
}

// ---- v0.3.4：规则来源标注（出处可追溯） ----
Console.WriteLine("[v0.3.4 规则来源标注]");
Check("rules-source-all-labelled", rules.All(r => !string.IsNullOrWhiteSpace(r.Source)));
Check("rules-source-feiyu-new", new[] { "gpu.amd.ppc", "dev.uv", "dev.pip", "wu.bits" }
    .All(id => rules.First(r => r.Id == id).Source == "肥鱼清理 v1.5.1 对照采纳"));
Check("rules-source-feiyu-supplemented", rules.First(r => r.Id == "browser.chrome.cache").Source.Contains("对照补入路径")
    && rules.First(r => r.Id == "versions.old").Source.Contains("对照补入名单"));
Check("rules-source-own", rules.First(r => r.Id == "temp.user").Source == "极清自研/实测");

// ---- v0.3.4.3：规则增补（清理大师对照＋JIEKE 对照） ----
Console.WriteLine("[v0.3.4.3 规则增补]");
Check("rules-source-cleanmaster-new", rules.First(r => r.Id == "app.apple.installercache").Source == "清理大师对照采纳");
Check("rules-source-cleanmaster-verified", new[] { "app.360safe.hotfix", "app.qqpcmgr.hotfix" }
    .All(id => rules.First(r => r.Id == id).Source == "清理大师对照＋现行核实"));
Check("rules-source-jieke-new", new[] { "social.teams", "social.teams.logs", "social.slack", "social.slack.logs",
        "social.discord", "social.discord.logs", "media.spotify", "app.onedrive.logs" }
    .All(id => rules.First(r => r.Id == id).Source == "JIEKE 对照采纳"));
Check("rules-source-jieke-supplemented", rules.First(r => r.Id == "logs.system").Source.Contains("JIEKE 对照补入路径"));
var appleRule = rules.First(r => r.Id == "app.apple.installercache");
Check("rule-apple-targets", appleRule.Targets.Count == 2
    && appleRule.Targets.Any(t => t.Root == @"%ProgramData%\Apple" && t.Sub == "Installer Cache")
    && appleRule.Targets.Any(t => t.Root == @"%ProgramData%\Apple Computer" && t.Sub == "Installer Cache"));
var hf360 = rules.First(r => r.Id == "app.360safe.hotfix");
Check("rule-360hotfix-targets", hf360.Targets.Count == 2
    && hf360.Targets.All(t => t.Sub == "hotfix")
    && hf360.Targets.Any(t => t.Root == @"%ProgramFiles(x86)%\360\360Safe"));
Check("rule-qqpcmgr-target", rules.First(r => r.Id == "app.qqpcmgr.hotfix").Targets
    .Any(t => t.Root == @"%ProgramData%\Tencent\QQPCMgr" && t.Sub == "Hotfix"));
Check("rule-spotify-targets", rules.First(r => r.Id == "media.spotify").Targets
    .Any(t => t.Root == @"%LocalAppData%\Spotify" && t.Sub == "Storage"));
Check("logs-system-backup-targets", rules.First(r => r.Id == "logs.system").Targets
    .Any(t => t.Root == @"%SystemRoot%\Logs\WindowsBackup")
    && rules.First(r => r.Id == "logs.system").Targets.Any(t => t.Sub == "" && t.Root.Contains("WindowsBackup")));

// ---- v0.3.4.5：规则挖掘 A 组落地（winapp2/官方文档/公开实测） ----
Console.WriteLine("[v0.3.4.5 规则挖掘 A 组]");
Check("rules-source-winapp2-new", new[] { "browser.opera.cache", "game.epic.cache", "game.steam.shadercache",
        "game.steam.packages", "game.battlenet.cache", "dev.vscode.cache", "app.wps.webcache" }
    .All(id => rules.First(r => r.Id == id).Source == "winapp2 对照采纳"));
Check("rules-source-winapp2-bleachbit", new[] { "game.steam.cache", "dev.githubdesktop", "dev.visualstudio" }
    .All(id => rules.First(r => r.Id == id).Source == "winapp2 对照采纳（含 BleachBit 对照补入路径）"));
Check("rules-source-official-docs", rules.First(r => r.Id == "dev.jetbrains.caches").Source == "JetBrains 官方文档对照采纳"
    && rules.First(r => r.Id == "dev.docker.logs").Source == "Docker 官方文档对照采纳");
Check("rules-source-public-new", new[] { "game.wegame.cache", "media.bilibili.cache", "media.tencentvideo.cache", "app.baidunetdisk.cache" }
    .All(id => rules.First(r => r.Id == id).Source == "公开实测对照采纳"));
// Steam 三条必须走注册表伪变量 %Steam% 定位安装目录，不许写死 Program Files 路径
//（game.steam.cache 另有一条 %LocalAppData%\Steam\htmlcache 是报告原有落点，不在此列）
Check("rule-steam-registry-root", new[] { "game.steam.cache", "game.steam.shadercache", "game.steam.packages" }
    .All(id => rules.First(r => r.Id == id).Targets.Any(t => t.Root == "%Steam%")
        && rules.First(r => r.Id == id).Targets.All(t => !t.Root.Contains("Program Files"))));
var pkgRule = rules.First(r => r.Id == "game.steam.packages");
Check("rule-steam-packages-pattern", pkgRule.Targets.Count == 1 && pkgRule.Targets[0].Mode == TargetMode.FilesOnly
    && pkgRule.Targets[0].FilePattern == "*.zip.*");
Check("rule-opera-local-only", rules.First(r => r.Id == "browser.opera.cache").Targets
    .All(t => t.Root.StartsWith("%LocalAppData%")));
Check("rule-battlenet-cache-only-pd", rules.First(r => r.Id == "game.battlenet.cache").Targets
    .Where(t => t.Root.StartsWith("%ProgramData%")).All(t => t.Sub == "Cache"));
Check("rule-jetbrains-caches-only", rules.First(r => r.Id == "dev.jetbrains.caches").Targets
    .All(t => t.Sub == @"*\caches"));
// C 组硬保护：WPS 文档备份本体与离线下载目录，字符串层必须拦住、且不许误拦邻位
Check("blacklist-wps-backup", PathSafety.IsBlacklisted(@"C:\Users\a\AppData\Roaming\Kingsoft\WPS Office\12.1\office6\backup\doc.wps", out var wpsReason) && wpsReason.Contains("硬保护"), wpsReason);
Check("blacklist-offlinecache", PathSafety.IsBlacklisted(@"C:\Users\a\AppData\Roaming\Youku\OfflineCache\movie.kux", out _));
Check("blacklist-fragment-no-overreach", !PathSafety.IsBlacklisted(@"C:\Users\a\AppData\Local\Kingsoft\WPS Office\12.1\office6\cache\x.bin", out _)
    && !PathSafety.IsBlacklisted(@"C:\Users\a\AppData\Local\SomeApp\backup\cache.bin", out _));
// %Steam% 展开与扫描：注入伪变量后 Steam 规则能命中；未注入时整项跳过不误伤
var steamRoot = Path.Combine(fx, "steam");
MakeFile("steam/appcache/httpcache/a.bin", 33, 1);
var steamEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Steam"] = steamRoot };
var steamScanner = new Scanner(new PathSafety(steamEnv));
var steamRule = rules.First(r => r.Id == "game.steam.cache");
var rSteam = steamScanner.ScanRule(steamRule);
Check("steam-scan-hit", rSteam.Files.Any(f => f.Path.EndsWith("a.bin") && f.Size == 33), $"got {rSteam.Files.Count}");
var rSteamNoVar = scanner.ScanRule(steamRule);
Check("steam-scan-skip-without-var", rSteamNoVar.Files.Count == 0 && rSteamNoVar.Warnings.Any(w => w.Contains("无法展开")), string.Join(";", rSteamNoVar.Warnings));

// ---- v0.3.4：LGHub settings.db 硬保护文件 ----
Console.WriteLine("[v0.3.4 LGHub 硬保护]");
var blf = PathSafety.BuildBlacklistFiles(@"C:\Users\a\AppData\Local");
Check("blacklistfiles-lghub", blf.Length == 1 && blf[0] == PathSafety.Normalize(@"C:\Users\a\AppData\Local\LGHUB\settings.db"), $"got {string.Join(",", blf)}");
Check("blacklistfiles-empty-env", PathSafety.BuildBlacklistFiles("").Length == 0);
// 静态硬保护表取自环境变量 LocalAppData（Windows 用户进程必有；本机没有时只验纯函数部分）
var envLocal = Environment.GetEnvironmentVariable("LocalAppData");
if (!string.IsNullOrEmpty(envLocal))
{
    Check("blacklist-lghub-settingsdb-hit", PathSafety.IsBlacklisted(Path.Combine(envLocal, "LGHUB", "settings.db"), out var blReason) && blReason.Contains("硬保护文件"), blReason);
    Check("blacklist-lghub-other-ok", !PathSafety.IsBlacklisted(Path.Combine(envLocal, "LGHUB", "cache.db"), out _));
    Check("blacklist-settingsdb-generic-ok", !PathSafety.IsBlacklisted(Path.Combine(envLocal, "SomeApp", "settings.db"), out _));
}

// ---- v0.3.4：depots 保留最新构建（ChildDirs + KeepNewestDirs） ----
Console.WriteLine("[v0.3.4 depots 保留最新构建]");
var depotsRoot = Path.Combine(fx, "lghub");
foreach (var (build, ageH) in new[] { ("1001", 24 * 30), ("1002", 24 * 20), ("1003", 24 * 10) })
{
    MakeFile($"lghub/depots/{build}/pkg.bin", 10, ageH);
    Directory.SetLastWriteTimeUtc(Path.Combine(depotsRoot, "depots", build), DateTime.UtcNow.AddHours(-ageH));
}
var depotsRule = new CleanRule
{
    Id = "t.lghub.depots", Tier = Tier.Two, MinAgeHours = 168,
    Targets = { new RuleTarget { Root = depotsRoot, Sub = "depots", Mode = TargetMode.ChildDirs, KeepNewestDirs = 1 } }
};
var rDepots = scanner.ScanRule(depotsRule);
Check("depots-old-builds-hit", rDepots.Files.Count == 2 && rDepots.Files.Any(f => f.Path.Contains("1001")) && rDepots.Files.Any(f => f.Path.Contains("1002")), $"got {rDepots.Files.Count}");
Check("depots-newest-kept", !rDepots.Files.Any(f => f.Path.Contains("1003")));
Check("depots-keep-warning", rDepots.Warnings.Any(w => w.Contains("保留最新 1 个子目录")), string.Join(";", rDepots.Warnings));
var depotsRuleAll = new CleanRule
{
    Id = "t.lghub.depots2", Tier = Tier.Two, MinAgeHours = 168,
    Targets = { new RuleTarget { Root = depotsRoot, Sub = "depots", Mode = TargetMode.ChildDirs, KeepNewestDirs = 3 } }
};
Check("depots-keep-all-when-few", scanner.ScanRule(depotsRuleAll).Files.Count == 0);

// ---- v0.3.4：残留认亲 ----
Console.WriteLine("[v0.3.4 残留认亲]");
var appWechat = ResidueMatcher.BuildApp("微信", @"C:\Program Files\Tencent\WeChat", "\"C:\\Program Files\\Tencent\\WeChat\\Uninstall.exe\"", "WeChat");
var appDoubao = ResidueMatcher.BuildApp("豆包", "", "\"C:\\Users\\a\\AppData\\Local\\Doubao\\Doubao.exe\" /uninstall", "");
var appQqMusic = ResidueMatcher.BuildApp("QQ音乐", @"C:\Program Files (x86)\Tencent\QQMusic", "", "QQMusic");
var residueApps = new List<InstalledAppInfo> { appWechat, appDoubao, appQqMusic };
Check("residue-own-by-vendor-seg", ResidueMatcher.Classify("Tencent", residueApps).Kind == ResidueKind.Owned);
Check("residue-own-by-exe-seg", ResidueMatcher.Classify("Doubao", residueApps).Kind == ResidueKind.Owned);
Check("residue-system-microsoft", ResidueMatcher.Classify("Microsoft", residueApps).Kind == ResidueKind.SystemComponent);
Check("residue-system-packagecache", ResidueMatcher.Classify("Package Cache", residueApps).Kind == ResidueKind.SystemComponent);
Check("residue-orphan", ResidueMatcher.Classify("SomeDeadApp", residueApps).Kind == ResidueKind.Orphan);
Check("residue-short-token-no-false-own", ResidueMatcher.Classify("QQ", residueApps).Kind == ResidueKind.Orphan);

// ---- v0.3.4：经验规则库 ----
Console.WriteLine("[v0.3.4 经验规则库]");
Check("exp-vendor-update", ExperienceRules.Match(@"C:\Users\a\AppData\Local\Doubao\User Data\update\update_download").Any(r => r.Id == "exp.vendor-update-residue"));
Check("exp-shader", ExperienceRules.Match(@"C:\Users\a\AppData\Local\NVIDIA\DXCache").Any(r => r.Id == "exp.shader-cost"));
Check("exp-installer", ExperienceRules.Match(@"C:\ProgramData\Package Cache\{ABC}").Any(r => r.Id == "exp.installer-cache"));
Check("exp-none", ExperienceRules.Match(@"C:\Users\a\AppData\Local\Temp").Count == 0);
Check("exp-forrule-shader", ExperienceRules.MatchForRule(rules.First(r => r.Id == "gpu.nvidia.cache")).Any(r => r.Id == "exp.shader-cost"));
Check("exp-forrule-versions", ExperienceRules.MatchForRule(rules.First(r => r.Id == "versions.old")).Any(r => r.Id == "exp.vendor-update-residue"));
Check("exp-advice-text", ExperienceRules.AdviceText(ExperienceRules.Match(@"C:\Users\a\AppData\Local\NVIDIA\DXCache")).Contains("着色器"));

// ---- v0.3.4：残留提示词（在装清单不外传） ----
Console.WriteLine("[v0.3.4 残留提示词]");
var orphanInfo = new ResidueFolderInfo
{
    Path = @"C:\Users\a\AppData\Local\DeadApp", RootLabel = "本地（Local）", Name = "DeadApp",
    Size = 123456, FileCount = 7, Kind = ResidueKind.Orphan,
    ExperienceIds = new List<string> { "exp.vendor-update-residue" }
};
var (_, residuePrompt) = AiAdvisor.BuildResiduePrompt(new[] { orphanInfo }, 3, 999000, 2, false);
Check("residue-prompt-has-orphan", residuePrompt.Contains("DeadApp"));
Check("residue-prompt-has-experience", residuePrompt.Contains("厂商更新残留"));
Check("residue-prompt-no-installed-names", !residuePrompt.Contains("微信") && !residuePrompt.Contains("QQ音乐") && !residuePrompt.Contains("豆包"));

// ---- v0.3.4：回收站结果判定四态 ----
Console.WriteLine("[v0.3.4 回收站判定]");
Check("recycle-api-clean", SpecialJudges.JudgeRecycleOutcome(0, 0, 0) == SpecialJudges.RecycleOutcome.ApiClean);
Check("recycle-api-plus-sweep", SpecialJudges.JudgeRecycleOutcome(0, 500, 0) == SpecialJudges.RecycleOutcome.ApiPlusSweep);
Check("recycle-direct-repair", SpecialJudges.JudgeRecycleOutcome(unchecked((int)0x8000FFFF), 500, 0) == SpecialJudges.RecycleOutcome.DirectRepair);
Check("recycle-failed", SpecialJudges.JudgeRecycleOutcome(0, 500, 100) == SpecialJudges.RecycleOutcome.Failed);
Check("recycle-failed-beats-hr", SpecialJudges.JudgeRecycleOutcome(unchecked((int)0x8000FFFF), 0, 100) == SpecialJudges.RecycleOutcome.Failed);

// ---- v0.3.4.1：清理项单项导出报告（与分析单项导出同模板头/同脱敏） ----
Console.WriteLine("[v0.3.4.1 规则项导出报告]");
var expItem = new ItemScanResult { Rule = new CleanRule { Id = "t9", Name = "测试缓存", Group = "应用缓存", Tier = Tier.Two, Description = "测试说明", Cost = "测试代价", Source = "极清自研/实测" } };
expItem.Files.Add(new FileHit { Path = @"C:\Users\SecretName\AppData\Local\X\small.bin", Size = 1024, LastWriteUtc = DateTime.UtcNow });
expItem.Files.Add(new FileHit { Path = @"C:\Users\SecretName\AppData\Local\X\big.bin", Size = 4096, LastWriteUtc = DateTime.UtcNow });
var repR = AiAdvisor.BuildRuleItemReport(expItem, redact: true);
Check("rule-report-header", repR.Contains("# 我的电脑磁盘占用报告（请 AI 帮我分析）") && repR.Contains("分成三档"));
Check("rule-report-meta", repR.Contains("测试缓存") && repR.Contains("二档·需确认") && repR.Contains("规则来源：极清自研/实测") && repR.Contains("清理代价：测试代价"));
Check("rule-report-top-order", repR.IndexOf("big.bin") > 0 && repR.IndexOf("big.bin") < repR.IndexOf("small.bin"));
Check("rule-report-redact", repR.Contains("<用户>") && !repR.Contains("SecretName") && repR.Contains("隐私处理"));
var repN = AiAdvisor.BuildRuleItemReport(expItem, redact: false);
Check("rule-report-noredact-keeps", repN.Contains("SecretName") && !repN.Contains("隐私处理"));
var repT3 = new ItemScanResult { Rule = new CleanRule { Id = "t10", Name = "孤立条目", Tier = Tier.Three } };
repT3.ReportLines.Add(@"C:\Program Files\Dead\App.exe");
var repT3Text = AiAdvisor.BuildRuleItemReport(repT3, redact: false);
Check("rule-report-lines", repT3Text.Contains("## 报告清单") && repT3Text.Contains("Dead") && repT3Text.Contains("三档·仅报告"));

// ---- v0.3.4.4：残留导出报告（在装清单不进报告） ----
Console.WriteLine("[v0.3.4.4 残留导出报告]");
var ownedInfo = new ResidueFolderInfo
{
    Path = @"C:\Users\a\AppData\Local\WeChat", RootLabel = "本地（Local）", Name = "WeChat",
    Size = 5000, FileCount = 9, Kind = ResidueKind.Owned, MatchedApp = "微信"
};
var sysInfo = new ResidueFolderInfo
{
    Path = @"C:\ProgramData\Microsoft", RootLabel = "ProgramData", Name = "Microsoft",
    Size = 100, FileCount = 1, Kind = ResidueKind.SystemComponent
};
var resAll = new List<ResidueFolderInfo> { orphanInfo, ownedInfo, sysInfo };
var repRes = AiAdvisor.BuildResidueReport(resAll, redact: true);
Check("residue-report-header", repRes.Contains("# 我的电脑磁盘占用报告（请 AI 帮我分析）") && repRes.Contains("分成三档"));
Check("residue-report-orphan-row", repRes.Contains("DeadApp") && repRes.Contains("本地（Local）") && repRes.Contains("| 7 |"));
Check("residue-report-experience", repRes.Contains("厂商更新残留"));
Check("residue-report-no-installed", !repRes.Contains("微信") && !repRes.Contains("WeChat") && !repRes.Contains("Microsoft"));
Check("residue-report-summary", repRes.Contains("有主") && repRes.Contains("系统与公共组件共 1 个"));
Check("residue-report-redact-line", repRes.Contains("隐私处理"));
var repResN = AiAdvisor.BuildResidueReport(resAll, redact: false);
Check("residue-report-noredact", !repResN.Contains("隐私处理"));
var repResEmpty = AiAdvisor.BuildResidueReport(new List<ResidueFolderInfo> { ownedInfo }, redact: false);
Check("residue-report-no-orphan", repResEmpty.Contains("没有扫出疑似残留"));

// ---- v0.3.4.4：手动解锁前置判定（用户裁决：与 AI 讲解解锁并存） ----
Console.WriteLine("[v0.3.4.4 手动解锁判定]");
Check("unlock-block-empty", ResidueUnlockPolicy.ManualUnlockBlockReason(new List<ResidueFolderInfo>()) != null);
Check("unlock-block-no-orphan", ResidueUnlockPolicy.ManualUnlockBlockReason(new List<ResidueFolderInfo> { ownedInfo, sysInfo }) != null);
Check("unlock-ok-with-orphan", ResidueUnlockPolicy.ManualUnlockBlockReason(resAll) == null);

// ---- v0.3.4.6：外部 AI 交叉验证修订（微信 4.x 落点 / 飞书拆分 / Discord / Telegram 补落点） ----
Console.WriteLine("[v0.3.4.6 交叉验证修订]");
// P0：wechat.files 的 4.x 落点必须收窄到 msg\file，msg 整目录不许再出现
var wfiles = rules.First(r => r.Id == "wechat.files");
Check("wechat-files-4x-narrowed", wfiles.Targets.Any(t => t.Sub == @"xwechat_files\*\msg\file")
    && wfiles.Targets.All(t => t.Sub != @"xwechat_files\*\msg"));
// wechat.media 补齐 4.x 的 attach/video，3.x 的 Image/Video 保持不动
// （v0.3.18.0 改判：wechat.media 拆为 wechat.chat.images / wechat.chat.videos
// 两条，落点逐条原样继承本断言的四个目标——图片吃 Image+attach、视频吃
// Video+video，不许串）
var wimg = rules.First(r => r.Id == "wechat.chat.images");
var wvid = rules.First(r => r.Id == "wechat.chat.videos");
Check("wechat-media-4x-added", wimg.Targets.Any(t => t.Sub == @"xwechat_files\*\msg\attach")
    && wimg.Targets.Any(t => t.Sub == @"WeChat Files\*\FileStorage\Image")
    && wimg.Targets.Count == 2
    && wvid.Targets.Any(t => t.Sub == @"xwechat_files\*\msg\video")
    && wvid.Targets.Any(t => t.Sub == @"WeChat Files\*\FileStorage\Video")
    && wvid.Targets.Count == 2
    && rules.All(r => r.Id != "wechat.media"));
// P1：飞书缓存本体不得再含 sdk_storage；登录状态单列二档、落点与原文案对齐
var feishu = rules.First(r => r.Id == "social.feishu");
Check("feishu-cache-no-sdk", feishu.Targets.Count == 3 && feishu.Targets.All(t => !t.Sub.Contains("sdk_storage")));
var feishuLogin = rules.First(r => r.Id == "social.feishu.login");
Check("feishu-login-split", feishuLogin.Targets.Count == 4 && feishuLogin.Targets.All(t => t.Sub.Contains("sdk_storage"))
    && feishuLogin.Cost.Contains("退出飞书登录") && feishuLogin.Cost.Contains("重新扫码登录"));
// 追加：Discord 补 Code Cache / GPUCache（与 Cache 同根同档）
// （v0.3.16.0 改判：PTB/Canary 两根同构子项并入后，根不再只有 discord
// 一根——三根并列，子项口径不变；新形状细验在第 22 节 discord-ptb-canary）
var discord = rules.First(r => r.Id == "social.discord");
Check("discord-code-gpu-cache", discord.Targets.Any(t => t.Sub == "Cache")
    && discord.Targets.Any(t => t.Sub == "Code Cache") && discord.Targets.Any(t => t.Sub == "GPUCache")
    && discord.Targets.All(t => t.Root is @"%AppData%\discord" or @"%AppData%\DiscordPTB" or @"%AppData%\DiscordCanary"));
// 追加：Telegram 补根目录 log.txt / debug.log（FilesOnly，不碰 tdata）
var telegram = rules.First(r => r.Id == "social.telegram");
Check("telegram-root-logs", telegram.Targets.Any(t => t.Mode == TargetMode.FilesOnly && t.Sub == "" && t.FilePattern == "log.txt")
    && telegram.Targets.Any(t => t.Mode == TargetMode.FilesOnly && t.Sub == "" && t.FilePattern == "debug.log"));

// ============ 12. v0.3.7：VolumeCache 签名修复＋进程隔离协议 / 大转储 / 只报告项 / CAM 体检 / 一键询问 AI ============
Console.WriteLine("[v0.3.7]");

// ---- VolumeCache 互操作签名审计（v0.3.6 崩溃根因回归钉） ----
// 真机事故：Initialize/InitializeEx 声明多了一个不存在的首参、缺了 LPWSTR*
// 输出参数、pdwFlags 误写 out，参数整体错位，处理器把注册表句柄当字符串
// 指针解引用 → AccessViolation 打死主进程。这里用反射把两个接口的声明
// 钉死成 emptyvc.h 原型，今后谁改错签名自测当场红。
var vcType = typeof(VolumeCacheCleaner);
var vcIf1 = vcType.GetNestedType("IEmptyVolumeCache", BindingFlags.NonPublic)!;
var vcIf2 = vcType.GetNestedType("IEmptyVolumeCache2", BindingFlags.NonPublic)!;
Check("vc-iid-v1", vcIf1.GUID == new Guid("8FCE5227-04DA-11d1-A004-00805F8ABE06"));
Check("vc-iid-v2", vcIf2.GUID == new Guid("02b7e3ba-4db3-11d2-b2d9-00c04f8eec8c"));
Check("vc-iface-iunknown", vcIf1.GetCustomAttribute<InterfaceTypeAttribute>()?.Value == ComInterfaceType.InterfaceIsIUnknown
    && vcIf2.GetCustomAttribute<InterfaceTypeAttribute>()?.Value == ComInterfaceType.InterfaceIsIUnknown);
// 反射口径（实测）：C# 的 ref 参数不带 In/Out 标志（IsIn=IsOut=false），
// out 参数只有 IsOut=true——两者靠这个区分，写错成 out 自测当场能红。
bool IsRef(ParameterInfo p) => p.ParameterType.IsByRef && !p.IsIn && !p.IsOut;
bool IsOut(ParameterInfo p) => p.ParameterType.IsByRef && p.IsOut && !p.IsIn;
var vcInit = vcIf1.GetMethod("Initialize")!.GetParameters();
Check("vc-init-shape", vcInit.Length == 5
    && vcInit[0].ParameterType == typeof(IntPtr)
    && vcInit[1].ParameterType == typeof(string)
    && vcInit[2].ParameterType == typeof(IntPtr).MakeByRefType() && IsOut(vcInit[2])
    && vcInit[3].ParameterType == typeof(IntPtr).MakeByRefType() && IsOut(vcInit[3])
    && vcInit[4].ParameterType == typeof(uint).MakeByRefType() && IsRef(vcInit[4]),
    $"params={vcInit.Length}");
var vcInitEx = vcIf2.GetMethod("InitializeEx")!.GetParameters();
Check("vc-initex-shape", vcInitEx.Length == 7
    && vcInitEx[0].ParameterType == typeof(IntPtr)
    && vcInitEx[1].ParameterType == typeof(string)
    && vcInitEx[2].ParameterType == typeof(string)
    && vcInitEx[3].ParameterType == typeof(IntPtr).MakeByRefType() && IsOut(vcInitEx[3])
    && vcInitEx[4].ParameterType == typeof(IntPtr).MakeByRefType() && IsOut(vcInitEx[4])
    && vcInitEx[5].ParameterType == typeof(IntPtr).MakeByRefType() && IsOut(vcInitEx[5])
    && vcInitEx[6].ParameterType == typeof(uint).MakeByRefType() && IsRef(vcInitEx[6]),
    $"params={vcInitEx.Length}");
var vcUsed = vcIf1.GetMethod("GetSpaceUsed")!.GetParameters();
var vcPurge = vcIf1.GetMethod("Purge")!.GetParameters();
var vcDeact = vcIf1.GetMethod("Deactivate")!.GetParameters();
Check("vc-rest-shape", vcUsed.Length == 2 && vcUsed[0].ParameterType == typeof(long).MakeByRefType() && vcUsed[1].ParameterType == typeof(IntPtr)
    && vcPurge.Length == 2 && vcPurge[0].ParameterType == typeof(long) && vcPurge[1].ParameterType == typeof(IntPtr)
    && vcDeact.Length == 1 && vcDeact[0].ParameterType == typeof(uint).MakeByRefType() && IsOut(vcDeact[0]));
Check("vc-method-sets", vcIf1.GetMethods().Select(m => m.Name).OrderBy(n => n).SequenceEqual(
        new[] { "Deactivate", "GetSpaceUsed", "Initialize", "Purge", "ShowProperties" })
    && vcIf2.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        .Select(m => m.Name).SequenceEqual(new[] { "InitializeEx" }));

// ---- VolumeCache 进程隔离协议（纯逻辑） ----
Check("vcproto-quote-spaces", VolumeCacheProtocol.Quote("Device Driver Packages") == "\"Device Driver Packages\"");
Check("vcproto-quote-plain", VolumeCacheProtocol.Quote(@"C:\") == @"C:\");
Check("vcproto-quote-trail-bs", VolumeCacheProtocol.Quote(@"C:\Program Files\") == "\"C:\\Program Files\\\\\"");
Check("vcproto-args", VolumeCacheProtocol.BuildArguments("probe", "Device Driver Packages", @"C:\")
    == "--volcache probe \"Device Driver Packages\" C:\\");
Check("vcproto-probe-roundtrip", VolumeCacheProtocol.TryParseProbe(VolumeCacheProtocol.FormatProbeResult(12345), out var pp1) && pp1 == 12345);
Check("vcproto-probe-fail-line", VolumeCacheProtocol.TryParseProbe(VolumeCacheProtocol.FormatProbeResult(-1), out var pp2) && pp2 == -1);
Check("vcproto-probe-crash-empty", !VolumeCacheProtocol.TryParseProbe("", out _) && !VolumeCacheProtocol.TryParseProbe(null, out _)
    && !VolumeCacheProtocol.TryParseProbe("some noise\nnot json\n", out _));
Check("vcproto-probe-noisy", VolumeCacheProtocol.TryParseProbe("warn line\n" + VolumeCacheProtocol.FormatProbeResult(777) + "\ntrailing", out var pp3) && pp3 == 777);
Check("vcproto-mode-mismatch", !VolumeCacheProtocol.TryParseProbe(VolumeCacheProtocol.FormatPurgeResult(true, ""), out _)
    && !VolumeCacheProtocol.TryParsePurge(VolumeCacheProtocol.FormatProbeResult(5), out _, out _));
Check("vcproto-purge-roundtrip", VolumeCacheProtocol.TryParsePurge(VolumeCacheProtocol.FormatPurgeResult(false, "系统接口返回 0x80070005"), out var pgOk, out var pgNote)
    && !pgOk && pgNote.Contains("0x80070005"));

// ---- 规则形状：windows.old 扩容 + 三条新规则 ----
var woRule = rules.First(r => r.Id == "windows.old");
Check("windows-old-getcurrent", woRule.Targets.Any(t => t.Root.Contains("$GetCurrent")) && woRule.SeparateConfirm);
var dumpRule = rules.First(r => r.Id == "dumps.oversized");
Check("dumps-rule-shape", dumpRule.Special == "big-dumps" && dumpRule.SeparateConfirm && dumpRule.Targets.Count == 0 && dumpRule.Group == "系统");
var dellRule = rules.First(r => r.Id == "dell.saremediation");
var emuRule = rules.First(r => r.Id == "emulators.data");
Check("report-rules-shape", dellRule.Tier == Tier.Three && dellRule.Special == "dell-saremediation" && dellRule.Targets.Count == 0
    && emuRule.Tier == Tier.Three && emuRule.Special == "emulator-data" && emuRule.Targets.Count == 0);

// ---- v0.3.26.0：权限记录日志异常膨胀（仅报告）形状与口径 ----
// 三档仅报告、Special 专用处理器、无目标（永不进清理链）、不默认勾、
// 不单独确认；文案必须带正解（KB5095093）与「不要直接删」的丑话，
// 且阈值口径与系统空间 CAM 专项同源（引擎 CamLogic 的 1 GB 常量）。
var walRule = rules.First(r => r.Id == "sys.capabilityaccess.wal.report");
Check("wal-rule-shape", walRule.Tier == Tier.Three && walRule.Special == "capabilityaccess-wal-report"
    && walRule.Targets.Count == 0 && walRule.Group == "系统" && !walRule.DefaultChecked && !walRule.SeparateConfirm);
Check("wal-rule-guidance", walRule.Description.Contains("KB5095093") && walRule.Description.Contains("不要直接删")
    && walRule.DescriptionEn.Contains("KB5095093") && CamLogic.WalReportThresholdBytes == 1024L * 1024 * 1024
    && CamLogic.WalFileName == "CapabilityAccessManager.db-wal");

// ---- v0.3.28.2：浏览器端侧 AI 模型（仅报告）形状与口径 ----
// 三档仅报告、Special 专用处理器、无目标（永不进清理链）、不默认勾、不单独确认；
// 文案必须带「删了会重新下载」的丑话与浏览器内开关指路（删了重下是这两条的命门）。
var chromeModelRule = rules.First(r => r.Id == "browser.chrome.ondemandmodel.report");
Check("chrome-model-rule-shape", chromeModelRule.Tier == Tier.Three && chromeModelRule.Special == "chrome-ondemandmodel-report"
    && chromeModelRule.Targets.Count == 0 && chromeModelRule.Group == "浏览器" && !chromeModelRule.DefaultChecked && !chromeModelRule.SeparateConfirm);
Check("chrome-model-rule-guidance", chromeModelRule.Description.Contains("OptGuideOnDeviceModel") && chromeModelRule.Description.Contains("重新下载")
    && chromeModelRule.Description.Contains("On-device AI") && chromeModelRule.DescriptionEn.Contains("OptGuideOnDeviceModel"));
var edgeModelRule = rules.First(r => r.Id == "browser.edge.ondemandmodel.report");
Check("edge-model-rule-shape", edgeModelRule.Tier == Tier.Three && edgeModelRule.Special == "edge-ondemandmodel-report"
    && edgeModelRule.Targets.Count == 0 && edgeModelRule.Group == "浏览器" && !edgeModelRule.DefaultChecked && !edgeModelRule.SeparateConfirm);
Check("edge-model-rule-guidance", edgeModelRule.Description.Contains("EdgeLLMOnDeviceModel") && edgeModelRule.Description.Contains("重新下载")
    && edgeModelRule.Description.Contains("edge://settings/ai") && edgeModelRule.DescriptionEn.Contains("EdgeLLMOnDeviceModel"));

// ---- v0.3.7.9 B 站狩猎 6 条：形状与收窄口径（报告为准，不许放宽） ----
// WeMeet：只收两个日志子目录，根目录（混登录信息/会议记录/下载）永不命中
var wemeet = rules.First(r => r.Id == "social.wemeet.logs");
Check("wemeet-logs-only", wemeet.Targets.Count == 2
    && wemeet.Targets.All(t => t.Root == @"%AppData%\Tencent\WeMeet")
    && wemeet.Targets.Any(t => t.Sub == @"Global\Logs") && wemeet.Targets.Any(t => t.Sub == "Logs"));
Check("wemeet-root-not-hit", wemeet.Targets.All(t => t.Sub.Length > 0)
    && !wemeet.Targets.Any(t => t.Sub.Equals("Global", StringComparison.OrdinalIgnoreCase)));
// DaVinci：只收两处 Support\logs；证伪的固定缓存路径（RenderCache）全库不许出现
var davinci = rules.First(r => r.Id == "app.davinci.logs");
Check("davinci-logs-only", davinci.Targets.Count == 2
    && davinci.Targets.All(t => t.Sub == "logs")
    && davinci.Targets.Any(t => t.Root == @"%AppData%\Blackmagic Design\DaVinci Resolve\Support")
    && davinci.Targets.Any(t => t.Root == @"%ProgramData%\Blackmagic Design\DaVinci Resolve\Support"));
Check("davinci-no-cache-path", rules.All(r => r.Targets.All(t =>
    !(t.Root + "\\" + t.Sub).Contains("RenderCache", StringComparison.OrdinalIgnoreCase)))
    && davinci.Targets.All(t => !(t.Root + "\\" + t.Sub).Contains("Cache", StringComparison.OrdinalIgnoreCase)));
// Filmora：二档默认不勾＋年龄门槛在场；目标恰为 ProgramFiles 的 log 与 Documents 下的自有 Temp
var filmora = rules.First(r => r.Id == "app.filmora.logs");
Check("filmora-shape", (int)filmora.Tier == 2 && !filmora.DefaultChecked && filmora.MinAgeHours > 0
    && filmora.Targets.Count == 2
    && filmora.Targets.Any(t => t.Root == @"%ProgramFiles%\Wondershare\Wondershare Filmora" && t.Sub == "log")
    && filmora.Targets.Any(t => t.Root == @"%USERPROFILE%\Documents\Wondershare Filmora" && t.Sub == "Temp"));
// 三条仅报告：Special 处理器在场、零路径目标（删除入口从数据层就不存在）
var msRule = rules.First(r => r.Id == "apple.mobilesync.backup");
var ollamaRule = rules.First(r => r.Id == "dev.ollama.models");
var jyDraftRule = rules.First(r => r.Id == "app.jianying.drafts");
Check("report3-shape", msRule.Special == "mobilesync-backup" && msRule.Targets.Count == 0
    && ollamaRule.Special == "ollama-models" && ollamaRule.Targets.Count == 0
    && jyDraftRule.Special == "jianying-drafts" && jyDraftRule.Targets.Count == 0);

// ---- 只报告目录收敛：不存在丢弃/同目录去重/父目录吞子目录 ----
var reportExisting = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    { @"C:\Users\x\AppData\Roaming\Apple Computer\MobileSync\Backup", @"C:\Users\x\Apple\MobileSync\Backup", @"C:\Users\x\Apple" };
var reportPicked = SpecialJudges.SelectReportDirs(new[]
{
    ("旧版", @"C:\Users\x\AppData\Roaming\Apple Computer\MobileSync\Backup"),
    ("旧版别名", @"c:\users\x\appdata\roaming\apple computer\mobilesync\backup"),
    ("商店版", @"C:\Users\x\Apple\MobileSync\Backup"),
    ("商店版父目录", @"C:\Users\x\Apple"),
    ("不存在的", @"C:\Nope\Missing"),
}, p => reportExisting.Contains(p));
Check("reportdirs-pick", reportPicked.Count == 2 && reportPicked[0].Label == "旧版" && reportPicked[1].Label == "商店版父目录",
    $"picked={reportPicked.Count}");
// 父目录先到时子目录被吞（防同一批字节数两遍）
var reportPicked2 = SpecialJudges.SelectReportDirs(new[]
{
    ("父", @"C:\Users\x\Apple"),
    ("子", @"C:\Users\x\Apple\MobileSync\Backup"),
}, p => reportExisting.Contains(p));
Check("reportdirs-parent-covers-child", reportPicked2.Count == 1 && reportPicked2[0].Label == "父");

// ---- Ollama 模型目录解析：环境变量优先，缺省回落 .ollama\models ----
Check("ollama-env-first", SpecialJudges.ResolveOllamaModelsDir(@"D:\AI\Models", @"C:\Users\x") == @"D:\AI\Models");
Check("ollama-env-blank-fallback", SpecialJudges.ResolveOllamaModelsDir("  ", @"C:\Users\x") == @"C:\Users\x\.ollama\models"
    && SpecialJudges.ResolveOllamaModelsDir(null, @"C:\Users\x\") == @"C:\Users\x\.ollama\models");
Check("ollama-no-home", SpecialJudges.ResolveOllamaModelsDir(null, null) == "" && SpecialJudges.ResolveOllamaModelsDir("", " ") == "");

// ---- 大转储选择：名闸/阈值边界/系统排除/黑名单/去重/降序 ----
const long MiB = 1024L * 1024;
Check("dumps-name-gate", SpecialJudges.IsOversizedDumpName("CrashDump.dmp") && SpecialJudges.IsOversizedDumpName("x.DMP")
    && !SpecialJudges.IsOversizedDumpName("x.mdmp") && !SpecialJudges.IsOversizedDumpName("x.dmp.bak") && !SpecialJudges.IsOversizedDumpName(""));
Check("dumps-threshold", SpecialJudges.OversizedDumpThresholdBytes == 512 * MiB
    && SpecialJudges.IsOversizedDump(512 * MiB, "a.dmp") && !SpecialJudges.IsOversizedDump(512 * MiB - 1, "a.dmp")
    && !SpecialJudges.IsOversizedDump(2 * GiB, "a.log"));
var dumpEntries = new List<RawEntry>
{
    new() { FullPath = @"C:\Games\SM2\CrashDump.dmp", Size = 600 * MiB },
    new() { FullPath = @"C:\Games\SM2\CrashDump.dmp", Size = 600 * MiB },
    new() { FullPath = @"C:\Windows\MEMORY.DMP", Size = 2 * GiB },
    new() { FullPath = @"C:\Windows\Minidump\a.dmp", Size = 600 * MiB },
    new() { FullPath = @"C:\Users\x\AppData\Local\CrashDumps\a.dmp", Size = 600 * MiB },
    new() { FullPath = @"C:\ProgramData\Microsoft\Windows\WER\ReportQueue\a.dmp", Size = 600 * MiB },
    new() { FullPath = @"C:\Windows\WinSxS\amd64_x\huge.dmp", Size = 3 * GiB },
    new() { FullPath = @"C:\Temp\small.dmp", Size = 100 * MiB },
    new() { FullPath = @"C:\Temp\dir.dmp", Size = 5 * GiB, IsDir = true },
    new() { FullPath = @"C:\Z\bigger.dmp", Size = 900 * MiB },
};
var dumpSysFiles = new[] { @"C:\Windows\MEMORY.DMP" };
var dumpSysDirs = new[] { @"C:\Windows\Minidump", @"C:\Windows\LiveKernelReports",
    @"C:\Users\x\AppData\Local\CrashDumps", @"C:\ProgramData\Microsoft\Windows\WER", @"C:\Users\x\AppData\Local\Microsoft\Windows\WER" };
var (dumpHits, dumpBlack, dumpSys) = SpecialJudges.SelectOversizedDumps(dumpEntries, dumpSysFiles, dumpSysDirs);
Check("dumps-select-count", dumpHits.Count == 2, $"hits={dumpHits.Count}");
Check("dumps-select-order", dumpHits.Count == 2 && dumpHits[0].FullPath.EndsWith("bigger.dmp") && dumpHits[1].FullPath.EndsWith("CrashDump.dmp"));
Check("dumps-select-excluded", dumpSys == 4, $"sys={dumpSys}");
Check("dumps-select-blacklisted", dumpBlack == 1, $"black={dumpBlack}");

// ---- Dell SARemediation 目录名判定 ----
Check("dell-name-exact", SpecialJudges.IsSaRemediationDirName("SARemediation") && SpecialJudges.IsSaRemediationDirName("saremediation"));
Check("dell-name-old-variant", SpecialJudges.IsSaRemediationDirName("SARemediation_old_de372b19-1111-2222-3333-444455556666"));
Check("dell-name-lookalike", !SpecialJudges.IsSaRemediationDirName("SARemediation2") && !SpecialJudges.IsSaRemediationDirName("SARemediation_oldX".Replace("_oldX", "X"))
    && !SpecialJudges.IsSaRemediationDirName("Dell") && !SpecialJudges.IsSaRemediationDirName("") && !SpecialJudges.IsSaRemediationDirName(null));

// ---- 模拟器候选收敛：vms 优先/不存在丢弃/重复与父子去重 ----
var emuExisting = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    { @"D:\LDPlayer9", @"D:\LDPlayer9\vms", @"C:\Program Files\Netease\MuMuPlayer-12.0", @"C:\ProgramData\BlueStacks_nxt", @"C:\ProgramData\BlueStacks_nxt\Engine" };
var emuPicked = SpecialJudges.SelectEmulatorDataDirs(new[]
{
    new SpecialJudges.EmulatorCandidate { Label = "雷电模拟器", DataDir = @"D:\LDPlayer9", PreferVmsSubdir = true },
    new SpecialJudges.EmulatorCandidate { Label = "雷电模拟器", DataDir = @"D:\LDPlayer9", PreferVmsSubdir = true },
    new SpecialJudges.EmulatorCandidate { Label = "MuMu 模拟器", DataDir = @"C:\Program Files\Netease\MuMuPlayer-12.0", PreferVmsSubdir = true },
    new SpecialJudges.EmulatorCandidate { Label = "夜神模拟器", DataDir = @"C:\NoxMissing", PreferVmsSubdir = false },
    new SpecialJudges.EmulatorCandidate { Label = "蓝叠模拟器（BlueStacks）", DataDir = @"C:\ProgramData\BlueStacks_nxt", PreferVmsSubdir = false },
    new SpecialJudges.EmulatorCandidate { Label = "蓝叠子目录", DataDir = @"C:\ProgramData\BlueStacks_nxt\Engine", PreferVmsSubdir = false },
}, p => emuExisting.Contains(p));
Check("emu-pick-count", emuPicked.Count == 3, $"picked={emuPicked.Count}");
Check("emu-pick-vms-first", emuPicked.Count == 3 && emuPicked[0].Dir == @"D:\LDPlayer9\vms"
    && emuPicked[1].Dir == @"C:\Program Files\Netease\MuMuPlayer-12.0"
    && emuPicked[2].Dir == @"C:\ProgramData\BlueStacks_nxt");

// ---- CAM 体检纯逻辑：修复构建/分流/阈值/路径硬校验 ----
Check("cam-fixed-builds", CamLogic.IsFixedBuild(26100, 8737) == true && CamLogic.IsFixedBuild(26100, 8736) == false
    && CamLogic.IsFixedBuild(26200, 9000) == true && CamLogic.IsFixedBuild(26200, 100) == false);
Check("cam-unknown-builds", CamLogic.IsFixedBuild(22631, 9999) == null && CamLogic.IsFixedBuild(0, 0) == null);
Check("cam-judge-below", CamLogic.JudgeCam(CamLogic.WalReportThresholdBytes - 1, false) == CamLogic.CamDisposition.BelowThreshold
    && CamLogic.JudgeCam(0, null) == CamLogic.CamDisposition.BelowThreshold);
Check("cam-judge-needs-update", CamLogic.JudgeCam(CamLogic.WalReportThresholdBytes, false) == CamLogic.CamDisposition.NeedsUpdate
    && CamLogic.JudgeCam(300L * GiB, false) == CamLogic.CamDisposition.NeedsUpdate);
Check("cam-judge-ready", CamLogic.JudgeCam(CamLogic.WalReportThresholdBytes, true) == CamLogic.CamDisposition.ReadyToClean
    && CamLogic.JudgeCam(5 * GiB, null) == CamLogic.CamDisposition.ReadyToClean);
var camPd = @"C:\ProgramData";
var camWal = @"C:\ProgramData\Microsoft\Windows\CapabilityAccessManager\CapabilityAccessManager.db-wal";
Check("cam-wal-path-ok", CamLogic.IsCamWalPath(camWal, camPd)
    && CamLogic.IsCamWalPath(camWal.ToUpperInvariant(), camPd));
Check("cam-wal-path-rejects-db", !CamLogic.IsCamWalPath(@"C:\ProgramData\Microsoft\Windows\CapabilityAccessManager\CapabilityAccessManager.db", camPd)
    && !CamLogic.IsCamWalPath(@"C:\ProgramData\Microsoft\Windows\CapabilityAccessManager\CapabilityAccessManager.db-shm", camPd));
Check("cam-wal-path-rejects-other", !CamLogic.IsCamWalPath(@"C:\Elsewhere\CapabilityAccessManager.db-wal", camPd)
    && !CamLogic.IsCamWalPath("", camPd) && !CamLogic.IsCamWalPath(null, camPd));

// ---- CAM 清理后服务恢复校验（v0.3.7.9）：运行/补启成功/补启失败三分支 ----
// 已在运行：直接 Running，补启一次都不许调
int camStartCalls = 0;
Check("cam-verify-running", CamLogic.VerifyCamService(() => true, () => camStartCalls++)
    == CamLogic.CamServiceRecovery.Running && camStartCalls == 0);
// 没在运行、补启后起来：Recovered，且恰好补启一次
bool camSvcUp = false; camStartCalls = 0;
Check("cam-verify-recovered", CamLogic.VerifyCamService(() => camSvcUp, () => { camStartCalls++; camSvcUp = true; })
    == CamLogic.CamServiceRecovery.Recovered && camStartCalls == 1);
// 没在运行、补启后仍没起来：Failed（宿主据此显式告警），补启仍只试一次
camStartCalls = 0;
Check("cam-verify-failed", CamLogic.VerifyCamService(() => false, () => camStartCalls++)
    == CamLogic.CamServiceRecovery.Failed && camStartCalls == 1);
// 探活抛错按没起来处理、补启抛错也不许把校验本身炸掉
Check("cam-verify-probe-throws", CamLogic.VerifyCamService(
    () => throw new InvalidOperationException("wmi down"), () => throw new InvalidOperationException("net start failed"))
    == CamLogic.CamServiceRecovery.Failed);

// ---- 一键询问 AI：模板原文钉死 + 询问包组装 ----
var tpl = AiAdvisor.CensusPromptTemplate;
Check("census-template-original", tpl.Contains("请帮我分析这台电脑的 C 盘") && tpl.Contains("本次只检查，不删除、不移动文件，不卸载软件，不修改系统设置")
    && tpl.Contains("先给我检查结果和清理建议，等我确认具体项目后再操作"));
Check("census-template-supplements", tpl.Contains("Top 20") && tpl.Contains("还在增长的请特别标注")
    && tpl.Contains("不要推荐任何第三方清理工具，不要建议清理注册表") && tpl.Contains("删错的后果")
    && tpl.Contains("先给汇总（三堆各自的可释放总量），再给明细") && tpl.Contains("不下“重复”结论"));
var censusData = new AiAdvisor.CensusData
{
    DriveLabel = "C:", DriveTotalBytes = 500 * GiB, DriveFreeBytes = 100 * GiB,
    NowLocal = new DateTime(2026, 12, 6, 12, 0, 0), RecentDays = 7,
};
censusData.TopDirs.Add(new AiAdvisor.CensusDirItem(@"C:\Users\Somebody\Downloads", 3 * GiB));
censusData.TopFiles.Add(new AiAdvisor.CensusFileItem(@"C:\Games\big.dmp", 2 * GiB, new DateTime(2026, 12, 5, 9, 0, 0)));
censusData.TopFiles.Add(new AiAdvisor.CensusFileItem(@"C:\Old\archive.zip", 1 * GiB, new DateTime(2025, 1, 1, 0, 0, 0)));
censusData.FocusItems.Add(new AiAdvisor.CensusMeasure("回收站", @"C:\$Recycle.Bin", 5 * GiB, true));
censusData.FocusItems.Add(new AiAdvisor.CensusMeasure("软件缓存（尚未做过清理扫描，本次未统计）", "", 0, false));
censusData.SystemItems.Add(new AiAdvisor.CensusSystemItem("Windows.old（旧系统）", 0, true, "未发现，没有升级残留"));
var pkg = AiAdvisor.BuildCensusPackage(censusData, redact: false);
Check("census-package-starts-with-template", pkg.StartsWith(tpl));
Check("census-package-sections", pkg.Contains("## 最大的文件夹（Top 20，实测）") && pkg.Contains("## 系统占用单列")
    && pkg.Contains(@"C:\$Recycle.Bin") && pkg.Contains("未能读取"));
Check("census-package-growing-flag", pkg.Contains("big.dmp") && pkg.Contains("可能还在增长")
    && pkg.Split('\n').First(l => l.Contains("archive.zip")).Contains("可能还在增长") == false);
var pkgRedacted = AiAdvisor.BuildCensusPackage(censusData, redact: true);
Check("census-package-redact", !pkgRedacted.Contains("Somebody") && pkgRedacted.Contains("<用户>")
    && pkg.Contains("Somebody"));
// v0.3.7.1 回归钉（真机实证）：Top 列表里含「用户配置根目录本身」一行时，
// 脱敏后该行大小不许丢——每行都必须带完整大小（数字＋单位）
var censusRoot = new AiAdvisor.CensusData
{
    DriveLabel = "C:", DriveTotalBytes = 500 * GiB, DriveFreeBytes = 100 * GiB,
    NowLocal = new DateTime(2026, 12, 6, 12, 0, 0), RecentDays = 7,
};
censusRoot.TopDirs.Add(new AiAdvisor.CensusDirItem(@"C:\Users\Somebody", 7 * GiB + 512 * 1024 * 1024));
censusRoot.TopDirs.Add(new AiAdvisor.CensusDirItem(@"C:\Windows", 8 * GiB));
censusRoot.TopFiles.Add(new AiAdvisor.CensusFileItem(@"C:\Users\Somebody\Downloads\setup.exe", 256 * 1024 * 1024, new DateTime(2026, 12, 1, 8, 0, 0)));
var pkgRoot = AiAdvisor.BuildCensusPackage(censusRoot, redact: true);
var sizeRe = new System.Text.RegularExpressions.Regex(@"\d+\.\d+ (B|KB|MB|GB|TB)");
string[] SectionLines(string pkgText, string header)
{
    var seg = pkgText.Split(new[] { header }, StringSplitOptions.None)[1];
    var end = seg.IndexOf("## ", StringComparison.Ordinal);
    if (end >= 0) seg = seg[..end];
    return seg.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("- ")).ToArray();
}
var rootDirLines = SectionLines(pkgRoot, "## 最大的文件夹（Top 20，实测）");
Check("census-topdirs-every-line-has-size", rootDirLines.Length == 2 && rootDirLines.All(l => sizeRe.IsMatch(l)),
    string.Join(" / ", rootDirLines));
Check("census-topdirs-profile-root-line-intact", rootDirLines.Any(l => l == @"- C:\Users\<用户>｜7.50 GB"),
    string.Join(" / ", rootDirLines));
var rootFileLines = SectionLines(pkgRoot, "## 最大的单个文件（Top 20，实测）");
Check("census-topfiles-every-line-has-size", rootFileLines.Length == 1 && rootFileLines.All(l => sizeRe.IsMatch(l)),
    string.Join(" / ", rootFileLines));
// 整树收集的取消打点（v0.3.7.1 假死修复的引擎侧）：令牌先取消时必须立刻抛、不许把树走完
var collectDir = Path.Combine(fx, "collect-cancel");
Directory.CreateDirectory(Path.Combine(collectDir, "a", "b"));
File.WriteAllText(Path.Combine(collectDir, "a", "f1.bin"), "x");
File.WriteAllText(Path.Combine(collectDir, "a", "b", "f2.bin"), "y");
Check("collect-tree-basic", Scanner.CollectTreeFiles(collectDir).Files.Count == 2);
using var preCancelled = new CancellationTokenSource();
preCancelled.Cancel();
bool collectThrew = false;
try { Scanner.CollectTreeFiles(collectDir, preCancelled.Token); }
catch (OperationCanceledException) { collectThrew = true; }
Check("collect-tree-cancelled-throws", collectThrew);
// 整树扩展名聚合（v0.3.7.3 切页假死根治的引擎侧）：一遍自底向上算清每个
// 目录的子树扩展名字节，占用图取色从「每问一个目录重扫整棵子树」变查表。
DirNode MkDir(string name, params FileNode[] files)
{
    var d = new DirNode { Name = name, FullPath = name };
    d.Files.AddRange(files);
    return d;
}
FileNode MkFile(string name, long size) => new() { Name = name, FullPath = name, Size = size };
var leafA = MkDir("a", MkFile("x.txt", 100), MkFile("y.bin", 50));
var leafB = MkDir("b", MkFile("z.txt", 30));
var treeRoot = MkDir("root", MkFile("r.bin", 200));
treeRoot.Children.Add(leafA); treeRoot.Children.Add(leafB);
leafA.Parent = treeRoot; leafB.Parent = treeRoot;
var totals = SpaceAnalyzer.BuildExtensionTotals(treeRoot);
Check("ext-totals-leaf-own-only", totals[leafA][".txt"] == 100 && totals[leafA][".bin"] == 50 && totals[leafA].Count == 2);
Check("ext-totals-root-aggregates-subtree", totals[treeRoot][".txt"] == 130 && totals[treeRoot][".bin"] == 250);
Check("ext-totals-every-dir-present", totals.Count == 3 && totals.ContainsKey(leafB) && totals[leafB][".txt"] == 30);
Check("ext-dominant-picks-largest", SpaceAnalyzer.DominantExtension(totals[treeRoot]) == ".bin");
Check("ext-dominant-empty-null", SpaceAnalyzer.DominantExtension(new Dictionary<string, long>()) == null);
var emptyDir = MkDir("empty");
var totals2 = SpaceAnalyzer.BuildExtensionTotals(emptyDir);
Check("ext-totals-empty-dir-empty-map", totals2[emptyDir].Count == 0 && SpaceAnalyzer.DominantExtension(totals2[emptyDir]) == null);

// ============ AnalysisTarget：盘符默认与目标校验（v0.3.7.6） ============
// 真机回归三条路径的纯逻辑钉死：未选点开始（空目标必须在入口被中文拦下）、
// 选自定义文件夹后开始（合法目录放行）、下拉默认态（任何情形都有默认盘）。
Console.WriteLine("[AnalysisTarget]");
var driveList = new List<AnalysisTarget.DriveChoice>
{
    new(@"C:\", true), new(@"D:\", false), new(@"E:\", false),
};
Check("pick-preferred-wins", AnalysisTarget.PickDefaultDrive(driveList, @"D:\") == @"D:\");
Check("pick-preferred-case-insensitive", AnalysisTarget.PickDefaultDrive(driveList, @"d:\") == @"D:\");
Check("pick-system-when-no-preferred", AnalysisTarget.PickDefaultDrive(driveList, null) == @"C:\");
Check("pick-first-when-no-system", AnalysisTarget.PickDefaultDrive(
    new List<AnalysisTarget.DriveChoice> { new(@"D:\", false), new(@"E:\", false) }, null) == @"D:\");
Check("pick-unknown-preferred-falls-to-system", AnalysisTarget.PickDefaultDrive(driveList, @"X:\") == @"C:\");
Check("pick-empty-list-null", AnalysisTarget.PickDefaultDrive(new List<AnalysisTarget.DriveChoice>(), null) == null);
// drives.list 迟到/为空的兜底：清单为空也必须算得出默认系统盘，下拉脸面永不为空。
Check("ensure-empty-list-system-root", AnalysisTarget.EnsureDefaultDrive(new List<AnalysisTarget.DriveChoice>(), null, @"C:\") == @"C:\");
Check("ensure-empty-list-bare-letter", AnalysisTarget.EnsureDefaultDrive(new List<AnalysisTarget.DriveChoice>(), null, "C:") == @"C:\");
Check("ensure-empty-list-null-root", AnalysisTarget.EnsureDefaultDrive(new List<AnalysisTarget.DriveChoice>(), null, null) == @"C:\");
Check("ensure-normal-list", AnalysisTarget.EnsureDefaultDrive(driveList, null, @"C:\") == @"C:\");

Func<string, bool> existsAll = _ => true;
Func<string, bool> existsNone = _ => false;
Check("validate-null-blocked", !AnalysisTarget.Validate(null, existsAll).Ok
    && AnalysisTarget.Validate(null, existsAll).Error == AnalysisTarget.EmptyTargetError);
Check("validate-empty-blocked", !AnalysisTarget.Validate("", existsAll).Ok
    && AnalysisTarget.Validate("", existsAll).Error == AnalysisTarget.EmptyTargetError);
Check("validate-blank-blocked", !AnalysisTarget.Validate("   ", existsAll).Ok);
Check("validate-relative-blocked", !AnalysisTarget.Validate(@"foo\bar", existsAll).Ok
    && AnalysisTarget.Validate(@"foo\bar", existsAll).Error == AnalysisTarget.NotRootedError);
Check("validate-drive-root-ok", AnalysisTarget.Validate(@"C:\", existsAll) is { Ok: true, Normalized: @"C:\" });
Check("validate-drive-letter-ok", AnalysisTarget.Validate("C:", existsAll) is { Ok: true, Normalized: @"C:\" });
Check("validate-custom-folder-ok", AnalysisTarget.Validate(@"D:\jiqing-v0.3.7.5", existsAll) is { Ok: true, Normalized: @"D:\jiqing-v0.3.7.5" });
Check("validate-custom-folder-slashes", AnalysisTarget.Validate("D:/data/sub/", existsAll) is { Ok: true, Normalized: @"D:\data\sub" });
Check("validate-missing-blocked", !AnalysisTarget.Validate(@"C:\", existsNone).Ok
    && AnalysisTarget.Validate(@"C:\", existsNone).Error == AnalysisTarget.MissingTargetError);
Check("validate-unc-ok", AnalysisTarget.Validate(@"\\server\share\dir", existsAll).Ok);

// ============ HumanError：错误文案人话守卫（v0.3.7.6） ============
// 全局纪律：弹给用户的错误文案不许带英文异常特征串；原文只进日志。
Console.WriteLine("[HumanError]");
const string ScreenshotRaw = "Drive name must be a root directory (i.e. 'C:\\') or a drive letter ('C'). (Parameter 'driveName')";
Check("raw-screenshot-looks-raw", HumanError.LooksRaw(ScreenshotRaw));
Check("raw-screenshot-sanitized", HumanError.Sanitize(ScreenshotRaw) == HumanError.GenericFallback
    && !HumanError.Sanitize(ScreenshotRaw).Contains("Parameter"));
Check("raw-js-style-looks-raw", HumanError.LooksRaw("Cannot set properties of null (setting 'innerHTML')"));
Check("raw-type-name-looks-raw", HumanError.LooksRaw("System.IO.IOException: The process cannot access the file"));
Check("raw-hex-looks-raw", HumanError.LooksRaw("操作失败 0x80070005"));
Check("own-busy-passes", HumanError.IsDisplayable("分析正忙（另一项分析操作还没结束），请稍等一下再试。"));
Check("own-cancel-passes", HumanError.IsDisplayable("已取消。"));
Check("own-wrapped-passes", HumanError.IsDisplayable("删除失败：这个文件正被别的程序占用"));
Check("own-mft-note-passes", HumanError.IsDisplayable("目录遍历（MFT 读取失败，已改走目录遍历）"));
Check("empty-not-displayable", !HumanError.IsDisplayable("") && !HumanError.IsDisplayable(null) && !HumanError.IsDisplayable("   "));
Check("sanitize-keeps-own", HumanError.Sanitize("还没有分析结果。") == "还没有分析结果。");
Check("forex-argument-human", !HumanError.ForException(new ArgumentException(ScreenshotRaw)).Contains("Parameter")
    && HumanError.ForException(new ArgumentException(ScreenshotRaw)).Contains("不合法"));
Check("forex-unauthorized-human", HumanError.ForException(new UnauthorizedAccessException("Access to the path is denied.")).Contains("权限不够"));
Check("forex-io-human", HumanError.ForException(new IOException("The device is not ready.")).Contains("读写磁盘时出错"));
Check("forex-own-message-passthrough", HumanError.ForException(new Exception("未知方法：foo.bar")) == "未知方法：foo.bar");
Check("wrap-clean-appends", HumanError.Wrap("删除失败", new Exception("文件正被占用")) == "删除失败：文件正被占用");
Check("wrap-raw-drops-detail", HumanError.Wrap("删除失败", new IOException("The process cannot access the file 'x' because it is being used by another process."))
    == "删除失败（详情已记入日志）");
// 守卫总断言：样本原文逐条过 Sanitize，产物一律不含英文异常特征串。
var rawSamples = new[]
{
    ScreenshotRaw,
    "Cannot set properties of null (setting 'onclick')",
    "System.UnauthorizedAccessException: Access to the path 'C:\\x' is denied.",
    "The drive name must be a root directory. (Parameter 'driveName')",
    "Object reference not set to an instance of an object.",
    "HRESULT: 0x80004005, Unspecified error",
};
Check("guard-samples-all-clean", rawSamples.All(s => !HumanError.LooksRaw(HumanError.Sanitize(s))));

// ============ DriveGuard：设备探活隔离（v0.3.7.7） ============
Console.WriteLine("[DriveGuard]");
// 全部健康：顺序与值原样回来
var okProbes = DriveGuard.ProbeAll(new[]
{
    new DriveGuard.Probe<long>(@"C:\", () => 100),
    new DriveGuard.Probe<long>(@"D:\", () => 200),
});
Check("guard-all-ok", okProbes.Count == 2 && okProbes.All(o => o.Ok) && okProbes[1].Value == 200);
// 一项探活抛错：只跳过它自己，其余照常；失败项留痕（盘名＋异常类型）
var mixedProbes = DriveGuard.ProbeAll(new[]
{
    new DriveGuard.Probe<long>(@"C:\", () => 100),
    new DriveGuard.Probe<long>(@"E:\", () => throw new IOException("设备未就绪")),
    new DriveGuard.Probe<long>(@"D:\", () => 200),
});
Check("guard-throw-isolated", mixedProbes.Count == 3 && mixedProbes[0].Ok && !mixedProbes[1].Ok && mixedProbes[2].Ok && mixedProbes[2].Value == 200);
Check("guard-throw-trace", mixedProbes[1].ErrorType == "IOException" && mixedProbes[1].SkipText.Contains(@"E:\"));
// 枚举中途消失：枚举时在、探活时已被拔出（抛错）——整表仍返回其余健康盘
var vanishProbes = DriveGuard.ProbeAll(new[]
{
    new DriveGuard.Probe<DriveGuard.DriveFacts>(@"C:\", () => new DriveGuard.DriveFacts(true, true, 500)),
    new DriveGuard.Probe<DriveGuard.DriveFacts>(@"F:\", () => throw new DriveNotFoundException("盘已被拔出")),
    new DriveGuard.Probe<DriveGuard.DriveFacts>(@"G:\", () => new DriveGuard.DriveFacts(false, false, 0)),
});
Check("guard-vanish-isolated", vanishProbes.Count == 3 && vanishProbes[0].Ok && !vanishProbes[1].Ok && vanishProbes[2].Ok && !vanishProbes[2].Value.IsReady && vanishProbes[0].Value.FreeBytes == 500);
// 长耗时探活：耗时留痕、其余项照常回来（慢不传染，慢有账可查）
var slowProbes = DriveGuard.ProbeAll(new[]
{
    new DriveGuard.Probe<int>(@"C:\", () => 1),
    new DriveGuard.Probe<int>(@"H:\", () => { System.Threading.Thread.Sleep(150); return 2; }),
    new DriveGuard.Probe<int>(@"D:\", () => 3),
});
Check("guard-slow-traced", slowProbes.All(o => o.Ok) && slowProbes[1].ElapsedMs >= 100 && slowProbes[2].Value == 3);
// 选盘口径：坏盘跳过后选次优；可移动盘哪怕空间最大也不候选；全坏回 null（调用方回落系统盘）
var pickOutcomes = DriveGuard.ProbeAll(new[]
{
    new DriveGuard.Probe<DriveGuard.DriveFacts>(@"C:\", () => new DriveGuard.DriveFacts(true, true, 300)),
    new DriveGuard.Probe<DriveGuard.DriveFacts>(@"E:\", () => throw new IOException("坏盘")),
    new DriveGuard.Probe<DriveGuard.DriveFacts>(@"D:\", () => new DriveGuard.DriveFacts(true, true, 900)),
    new DriveGuard.Probe<DriveGuard.DriveFacts>(@"F:\", () => new DriveGuard.DriveFacts(false, true, 99999)),
});
Check("guard-pick-roomiest", DriveGuard.PickRoomiestFixed(pickOutcomes) == @"D:\");
var allBadProbes = DriveGuard.ProbeAll(new[]
{
    new DriveGuard.Probe<DriveGuard.DriveFacts>(@"E:\", () => throw new IOException("坏盘")),
});
Check("guard-pick-none-null", DriveGuard.PickRoomiestFixed(allBadProbes) == null);
// 与默认盘口径组合：坏盘被剔后，存活清单喂 EnsureDefaultDrive，默认系统盘仍在位
var survivingChoices = pickOutcomes.Where(o => o.Ok)
    .Select(o => new AnalysisTarget.DriveChoice(o.Name, o.Name == @"C:\")).ToList();
Check("guard-default-drive-survives", AnalysisTarget.EnsureDefaultDrive(survivingChoices, null, @"C:\") == @"C:\");

// ============ MFT 读取取消（v0.3.7.7） ============
Console.WriteLine("[MftCancel]");
using var mftCts = new System.Threading.CancellationTokenSource();
mftCts.Cancel();
bool readAllCancelled = false;
try { MftParser.ReadAll(new MemoryStream(Array.Empty<byte>()), 1024, null, 4096, null, mftCts.Token); }
catch (OperationCanceledException) { readAllCancelled = true; }
Check("mft-readall-cancelled", readAllCancelled);
bool runsCancelled = false;
try { MftParser.ReadViaRuns(new MemoryStream(Array.Empty<byte>()), new List<MftRun>(), 4096, 1024, 0, null, null, mftCts.Token); }
catch (OperationCanceledException) { runsCancelled = true; }
Check("mft-readviaruns-cancelled", runsCancelled);
Check("mft-readall-empty-ok", MftParser.ReadAll(new MemoryStream(Array.Empty<byte>()), 1024).Count == 0);

// ============ DriveProbeCache：探活缓存与调度策略（v0.3.7.8） ============
// 「探活全异步、界面永不等盘」的策略钉死：假探活永久阻塞（开一轮永不
// 结算）时，其他盘的探活/读缓存/启动选盘全部照常；负结果 TTL 内不重
// 复冷探；超时放弃后的迟到结果按代际丢弃。时钟全用假时间注入。
Console.WriteLine("[DriveProbeCache]");
var pcT0 = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
var pc = new DriveProbeCache();
// 在飞去重：同一盘同时只许一轮
Check("cache-begin-first-ok", pc.TryBeginProbe(@"C:\", pcT0, false, out var pcGenC1) && pcGenC1 > 0);
Check("cache-begin-duplicate-blocked", !pc.TryBeginProbe(@"C:\", pcT0, false, out _));
// 假探活永久阻塞：Z: 开一轮永不结算——其他盘的探活与结算不受任何影响
Check("cache-blocked-z-begins", pc.TryBeginProbe(@"Z:\", pcT0, false, out var pcGenZ1));
Check("cache-blocked-others-still-work", pc.TryBeginProbe(@"D:\", pcT0, false, out var pcGenD1)
    && pc.CompleteProbe(@"D:\", pcGenD1, new DriveGuard.DriveFacts(true, true, 500, 1000), 3, pcT0)
    && pc.GetLastKnown(@"D:\") is { HasFacts: true } e1 && e1.Facts.FreeBytes == 500 && e1.Facts.TotalBytes == 1000);
Check("cache-blocked-z-no-entry-yet", pc.GetLastKnown(@"Z:\") == null && pc.IsInFlight(@"Z:\"));
// 正 TTL：60 秒内算新鲜、不许重探；显式刷新可绕过正 TTL
Check("cache-complete-c", pc.CompleteProbe(@"C:\", pcGenC1, new DriveGuard.DriveFacts(true, true, 700, 2000), 5, pcT0));
Check("cache-positive-ttl-blocks", !pc.TryBeginProbe(@"C:\", pcT0.AddSeconds(30), false, out _));
Check("cache-positive-ttl-bypassable", pc.TryBeginProbe(@"C:\", pcT0.AddSeconds(30), true, out var pcGenC2) && pcGenC2 != pcGenC1);
Check("cache-complete-c2", pc.CompleteProbe(@"C:\", pcGenC2, new DriveGuard.DriveFacts(true, true, 650, 2000), 4, pcT0.AddSeconds(30)));
// 正 TTL 过期：62 秒后（距上次结算 32 秒……以结算点 +61s 验）可重探，且旧结算仍可读
Check("cache-positive-expired-reprobe", pc.TryBeginProbe(@"C:\", pcT0.AddSeconds(30).AddSeconds(61), false, out _));
Check("cache-lastknown-survives-expiry", pc.GetLastKnown(@"C:\") is { HasFacts: true });
// 负 TTL：失败结算后 5 分钟内绝不重探——显式刷新（bypass）也绕不过去
var pc2 = new DriveProbeCache();
Check("cache-neg-begin", pc2.TryBeginProbe(@"Z:\", pcT0, false, out var pc2GenZ1));
Check("cache-neg-fail", pc2.FailProbe(@"Z:\", pc2GenZ1, "IOException", "设备未就绪", 21049, pcT0));
Check("cache-negative-ttl-blocks", !pc2.TryBeginProbe(@"Z:\", pcT0.AddMinutes(1), false, out _));
Check("cache-negative-ttl-not-bypassable", !pc2.TryBeginProbe(@"Z:\", pcT0.AddMinutes(1), true, out _));
Check("cache-negative-expired-reprobe", pc2.TryBeginProbe(@"Z:\", pcT0.AddMinutes(5).AddSeconds(1), false, out var pc2GenZ2) && pc2GenZ2 != pc2GenZ1);
// 超时放弃后的迟到结果：宿主以 ProbeTimeout 先落负账（代际 2 已在飞时，
// 旧代际 1 的成功结算必须被丢弃，账本保持代际 2 的状态）
var pc3 = new DriveProbeCache();
pc3.TryBeginProbe(@"Z:\", pcT0, false, out var pc3Gen1);
Check("cache-timeout-abandon", pc3.FailProbe(@"Z:\", pc3Gen1, "ProbeTimeout", "探活超过 30 秒未返回", 30000, pcT0.AddSeconds(30)));
Check("cache-late-result-discarded", !pc3.CompleteProbe(@"Z:\", pc3Gen1, new DriveGuard.DriveFacts(false, true, 1, 2), 45000, pcT0.AddSeconds(45))
    && pc3.GetLastKnown(@"Z:\") is { Failed: true } e3 && e3.ErrorType == "ProbeTimeout");
// 未就绪也是负口径：探成功但 IsReady=false 的盘同样受负 TTL 压制
var pc4 = new DriveProbeCache();
pc4.TryBeginProbe(@"E:\", pcT0, false, out var pc4Gen);
pc4.CompleteProbe(@"E:\", pc4Gen, new DriveGuard.DriveFacts(false, false, 0, 0), 21000, pcT0);
Check("cache-notready-negative-ttl", !pc4.TryBeginProbe(@"E:\", pcT0.AddMinutes(2), true, out _)
    && pc4.TryBeginProbe(@"E:\", pcT0.AddMinutes(6), false, out _));
// Observe：在飞时不抢、空闲时喂缓存；Invalidate 后旧结算消失
var pc5 = new DriveProbeCache();
pc5.TryBeginProbe(@"C:\", pcT0, false, out var pc5Gen);
pc5.Observe(@"C:\", new DriveGuard.DriveFacts(true, true, 111, 222), 1, pcT0);
Check("cache-observe-blocked-while-inflight", pc5.GetLastKnown(@"C:\") == null);
pc5.CompleteProbe(@"C:\", pc5Gen, new DriveGuard.DriveFacts(true, true, 333, 444), 2, pcT0);
pc5.Observe(@"D:\", new DriveGuard.DriveFacts(true, true, 555, 666), 1, pcT0);
Check("cache-observe-stores", pc5.GetLastKnown(@"D:\") is { HasFacts: true } e5 && e5.Facts.FreeBytes == 555);
pc5.Invalidate(@"C:\");
Check("cache-invalidate-clears", pc5.GetLastKnown(@"C:\") == null && pc5.GetLastKnown(@"D:\") != null);

// ============ DriveSelection：启动选盘纯逻辑（v0.3.7.8） ============
// 启动路径零同步探活的结构钉死：选盘函数只收「逻辑清单＋盘类型」——
// 盘类型判断抛错只跳过自己；全部候选都坏/都不是固定盘时有界回落系统盘。
Console.WriteLine("[DriveSelection]");
var selDrives = new List<string> { @"C:\", @"D:\", @"E:\" };
Func<string, DriveType?> selTypes = n => n switch
{
    @"E:\" => DriveType.Network,
    _ => DriveType.Fixed,
};
Check("selection-first-fixed-nonsystem", DriveSelection.PickStartupDrive(selDrives, selTypes, @"C:\") == @"D:\");
Func<string, DriveType?> selThrowing = n => n == @"D:\" ? throw new IOException("盘不在") : DriveType.Fixed;
Check("selection-thrower-skipped", DriveSelection.PickStartupDrive(selDrives, selThrowing, @"C:\") == @"E:\");
Func<string, DriveType?> selAllBad = _ => throw new IOException("全坏");
Check("selection-all-bad-system-fallback", DriveSelection.PickStartupDrive(selDrives, selAllBad, @"C:\") == @"C:\");
Func<string, DriveType?> selNoneFixed = _ => DriveType.Removable;
Check("selection-none-fixed-system-fallback", DriveSelection.PickStartupDrive(selDrives, selNoneFixed, "C:") == @"C:\");
Check("selection-empty-list-system-fallback", DriveSelection.PickStartupDrive(new List<string>(), selTypes, null) == @"C:\");

// ============ 13. v0.3.8：问题反馈 B 类落地（对账单/回涨榜/会诊/SVI 总账/专业残留会诊/新规则） ============
Console.WriteLine("[v0.3.8 ProblemHunting]");
// ---- 新规则形状 ----
var wpsRule = rules.First(r => r.Id == "app.wps.cloudfiles");
Check("wps-report-shape", wpsRule.Special == "wps-cloud-files" && wpsRule.Targets.Count == 0 && wpsRule.Tier == Tier.Three);
var qqpy = rules.First(r => r.Id == "app.qqpinyin.dictbackup");
Check("qqpinyin-shape", qqpy.Targets.Count == 1 && qqpy.Targets[0].Sub == @"users\*\dict"
    && qqpy.Targets[0].Mode == TargetMode.FilesOnly && qqpy.Targets[0].FilePattern == "1?????????"
    && qqpy.Targets[0].KeepNewest == 2 && qqpy.Targets[0].Root.Contains("QQPinyin"),
    $"targets={qqpy.Targets.Count}");
Check("qqpinyin-glob-hits-backup", Scanner.GlobMatch("1699999999", "1?????????") && Scanner.GlobMatch("1700000001", "1?????????"));
Check("qqpinyin-glob-spares-dict", !Scanner.GlobMatch("userdict.bin", "1?????????")
    && !Scanner.GlobMatch("16999999999", "1?????????") && !Scanner.GlobMatch("2699999999", "1?????????"));

// ---- B1 空间对账单 ----
long G = 1024L * 1024 * 1024;
LedgerInputs LedgerBase() => new()
{
    HasCapacity = true, CapacityBytes = 165 * G, FreeBytes = 50 * G, IsMftRoute = true,
    ScanAllocatedBytes = 113 * G, SviScanBytes = 10 * G, SviRealBytes = 12 * G,
    TopDirs = new() { ("Windows", @"C:\Windows", 40 * G), ("Users", @"C:\Users", 30 * G),
                      ("Program Files", @"C:\Program Files", 20 * G), ("System Volume Information", @"C:\System Volume Information", 10 * G) },
    RootFiles = new() { ("hiberfil.sys", 8 * G), ("pagefile.sys", 4 * G), ("dump.tmp", 1 * G) }
};
var led1 = LedgerLogic.Build(LedgerBase());
Check("ledger-balanced", led1.DiffVerdict == LedgerDiffVerdict.Balanced && led1.DiffBytes == 0,
    $"diff={led1.DiffBytes} explained={led1.ExplainedBytes}");
Check("ledger-explained-math", led1.ExplainedBytes == 115 * G, $"explained={led1.ExplainedBytes}");
Check("ledger-svi-line", led1.Lines.Any(l => l.Kind == LedgerLineKind.Svi && l.Bytes == 12 * G));
Check("ledger-sysfiles-lines", led1.Lines.Any(l => l.Kind == LedgerLineKind.Hiberfil && l.Bytes == 8 * G)
    && led1.Lines.Any(l => l.Kind == LedgerLineKind.Pagefile && l.Bytes == 4 * G)
    && led1.Lines.Any(l => l.Kind == LedgerLineKind.RootOtherFiles && l.Bytes == 1 * G));
Check("ledger-lines-sum", led1.Lines.Where(l => !l.IsReference).Sum(l => l.Bytes) == led1.ExplainedBytes);
var led2in = LedgerBase(); led2in.CapacityBytes = 200 * G;
var led2 = LedgerLogic.Build(led2in);
Check("ledger-large-diff", led2.DiffVerdict == LedgerDiffVerdict.Large && led2.DiffBytes == 35 * G);
var led3in = LedgerBase(); led3in.HasCapacity = false; led3in.SviRealBytes = null; led3in.SviScanBytes = 0; led3in.ScanAllocatedBytes = 103 * G;
var led3 = LedgerLogic.Build(led3in);
Check("ledger-nocapacity-unknown", led3.DiffVerdict == LedgerDiffVerdict.Unknown && led3.ExplainedBytes == 103 * G);
var led4in = LedgerBase(); led4in.HasDeletedData = true; led4in.DeletedKnownBytes = 3 * G; led4in.DeletedUnknownCount = 5;
var led4 = LedgerLogic.Build(led4in);
Check("ledger-deleted-reference-only", led4.Lines.Any(l => l.Kind == LedgerLineKind.DeletedReference && l.IsReference)
    && led4.ExplainedBytes == led1.ExplainedBytes);
var led5in = LedgerBase();
for (int i = 0; i < 10; i++) led5in.TopDirs.Add(($"Dir{i}", $@"C:\Dir{i}", 1 * G));
led5in.ScanAllocatedBytes += 10 * G; led5in.CapacityBytes += 10 * G;
var led5 = LedgerLogic.Build(led5in);
Check("ledger-otherdirs-merged", led5.Lines.Any(l => l.Kind == LedgerLineKind.OtherDirs)
    && led5.Lines.Count(l => l.Kind == LedgerLineKind.Dir) == 8);

// ---- B2 回涨榜 ----
Check("regrowth-cause-hibernate", RegrowthCauseClassifier.Classify(@"C:\hiberfil.sys", true) == RegrowthCause.HibernateRestored);
Check("regrowth-cause-svi", RegrowthCauseClassifier.Classify(@"C:\System Volume Information", false) == RegrowthCause.ShadowCopyGrowth);
Check("regrowth-cause-update", RegrowthCauseClassifier.Classify(@"C:\Windows\SoftwareDistribution\Download", false) == RegrowthCause.WindowsUpdate);
Check("regrowth-cause-chat", RegrowthCauseClassifier.Classify(@"C:\Users\x\AppData\Roaming\Tencent\WeChat", false) == RegrowthCause.ChatRewrite);
Check("regrowth-cause-cache", RegrowthCauseClassifier.Classify(@"C:\Users\x\AppData\Local\NVIDIA\DXCache", false) == RegrowthCause.CacheRebuild);
Check("regrowth-cause-recording", RegrowthCauseClassifier.Classify(@"C:\Users\x\AppData\Roaming\ACCLOS\aclos-highlight", false) == RegrowthCause.GameRecording);
Check("regrowth-cause-transit", RegrowthCauseClassifier.Classify(@"D:\Steam\steamapps\downloading", false) == RegrowthCause.DownloadTransit);
Check("regrowth-cause-other", RegrowthCauseClassifier.Classify(@"C:\Users\x\Documents", false) == RegrowthCause.Other);
AnalysisSnapshot SnapOf(long t, (string, long)[] dirs, (string, long)[] files) => new()
{
    Drive = @"C:\", TimeUtc = DateTime.UnixEpoch.AddDays(t), Route = "Mft",
    Dirs = dirs.Select(d => new SnapDir { Path = d.Item1, Size = d.Item2 }).ToList(),
    TopFiles = files.Select(f => new SnapFile { Path = f.Item1, Size = f.Item2 }).ToList()
};
var rgOld = SnapOf(1, new[] { (@"C:\Windows", 10 * G) }, Array.Empty<(string, long)>());
var rgNew = SnapOf(2, new[] { (@"C:\Windows", 10 * G), (@"C:\Users\x\AppData\Local\NVIDIA\DXCache", 5 * G) },
    new[] { (@"C:\hiberfil.sys", 8 * G) });
var rgReport = RegrowthAnalyzer.Build(SnapshotDiff.Compare(rgOld, rgNew));
Check("regrowth-total", rgReport.TotalGrewBytes == 13 * G, $"grew={rgReport.TotalGrewBytes}");
Check("regrowth-hibernate-flag", rgReport.HibernateRestored);
Check("regrowth-ranked", rgReport.Items.Count == 2 && rgReport.Items[0].Cause == RegrowthCause.HibernateRestored);

// ---- B4 删不掉会诊 ----
LockProbeFacts Facts() => new() { Exists = true, IsDir = false, OwnerSid = "S-1-5-21-1-2-3-1001", OwnerResolvable = true, OwnerIsCurrentUser = true };
var lcFacts = Facts(); lcFacts.Exists = false;
Check("clinic-notfound", LockClinic.Diagnose(lcFacts).Category == LockCategory.NotFound
    && !LockClinic.Diagnose(lcFacts).CanTryQuarantine);
var lcApp = Facts(); lcApp.Lockers.Add(new LockingProcessInfo { Name = "chrome.exe", Id = 42 });
Check("clinic-app", LockClinic.Diagnose(lcApp).Category == LockCategory.LockedByApp);
var lcExp = Facts(); lcExp.Lockers.Add(new LockingProcessInfo { Name = "explorer.exe", Id = 7, IsExplorer = true });
Check("clinic-explorer", LockClinic.Diagnose(lcExp).Category == LockCategory.LockedByExplorer);
var lcSvc = Facts(); lcSvc.Lockers.Add(new LockingProcessInfo { Name = "svchost.exe", Id = 3, IsServiceOrSystem = true });
Check("clinic-service", LockClinic.Diagnose(lcSvc).Category == LockCategory.LockedByService);
var lcOwn = Facts(); lcOwn.OwnerResolvable = false; lcOwn.OwnerIsCurrentUser = false;
var lcOwnDiag = LockClinic.Diagnose(lcOwn);
Check("clinic-owner-anomaly", lcOwnDiag.Category == LockCategory.OwnerAnomaly && lcOwnDiag.CanTryQuarantine);
var lcBoth = Facts(); lcBoth.OwnerResolvable = false; lcBoth.OwnerIsCurrentUser = false;
lcBoth.Lockers.Add(new LockingProcessInfo { Name = "QQ.exe", Id = 9 });
var lcBothDiag = LockClinic.Diagnose(lcBoth);
Check("clinic-lock-wins-owner-noted", lcBothDiag.Category == LockCategory.LockedByApp && lcBothDiag.Explanation.Contains("旧账户"));
var lcAdmin = Facts(); lcAdmin.OwnerResolvable = false; lcAdmin.OwnerIsCurrentUser = false; lcAdmin.OwnerIsAdminsOrSystem = true;
Check("clinic-admin-owner-not-anomaly", LockClinic.Diagnose(lcAdmin).Category == LockCategory.NotLocked);
var lcFail = Facts(); lcFail.ProbeFailed = true;
Check("clinic-probe-failed-unknown", LockClinic.Diagnose(lcFail).Category == LockCategory.Unknown);
Check("clinic-notlocked", LockClinic.Diagnose(Facts()).Category == LockCategory.NotLocked);

// ---- B3 卷影上限 ----
Check("shadow-validate-min", !SystemSpaceLogic.ValidateShadowMaxSize(512, 0, out _));
Check("shadow-validate-ok", SystemSpaceLogic.ValidateShadowMaxSize(1024, 0, out _));
Check("shadow-validate-over-volume", !SystemSpaceLogic.ValidateShadowMaxSize(2048, 1 * G, out _));
Check("shadow-resize-args", SystemSpaceLogic.BuildResizeShadowArgs("C:", 10240)
    == "resize shadowstorage /for=C: /on=C: /maxsize=10240MB");

// ---- B7 专业软件残留会诊 ----
Check("pro-autodesk", ProSoftwareFamilies.MatchFamily("Autodesk")?.Id == "autodesk");
Check("pro-solidworks", ProSoftwareFamilies.MatchFamily("SOLIDWORKS")?.Id == "solidworks");
Check("pro-keil", ProSoftwareFamilies.MatchFamily("Keil_v5")?.Id == "keil");
Check("pro-veeam", ProSoftwareFamilies.MatchFamily("Veeam")?.Id == "veeam");
Check("pro-none", ProSoftwareFamilies.MatchFamily("Tencent") == null);
ResidueFolderInfo RF(string name, ResidueKind kind, long size) => new()
{ Path = @"C:\Users\x\AppData\Local\" + name, RootLabel = "本地（Local）", Name = name, Size = size, FileCount = 3, Kind = kind };
var clinics = ProResidueClinic.Build(new List<ResidueFolderInfo>
{
    RF("Autodesk", ResidueKind.Orphan, 5 * G), RF("AutoCAD 2024", ResidueKind.Orphan, 2 * G),
    RF("Autodesk", ResidueKind.Owned, 9 * G), RF("Tencent", ResidueKind.Orphan, 1 * G)
});
Check("pro-clinic-groups-orphans-only", clinics.Count == 1 && clinics[0].Folders.Count == 2 && clinics[0].TotalSize == 7 * G,
    $"clinics={clinics.Count}");

// ---- B6/B8 经验库新条文 ----
Check("exp-recording-hit", ExperienceRules.Match(@"C:\Users\x\AppData\Roaming\ACCLOS\aclos-highlight\wonderfulVideos123")
    .Any(r => r.Id == "exp.game-recording"));
Check("exp-transit-hit", ExperienceRules.Match(@"C:\Program Files (x86)\Steam\steamapps\downloading")
    .Any(r => r.Id == "exp.launcher-transit"));
Check("exp-cloudsave-hit", ExperienceRules.Match(@"C:\Users\x\AppData\Local\UU\CloudSave")
    .Any(r => r.Id == "exp.cloud-save"));


// ============ 14. v0.3.8.1：双源规则入仓 + 审计清账（F11/F14/F15/F22-a/F28/F29/F30） ============
Console.WriteLine("[v0.3.8.1]");

// ---- 规则：总数与档位分布（v0.3.8.1 立 159 = 80/71/8；v0.3.8.4 录屏报告批
// 全进三档后同步为 166 = 一档 80 / 二档 71 / 三档 15；v0.3.8.5 路径情报批
// （16 一档＋12 二档＋4 三档）后同步为 198 = 一档 96 / 二档 83 / 三档 19；
// v0.3.9.0 被遗忘的压缩包进三档后同步为 199 = 一档 96 / 二档 83 / 三档 20；
// v0.3.14.0 单源情报仅报告转正批 8 条全进三档后同步为 207 = 96 / 83 / 28；
// v0.3.15.0 立项批 5 条（一档 1＋二档 4）＋仅报告 5 条全进三档后同步为
// 217 = 97 / 87 / 33；v0.3.16.0 攒批（可清 7 条：一档 2＋二档 5；仅报告
// 21 条全进三档）后同步为 245 = 99 / 92 / 54；v0.3.17.0 QQ 群拆三挡
// （二档 1 条拆为一档 1＋二档 1＋三档 1）后同步为 247 = 100 / 92 / 55；
// v0.3.18.0 专项大改（qq.media/wechat.media 各拆二、qq.files 二档转三档、
// 新立缩略图一档＋消息备份/数据库三档两条）后同步为 252 = 102 / 92 / 58，
// 总量断言自本版起移交第 25 节 qqwx-distribution，本处只留档位结构哨兵） ----
Check("rules-tier-dist-245", rules.Count == 271 // v0.3.29.0 改判：265 → 271、103/93/69 → 103/97/71（规则八件：新增二档 3＋三档 3，VS 三档升二档）
    && rules.Count(r => r.Tier == Tier.One) == 103
    && rules.Count(r => r.Tier == Tier.Two) == 97
    && rules.Count(r => r.Tier == Tier.Three) == 71,
    $"total={rules.Count} t1={rules.Count(r => r.Tier == Tier.One)} t2={rules.Count(r => r.Tier == Tier.Two)} t3={rules.Count(r => r.Tier == Tier.Three)}");

// ---- 新规则形状与边界 ----
var dropboxCache = rules.First(r => r.Id == "app.dropbox.cache");
Check("dropbox-cache-shape", dropboxCache.Targets.Count == 1
    && dropboxCache.Targets[0].Root == @"%AppData%\Dropbox" && dropboxCache.Targets[0].Sub == "*Cache*");
var psRule = rules.First(r => r.Id == "app.photoshop.cache");
Check("photoshop-targets-no-settings-body", psRule.Targets.Count == 4
    && psRule.Targets.All(t => !t.Sub.EndsWith("Settings") && !t.Sub.EndsWith(@"Adobe Photoshop*")),
    string.Join(";", psRule.Targets.Select(t => t.Sub)));
var itunesRule = rules.First(r => r.Id == "app.itunes.cache");
Check("itunes-single-file", itunesRule.Targets.Count == 1
    && itunesRule.Targets[0].Mode == TargetMode.FilesOnly && itunesRule.Targets[0].FilePattern == "Cache.db");
var storeState = rules.First(r => r.Id == "store.statecache");
Check("store-statecache-shape", storeState.Targets.Count == 1
    && storeState.Targets[0].Root.EndsWith("Microsoft.WindowsStore_8wekyb3d8bbwe")
    && storeState.Targets[0].Sub == @"LocalState\Cache");
// 传递优化不另立路径规则：现行 deliveryopt 走系统 cmdlet（Special），手工删服务目录是更差口径
Check("no-manual-deliveryopt-dirs", !rules.Any(r => r.Targets.Any(t => (t.Root + "\\" + (t.Sub ?? "")).Contains("DeliveryOptimization"))));

// ---- 扫描夹具：新规则的收窄口径 ----
var env2 = new Dictionary<string, string>(env, StringComparer.OrdinalIgnoreCase) { ["AppData"] = Path.Combine(fx, "roaming") };
var scanner3 = new Scanner(new PathSafety(env2));
MakeFile("roaming/Dropbox/SomeCache/a.bin", 10, 1);
MakeFile("roaming/Dropbox/installer/b.bin", 10, 1);
MakeFile("roaming/Dropbox/Filecache.db", 10, 1); // 索引库是文件、不在 *Cache* 目录里，不收
var rDrop = scanner3.ScanRule(dropboxCache);
Check("dropbox-scan-scope", rDrop.Files.Count == 1 && rDrop.Files[0].Path.EndsWith("a.bin"),
    string.Join(";", rDrop.Files.Select(f => f.Path)));

MakeFile("roaming/Adobe/Adobe Photoshop 2024/TileCache/x.bin", 10, 1);
MakeFile("roaming/Adobe/Adobe Photoshop 2024/Adobe Photoshop 2024 Settings/keep.8bp", 10, 1); // Settings 本体不碰
MakeFile("roaming/Adobe/Adobe Photoshop 2024/Adobe Photoshop 2024 Settings/CrashLogs/c.log", 10, 1);
MakeFile("roaming/Adobe/Adobe Photoshop 2024/Logs/l.log", 10, 1);
MakeFile("roaming/Adobe/Adobe Photoshop 2024/Adobe Photoshop 2024 Settings/web-cache-temp/w.bin", 10, 1);
var rPs = scanner3.ScanRule(psRule);
Check("photoshop-scan-scope", rPs.Files.Count == 4 && !rPs.Files.Any(f => f.Path.EndsWith("keep.8bp")),
    string.Join(";", rPs.Files.Select(f => f.Path)));

MakeFile("local/Apple Computer/iTunes/Cache.db", 10, 1);
MakeFile("local/Apple Computer/iTunes/other.db", 10, 1);
var rIt = scanner.ScanRule(itunesRule);
Check("itunes-scan-scope", rIt.Files.Count == 1 && rIt.Files[0].Path.EndsWith("Cache.db"),
    string.Join(";", rIt.Files.Select(f => f.Path)));

MakeFile("local/TeamViewer/EdgeBrowserCache/c.bin", 10, 1);
MakeFile("local/TeamViewer/Database/tvchatfilecache.db", 10, 1); // 聊天文件缓存库不在 *Cache 目录口径内
var tvRule = rules.First(r => r.Id == "app.teamviewer.cache");
var rTv = scanner.ScanRule(tvRule);
Check("teamviewer-scan-scope", rTv.Files.Count == 1 && rTv.Files[0].Path.EndsWith("c.bin"),
    string.Join(";", rTv.Files.Select(f => f.Path)));

// ---- F11：页面文件回写保真（解析不了的行原文透传） ----
var rawPf = new List<string> { @"\\?\C:\pagefile.sys 0 0", @"D:\mypage.sys 1024 2048", @"E:\page file.sys 512 512" };
var merged1 = SystemSpaceLogic.MergePagingFileLines(rawPf,
    new Dictionary<string, SystemSpaceLogic.PageFileEntry?> { ["C:"] = new("C:", 100, 200) });
Check("pf-merge-replaces-prefixed", merged1.Count == 3 && merged1[0] == @"C:\pagefile.sys 100 200"
    && merged1[1] == @"D:\mypage.sys 1024 2048" && merged1[2] == @"E:\page file.sys 512 512", string.Join("|", merged1));
var merged2 = SystemSpaceLogic.MergePagingFileLines(rawPf,
    new Dictionary<string, SystemSpaceLogic.PageFileEntry?> { ["D:"] = null });
Check("pf-merge-remove-keeps-unparsed", merged2.Count == 2 && merged2[0].StartsWith(@"\\?\") && merged2[1].StartsWith("E:"),
    string.Join("|", merged2));
var merged3 = SystemSpaceLogic.MergePagingFileLines(rawPf,
    new Dictionary<string, SystemSpaceLogic.PageFileEntry?> { ["F:"] = new("F:", 0, 0) });
Check("pf-merge-appends-new", merged3.Count == 4 && merged3[3] == @"F:\pagefile.sys 0 0", string.Join("|", merged3));
Check("pf-driveofrawline", SystemSpaceLogic.DriveOfRawLine(@"\\?\D:\x.sys 1 2") == "D:"
    && SystemSpaceLogic.DriveOfRawLine("garbage") == null);

// ---- F14：还原先验后移；F22-a：manifest 原子写 ----
var q2 = new QuarantineStore(Path.Combine(fx, "quar2"));
var victim2 = MakeFile("victim/keep.txt", 64, 1);
var batch2 = q2.CreateBatch("自测");
var mv2 = q2.MoveIn(batch2, new[] { (victim2, "t.rule", "测试项") });
Check("f14-setup-moved", mv2.Moved == 1 && !File.Exists(victim2));
var entry2 = batch2.Entries.Single();
var stored2 = Path.Combine(batch2.Dir, "files", entry2.StoredRelativePath);
var storedBytes = File.ReadAllBytes(stored2); storedBytes[0] ^= 0xFF; File.WriteAllBytes(stored2, storedBytes); // 同大小篡改 → 哈希路径拦截
var ro2 = q2.Restore(batch2);
Check("f14-corrupt-copy-blocked", ro2.Restored == 0 && ro2.Failed == 1 && entry2.Status == "Quarantined"
    && File.Exists(stored2) && !File.Exists(victim2),
    $"restored={ro2.Restored} failed={ro2.Failed} status={entry2.Status}");
Check("f22a-manifest-atomic", !File.Exists(Path.Combine(batch2.Dir, "manifest.json.tmp"))
    && q2.ListBatches().Any(b => b.BatchId == batch2.BatchId));

// ---- F15：快照口径版本 ----
var snapBuilt = AnalysisSnapshotBuilder.Build(snapResult, @"C:\", DateTime.UtcNow);
Check("f15-builder-stamps-caliber", snapBuilt.Caliber == AnalysisSnapshot.CurrentCaliber, $"caliber={snapBuilt.Caliber}");
var snapLegacy = new AnalysisSnapshot { Caliber = 0, Route = "Mft" };
var snapCurrent = new AnalysisSnapshot { Caliber = AnalysisSnapshot.CurrentCaliber, Route = "Mft" };
Check("f15-caliber-changed", SnapshotDiff.Compare(snapLegacy, snapCurrent).CaliberChanged);
Check("f15-caliber-same", !SnapshotDiff.Compare(snapCurrent, snapCurrent).CaliberChanged);

// ---- F28：父链深度上限 512 + 超限计数 ----
List<MftEntry> ChainOf(int depth)
{
    var list = new List<MftEntry> { new() { RecordNumber = 5, Name = ".", ParentRecord = 5, IsDirectory = true } };
    for (int i = 1; i <= depth; i++)
        list.Add(new MftEntry { RecordNumber = 100 + i, Name = "d" + i, ParentRecord = i == 1 ? 5 : 100 + i - 1, IsDirectory = true });
    list.Add(new MftEntry { RecordNumber = 9999, Name = "leaf.bin", ParentRecord = 100 + depth, Size = 7 });
    return list;
}
var leaf100 = MftParser.ToRawEntries(ChainOf(100), @"C:\").First(r => r.FullPath.EndsWith("leaf.bin"));
Check("f28-deep-100-ok", leaf100.FullPath.Split('\\').Length == 102, leaf100.FullPath);
var statsDeep = new MftScanStats();
// 子先父后（逆序喂入）：pathCache 还没暖起来，第一条路径就得整链上溯，深度上限才会真的触发
MftParser.ToRawEntries(ChainOf(600).AsEnumerable().Reverse().ToList(), @"C:\", statsDeep);
Check("f28-deep-600-hung-counted", statsDeep.PathsHungToRoot >= 1, $"hung={statsDeep.PathsHungToRoot}");

// ---- F29：USA 未校验放行计数；F30：涓流短读结果一致 ----
var volC = new byte[(300 + 14) * CS];
Array.Fill(volC, (byte)0xEE);
var runsC = EncodeRuns((14, 300));
PutRec(volC, 300L * CS, AssembleRecord(false, MakeFileNameAttr(5, "$MFT"), MakeDataAttr(0, runsC, 14L * CS)));
PutRec(volC, 300L * CS + 5 * RS, MakeRecord(5, ".", true, 0, 0));
var badUsaRec = MakeRecord(5, "nousa.bin", false, 4242, 8192);
BitConverter.GetBytes((ushort)1).CopyTo(badUsaRec, 6);   // usaCount=1 → USA 头不可用
BitConverter.GetBytes((ushort)0).CopyTo(badUsaRec, 510);  // 扇区尾摆回 fixup 本应还原的原值（记录本身完好）
BitConverter.GetBytes((ushort)0).CopyTo(badUsaRec, 1022);
PutRec(volC, 300L * CS + 6 * RS, badUsaRec);
var statsC = new MftScanStats();
List<MftEntry> entriesC;
using (var msC = new MemoryStream(volC))
{
    var layoutC = MftParser.ReadMftLayout(msC, 300L * CS, CS, RS, statsC);
    entriesC = MftParser.ReadViaRuns(msC, layoutC, CS, RS, 7L * RS, statsC);
}
Check("f29-usa-skipped-counted", entriesC.Any(e => e.Name == "nousa.bin" && e.Size == 4242) && statsC.UsaSkipped == 1,
    $"usa={statsC.UsaSkipped} entries={entriesC.Count}");
var statsT = new MftScanStats();
using (var trickle = new TrickleStream(new MemoryStream(volC), 100))
{
    var layoutT = MftParser.ReadMftLayout(trickle, 300L * CS, CS, RS, statsT);
    var entriesT = MftParser.ReadViaRuns(trickle, layoutT, CS, RS, 7L * RS, statsT);
    Check("f30-trickle-identical", entriesT.Count == entriesC.Count
        && entriesT.Any(e => e.Name == "nousa.bin" && e.Size == 4242)
        && statsT.BadSignature == statsC.BadSignature && statsT.UsaSkipped == statsC.UsaSkipped,
        $"n={entriesT.Count}/{entriesC.Count} bad={statsT.BadSignature}/{statsC.BadSignature} usa={statsT.UsaSkipped}/{statsC.UsaSkipped}");
}

// ============ 15. v0.3.8.2：更新提醒纯逻辑（UpdateCheck） ============
Console.WriteLine("[v0.3.8.2 UpdateCheck]");
{
    // 解析：v 前缀可有可无、空白容忍；脏串一律 null
    Check("upd-parse-v", UpdateCheck.ParseVersion("v0.3.8.2") is [0, 3, 8, 2]);
    Check("upd-parse-plain", UpdateCheck.ParseVersion("0.3.8.2") is [0, 3, 8, 2]);
    Check("upd-parse-bigV-trim", UpdateCheck.ParseVersion(" V1.2 ") is [1, 2]);
    Check("upd-parse-null", UpdateCheck.ParseVersion(null) == null);
    Check("upd-parse-empty", UpdateCheck.ParseVersion("") == null && UpdateCheck.ParseVersion("v") == null);
    Check("upd-parse-alpha", UpdateCheck.ParseVersion("v0.3.x") == null);
    Check("upd-parse-suffix", UpdateCheck.ParseVersion("0.3.8.1-beta") == null);
    Check("upd-parse-gap", UpdateCheck.ParseVersion("0..1") == null && UpdateCheck.ParseVersion("0.3.") == null);
    Check("upd-parse-sign", UpdateCheck.ParseVersion("+1.2") == null && UpdateCheck.ParseVersion("-1") == null);
    Check("upd-parse-overflow", UpdateCheck.ParseVersion("99999999999.1") == null);

    // 比较：相等/更新/更旧/段数不等（缺段按 0）
    Check("upd-cmp-equal", !UpdateCheck.IsNewer("v0.3.8.2", "0.3.8.2"));
    Check("upd-cmp-newer", UpdateCheck.IsNewer("v0.3.8.2", "0.3.8.1"));
    Check("upd-cmp-newer-minor", UpdateCheck.IsNewer("v0.3.9", "0.3.8.9"));
    Check("upd-cmp-newer-major", UpdateCheck.IsNewer("v1", "0.9.9"));
    Check("upd-cmp-older", !UpdateCheck.IsNewer("v0.3.8.0", "0.3.8.1"));
    Check("upd-cmp-seg-shorter-equal", !UpdateCheck.IsNewer("0.3.8", "0.3.8.0"));
    Check("upd-cmp-seg-longer-newer", UpdateCheck.IsNewer("0.3.8.1", "0.3.8"));
    Check("upd-cmp-invalid-latest", !UpdateCheck.IsNewer("garbage", "0.3.8.1") && !UpdateCheck.IsNewer(null, "0.3.8.1"));
    Check("upd-cmp-invalid-current", !UpdateCheck.IsNewer("v0.3.9", "garbage") && !UpdateCheck.IsNewer("v0.3.9", null));

    // releases.atom 取 tag（v0.3.8.5：api.github.com 在用户机器被限额 403，
    // 改走 github.com 网页域名 feed；feed 倒序、只认第一条 entry）
    const string atomTwo = """
        <?xml version="1.0" encoding="UTF-8"?>
        <feed xmlns="http://www.w3.org/2005/Atom">
          <entry>
            <id>tag:github.com,2008:Repository/1/v0.3.9.1</id>
            <link rel="alternate" type="text/html" href="https://github.com/xiyanwanjiaa/jiqing/releases/tag/v0.3.9.1"/>
            <title>极清 v0.3.9.1</title>
          </entry>
          <entry>
            <id>tag:github.com,2008:Repository/1/v0.3.9.0</id>
            <link rel="alternate" type="text/html" href="https://github.com/xiyanwanjiaa/jiqing/releases/tag/v0.3.9.0"/>
            <title>极清 v0.3.9.0</title>
          </entry>
        </feed>
        """;
    Check("upd-extract-first-entry", UpdateCheck.ExtractLatestTag(atomTwo) == "v0.3.9.1");
    const string atomIdOnly = """
        <feed xmlns="http://www.w3.org/2005/Atom">
          <entry>
            <id>tag:github.com,2008:Repository/1/releases/tag/v0.4.0</id>
            <title>release</title>
          </entry>
        </feed>
        """;
    Check("upd-extract-id-fallback", UpdateCheck.ExtractLatestTag(atomIdOnly) == "v0.4.0");
    const string atomTitleOnly = """
        <feed xmlns="http://www.w3.org/2005/Atom">
          <entry>
            <id>tag:github.com,2008:Repository/1/12345</id>
            <title>极清 v0.4.1 发布</title>
          </entry>
        </feed>
        """;
    Check("upd-extract-title-fallback", UpdateCheck.ExtractLatestTag(atomTitleOnly) == "v0.4.1");
    Check("upd-extract-noentry", UpdateCheck.ExtractLatestTag("<feed xmlns=\"http://www.w3.org/2005/Atom\"></feed>") == null);
    Check("upd-extract-badxml", UpdateCheck.ExtractLatestTag("not xml") == null && UpdateCheck.ExtractLatestTag("") == null && UpdateCheck.ExtractLatestTag(null) == null);
    Check("upd-extract-badtag", UpdateCheck.ExtractLatestTag(atomTwo.Replace("v0.3.9.1", "nightly")) == null);

    // 提示合并判定：关掉的版本不再提、更新的版本再提、关的写法带不带 v 都认
    Check("upd-prompt-yes", UpdateCheck.ShouldPrompt("v0.3.9", "0.3.8.2", ""));
    Check("upd-prompt-dismissed", !UpdateCheck.ShouldPrompt("v0.3.9", "0.3.8.2", "v0.3.9"));
    Check("upd-prompt-dismissed-plain", !UpdateCheck.ShouldPrompt("v0.3.9", "0.3.8.2", "0.3.9"));
    Check("upd-prompt-next-version", UpdateCheck.ShouldPrompt("v0.3.10", "0.3.8.2", "v0.3.9"));
    Check("upd-prompt-not-newer", !UpdateCheck.ShouldPrompt("v0.3.8.2", "0.3.8.2", ""));
}

// ============ 16. v0.3.8.4：录屏/录像堆积报告批（七条三档仅报告） ============
Console.WriteLine("[v0.3.8.4 Recording Reports]");
// ---- 规则形状：六条目录型只报告——Special 在场、零路径目标（删除入口从数据层就不存在） ----
var recSpecials = new Dictionary<string, string>
{
    ["steam.gamerecordings"] = "steam-gamerecordings",
    ["gamebar.captures"] = "gamebar-captures",
    ["amd.relive"] = "amd-relive",
    ["bandicam.output"] = "bandicam-output",
    ["lol.replays"] = "lol-replays",
    ["lol.highlights"] = "lol-highlights",
};
foreach (var (rid, sp) in recSpecials)
{
    var rr = rules.First(r => r.Id == rid);
    Check($"rec-shape-{rid}", rr.Tier == Tier.Three && rr.Special == sp && rr.Targets.Count == 0
        && !rr.DefaultChecked && !rr.SeparateConfirm, $"tier={(int)rr.Tier} special={rr.Special} targets={rr.Targets.Count}");
}
// ---- 大视频兜底形状：与 big-logs/big-dumps 同为全盘 Special，但定三档、
// 绝不单独确认、绝不进清理链——这是与两位兄长最要紧的差别，钉死 ----
var vidRule = rules.First(r => r.Id == "videos.oversized");
Check("videos-rule-shape", vidRule.Tier == Tier.Three && vidRule.Special == "big-videos"
    && vidRule.Targets.Count == 0 && vidRule.Group == "系统" && !vidRule.SeparateConfirm && !vidRule.NoQuarantine);

// ---- 视频名判定：九种后缀全收（大小写不敏感），近似名/备份名/源码名一律不收 ----
Check("videos-name-all", new[] { "a.mp4", "a.mkv", "a.mov", "a.avi", "a.flv", "a.wmv", "a.webm", "a.m4v", "a.ts" }
    .All(n => SpecialJudges.IsOversizedVideoName(n)));
Check("videos-name-case", SpecialJudges.IsOversizedVideoName("CLIP.MP4") && SpecialJudges.IsOversizedVideoName("Movie.MkV"));
Check("videos-name-not-lookalike", !SpecialJudges.IsOversizedVideoName("a.mp4.bak") && !SpecialJudges.IsOversizedVideoName("a.mkvx")
    && !SpecialJudges.IsOversizedVideoName("a.tsx") && !SpecialJudges.IsOversizedVideoName("a.mpeg")
    && !SpecialJudges.IsOversizedVideoName("mp4") && !SpecialJudges.IsOversizedVideoName("") && !SpecialJudges.IsOversizedVideoName(null));
// ---- 阈值边界：1 GiB 整（含）命中、差 1 字节不命中；名字不对再大也不命中 ----
Check("videos-threshold", SpecialJudges.OversizedVideoThresholdBytes == GiB
    && SpecialJudges.IsOversizedVideo(GiB, "a.mp4") && !SpecialJudges.IsOversizedVideo(GiB - 1, "a.mp4")
    && !SpecialJudges.IsOversizedVideo(50 * GiB, "a.log") && !SpecialJudges.IsOversizedVideo(50 * GiB, "a.dmp"));
// ---- 选择逻辑：命中/覆盖排除（专项目录不重复计）/黑名单/去重/小文件漏/目录跳过/降序 ----
var vidCovered = new[] { @"C:\Users\x\Videos\Captures", @"C:\Users\x\Documents\League of Legends\Highlights" };
var vidEntries = new List<RawEntry>
{
    new() { FullPath = @"C:\Users\x\Videos\movie.mp4", Size = 3 * GiB },
    new() { FullPath = @"C:\Users\x\Videos\movie.mp4", Size = 3 * GiB },
    new() { FullPath = @"C:\Users\x\Videos\Captures\clip.mp4", Size = 2 * GiB },
    new() { FullPath = @"C:\Users\x\Documents\League of Legends\Highlights\h.mp4", Size = 1536 * MiB },
    new() { FullPath = @"C:\Windows\WinSxS\big.mp4", Size = 4 * GiB },
    new() { FullPath = @"C:\Temp\small.mp4", Size = 100 * MiB },
    new() { FullPath = @"C:\Temp\dir.mp4", Size = 5 * GiB, IsDir = true },
    new() { FullPath = @"C:\a\film.MKV", Size = 2 * GiB },
    new() { FullPath = @"C:\a\notes.txt", Size = 9 * GiB },
};
var (vidHits, vidBlack, vidCoveredCount) = SpecialJudges.SelectOversizedVideos(vidEntries, vidCovered);
Check("videos-select-count", vidHits.Count == 2, $"hits={vidHits.Count}");
Check("videos-select-order", vidHits.Count == 2 && vidHits[0].FullPath.EndsWith("movie.mp4") && vidHits[1].FullPath.EndsWith("film.MKV"));
Check("videos-select-covered", vidCoveredCount == 2, $"covered={vidCoveredCount}");
Check("videos-select-blacklisted", vidBlack == 1, $"black={vidBlack}");
// 覆盖目录只认目录内：同前缀的隔壁目录（Captures2）不许被误吞
var (vidSibling, _, vidSiblingCovered) = SpecialJudges.SelectOversizedVideos(new List<RawEntry>
{
    new() { FullPath = @"C:\Users\x\Videos\Captures2\a.mp4", Size = 2 * GiB },
}, vidCovered);
Check("videos-select-sibling-not-covered", vidSibling.Count == 1 && vidSiblingCovered == 0);

// ============ 17. v0.3.8.5：路径情报批 + 离线视频定位 + 下载残件 + 项目产物 ============
Console.WriteLine("[v0.3.8.5 Path Intel]");
// ---- 新规则形状：四条三档 Special 零路径目标（删除入口从数据层不存在） ----
var intelSpecials = new Dictionary<string, string>
{
    ["ai.models.storage"] = "ai-model-storage",
    ["media.offlinevideos"] = "offline-videos",
    ["downloads.stale"] = "stale-downloads",
    ["dev.project-artifacts"] = "project-artifacts",
};
foreach (var (id, special) in intelSpecials)
{
    var r = rules.First(x => x.Id == id);
    Check($"intel-{id}-shape", r.Tier == Tier.Three && r.Special == special && r.Targets.Count == 0 && !r.DefaultChecked);
}
// 路径规则边界：HF xet 只收缓存段、staging 不碰；搜狗输入法只收 ProgramData 的 CEF 缓存段
var xet = rules.First(r => r.Id == "dev.huggingface.xet");
Check("xet-no-staging", xet.Targets.Count == 3 && xet.Targets.All(t => !t.Sub.Contains("staging")));
var sogouInput = rules.First(r => r.Id == "app.sogouinput.cefcache");
Check("sogouinput-cef-only", sogouInput.Targets.Count == 2
    && sogouInput.Targets.All(t => t.Root == @"%ProgramData%\SogouInput\SGCefCache\SGMyInput\CefLocalStorage"
        && (t.Sub == "Cache" || t.Sub == "Code Cache")));
// OBS 扩容：wxobs-studio 三件套已并入 app.obs.logs
var obsRule = rules.First(r => r.Id == "app.obs.logs");
Check("obs-wxobs-targets", obsRule.Targets.Any(t => t.Root == @"%AppData%\wxobs-studio" && t.Sub == "logs")
    && obsRule.Targets.Any(t => t.Root == @"%AppData%\wxobs-studio" && t.Sub == "crashes")
    && obsRule.Targets.Any(t => t.Root == @"%AppData%\obs-studio" && t.Sub == "profiler_data"));

// ---- 离线视频定位：腾讯 QLDownload.xml ----
string TencentXml(string shortcut) => $"""
    <?xml version="1.0" encoding="UTF-8"?>
    <QLDownload><DownloadInfo>
      <list parent="4"><item><l fid="abc123.hls" cache_complete="true"/><info><FormatSegment ShortCutFile="{shortcut}"/></info></item></list>
      <list parent="1"><item><info><FormatSegment ShortCutFile="D:\other\下载剧集快捷方式\x.lnk"/></info></item></list>
    </DownloadInfo></QLDownload>
    """;
var hex32 = "0123456789abcdef0123456789abcdef";
var tGood = System.Text.Encoding.UTF8.GetBytes(TencentXml($@"D:\QLDownload\{hex32}\fid001\下载剧集快捷方式\剧集一.lnk"));
Check("tx-root-ok", OfflineCatalog.TencentDownloadRoot(tGood) == $@"D:\QLDownload\{hex32}");
var tBadName = System.Text.Encoding.UTF8.GetBytes(TencentXml($@"D:\QLDownload\{hex32}\fid001\快捷方式\剧集一.lnk"));
Check("tx-root-bad-dirname", OfflineCatalog.TencentDownloadRoot(tBadName) == null);
var tBadHex = System.Text.Encoding.UTF8.GetBytes(TencentXml(@"D:\QLDownload\nothex\fid001\下载剧集快捷方式\剧集一.lnk"));
Check("tx-root-bad-hex", OfflineCatalog.TencentDownloadRoot(tBadHex) == null);
Check("tx-root-garbage", OfflineCatalog.TencentDownloadRoot(System.Text.Encoding.UTF8.GetBytes("not xml")) == null
    && OfflineCatalog.TencentDownloadRoot(null) == null && OfflineCatalog.TencentDownloadRoot(Array.Empty<byte>()) == null);

// ---- 离线视频定位：优酷 data.json ----
string YoukuJson(string fp) => "{\"download\":{\"taskList\":[{\"filePath\":\"" + fp.Replace("\\", "\\\\") + "\",\"status\":2}]}}";
Check("yk-root-ok", OfflineCatalog.YoukuDownloadRoot(System.Text.Encoding.UTF8.GetBytes(YoukuJson(@"E:\Youku\download\电视剧\ep1.ykv"))) == @"E:\Youku\download");
Check("yk-root-notykv", OfflineCatalog.YoukuDownloadRoot(System.Text.Encoding.UTF8.GetBytes(YoukuJson(@"E:\Youku\download\ep1.mp4"))) == null);
Check("yk-root-nodownload", OfflineCatalog.YoukuDownloadRoot(System.Text.Encoding.UTF8.GetBytes(YoukuJson(@"E:\Youku\videos\ep1.ykv"))) == null);
Check("yk-root-empty", OfflineCatalog.YoukuDownloadRoot(System.Text.Encoding.UTF8.GetBytes("{\"download\":{\"taskList\":[]}}")) == null
    && OfflineCatalog.YoukuDownloadRoot(System.Text.Encoding.UTF8.GetBytes("{}")) == null);

// ---- 离线视频定位：爱奇艺 SQLite（真夹具：python sqlite3 生成） ----
// 夹具 A：page_size=1024，列序 Id/Name/Size/Data（键不在首列），UTF-8 小 XML
var fxA = Convert.FromBase64String("U1FMaXRlIGZvcm1hdCAzAAQAAQEAQCAgAAAAAgAAAAIAAAAAAAAAAAAAAAEAAAAEAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAC52iQ0AAAABA4kAA4kAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB1AQcXISEBgTV0YWJsZXRhYmxlX2ZpbGV0YWJsZV9maWxlAkNSRUFURSBUQUJMRSB0YWJsZV9maWxlIChJZCBJTlRFR0VSIFBSSU1BUlkgS0VZLCBOYW1lIFRFWFQsIFNpemUgSU5URUdFUiwgRGF0YSBCTE9CKQ0AAAADAvUAA+wDCQL1AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAASAwUAJQkOVHJhaWxpbmcueG1s/4FgAgYAKQKDIERvd25sb2FkZWQueG1sAMo8P3htbCB2ZXJzaW9uPSIxLjAiIGVuY29kaW5nPSJVVEYtOCI/PjxEb3dubG9hZGVkPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcaXF5XGRvd25sb2FkXG1vdmllIiBTYXZlRmlsZU5hbWU9ImVwMS5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XGlxeVxkb3dubG9hZFxzaG93IiBTYXZlRmlsZU5hbWU9ImVwMi5xc3YiLz48L0Rvd25sb2FkZWQ+EgEFAB8BEk90aGVyLnhtbAMBAgM=");
Check("iqy-blob-roundtrip", OfflineCatalog.SqliteReadBlob(fxA, "table_file", "Name", "Downloaded.xml", "Data") is { Length: > 50 });
Check("iqy-root-ok", OfflineCatalog.IqiyiDownloadRoot(fxA) == @"D:\iqy\download");
Check("iqy-missing-key", OfflineCatalog.SqliteReadBlob(fxA, "table_file", "Name", "Nope.xml", "Data") == null);
Check("iqy-missing-table", OfflineCatalog.SqliteReadBlob(fxA, "nope_table", "Name", "Downloaded.xml", "Data") == null);
// 夹具 B：page_size=512，列序 Name/Data/Id，GBK 大 XML（约 6 KB，必走溢出页链）
var fxB = Convert.FromBase64String("U1FMaXRlIGZvcm1hdCAzAAIAAQEAQCAgAAAAAgAAAAsAAAAAAAAAAAAAAAEAAAAEAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAC52iQ0AAAABAZcAAZcAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABnAQcXISEBgRl0YWJsZXRhYmxlX2ZpbGV0YWJsZV9maWxlAkNSRUFURSBUQUJMRSB0YWJsZV9maWxlIChOYW1lIFRFWFQsIERhdGEgQkxPQiwgSWQgSU5URUdFUiBQUklNQVJZIEtFWSkNAAAAAQETAAETAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAKVCBwUpymoARG93bmxvYWRlZC54bWw8P3htbCB2ZXJzaW9uPSIxLjAiIGVuY29kaW5nPSJVVEYtOCI/PjxEb3dubG9hZGVkPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvMCIgU2F2ZUZpbGVOYW1lPSJlcDAucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK8xIiBTYXZlRmlsZU5hbWU9ImVwMS5xc3YiLz48Q2ggU3RhAAAAAwAAAAR0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvMiIgU2F2ZUZpbGVOYW1lPSJlcDIucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK8zIiBTYXZlRmlsZU5hbWU9ImVwMy5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzQiIFNhdmVGaWxlTmFtZT0iZXA0LnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvNSIgU2F2ZUZpbGVOYW1lPSJlcDUucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK82IiBTYXZlRmlsZU5hbWU9ImVwNi5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzciIFNhdmVGaWxlTmFtZT0iZXA3LnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvOCIgAAAABVNhdmVGaWxlTmFtZT0iZXA4LnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvOSIgU2F2ZUZpbGVOYW1lPSJlcDkucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK8xMCIgU2F2ZUZpbGVOYW1lPSJlcDEwLnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvMTEiIFNhdmVGaWxlTmFtZT0iZXAxMS5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzEyIiBTYXZlRmlsZU5hbWU9ImVwMTIucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK8xMyIgU2F2ZUZpbGVOYW1lPSJlcDEzLnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvMTQiIFNhdmVGaWxlTmFtZT0iZXAxNC5xc3YiLz48Q2ggU3RhdGU9IjQAAAAGIiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK8xNSIgU2F2ZUZpbGVOYW1lPSJlcDE1LnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvMTYiIFNhdmVGaWxlTmFtZT0iZXAxNi5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzE3IiBTYXZlRmlsZU5hbWU9ImVwMTcucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK8xOCIgU2F2ZUZpbGVOYW1lPSJlcDE4LnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvMTkiIFNhdmVGaWxlTmFtZT0iZXAxOS5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzIwIiBTYXZlRmlsZU5hbWU9ImVwMjAucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXAAAAAe+57yvMjEiIFNhdmVGaWxlTmFtZT0iZXAyMS5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzIyIiBTYXZlRmlsZU5hbWU9ImVwMjIucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK8yMyIgU2F2ZUZpbGVOYW1lPSJlcDIzLnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvMjQiIFNhdmVGaWxlTmFtZT0iZXAyNC5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzI1IiBTYXZlRmlsZU5hbWU9ImVwMjUucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK8yNiIgU2F2ZUZpbGVOYW1lPSJlcDI2LnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvMjciIFNhdmVGaWxlTmFtZT0iZXAyNy5xc3YiLz48AAAACENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK8yOCIgU2F2ZUZpbGVOYW1lPSJlcDI4LnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvMjkiIFNhdmVGaWxlTmFtZT0iZXAyOS5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzMwIiBTYXZlRmlsZU5hbWU9ImVwMzAucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK8zMSIgU2F2ZUZpbGVOYW1lPSJlcDMxLnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvMzIiIFNhdmVGaWxlTmFtZT0iZXAzMi5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzMzIiBTYXZlRmlsZU5hbWU9ImVwMzMucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08YAAAAJtVxkb3dubG9hZFy+57yvMzQiIFNhdmVGaWxlTmFtZT0iZXAzNC5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzM1IiBTYXZlRmlsZU5hbWU9ImVwMzUucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK8zNiIgU2F2ZUZpbGVOYW1lPSJlcDM2LnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvMzciIFNhdmVGaWxlTmFtZT0iZXAzNy5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzM4IiBTYXZlRmlsZU5hbWU9ImVwMzgucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK8zOSIgU2F2ZUZpbGVOYW1lPSJlcDM5LnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvNDAiIFNhdmVGaWxlTmFtZT0iZQAAAApwNDAucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK80MSIgU2F2ZUZpbGVOYW1lPSJlcDQxLnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvNDIiIFNhdmVGaWxlTmFtZT0iZXA0Mi5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzQzIiBTYXZlRmlsZU5hbWU9ImVwNDMucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK80NCIgU2F2ZUZpbGVOYW1lPSJlcDQ0LnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvNDUiIFNhdmVGaWxlTmFtZT0iZXA0NS5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzQ2IiBTYXZlRmlsZU5hbWU9ImVwNDYucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEAAAACzpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvNDciIFNhdmVGaWxlTmFtZT0iZXA0Ny5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzQ4IiBTYXZlRmlsZU5hbWU9ImVwNDgucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK80OSIgU2F2ZUZpbGVOYW1lPSJlcDQ5LnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvNTAiIFNhdmVGaWxlTmFtZT0iZXA1MC5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzUxIiBTYXZlRmlsZU5hbWU9ImVwNTEucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK81MiIgU2F2ZUZpbGVOYW1lPSJlcDUyLnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvNTMiIFNhdmUAAAAARmlsZU5hbWU9ImVwNTMucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK81NCIgU2F2ZUZpbGVOYW1lPSJlcDU0LnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvNTUiIFNhdmVGaWxlTmFtZT0iZXA1NS5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzU2IiBTYXZlRmlsZU5hbWU9ImVwNTYucXN2Ii8+PENoIFN0YXRlPSI0IiBTYXZlRGlyPSJEOlywrsbm0tXK08a1XGRvd25sb2FkXL7nvK81NyIgU2F2ZUZpbGVOYW1lPSJlcDU3LnFzdiIvPjxDaCBTdGF0ZT0iNCIgU2F2ZURpcj0iRDpcsK7G5tLVytPGtVxkb3dubG9hZFy+57yvNTgiIFNhdmVGaWxlTmFtZT0iZXA1OC5xc3YiLz48Q2ggU3RhdGU9IjQiIFNhdmVEaXI9IkQ6XLCuxubS1crTxrVcZG93bmxvYWRcvue8rzU5IiBTYXZlRmlsZU5hbWU9ImVwNTkucXN2Ii8+PC9Eb3dubG9hZGVkPg==");
Check("iqy-root-overflow-gbk", OfflineCatalog.IqiyiDownloadRoot(fxB) == @"D:\爱奇艺视频\download");
// SQLite 失败关闭：垃圾字节/截断一律 null，绝不抛
Check("iqy-sqlite-garbage", OfflineCatalog.SqliteReadBlob(new byte[] { 1, 2, 3 }, "table_file", "Name", "Downloaded.xml", "Data") == null
    && OfflineCatalog.SqliteReadBlob(null, "table_file", "Name", "Downloaded.xml", "Data") == null);
var fxTrunc = fxA.Take(fxA.Length / 2).ToArray();
Check("iqy-sqlite-truncated", OfflineCatalog.SqliteReadBlob(fxTrunc, "table_file", "Name", "Downloaded.xml", "Data") == null);

// ---- Downloads 未完成残件 ----
Check("stale-name-exts", SpecialJudges.IsStalePartialName("a.crdownload") && SpecialJudges.IsStalePartialName("B.PART")
    && SpecialJudges.IsStalePartialName("c.partial") && SpecialJudges.IsStalePartialName("d.download") && SpecialJudges.IsStalePartialName("e.tmp"));
Check("stale-name-not", !SpecialJudges.IsStalePartialName("a.zip") && !SpecialJudges.IsStalePartialName(".tmp")
    && !SpecialJudges.IsStalePartialName("tmp") && !SpecialJudges.IsStalePartialName("") && !SpecialJudges.IsStalePartialName(null)
    && !SpecialJudges.IsStalePartialName("a.tmp.bak"));
var staleNow = new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc);
var staleEntries = new List<RawEntry>
{
    new() { FullPath = @"C:\Users\x\Downloads\old.crdownload", Size = 500, LastWriteUtc = staleNow.AddDays(-8) },
    new() { FullPath = @"C:\Users\x\Downloads\fresh.part", Size = 900, LastWriteUtc = staleNow.AddDays(-2) },
    new() { FullPath = @"C:\Users\x\Downloads\done.zip", Size = 900, LastWriteUtc = staleNow.AddDays(-30) },
    new() { FullPath = @"C:\Users\x\Downloads\sub\big.tmp", Size = 2000, LastWriteUtc = staleNow.AddDays(-7) },
    new() { FullPath = @"C:\Users\x\Downloads\old.crdownload", Size = 500, LastWriteUtc = staleNow.AddDays(-8) },
    new() { FullPath = @"C:\Windows\WinSxS\evil.tmp", Size = 700, LastWriteUtc = staleNow.AddDays(-30) },
    new() { FullPath = @"C:\Users\x\Downloads\dir.tmp", Size = 300, LastWriteUtc = staleNow.AddDays(-30), IsDir = true },
};
var (staleHits, staleBlack) = SpecialJudges.SelectStalePartials(staleEntries, staleNow);
Check("stale-select-count", staleHits.Count == 2, $"hits={staleHits.Count}");
Check("stale-select-order", staleHits.Count == 2 && staleHits[0].FullPath.EndsWith("big.tmp") && staleHits[1].FullPath.EndsWith("old.crdownload"));
Check("stale-select-blacklisted", staleBlack == 1, $"black={staleBlack}");

// ---- 项目构建产物：标记映射 + git 闸门 ----
var nodeArts = ProjectArtifacts.ArtifactDirsFor(new[] { "package.json", "index.js" }, new[] { "src", "node_modules" });
Check("proj-node", nodeArts.Contains("node_modules") && nodeArts.Contains(@".next\cache") && nodeArts.Count == 5);
var unityArts = ProjectArtifacts.ArtifactDirsFor(new[] { "Assembly-CSharp.csproj" }, new[] { "Assets", "ProjectSettings", "Library" });
Check("proj-unity", unityArts.Contains("Library") && unityArts.Contains("bin") && unityArts.Count == 5); // Unity 的 Obj 与 .NET 的 obj 大小写去重为一
var unityFake = ProjectArtifacts.ArtifactDirsFor(new[] { "Assembly-CSharp.csproj" }, new[] { "Assets" });
Check("proj-unity-needs-trio", !unityFake.Contains("Library") && unityFake.Contains("bin"));
var cargoMaven = ProjectArtifacts.ArtifactDirsFor(new[] { "Cargo.toml", "pom.xml" }, Array.Empty<string>());
Check("proj-dedupe-target", cargoMaven.Count == 1 && cargoMaven[0] == "target");
Check("proj-none", ProjectArtifacts.ArtifactDirsFor(new[] { "readme.md" }, new[] { "docs" }).Count == 0);
Check("gate-report-free", ProjectArtifacts.JudgeGate(false, false, false, 0) == ProjectArtifacts.GateVerdict.Report);
Check("gate-report-verified", ProjectArtifacts.JudgeGate(false, true, true, 0) == ProjectArtifacts.GateVerdict.Report);
Check("gate-skip-tracked", ProjectArtifacts.JudgeGate(false, true, true, 3) == ProjectArtifacts.GateVerdict.SkipTracked);
Check("gate-skip-unverified", ProjectArtifacts.JudgeGate(false, true, false, 0) == ProjectArtifacts.GateVerdict.SkipUnverified);
Check("gate-skip-owngit", ProjectArtifacts.JudgeGate(true, true, true, 0) == ProjectArtifacts.GateVerdict.SkipOwnGitRepo);

// ---- AI 模型目录候选合成 ----
var aiCands = SpecialJudges.AiModelDirCandidates(null, null, null, null,
    @"C:\Users\x", @"C:\Users\x\AppData\Local", @"C:\Users\x\AppData\Roaming", null);
Check("ai-cands-defaults", aiCands.Count == 8
    && aiCands.Any(c => c.Dir == @"C:\Users\x\.cache\huggingface\hub")
    && aiCands.Any(c => c.Dir == @"C:\Users\x\AppData\Roaming\Jan\data\models")
    && aiCands.Any(c => c.Dir == @"C:\Users\x\.cache\modelscope\hub\models"), $"n={aiCands.Count}");
var aiEnv = SpecialJudges.AiModelDirCandidates(@"D:\hf", null, @"E:\ms", null,
    @"C:\Users\x", @"C:\Users\x\AppData\Local", @"C:\Users\x\AppData\Roaming", @"F:\JanData");
Check("ai-cands-env", aiEnv.Any(c => c.Dir == @"D:\hf")
    && aiEnv.Any(c => c.Dir == @"E:\ms\models")
    && aiEnv.Any(c => c.Dir == @"F:\JanData\models"));

// ============ 18. v0.3.8.6：隔离区改址迁移（同卷改名/跨卷复制校验/失败回滚/只改指向） ============
Console.WriteLine("[v0.3.8.6 Ji Regret Box Migration]");
// 造一个带内容的隔离区：n 个源文件移入，返回 (store, 原路径→哈希)
(QuarantineStore Store, Dictionary<string, string> Hashes) BuildMigStore(string root, string srcDir, int n, int seed)
{
    Directory.CreateDirectory(srcDir);
    var map = new Dictionary<string, string>();
    var r = new Random(seed);
    for (int i = 0; i < n; i++)
    {
        var p = Path.Combine(srcDir, $"m{i}.bin");
        var data = new byte[r.Next(50, 1500)];
        r.NextBytes(data);
        File.WriteAllBytes(p, data);
        map[p] = Convert.ToHexString(SHA256.HashData(data));
    }
    var st = new QuarantineStore(root);
    var bt = st.CreateBatch("migtest");
    var mv = st.MoveIn(bt, map.Keys.Select(p => (p, "t.mig", "迁移测试")));
    if (mv.Failed != 0) throw new Exception("迁移夹具造数失败");
    return (st, map);
}

// ---- 同卷：直接改名 ----
var migProg = new SyncProgress();
var (storeA, mapA) = BuildMigStore(Path.Combine(fx, "migA"), Path.Combine(fx, "mig-src-a"), 5, 11);
var ocA = storeA.MigrateTo(Path.Combine(fx, "migB"), migProg);
Check("migrate-samevol-ok", ocA.Success && ocA.SameVolume && ocA.FileCount == 5 && ocA.BatchCount == 1,
    $"ok={ocA.Success} same={ocA.SameVolume} files={ocA.FileCount} err={ocA.Error}");
Check("migrate-samevol-source-gone", !Directory.Exists(Path.Combine(fx, "migA", "batches"))
    && new QuarantineStore(Path.Combine(fx, "migA")).ListBatches().Count == 0);
var storeB = new QuarantineStore(Path.Combine(fx, "migB"));
var lbB = storeB.ListBatches();
Check("migrate-samevol-listed", lbB.Count == 1 && lbB[0].Entries.Count(e => e.Status == "Quarantined") == 5);
var firstEntry = lbB[0].Entries.First(e => e.Status == "Quarantined");
var rstB = storeB.Restore(lbB[0], new[] { firstEntry.Id });
Check("migrate-samevol-restore", rstB.Restored == 1
    && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(firstEntry.OriginalPath))) == mapA[firstEntry.OriginalPath],
    $"restored={rstB.Restored}");
Check("migrate-progress-reported", migProg.Lines.Count >= 2 && migProg.Lines.Any(l => l.Contains("完成")));

// ---- 跨卷（forceCopyPath 强制走复制＋校验路径）：复制→按 manifest 哈希校验→删源 ----
var (storeC, _) = BuildMigStore(Path.Combine(fx, "migC"), Path.Combine(fx, "mig-src-c"), 4, 22);
var ocC = storeC.MigrateTo(Path.Combine(fx, "migD"), null, default, forceCopyPath: true);
Check("migrate-crossvol-ok", ocC.Success && !ocC.SameVolume && ocC.FileCount == 4, $"ok={ocC.Success} err={ocC.Error}");
Check("migrate-crossvol-source-gone", !Directory.Exists(Path.Combine(fx, "migC", "batches")));
var lbD = new QuarantineStore(Path.Combine(fx, "migD")).ListBatches();
bool crossHashes = lbD.Count == 1 && lbD[0].Entries.Where(e => e.Status == "Quarantined").All(e =>
    QuarantineStore.HashFile(Path.Combine(lbD[0].Dir, "files", e.StoredRelativePath)) == e.Sha256);
Check("migrate-crossvol-hashes", crossHashes);

// ---- 跨卷校验失败：整批回滚（源不动、目标副本清净、报错点名哈希） ----
var (storeE, _) = BuildMigStore(Path.Combine(fx, "migE"), Path.Combine(fx, "mig-src-e"), 3, 33);
var lbE = storeE.ListBatches();
var corruptEntry = lbE[0].Entries.First(e => e.Status == "Quarantined");
var storedPath = Path.Combine(lbE[0].Dir, "files", corruptEntry.StoredRelativePath);
var bytes = File.ReadAllBytes(storedPath); bytes[0] ^= 0xFF; File.WriteAllBytes(storedPath, bytes); // 等长翻转：大小不变、哈希必变
var ocE = storeE.MigrateTo(Path.Combine(fx, "migF"), null, default, forceCopyPath: true);
Check("migrate-verifyfail-stops", !ocE.Success && ocE.Error != null && ocE.Error.Contains("哈希"), $"ok={ocE.Success} err={ocE.Error}");
Check("migrate-verifyfail-source-intact", storeE.ListBatches().Count == 1
    && storeE.ListBatches()[0].Entries.Count(e => e.Status == "Quarantined") == 3
    && File.Exists(storedPath));
Check("migrate-verifyfail-dest-cleaned", !Directory.Exists(Path.Combine(fx, "migF", "batches")));

// ---- 只改指向：不搬＝新店空、旧店原样（宿主登记遗留靠这组引擎事实） ----
var (storeG, _) = BuildMigStore(Path.Combine(fx, "migG"), Path.Combine(fx, "mig-src-g"), 2, 44);
var storeH = new QuarantineStore(Path.Combine(fx, "migH"));
Check("migrate-repoint-newempty", storeH.ListBatches().Count == 0 && storeH.TotalQuarantinedBytes() == 0);
Check("migrate-repoint-oldintact", storeG.ListBatches().Count == 1
    && storeG.ListBatches()[0].Entries.Count(e => e.Status == "Quarantined") == 2
    && storeG.TotalQuarantinedBytes() > 0);

// ---- 边界：同根无操作成功；空区成功；目标同名批次预检拦截 ----
var ocNoop = storeG.MigrateTo(Path.Combine(fx, "migG"));
Check("migrate-noop-same-root", ocNoop.Success && ocNoop.FileCount == 0 && storeG.ListBatches().Count == 1);
var ocEmpty = new QuarantineStore(Path.Combine(fx, "migEmpty")).MigrateTo(Path.Combine(fx, "migEmpty2"));
Check("migrate-empty-ok", ocEmpty.Success && ocEmpty.BatchCount == 0);
var (storeI, _) = BuildMigStore(Path.Combine(fx, "migI"), Path.Combine(fx, "mig-src-i"), 1, 55);
var lbI = storeI.ListBatches();
Directory.CreateDirectory(Path.Combine(fx, "migJ", "batches", lbI[0].BatchId)); // 目标先摆一个同名批次
var ocCol = storeI.MigrateTo(Path.Combine(fx, "migJ"));
Check("migrate-collision-blocked", !ocCol.Success && storeI.ListBatches().Count == 1
    && Directory.Exists(lbI[0].Dir), $"ok={ocCol.Success} err={ocCol.Error}");

// ============ 19. v0.3.9.0：双语字段 + 着色器三模式 + 被遗忘的压缩包 ============
Console.WriteLine("[v0.3.9.0 Bilingual/ShaderModes/Archives]");
// ---- 双语：全部规则英文字段齐全、无 CJK 混入、校验放行空英文（旧数据兼容） ----
Check("i18n-all-rules-have-en", rules.All(r => r.NameEn.Length > 0 && r.GroupEn.Length > 0
    && r.DescriptionEn.Length > 0 && r.CostEn.Length > 0));
Check("i18n-en-no-cjk", rules.All(r => (r.NameEn + r.GroupEn + r.DescriptionEn + r.CostEn)
    .All(c => c < 0x4E00 || c > 0x9FFF)));
var arc = rules.First(r => r.Id == "archives.forgotten");
Check("archives-rule-shape", arc.Tier == Tier.Three && arc.Special == "forgotten-archives"
    && arc.Targets.Count == 0 && !arc.DefaultChecked && arc.Source.Contains("极清自研"));
// 着色器五条：二档默认不勾、MinAgeHours 必须 0（三模式在宿主/前端裁剪，
// 绝不能被 WebState 的 720/48 小时改龄劫持）。v0.3.17.0 改判：名单已含
// QQ 群图片（一档）/群视频（二档），档位断言只钉着色器五条本身。
var shaderFive = new[] { "gpu.nvidia.cache", "gpu.amd.cache", "gpu.intel.cache", "gpu.d3d.cache", "game.steam.shadercache" };
Check("shader-rules-shape", shaderFive.All(id =>
{
    var r = rules.First(x => x.Id == id);
    return r.Tier == Tier.Two && !r.DefaultChecked;
}));
Check("shader-rules-no-minage", ShaderCache.RuleIds.All(id => rules.First(x => x.Id == id).Targets.All(t => (t.MinAgeHours ?? 0) == 0)
    && rules.First(x => x.Id == id).MinAgeHours == 0));

// ---- 着色器三模式（引擎 ShaderCache） ----
var scNow = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
FileHit FH(string p, long size, DateTime utc) => new() { Path = p, Size = size, LastWriteUtc = utc };
// 本地年月分桶：用本地时间构造再转 UTC，避免测试机时区影响断言
DateTime LocalUtc(int y, int m, int d) => new DateTime(y, m, d, 12, 0, 0).ToUniversalTime();
var scFiles = new List<FileHit>
{
    FH("a", 100, LocalUtc(2026, 11, 3)),
    FH("b", 200, LocalUtc(2026, 11, 20)),
    FH("c", 400, LocalUtc(2026, 9, 15)),
    FH("d", 800, scNow.AddDays(-5)),
};
var buckets = ShaderCache.Bucketize(scFiles);
Check("shader-buckets-count", buckets.Count == 3, $"n={buckets.Count}");
Check("shader-buckets-order-desc", buckets[0].Key.CompareTo(buckets[1].Key) > 0 && buckets[1].Key.CompareTo(buckets[2].Key) > 0);
var novBucket = buckets.First(b => b.Key == "2026-11");
Check("shader-bucket-nov", novBucket.Count == 2 && novBucket.Bytes == 300, $"c={novBucket.Count} b={novBucket.Bytes}");
Check("shader-monthkey-local", ShaderCache.MonthKey(LocalUtc(2026, 1, 31)) == "2026-01");
// 30 天边界：恰好 30 天前算旧、30 天差 1 秒不算
Check("shader-age30-exact", ShaderCache.IsOlderThan30Days(scNow.AddDays(-30), scNow));
Check("shader-age30-inside", !ShaderCache.IsOlderThan30Days(scNow.AddDays(-30).AddSeconds(1), scNow));
Check("shader-age30-recent", !ShaderCache.IsOlderThan30Days(scNow.AddDays(-1), scNow));
// Filter：全部＝原样（与现行整树行为一致）、Age30 只留旧、Months 只留所选月
var fAll = ShaderCache.Filter(scFiles, ShaderCache.Mode.All, null, scNow);
Check("shader-filter-all-parity", fAll.Count == scFiles.Count && fAll.Sum(f => f.Size) == scFiles.Sum(f => f.Size));
var fAge = ShaderCache.Filter(scFiles, ShaderCache.Mode.Age30, null, scNow);
Check("shader-filter-age30", fAge.Count == 2 && fAge.All(f => f.Path is "a" or "c"), $"n={fAge.Count}");
var fMon = ShaderCache.Filter(scFiles, ShaderCache.Mode.Months, new[] { "2026-09" }, scNow);
Check("shader-filter-months", fMon.Count == 1 && fMon[0].Path == "c");
Check("shader-filter-months-empty", ShaderCache.Filter(scFiles, ShaderCache.Mode.Months, Array.Empty<string>(), scNow).Count == 0
    && ShaderCache.Filter(scFiles, ShaderCache.Mode.Months, null, scNow).Count == 0);
Check("shader-parsemode", ShaderCache.ParseMode("all") == ShaderCache.Mode.All
    && ShaderCache.ParseMode("months") == ShaderCache.Mode.Months
    && ShaderCache.ParseMode("age30") == ShaderCache.Mode.Age30
    && ShaderCache.ParseMode("junk") == ShaderCache.Mode.Age30
    && ShaderCache.ParseMode(null) == ShaderCache.Mode.Age30);
Check("shader-isrule", ShaderCache.IsShaderRule("gpu.nvidia.cache") && ShaderCache.IsShaderRule("game.steam.shadercache")
    && !ShaderCache.IsShaderRule("gpu.nvidia.downloader") && !ShaderCache.IsShaderRule("temp.user"));
// 日期三模式在 QQ 群的范围（v0.3.10.0 立、v0.3.17.0 改判）：拆三挡后
// 群图片（一档默认勾）/群视频（二档）两条入名单、各自带三模式文案；
// 群文件转三档仅报告不入名单。QQ 个人聊天图片/视频、QQ 接收文件、
// 微信各行明确不在名单（用户拍板的范围红线，逐条钉死）
var qqi = rules.First(r => r.Id == "qq.group.images");
var qqv = rules.First(r => r.Id == "qq.group.videos");
Check("datedmode-qqgroup-in", ShaderCache.IsShaderRule("qq.group.images") && ShaderCache.IsShaderRule("qq.group.videos")
    && qqi.Tier == Tier.One && qqi.DefaultChecked && qqi.MinAgeHours == 0
    && qqv.Tier == Tier.Two && !qqv.DefaultChecked && qqv.MinAgeHours == 0
    && qqi.Description.Contains("仅删 30 天前") && qqv.Description.Contains("仅删 30 天前")
    && qqi.DescriptionEn.Contains("30 days") && qqv.DescriptionEn.Contains("30 days"));
// （v0.3.18.0 改判：qq.media/wechat.media 已拆条退役——私聊/微信聊天图片
// 视频按稿入名单（下条 datedmode-chat-in 钉）；仍在名单外的钉死不变：
// 接收文件、群文件报告、缓存两条不给日期模式）
Check("datedmode-scope-lock", !ShaderCache.IsShaderRule("qq.files")
    && !ShaderCache.IsShaderRule("qq.group.files") && !ShaderCache.IsShaderRule("qq.group")
    && !ShaderCache.IsShaderRule("qq.msgbackup") && !ShaderCache.IsShaderRule("qq.databases")
    && !ShaderCache.IsShaderRule("wechat.files")
    && !ShaderCache.IsShaderRule("wechat.cache") && !ShaderCache.IsShaderRule("qq.cache"));
Check("datedmode-chat-in", ShaderCache.IsShaderRule("qq.chat.images") && ShaderCache.IsShaderRule("qq.chat.videos")
    && ShaderCache.IsShaderRule("wechat.chat.images") && ShaderCache.IsShaderRule("wechat.chat.videos"));

// ---- 按账号裁剪（引擎 ChatDataFamily.FilterByAccounts，v0.3.29.0） ----
// 卡面勾了哪几个号只清哪几个号：null/全选原样全量（含无归属文件，与旧
// 整行口径一致）；子集只留选中账号的文件，无归属的一律不带走；空选＝空集。
FileHit AF(string p, long size, string acct) => new() { Path = p, Size = size, LastWriteUtc = scNow, Account = acct };
var acctFiles = new List<FileHit>
{
    AF("a1", 100, "10001"), AF("a2", 200, "10001"),
    AF("b1", 400, "10002"),
    AF("c1", 800, "wxid_x"),
    AF("root", 1600, ""),
};
Check("acct-filter-null-all", ChatDataFamily.FilterByAccounts(acctFiles, null).Count == 5
    && ChatDataFamily.FilterByAccounts(acctFiles, null).Sum(f => f.Size) == 3100);
Check("acct-filter-all-selected", ChatDataFamily.FilterByAccounts(acctFiles, new[] { "10001", "10002", "wxid_x" }).Count == 5);
var acctSub = ChatDataFamily.FilterByAccounts(acctFiles, new[] { "10001", "wxid_x" });
Check("acct-filter-subset", acctSub.Count == 3 && acctSub.Sum(f => f.Size) == 1100
    && acctSub.All(f => f.Account is "10001" or "wxid_x"), $"n={acctSub.Count}");
Check("acct-filter-subset-no-unattributed", !acctSub.Any(f => f.Path == "root"));
Check("acct-filter-empty", ChatDataFamily.FilterByAccounts(acctFiles, Array.Empty<string>()).Count == 0);
Check("acct-filter-unknown-name", ChatDataFamily.FilterByAccounts(acctFiles, new[] { "99999" }).Count == 0);
Check("acct-filter-no-accounts-at-all", ChatDataFamily.FilterByAccounts(
    new List<FileHit> { AF("x", 1, ""), AF("y", 2, "") }, new[] { "10001" }).Count == 0);
Check("acct-filter-exact-case", ChatDataFamily.FilterByAccounts(acctFiles, new[] { "WXID_X" }).Count == 0);

// ---- 被遗忘的压缩包（引擎 SelectForgottenArchives） ----
Check("archives-name", SpecialJudges.IsForgottenArchiveName("a.zip") && SpecialJudges.IsForgottenArchiveName("B.ISO")
    && SpecialJudges.IsForgottenArchiveName("x.tar.gz") && SpecialJudges.IsForgottenArchiveName("y.7z")
    && !SpecialJudges.IsForgottenArchiveName("a.txt") && !SpecialJudges.IsForgottenArchiveName("a.zipx")
    && !SpecialJudges.IsForgottenArchiveName(""));
long arcMB = 1024L * 1024;
var arcNow = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
RawEntry RE(string p, long size, double ageDays, bool isDir = false) => new()
{ FullPath = p, Size = size, LastWriteUtc = arcNow.AddDays(-ageDays), IsDir = isDir };
var arcEntries = new List<RawEntry>
{
    RE(@"C:\Users\a\Downloads\big.zip", 300 * arcMB, 200),            // 命中
    RE(@"C:\Users\a\Downloads\huge.iso", 500 * arcMB, 400),           // 命中（更大，排第一）
    RE(@"C:\Users\a\Downloads\small.zip", 100 * arcMB, 200),          // 太小
    RE(@"C:\Users\a\Downloads\new.zip", 300 * arcMB, 30),             // 太新
    RE(@"C:\Users\a\Downloads\edge.zip", 200 * arcMB, 180),           // 恰好边界：200MB＋180 天 → 命中
    RE(@"C:\Users\a\Downloads\dir.zip", 300 * arcMB, 200, isDir: true), // 目录跳过
    RE(@"C:\Program Files\App\setup.zip", 300 * arcMB, 200),          // 程序区
    RE(@"C:\Users\a\AppData\Local\App\cache.zip", 300 * arcMB, 200),  // AppData 段 → 程序区口径
    RE(@"C:\x\DriverStore\FileRepository\big.zip", 300 * arcMB, 200), // 黑名单段
    RE(@"D:\Downloads\big.zip", 300 * arcMB, 200),                    // 非系统盘 → 范围外（v0.3.9.1）
    RE(@"D:\Downloads\huge.iso", 500 * arcMB, 400),                   // 非系统盘 → 范围外
    RE(@"D:\x\DriverStore\FileRepository\big.zip", 300 * arcMB, 200), // 非系统盘 → 不计黑名单
    RE(@"C:\Users\a\Downloads\big.zip", 300 * arcMB, 200),            // 重复路径去重
};
var arcProg = new List<string> { @"C:\Program Files", @"C:\Windows", @"C:\ProgramData" };
var (arcHits, arcBlack, arcProgCount) = SpecialJudges.SelectForgottenArchives(arcEntries, arcNow, arcProg, @"C:\");
Check("archives-hits", arcHits.Count == 3, $"n={arcHits.Count}");
Check("archives-sort-desc", arcHits.Count == 3 && arcHits[0].FullPath.EndsWith("huge.iso") && arcHits[2].FullPath.EndsWith("edge.zip"));
Check("archives-program-area", arcProgCount == 2, $"n={arcProgCount}");
Check("archives-blacklisted", arcBlack == 1, $"n={arcBlack}");
Check("archives-thresholds", SpecialJudges.ForgottenArchiveMinBytes == 200 * arcMB
    && SpecialJudges.ForgottenArchiveMinAgeDays == 180);
// v0.3.9.1 范围锁定：只有其他盘条目时零命中、零计数；系统盘根换到 D 盘则
// D 盘命中、C 盘全灭——范围严格由 systemDriveRoot 决定，不许再扫全盘。
var (arcDOnly, arcDBlack, arcDProg) = SpecialJudges.SelectForgottenArchives(
    arcEntries.Where(e => e.FullPath.StartsWith("D:")).ToList(), arcNow, arcProg, @"C:\");
Check("archives-system-drive-only", arcDOnly.Count == 0 && arcDBlack == 0 && arcDProg == 0,
    $"hits={arcDOnly.Count} black={arcDBlack} prog={arcDProg}");
var (arcRootD, _, _) = SpecialJudges.SelectForgottenArchives(arcEntries, arcNow, arcProg, @"D:\");
Check("archives-root-follows-param", arcRootD.Count == 2 && arcRootD.All(h => h.FullPath.StartsWith("D:")),
    $"n={arcRootD.Count}");

// ============ 20. v0.3.14.0：单源情报仅报告转正批（8 条三档） + ComfyUI 补入 ============
Console.WriteLine("[v0.3.14.0 Report-Only Intel]");
// ---- 8 条新规则形状：三档 + Special 对位 + 零路径目标 + 默认不勾
// （删除入口从数据层就不存在，与历批仅报告规则同一口径） ----
var report14 = new Dictionary<string, string>
{
    ["app.qianwen.report"] = "qianwen-report",
    ["app.bcut.cache"] = "bcut-report",
    ["app.huya.residue"] = "huya-report",
    ["app.foxit.addon"] = "foxit-addon-report",
    ["gpu.nvidia.applogs"] = "nvidia-applogs-report",
    ["dev.crashreportclient.logs"] = "crashreportclient-report",
    ["game.wegame.recordings"] = "wegame-recordings-report",
    ["wechat.radium"] = "wechat-radium-report",
};
foreach (var (id, special) in report14)
{
    var r = rules.First(x => x.Id == id);
    Check($"report14-{id}-shape", r.Tier == Tier.Three && r.Special == special && r.Targets.Count == 0 && !r.DefaultChecked);
}
// 千问根目录是禁区（登录态/对话）：候选只许含更新器目录与点名的缓存
// 子目录，tongyi 根与 Local Storage/IndexedDB 一律不许出现
var qwCands = SpecialJudges.QianwenReportCandidates(@"C:\Users\x\AppData\Roaming", @"C:\Users\x\AppData\Local");
Check("qianwen-candidates-count", qwCands.Count == 5, $"n={qwCands.Count}");
Check("qianwen-candidates-no-root", qwCands.All(c => !c.Dir.Equals(@"C:\Users\x\AppData\Roaming\tongyi", StringComparison.OrdinalIgnoreCase)
    && !c.Dir.Contains("Local Storage") && !c.Dir.Contains("IndexedDB"))
    && qwCands.Any(c => c.Dir.EndsWith(@"tongyi-desktop-updater"))
    && qwCands.Any(c => c.Dir.EndsWith(@"tongyi\Cache")));
// Dawn/虎牙目录名判定：只认前缀
Check("dawn-name-gate", SpecialJudges.IsDawnCacheDirName("DawnCache") && SpecialJudges.IsDawnCacheDirName("DawnWebGPUCache")
    && !SpecialJudges.IsDawnCacheDirName("Cache") && !SpecialJudges.IsDawnCacheDirName("") && !SpecialJudges.IsDawnCacheDirName(null));
Check("huya-name-gate", SpecialJudges.IsHuyaDirName("huya") && SpecialJudges.IsHuyaDirName("HuyaLive")
    && !SpecialJudges.IsHuyaDirName("myhuya") && !SpecialJudges.IsHuyaDirName("") && !SpecialJudges.IsHuyaDirName(null));
// ComfyUI 候选：安装位置补 \models（已是 models 不重复补）、空位置跳过、
// 用户目录约定克隆位兜底
var comfyCands = SpecialJudges.ComfyUiModelDirCandidates(
    new[] { @"D:\ComfyUI_windows_portable\ComfyUI", "", @"E:\foo\models" }, @"C:\Users\x");
Check("comfyui-candidates", comfyCands.Count == 3
    && comfyCands.Any(c => c.Dir == @"D:\ComfyUI_windows_portable\ComfyUI\models")
    && comfyCands.Any(c => c.Dir == @"E:\foo\models")
    && comfyCands.Any(c => c.Dir == @"C:\Users\x\ComfyUI\models"),
    $"n={comfyCands.Count}");
// ai.models.storage 已补 ComfyUI 口径
var aiStorage = rules.First(r => r.Id == "ai.models.storage");
Check("ai-storage-comfyui", aiStorage.Description.Contains("ComfyUI") && aiStorage.DescriptionEn.Contains("ComfyUI"));

// ============ 21. v0.3.15.0：立项批 5 条 + 大体量仅报告 4 件 + Discord Clips ============
Console.WriteLine("[v0.3.15.0 Rule Batch R2]");
// ---- 仅报告 5 条形状：三档 + Special 对位 + 零路径目标 + 默认不勾
// （删除入口从数据层就不存在，与历批仅报告规则同一口径） ----
var report15 = new Dictionary<string, string>
{
    ["sys.wsl.vhdx"] = "wsl-vhdx-report",
    ["dev.docker.vhdx"] = "docker-vhdx-report",
    ["sys.packagecache"] = "packagecache-report",
    // v0.3.29.0 改判：dev.vs.packages 升二档可删，退出仅报告集合（形状断言见第 35 节）
    ["social.discord.clips"] = "discord-clips-report",
};
foreach (var (id, special) in report15)
{
    var r = rules.First(x => x.Id == id);
    Check($"report15-{id}-shape", r.Tier == Tier.Three && r.Special == special && r.Targets.Count == 0 && !r.DefaultChecked);
}
// ---- Cursor：一档点名缓存子目录，User 目录（设置/聊天）绝不入选 ----
// （v0.3.16.0 改判：补 Dawn 系缓存/字典/Crashpad 5 子项后 6 → 11，
// User 红线不变；新形状细验在第 22 节 cursor-dawn-batch）
var cursorRule = rules.First(r => r.Id == "dev.cursor.cache");
Check("cursor-shape", cursorRule.Tier == Tier.One && cursorRule.DefaultChecked
    && cursorRule.Targets.Count == 11
    && cursorRule.Targets.All(t => t.Root == @"%AppData%\Cursor")
    && cursorRule.SkipIfProcessRunning.Contains("Cursor.exe"));
Check("cursor-no-user-dir", cursorRule.Targets.All(t =>
    new[] { "Cache", "Code Cache", "GPUCache", "CachedData", "CachedExtensionVSIXs", "logs",
            "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", @"Shared Dictionary\cache", @"Crashpad\reports" }.Contains(t.Sub)
    && !t.Sub.Contains("User")));

// ---- QQ音乐 Local 侧：二档，只收 Cache 与 Log 两个子目录 ----
var qqmLocal = rules.First(r => r.Id == "media.qqmusic.localcache");
Check("qqmusic-local-shape", qqmLocal.Tier == Tier.Two && !qqmLocal.DefaultChecked
    && qqmLocal.Targets.Count == 2
    && qqmLocal.Targets.All(t => t.Root == @"%LocalAppData%\Tencent\QQMusic")
    && qqmLocal.Targets.Select(t => t.Sub).OrderBy(s => s).SequenceEqual(new[] { "Cache", "Log" }));
// ---- 新版 Teams：二档，只许 EBWebView 下的缓存类子目录＋logs/tmp，
// 登录态（Cookie/Local Storage）与 EBWebView 整根绝不入选 ----
var teamsNew = rules.First(r => r.Id == "social.teams.new");
Check("teamsnew-shape", teamsNew.Tier == Tier.Two && !teamsNew.DefaultChecked
    && teamsNew.Targets.Count == 5
    && teamsNew.Targets.All(t => t.Root.EndsWith(@"LocalCache\Microsoft\MSTeams"))
    && teamsNew.SkipIfProcessRunning.Contains("ms-teams.exe"));
Check("teamsnew-no-login-state", teamsNew.Targets.All(t =>
    new[] { @"EBWebView\*\Cache", @"EBWebView\*\Code Cache", @"EBWebView\*\GPUCache", "logs", "tmp" }.Contains(t.Sub)
    && !t.Sub.Contains("Local Storage") && !t.Sub.Contains("Cookies") && !t.Sub.Contains("Network")));
// ---- ToDesk 日志：二档 3 落点（PF x86/PF/Local），PF 侧需管理员 ----
var todeskRule = rules.First(r => r.Id == "app.todesk.logs");
Check("todesk-shape", todeskRule.Tier == Tier.Two && !todeskRule.DefaultChecked && todeskRule.NeedsAdmin
    && todeskRule.Targets.Count == 3 && todeskRule.Targets.All(t => t.Sub == "Logs")
    && todeskRule.Targets.Any(t => t.Root == @"%ProgramFiles(x86)%\ToDesk")
    && todeskRule.Targets.Any(t => t.Root == @"%LocalAppData%\ToDesk"));
// ---- 虚幻 DDC：二档，只收 DerivedDataCache 与 Zen ----
var unrealDdc = rules.First(r => r.Id == "dev.unreal.ddc");
Check("unreal-ddc-shape", unrealDdc.Tier == Tier.Two && !unrealDdc.DefaultChecked
    && unrealDdc.Targets.Count == 2
    && unrealDdc.Targets.All(t => t.Root == @"%LocalAppData%\UnrealEngine\Common")
    && unrealDdc.Targets.Select(t => t.Sub).OrderBy(s => s).SequenceEqual(new[] { "DerivedDataCache", "Zen" }));
// ---- VS Code 补 Insiders：目标 6 → 12，Insiders 根同名子目录一套，
// User/workspaceStorage 不随之放大（仍只限原 6 个点名子目录） ----
// （v0.3.16.0 改判：两根各补 Dawn 系 5 子项后 12 → 22、Insiders 6 → 11，
// 两根子项集仍同构；细验在第 22 节 vscode-dawn-batch）
var vscodeRule = rules.First(r => r.Id == "dev.vscode.cache");
Check("vscode-insiders", vscodeRule.Targets.Count == 22
    && vscodeRule.Targets.Count(t => t.Root == @"%AppData%\Code - Insiders") == 11
    && vscodeRule.Targets.Where(t => t.Root == @"%AppData%\Code - Insiders").Select(t => t.Sub)
        .OrderBy(s => s).SequenceEqual(vscodeRule.Targets.Where(t => t.Root == @"%AppData%\Code").Select(t => t.Sub).OrderBy(s => s))
    && vscodeRule.Description.Contains("Insiders"));

// ============ 22. v0.3.16.0：攒批（规则 28 条 + 身份识别 + 整盘问 AI + 隔离区密码锁） ============
Console.WriteLine("[v0.3.16.0 Stockpile Batch]");
// ---- 总量口径：245 条 = 一档 99 / 二档 92 / 三档 54（v0.3.17.0 改判：
// QQ 群拆三挡后 247 = 100 / 92 / 55；v0.3.18.0 再改判：专项大改后
// 252 = 102 / 92 / 58，总量断言移交第 25 节 qqwx-distribution，
// 本节只留本批 28 条的形状断言） ----
Check("batch245-total", rules.Count == 271, $"count={rules.Count}"); // v0.3.21.0 改判：252 → 261（结构补齐增 9 条）；v0.3.26.0 改判：261 → 262（wal 报告增 1 条）；v0.3.28.0 改判：262 → 263（时点还原报告增 1 条）；v0.3.28.2 改判：263 → 265（端侧 AI 模型报告增 2 条）；v0.3.29.0 改判：265 → 271（规则八件新增 6 条）
Check("batch245-tiers", rules.Count(r => r.Tier == Tier.One) == 103
    && rules.Count(r => r.Tier == Tier.Two) == 97
    && rules.Count(r => r.Tier == Tier.Three) == 71); // v0.3.29.0 改判：103/93/69 → 103/97/71
// ---- 仅报告 21 条形状：三档 + Special 对位 + 零路径目标 + 默认不勾 ----
var report16 = new Dictionary<string, string>
{
    ["sys.eventlogs.report"] = "eventlogs-report",
    ["sys.patchcache.report"] = "patchcache-report",
    ["app.officectr.report"] = "officectr-report",
    ["sys.widgets.cache"] = "widgets-report",
    ["dev.ngen.report"] = "ngen-report",
    ["media.spotify.store.report"] = "spotify-store-report",
    ["ai.kimi.updater.report"] = "kimi-updater-report",
    ["app.doubao.cache.report"] = "doubao-cache-report",
    ["app.doubao.hotfix.report"] = "doubao-hotfix-report",
    ["dev.codex.cache.report"] = "codex-cache-report",
    ["social.wemeet.recordings.report"] = "wemeet-recordings-report",
    ["sys.java.installcache.report"] = "java-installcache-report",
    ["sys.diagtrack.etl"] = "diagtrack-report",
    ["sys.uso.logs"] = "uso-logs-report",
    ["app.office.filecache"] = "office-filecache-report",
    ["app.sunlogin.logs"] = "sunlogin-logs-report",
    ["media.iqiyi.cache"] = "iqiyi-report",
    ["dev.jetbrains.logs.report"] = "jetbrains-logs-report",
    ["browser.metrics.report"] = "browsermetrics-report",
    ["app.kuwo.cache"] = "kuwo-report",
    ["ai.yuanbao.report"] = "yuanbao-report",
};
foreach (var (id, special) in report16)
{
    var r = rules.First(x => x.Id == id);
    Check($"report16-{id}-shape", r.Tier == Tier.Three && r.Special == special && r.Targets.Count == 0 && !r.DefaultChecked);
}
// ---- 靠谱可清 7 条形状 ----
var waNew = rules.First(r => r.Id == "social.whatsapp.new");
Check("whatsapp-new-shape", waNew.Tier == Tier.One && waNew.DefaultChecked && waNew.Targets.Count == 4
    && waNew.Targets.All(t => t.Root.Contains("5319275A.WhatsAppDesktop") && t.Root.EndsWith(@"EBWebView\Default"))
    && waNew.Targets.Select(t => t.Sub).OrderBy(s => s).SequenceEqual(new[] { "Cache", "Code Cache", "GPUCache", @"Service Worker\CacheStorage" }.OrderBy(s => s)));
var waTr = rules.First(r => r.Id == "social.whatsapp.transfers");
Check("whatsapp-transfers-shape", waTr.Tier == Tier.Two && !waTr.DefaultChecked && waTr.Targets.Count == 2
    && waTr.Targets.All(t => t.Root.EndsWith("LocalState")));
var trae = rules.First(r => r.Id == "dev.trae.cache");
Check("trae-shape", trae.Tier == Tier.One && trae.DefaultChecked && trae.Targets.Count == 22
    && trae.Targets.Any(t => t.Root == @"%AppData%\Trae") && trae.Targets.Any(t => t.Root == @"%AppData%\Trae CN"));
Check("trae-no-user-data", trae.Targets.All(t => !t.Sub.Contains("User") && !t.Sub.Contains("VMCache") && !t.Sub.Contains("ModularData")));
var douyin = rules.First(r => r.Id == "media.douyin.cache");
Check("douyin-shape", douyin.Tier == Tier.Two && !douyin.DefaultChecked && douyin.Targets.Count == 1
    && douyin.Targets[0].Root == @"%LocalAppData%\Douyin" && douyin.Targets[0].Sub == "Cache");
var bdUp = rules.First(r => r.Id == "app.baidunetdisk.updatepkgs");
Check("baidunetdisk-updatepkgs-shape", bdUp.Tier == Tier.Two && !bdUp.DefaultChecked && bdUp.MinAgeHours == 48
    && bdUp.Targets.Count == 1 && bdUp.Targets[0].Sub == "Download");
var javaCache = rules.First(r => r.Id == "dev.java.cache");
Check("java-cache-shape", javaCache.Tier == Tier.Two && !javaCache.DefaultChecked && javaCache.Targets.Count == 2
    && javaCache.Targets.Any(t => t.Sub == "*Cache") && javaCache.Targets.Any(t => t.Sub == "SystemCache"));
var dbWeb = rules.First(r => r.Id == "app.doubao.webcache");
Check("doubao-webcache-shape", dbWeb.Tier == Tier.Two && !dbWeb.DefaultChecked && dbWeb.Targets.Count == 1
    && dbWeb.Targets[0].Sub == @"Default\Cache");
// ---- 存量补子项：VS Code 12 → 22（Dawn 系+字典+Crashpad，两根各一份）、
// Cursor 6 → 11、Discord 补 PTB/Canary（缓存 3 → 9、日志 1 → 3）、
// Spotify 补官网版 Data 目录 ----
Check("vscode-dawn-batch", vscodeRule.Targets.Count == 22
    && vscodeRule.Targets.Count(t => t.Sub == "DawnCache") == 2
    && vscodeRule.Targets.Count(t => t.Sub == @"Shared Dictionary\cache") == 2
    && vscodeRule.Targets.Count(t => t.Sub == @"Crashpad\reports") == 2);
Check("cursor-dawn-batch", cursorRule.Targets.Count == 11 && cursorRule.Targets.Any(t => t.Sub == "DawnWebGPUCache"));
var discordRule = rules.First(r => r.Id == "social.discord");
Check("discord-ptb-canary", discordRule.Targets.Count == 9
    && discordRule.Targets.Any(t => t.Root == @"%AppData%\DiscordPTB")
    && discordRule.Targets.Any(t => t.Root == @"%AppData%\DiscordCanary"));
var discordLogs = rules.First(r => r.Id == "social.discord.logs");
Check("discord-logs-ptb-canary", discordLogs.Targets.Count == 3
    && discordLogs.Targets.All(t => t.Sub == "logs"));
var spotifyRule = rules.First(r => r.Id == "media.spotify");
Check("spotify-data-dir", spotifyRule.Targets.Any(t => t.Root == @"%LocalAppData%\Spotify" && t.Sub == "Data"));
// ---- 浏览器 File System 身份识别（引擎纯函数） ----
var edgePath = @"C:\Users\ExampleUser\AppData\Local\Microsoft\Edge\User Data\Default\File System\002\t\00\00000009";
var match = BrowserFileId.MatchPath(edgePath);
Check("browserid-match-edge", match != null && match.Browser == "Microsoft Edge" && match.Profile == "Default"
    && match.Bucket == "002" && match.FileSystemRoot.EndsWith(@"\Default\File System"));
Check("browserid-match-none", BrowserFileId.MatchPath(@"C:\Users\ExampleUser\Documents\a.zip") == null
    && BrowserFileId.MatchPath(@"C:\Program Files\File System\x") == null);
var zipHead = new List<byte> { 0x50, 0x4B, 0x03, 0x04 };
zipHead.AddRange(new byte[22]);
var entryName = Encoding.UTF8.GetBytes("Conversation with Muse AI.txt");
zipHead.Add((byte)entryName.Length); zipHead.Add(0); zipHead.Add(0); zipHead.Add(0);
zipHead.AddRange(entryName);
var sniffZip = BrowserFileId.SniffHead(zipHead.ToArray());
Check("browserid-sniff-zip", sniffZip.Format == "zip" && sniffZip.ZipFirstEntry == "Conversation with Muse AI.txt");
var mp4Head = new byte[] { 0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m' };
Check("browserid-sniff-video", BrowserFileId.SniffHead(mp4Head).Format == "video");
Check("browserid-sniff-unknown", BrowserFileId.SniffHead(new byte[64]).Format == "unknown");
var originsBytes = Encoding.ASCII.GetBytes("xxhttps://muse.ai\x00yyhttps://example.com:8443/zzhttps://muse.ai");
var origins = BrowserFileId.ExtractOrigins(originsBytes);
Check("browserid-origins", origins.Count == 2 && origins[0] == "https://muse.ai" && origins[1] == "https://example.com:8443");
// ---- 空间分析整盘问 AI 提示词（分层口径：只拼报告，不拼全量清单） ----
var (ovSys, ovUser) = AiAdvisor.BuildAnalysisOverviewPrompt("REPORT-MARKER 总览正文", false);
Check("analysis-ai-overview", ovUser.Contains("REPORT-MARKER") && ovUser.Contains("点名") && ovSys == AiAdvisor.SystemPrompt);
var (drSys, drUser) = AiAdvisor.BuildAnalysisDrillPrompt("ITEM-MARKER 明细正文", false);
Check("analysis-ai-drill", drUser.Contains("ITEM-MARKER") && drSys == AiAdvisor.SystemPrompt);
// ---- 隔离区密码锁（用户点名五项口径） ----
Check("qlock-unset-open", !QuarantineLock.IsSet("", "")
    && QuarantineLock.Decide("", "", null) == QuarantineLock.Gate.NotSet
    && QuarantineLock.Decide("", "", "anything") == QuarantineLock.Gate.NotSet);
var (qSalt, qHash) = QuarantineLock.CreateHash("correct horse");
Check("qlock-set-blocks-without", QuarantineLock.IsSet(qSalt, qHash)
    && QuarantineLock.Decide(qSalt, qHash, null) == QuarantineLock.Gate.Required
    && QuarantineLock.Decide(qSalt, qHash, "") == QuarantineLock.Gate.Required);
Check("qlock-correct-opens", QuarantineLock.Verify("correct horse", qSalt, qHash)
    && QuarantineLock.Decide(qSalt, qHash, "correct horse") == QuarantineLock.Gate.Granted);
Check("qlock-wrong-denied", !QuarantineLock.Verify("wrong", qSalt, qHash)
    && QuarantineLock.Decide(qSalt, qHash, "wrong") == QuarantineLock.Gate.Denied);
var (qSalt2, qHash2) = QuarantineLock.CreateHash("correct horse");
Check("qlock-salt-random", qSalt != qSalt2 && qHash != qHash2 && QuarantineLock.Verify("correct horse", qSalt2, qHash2));
Check("qlock-off-open-again", QuarantineLock.Decide("", "", null) == QuarantineLock.Gate.NotSet);
Check("qlock-corrupt-store-denied", !QuarantineLock.Verify("correct horse", "!!!", "!!!")
    && QuarantineLock.Decide("!!!", "!!!", "correct horse") == QuarantineLock.Gate.Denied);

// ============ 23. v0.3.17.0：路径三件＋QQ 群拆三挡 ============
Console.WriteLine("[v0.3.17.0 Paths/QQSplit]");
// ---- 替代根余段纯函数：QQ 形（锚＝Tencent Files，余段按账号展开）、
// 叶子形（余段＝最后一段）、通配打头（余段＝全段）、空 Sub ----
Check("xroot-remainder-qq", ExtraRoots.Remainder(@"Tencent Files\*\Image\Group") == @"*\Image\Group"
    && ExtraRoots.AnchorSegments(@"Tencent Files\*\Image\Group") == 1);
Check("xroot-remainder-leaf", ExtraRoots.Remainder("Temp") == "Temp" && ExtraRoots.AnchorSegments("Temp") == 0);
Check("xroot-remainder-globfirst", ExtraRoots.Remainder(@"*\Cache") == @"*\Cache" && ExtraRoots.AnchorSegments(@"*\Cache") == 0);
Check("xroot-remainder-mid", ExtraRoots.Remainder(@"users\*\dict") == @"*\dict" && ExtraRoots.AnchorSegments(@"users\*\dict") == 1);
Check("xroot-remainder-lit2", ExtraRoots.Remainder(@"Shared Dictionary\cache") == "cache" && ExtraRoots.AnchorSegments(@"Shared Dictionary\cache") == 1);
Check("xroot-remainder-empty", ExtraRoots.Remainder("") == "" && ExtraRoots.Remainder(null) == "");

// ---- 扫描行为：默认路径与用户添加路径（替代根）双命中 ----
var env17 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    ["USERPROFILE"] = Path.Combine(fx, "x17", "user"),
    ["TEMP"] = Path.Combine(fx, "x17", "temp"),
    ["LocalAppData"] = Path.Combine(fx, "x17", "local"),
    ["AppData"] = Path.Combine(fx, "x17", "roaming"),
    ["SystemRoot"] = Path.Combine(fx, "x17", "win"),
    ["ProgramData"] = Path.Combine(fx, "x17", "programdata"),
};
var safety17 = new PathSafety(env17);
string XFile(string baseDir, string rel, int size, double ageHours)
{
    // rel 是 Windows 风格反斜杠分段：逐段 Combine 拼成本机路径（Linux 下
    // 整段塞给 Path.Combine 会被当成一个带反斜杠的文件名，夹具就造错了）
    var p = baseDir;
    foreach (var seg in rel.Split('\\', StringSplitOptions.RemoveEmptyEntries)) p = Path.Combine(p, seg);
    Directory.CreateDirectory(Path.GetDirectoryName(p)!);
    File.WriteAllBytes(p, new byte[size]);
    File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddHours(-ageHours));
    return p;
}
var imgRule = new CleanRule
{
    Id = "t.qqimg", Tier = Tier.One, MinAgeHours = 48,
    Targets = { new RuleTarget { Root = @"%USERPROFILE%\Documents", Sub = @"Tencent Files\*\Image\Group", Mode = TargetMode.Tree } }
};
var defBase = Path.Combine(fx, "x17", "user", "Documents");
var altBase = Path.Combine(fx, "x17", "qqdata");   // 替代根（D:\Tencent Files）等价物
XFile(defBase, @"Tencent Files\111\Image\Group\def.jpg", 10, 96);
XFile(altBase, @"222\Image\Group\alt.jpg", 20, 96);
XFile(altBase, @"222\Image\Group\young.jpg", 30, 1);        // 年龄门槛在新路径同样生效
XFile(altBase, @"222\Image\Group\Login Data", 40, 96);      // 黑名单在新路径同样生效
var scanPlain = new Scanner(safety17).ScanRule(imgRule);
Check("xroot-default-only", scanPlain.Files.Count == 1 && scanPlain.Files[0].Path.EndsWith("def.jpg"), $"n={scanPlain.Files.Count}");
var extras17 = new Dictionary<string, IReadOnlyList<string>> { ["t.qqimg"] = new List<string> { altBase } };
var scanAlt = new Scanner(safety17, extraRoots: extras17).ScanRule(imgRule);
Check("xroot-alt-hit", scanAlt.Files.Any(f => f.Path.EndsWith("alt.jpg")) && scanAlt.Files.Any(f => f.Path.EndsWith("def.jpg")), $"n={scanAlt.Files.Count}");
Check("xroot-alt-age-gate", !scanAlt.Files.Any(f => f.Path.EndsWith("young.jpg")) && scanAlt.Skips.TooYoung >= 1);
Check("xroot-alt-blacklist", !scanAlt.Files.Any(f => f.Path.EndsWith("Login Data")) && scanAlt.Skips.Blacklisted >= 1);
Check("xroot-dirs-found", !scanAlt.NoTargetDirFound && !scanPlain.NoTargetDirFound);

// ---- 默认路径不存在打标：全不存在=true；有一处在=false；目录在但空=false ----
var missRule = new CleanRule
{
    Id = "t.miss", Tier = Tier.One, MinAgeHours = 0,
    Targets = { new RuleTarget { Root = @"%USERPROFILE%\Documents", Sub = @"Tencent Files\*\Image\Group", Mode = TargetMode.Tree } }
};
var envMiss = new Dictionary<string, string>(env17, StringComparer.OrdinalIgnoreCase)
    { ["USERPROFILE"] = Path.Combine(fx, "x17", "nouser") };
var scanMiss = new Scanner(new PathSafety(envMiss)).ScanRule(missRule);
Check("paths-missing-flag", scanMiss.NoTargetDirFound && scanMiss.Files.Count == 0);
var scanMissAlt = new Scanner(new PathSafety(envMiss), extraRoots: extras17).ScanRule(
    new CleanRule { Id = "t.qqimg", Tier = Tier.One, MinAgeHours = 48, Targets = imgRule.Targets });
Check("paths-missing-alt-saves", !scanMissAlt.NoTargetDirFound && scanMissAlt.Files.Any(f => f.Path.EndsWith("alt.jpg")));
Directory.CreateDirectory(Path.Combine(fx, "x17", "user", "Documents", "Tencent Files", "333", "Image", "Group"));
var scanEmptyDir = new Scanner(safety17).ScanRule(imgRule);
Check("paths-empty-dir-not-missing", !scanEmptyDir.NoTargetDirFound);

// ---- QQ 群拆三挡形状：图片/视频目标精确、文件三档 Special 无目标、旧 ID 退役 ----
var gImg = rules.First(r => r.Id == "qq.group.images");
var gVid = rules.First(r => r.Id == "qq.group.videos");
var gFil = rules.First(r => r.Id == "qq.group.files");
// （v0.3.18.0 改判：群图片并入 Image 根直属散图——目标增至三条，根直属
// 一条 FilesOnly 且钉 *.db 排除；总量断言移交第 25 节 qqwx-distribution）
Check("qqsplit-images-targets", gImg.Targets.Select(t => t.Sub).OrderBy(s => s).SequenceEqual(
    new[] { @"Tencent Files\*\Image\Group", @"Tencent Files\*\Image\Group2", @"Tencent Files\*\Image" }.OrderBy(s => s))
    && gImg.Targets.Single(t => t.Sub == @"Tencent Files\*\Image").Mode == TargetMode.FilesOnly
    && gImg.Targets.Single(t => t.Sub == @"Tencent Files\*\Image").ExcludeFilePattern == "*.db");
Check("qqsplit-videos-targets", gVid.Targets.Select(t => t.Sub).OrderBy(s => s).SequenceEqual(
    new[] { @"Tencent Files\*\Video\Group", @"Tencent Files\*\Video\Group2", @"Tencent Files\*\Video" }.OrderBy(s => s))
    && gVid.Targets.Single(t => t.Sub == @"Tencent Files\*\Video").Mode == TargetMode.FilesOnly
    && gVid.Targets.Single(t => t.Sub == @"Tencent Files\*\Video").ExcludeFilePattern == "*.db");
Check("qqsplit-files-report-shape", gFil.Tier == Tier.Three && gFil.Special == "qq-group-files-report"
    && gFil.Targets.Count == 0 && !gFil.DefaultChecked);
Check("qqsplit-old-id-gone", rules.All(r => r.Id != "qq.group"));

// ============ 24. v0.3.17.1：群视频补 Video 根直属＋替代根根族共享 ============
Console.WriteLine("[v0.3.17.1 VideoRoot/FamilyRoots]");
// ---- 根族划分：QQ 的 Tencent Files 锚一族（含无目标的群文件报告项），
// 微信不入族、反向也不入 ----
var famVid = ExtraRoots.FamilyOf("qq.group.videos", rules);
Check("family-qq-clan", new[] { "qq.cache", "qq.files", "qq.chat.images", "qq.chat.videos", "qq.thumbnails", "qq.group.images", "qq.group.videos", "qq.group.files", "qq.msgbackup", "qq.databases" }
    .All(id => famVid.Contains(id, StringComparer.OrdinalIgnoreCase)), string.Join(",", famVid));
var wechatId = rules.First(r => r.Id.Contains("wechat", StringComparison.OrdinalIgnoreCase)).Id;
Check("family-wechat-out", !famVid.Contains(wechatId, StringComparer.OrdinalIgnoreCase)
    && !ExtraRoots.FamilyOf(wechatId, rules).Contains("qq.group.videos", StringComparer.OrdinalIgnoreCase));
Check("family-files-joins", ExtraRoots.FamilyOf("qq.group.files", rules)
    .Contains("qq.group.videos", StringComparer.OrdinalIgnoreCase));

// ---- 真机结构夹具（用户 2026-12-08 实测形态）：账号夹 Image\Group 有图、
// Video 根直属平铺文件、Video\Group 另有一份、C2C 是私聊地盘、Video 根
// 混着黑名单文件。默认位置留空，只靠加到替代根命中 ----
var env171 = new Dictionary<string, string>(env17, StringComparer.OrdinalIgnoreCase)
    { ["USERPROFILE"] = Path.Combine(fx, "x171", "user") };
var safety171 = new PathSafety(env171);
var qqRoot171 = Path.Combine(fx, "x171", "qqroot");
XFile(qqRoot171, @"1234567890\Image\Group\pic.jpg", 11, 96);
XFile(qqRoot171, @"1234567890\Image\C2C\priv.jpg", 12, 96);
XFile(qqRoot171, @"1234567890\Video\a1b2c3.png", 21, 96);   // Video 根直属（hash 名平铺）
XFile(qqRoot171, @"1234567890\Video\Group\g.mp4", 22, 96);
XFile(qqRoot171, @"1234567890\Video\C2C\c.mp4", 23, 96);     // 私聊视频：群视频不许染指
XFile(qqRoot171, @"1234567890\Video\Login Data", 24, 96);    // 黑名单在新落点同样生效
var extras171 = new Dictionary<string, IReadOnlyList<string>>
{
    ["qq.group.images"] = new List<string> { qqRoot171 },
    ["qq.group.videos"] = new List<string> { qqRoot171 },
};
var scanImg171 = new Scanner(safety171, extraRoots: extras171).ScanRule(gImg);
Check("vidroot-images-hit", scanImg171.Files.Count == 1 && scanImg171.Files[0].Path.EndsWith("pic.jpg"),
    $"n={scanImg171.Files.Count}");
var scanVid171 = new Scanner(safety171, extraRoots: extras171).ScanRule(gVid);
Check("vidroot-videos-hit-nodup", scanVid171.Files.Count == 2
    && scanVid171.Files.Any(f => f.Path.EndsWith("a1b2c3.png"))
    && scanVid171.Files.Any(f => f.Path.EndsWith("g.mp4"))
    && scanVid171.Files.Sum(f => f.Size) == 43,
    $"n={scanVid171.Files.Count}");
Check("vidroot-c2c-untouched", !scanVid171.Files.Any(f => f.Path.EndsWith("c.mp4")));
Check("vidroot-blacklist", !scanVid171.Files.Any(f => f.Path.EndsWith("Login Data")) && scanVid171.Skips.Blacklisted >= 1);
// 年龄门槛在新落点同样生效：给群视频规则套 48 小时门槛，根下直属的新文件必须被挡
XFile(qqRoot171, @"1234567890\Video\young.png", 25, 1);
var gVidAged = new CleanRule
{
    Id = gVid.Id, Tier = gVid.Tier, MinAgeHours = 48,
    Targets = gVid.Targets, SkipIfProcessRunning = gVid.SkipIfProcessRunning,
};
var scanVidAged = new Scanner(safety171, extraRoots: extras171).ScanRule(gVidAged);
Check("vidroot-age-gate", !scanVidAged.Files.Any(f => f.Path.EndsWith("young.png")) && scanVidAged.Skips.TooYoung >= 1
    && scanVidAged.Files.Count == 2, $"n={scanVidAged.Files.Count}");
// 去重钉死：Tree(Video) 与 Tree(Video\Group) 交叠时，Group 里的文件只计一次
var dupRule = new CleanRule
{
    Id = "t.dup", Tier = Tier.Two, MinAgeHours = 0,
    Targets =
    {
        new RuleTarget { Root = @"%USERPROFILE%\Documents", Sub = @"Tencent Files\*\Video", Mode = TargetMode.Tree },
        new RuleTarget { Root = @"%USERPROFILE%\Documents", Sub = @"Tencent Files\*\Video\Group", Mode = TargetMode.Tree },
    }
};
var dupBase = Path.Combine(fx, "x171", "user", "Documents");
XFile(dupBase, @"Tencent Files\999\Video\Group\only.mp4", 31, 96);
XFile(dupBase, @"Tencent Files\999\Video\root.mp4", 32, 96);
var scanDup = new Scanner(safety171).ScanRule(dupRule);
Check("vidroot-dedup-overlap", scanDup.Files.Count == 2 && scanDup.Files.Sum(f => f.Size) == 63,
    $"n={scanDup.Files.Count}");

// ============ 25. v0.3.18.0：QQ/微信专项大改（用户真实结构夹具） ============
Console.WriteLine("[v0.3.18.0 QQWeChatRework]");
Check("qqwx-distribution", rules.Count == 271 // v0.3.21.0 改判：252 → 261、102/92/58 → 103/93/65（结构补齐增 9 条）；v0.3.26.0 改判：261 → 262、t3 65 → 66（wal 报告增 1 条，非专清族）；v0.3.28.0 改判：262 → 263、t3 66 → 67（时点还原报告增 1 条，非专清族）；v0.3.28.2 改判：263 → 265、t3 67 → 69（端侧 AI 模型报告增 2 条，非专清族）；v0.3.29.0 改判：265 → 271、103/93/69 → 103/97/71（规则八件，非专清族）
    && rules.Count(r => r.Tier == Tier.One) == 103
    && rules.Count(r => r.Tier == Tier.Two) == 97
    && rules.Count(r => r.Tier == Tier.Three) == 71,
    $"n={rules.Count}");
Check("qqwx-old-ids-gone", rules.All(r => r.Id != "qq.media" && r.Id != "wechat.media"));
var qFilesR = rules.First(r => r.Id == "qq.files");
var qBackR = rules.First(r => r.Id == "qq.msgbackup");
var qDbR = rules.First(r => r.Id == "qq.databases");
Check("qqwx-reports-shape", qFilesR.Tier == Tier.Three && qFilesR.Special == "qq-files-report" && qFilesR.Targets.Count == 0 && !qFilesR.DefaultChecked
    && qBackR.Tier == Tier.Three && qBackR.Special == "qq-msgbackup-report" && qBackR.Targets.Count == 0
    && qDbR.Tier == Tier.Three && qDbR.Special == "qq-databases-report" && qDbR.Targets.Count == 0
    && ExtraRoots.QqReportSpecials.Length == 9); // v0.3.21.0 改判：NT 四项＋经典语音五项同归 Tencent Files 锚族，4 → 9
// 新报告项与数据根同族：数据库总览反查也应看到整族（替代根互享的根）
Check("qqwx-family-from-report", ExtraRoots.FamilyOf("qq.databases", rules)
    .Contains("qq.group.videos", StringComparer.OrdinalIgnoreCase)
    && ExtraRoots.FamilyOf("qq.databases", rules).Contains("qq.files", StringComparer.OrdinalIgnoreCase));
// 账号归属纯函数：通配段取值、无通配为空、深度对不上为空
{
    var aRoot = Path.Combine("base", "Documents");
    var aDir = Path.Combine(aRoot, "Tencent Files", "111", "Image", "Group");
    Check("account-segment", Scanner.AccountSegment(aRoot, @"Tencent Files\*\Image\Group", aDir) == "111"
        && Scanner.AccountSegment(aRoot, @"Tencent Files\Cache", aDir) == ""
        && Scanner.AccountSegment(aRoot, @"Tencent Files\*\Image", aDir) == ""
        && Scanner.AccountSegment(aRoot, "", aDir) == "");
}
// ---- 真机结构夹具（用户 2026-12-08 实测形态，双账号）：Image 多子夹、
// Video 根平铺、账号根 *.db 在场、FileRecv/MsgBackup 在场。断言各新卡
// 命中不串界、账号归属正确、.db 零删除入口 ----
var env25 = new Dictionary<string, string>(env17, StringComparer.OrdinalIgnoreCase)
    { ["USERPROFILE"] = Path.Combine(fx, "x25", "user") };
var safety25 = new PathSafety(env25);
var docBase25 = Path.Combine(fx, "x25", "user", "Documents");
XFile(docBase25, @"Tencent Files\111\Image\Group\g1.jpg", 100, 96);
XFile(docBase25, @"Tencent Files\111\Image\Group2\g2.jpg", 90, 96);
XFile(docBase25, @"Tencent Files\111\Image\loose.jpg", 80, 96);          // 根直属散图 → 群图片
XFile(docBase25, @"Tencent Files\111\Image\stray.db", 999, 96);         // 根直属 .db 探针：必须被排除通配挡下
XFile(docBase25, @"Tencent Files\111\Image\C2C\p1.jpg", 70, 24 * 200);  // 私聊图（老，验三档过滤）
XFile(docBase25, @"Tencent Files\111\Image\Thumbnails\t1.jpg", 10, 96);
XFile(docBase25, @"Tencent Files\111\Image\PicFileThumbnails\t2.jpg", 9, 96);
XFile(docBase25, @"Tencent Files\111\Video\vroot.mp4", 60, 96);         // Video 根平铺 → 群视频
XFile(docBase25, @"Tencent Files\111\Video\strayv.db", 888, 96);        // Video 根 .db 探针
XFile(docBase25, @"Tencent Files\111\Video\Group\gv.mp4", 50, 96);
XFile(docBase25, @"Tencent Files\111\Video\C2C\cv.mp4", 40, 96);        // 私聊视频
XFile(docBase25, @"Tencent Files\111\FileRecv\doc.pdf", 30, 96);
XFile(docBase25, @"Tencent Files\111\MsgBackup\b1\bak.dat", 20, 96);
XFile(docBase25, @"Tencent Files\111\Msg3.0.db", 777, 96);              // 聊天数据库本体探针
XFile(docBase25, @"Tencent Files\111\Cache\c1.tmp", 5, 96);
XFile(docBase25, @"Tencent Files\222\Image\Group\bg.jpg", 55, 96);
XFile(docBase25, @"Tencent Files\222\Image\C2C\bp.jpg", 45, 1);         // 私聊图（新，三档过滤应留下）
XFile(docBase25, @"Tencent Files\222\Video\C2C\bv.mp4", 35, 96);
var scanner25 = new Scanner(safety25);
ItemScanResult Scan25(string id) => scanner25.ScanRule(rules.First(r => r.Id == id));
var sGImg = Scan25("qq.group.images");
Check("qqwx-group-images-hits", sGImg.Files.Count == 4
    && sGImg.Files.Sum(f => f.Size) == 325
    && sGImg.Files.Where(f => f.Account == "111").Sum(f => f.Size) == 270
    && sGImg.Files.Where(f => f.Account == "222").Sum(f => f.Size) == 55,
    $"n={sGImg.Files.Count} sum={sGImg.Files.Sum(f => f.Size)}");
Check("qqwx-group-images-no-stray", !sGImg.Files.Any(f => f.Path.EndsWith(".db"))
    && !sGImg.Files.Any(f => f.Path.Contains("C2C")) && !sGImg.Files.Any(f => f.Path.Contains("Thumbnails")));
var sCImg = Scan25("qq.chat.images");
Check("qqwx-chat-images-hits", sCImg.Files.Count == 2
    && sCImg.Files.Where(f => f.Account == "111").Sum(f => f.Size) == 70
    && sCImg.Files.Where(f => f.Account == "222").Sum(f => f.Size) == 45,
    $"n={sCImg.Files.Count}");
// 三档模式在私聊图上同口径：仅删 30 天前 → 只剩老图 p1.jpg
var age30CImg = ShaderCache.Filter(sCImg.Files, ShaderCache.Mode.Age30, null, DateTime.UtcNow);
Check("qqwx-chat-images-age30", age30CImg.Count == 1 && age30CImg[0].Path.EndsWith("p1.jpg"));
var sCVid = Scan25("qq.chat.videos");
Check("qqwx-chat-videos-hits", sCVid.Files.Count == 2
    && sCVid.Files.Where(f => f.Account == "111").Sum(f => f.Size) == 40
    && sCVid.Files.Where(f => f.Account == "222").Sum(f => f.Size) == 35,
    $"n={sCVid.Files.Count}");
var sGVid = Scan25("qq.group.videos");
Check("qqwx-group-videos-hits", sGVid.Files.Count == 2 && sGVid.Files.Sum(f => f.Size) == 110
    && !sGVid.Files.Any(f => f.Path.EndsWith(".db")) && !sGVid.Files.Any(f => f.Path.Contains("C2C")),
    $"n={sGVid.Files.Count}");
var sThumb = Scan25("qq.thumbnails");
Check("qqwx-thumbnails-hits", sThumb.Files.Count == 2 && sThumb.Files.Sum(f => f.Size) == 19
    && sThumb.Files.All(f => f.Account == "111"), $"n={sThumb.Files.Count}");
// .db 零删除入口（红线总验）：全部可清 QQ 规则扫一遍，任何 .db 不许出现
var allDeletable25 = new[] { "qq.cache", "qq.chat.images", "qq.chat.videos", "qq.thumbnails", "qq.group.images", "qq.group.videos" }
    .SelectMany(id => Scan25(id).Files).ToList();
Check("qqwx-db-never-deletable", allDeletable25.Count > 0 && !allDeletable25.Any(f => f.Path.EndsWith(".db", StringComparison.OrdinalIgnoreCase)),
    $"n={allDeletable25.Count}");
// 报告三兄弟经通用扫描器零命中（Special 跳过＝永不进 Files）
Check("qqwx-reports-scanner-empty", Scan25("qq.files").Files.Count == 0
    && Scan25("qq.msgbackup").Files.Count == 0 && Scan25("qq.databases").Files.Count == 0
    && Scan25("qq.group.files").Files.Count == 0);

// ============ 26. v0.3.19.0：QQ/微信专清独立成页（判族与分区名单） ============
// 切割的命门在引擎名单：IsFamily 决定首页扫不扫、专清页扫哪些（宿主
// ScanSetAsync 按它分流）；分区名单决定卡片落哪一区。名单错一条，
// 首页就漏切割或专清页凭空多/少一项——这里逐条钉死。
Console.WriteLine("[v0.3.19.0 ChatDataFamily]");
Check("chatfam-prefix", ChatDataFamily.IsFamily("qq.cache") && ChatDataFamily.IsFamily("wechat.radium")
    && ChatDataFamily.IsFamily("QQ.Cache"));
// 腾讯系其他产品不许误伤进族（它们留在首页照常清理）：企业微信/QQ音乐/
// QQ浏览器/QQ影音/电脑管家/WeGame/腾讯会议
Check("chatfam-no-collateral", new[] { "social.wxwork", "media.qqmusic", "browser.qq.cache",
        "media.tencentvideo.cache", "app.qqpcmgr.hotfix", "game.wegame.cache",
        "social.wemeet.logs", "social.wemeet.recordings.report" }
    .All(id => !ChatDataFamily.IsFamily(id)));
// 分区完整性：现行规则里每个族成员恰好落一个分区；名单无交叠、无虚指
var famIds26 = rules.Where(r => ChatDataFamily.IsFamily(r.Id)).Select(r => r.Id).ToList();
var parts26 = new[] { ChatDataFamily.QqCleanIds, ChatDataFamily.QqReportIds, ChatDataFamily.WechatCleanIds, ChatDataFamily.WechatReportIds };
Check("chatfam-partition-complete", famIds26.Count == 24
    && famIds26.All(id => parts26.Count(p => p.Contains(id, StringComparer.OrdinalIgnoreCase)) == 1)
    && parts26.SelectMany(p => p).All(id => rules.Any(r => r.Id == id))
    && ChatDataFamily.AllIds.Length == 24,
    $"fam={famIds26.Count}"); // v0.3.21.0 改判：族成员 15 → 24（QQ NT 7 项＋微信迁移/备份 2 项）
// 报告名单全是三档（只报告的身份不许漂移成可清）
Check("chatfam-reports-are-tier3", ChatDataFamily.QqReportIds.Concat(ChatDataFamily.WechatReportIds)
    .All(id => rules.First(r => r.Id == id).Tier == Tier.Three));
// 可清名单不许混三档（勾选清理的来源必须全是可清档）
Check("chatfam-clean-no-tier3", ChatDataFamily.QqCleanIds.Concat(ChatDataFamily.WechatCleanIds)
    .All(id => rules.First(r => r.Id == id).Tier != Tier.Three));

// ============ 27. v0.3.19.1：默认位置零替代根必命中（用户 13:03 追加核验） ============
// 口径：QQ/微信数据在默认位置（%USERPROFILE%\Documents 下，从没挪过盘）
// 的用户，专清页不加任何根也必须能扫——替代根只是叠加。引擎 ScanTarget
// 恒把默认目标对放第一位、替代根对随后追加；本节用显式空替代根字典的
// 扫描器＋现行真规则＋默认结构夹具把这条钉死（第 25 节 QQ 侧已隐含验
// 过，本节显式立名并补微信侧）。报告三兄弟的默认根在宿主 QqDataRoots
// 里同口径（默认 Documents\Tencent Files 居首），其形状已由第 25 节
// qqwx-reports-shape 与契约比对 45 的源码钉子共同把守。
Console.WriteLine("[v0.3.19.1 DefaultLocationZeroRoots]");
var emptyExtras27 = new Dictionary<string, IReadOnlyList<string>>();
var scanner27 = new Scanner(safety25, extraRoots: emptyExtras27);
ItemScanResult Scan27(string id) => scanner27.ScanRule(rules.First(r => r.Id == id));
// QQ 侧（复用第 25 节默认结构夹具，数值与第 25 节同源同值）
var dGImg = Scan27("qq.group.images");
Check("chatdef-zero-roots-qq-group-images", dGImg.Files.Count == 4 && dGImg.Files.Sum(f => f.Size) == 325
    && !dGImg.NoTargetDirFound, $"n={dGImg.Files.Count}");
var dCVid = Scan27("qq.chat.videos");
Check("chatdef-zero-roots-qq-chat-videos", dCVid.Files.Count == 2 && dCVid.Files.Sum(f => f.Size) == 75
    && !dCVid.NoTargetDirFound, $"n={dCVid.Files.Count}");
// 微信侧默认结构夹具（一代 WeChat Files＋二代 xwechat_files 并存）
var prof27 = Path.Combine(fx, "x25", "user");
XFile(prof27, @"Documents\WeChat Files\wxid_a\FileStorage\Image\wi.jpg", 100, 96);
XFile(prof27, @"Documents\WeChat Files\wxid_a\FileStorage\Video\wv.mp4", 200, 96);
XFile(prof27, @"Documents\WeChat Files\wxid_a\FileStorage\Cache\wc.tmp", 50, 96);
XFile(prof27, @"Documents\WeChat Files\wxid_a\FileStorage\File\wf.pdf", 70, 96);
XFile(prof27, @"xwechat_files\wxid_a\msg\attach\wa.jpg", 30, 96);
XFile(prof27, @"xwechat_files\wxid_a\msg\video\wv2.mp4", 40, 96);
XFile(prof27, @"xwechat_files\wxid_a\cache\xc.tmp", 60, 96);
var dWImg = Scan27("wechat.chat.images");
Check("chatdef-zero-roots-wechat-images", dWImg.Files.Count == 2 && dWImg.Files.Sum(f => f.Size) == 130
    && dWImg.Files.All(f => f.Account == "wxid_a") && !dWImg.NoTargetDirFound, $"n={dWImg.Files.Count}");
var dWVid = Scan27("wechat.chat.videos");
Check("chatdef-zero-roots-wechat-videos", dWVid.Files.Count == 2 && dWVid.Files.Sum(f => f.Size) == 240
    && !dWVid.NoTargetDirFound, $"n={dWVid.Files.Count}");
var dWCache = Scan27("wechat.cache");
Check("chatdef-zero-roots-wechat-cache", dWCache.Files.Count == 2 && dWCache.Files.Sum(f => f.Size) == 110
    && !dWCache.NoTargetDirFound, $"n={dWCache.Files.Count}");
var dWFiles = Scan27("wechat.files");
Check("chatdef-zero-roots-wechat-files", dWFiles.Files.Count == 1 && dWFiles.Files.Sum(f => f.Size) == 70
    && !dWFiles.NoTargetDirFound, $"n={dWFiles.Files.Count}");

// ============ 28. v0.3.19.1：扫描进度 tick 契约（百分比口径的引擎底座） ============
// 百分比＝扫描单元（目标）完成度：tick 报（已完成目标数, 目标总数,
// 已发现文件数），宿主 ScanUnitProgress 据此折算。钉三件：①每完成一个
// 目标必报且终值 done==total；②文件数单调不减；③单个大目标内部每
// 4096 个文件补报一次（80 万文件量级下百分比不能冻在一个目标上）。
Console.WriteLine("[v0.3.19.1 ScanTick]");
var ticks28 = new List<(int Done, int Total, long Found)>();
var scanner28 = new Scanner(safety25, tick: (d, t, f) => ticks28.Add((d, t, f)));
var tickRule28 = rules.First(r => r.Id == "qq.group.images");
var tickRes28 = scanner28.ScanRule(tickRule28);
Check("tick-per-target", ticks28.Count >= tickRule28.Targets.Count
    && ticks28[^1].Done == tickRule28.Targets.Count && ticks28[^1].Total == tickRule28.Targets.Count
    && tickRes28.Files.Count == 4, $"ticks={ticks28.Count}");
Check("tick-files-monotonic", ticks28.Zip(ticks28.Skip(1), (a, b) => b.Found >= a.Found).All(x => x)
    && ticks28[^1].Found == 4, $"last={ticks28[^1].Found}");
// 大目标内部补报：单目标 4500 个文件 → 至少一条 4096 整数倍的途中 tick
var bigBase28 = Path.Combine(fx, "x28", "user");
for (int i = 0; i < 4500; i++) XFile(bigBase28, $@"bigtree\f{i}.bin", 1, 96);
var env28 = new Dictionary<string, string>(env17, StringComparer.OrdinalIgnoreCase)
    { ["USERPROFILE"] = bigBase28 };
var ticksBig = new List<(int Done, int Total, long Found)>();
var bigRule28 = new CleanRule
{
    Id = "t.bigtree", Tier = Tier.One, MinAgeHours = 0,
    Targets = { new RuleTarget { Root = "%USERPROFILE%", Sub = "bigtree", Mode = TargetMode.Tree } }
};
var bigRes28 = new Scanner(new PathSafety(env28), tick: (d, t, f) => ticksBig.Add((d, t, f))).ScanRule(bigRule28);
Check("tick-mid-target", bigRes28.Files.Count == 4500
    && ticksBig.Any(t => t.Done == 0 && t.Found == 4096)
    && ticksBig[^1].Done == 1 && ticksBig[^1].Total == 1 && ticksBig[^1].Found == 4500,
    $"ticks={ticksBig.Count}");

// ============ 29. v0.3.21.0 结构补齐：微信多层展开＋QQ NT 落点 ============
// 微信零命中的根因（用户真机 2026-12-08）：加的根（如 D:\WeChat Files）与真实
// 落点隔着 xwechat_files\<账号> 或 WeChat Files\<账号> 一层，旧展开
// （余段直拼）拼不上。本节以用户真机结构建夹具：外层根 / 层 / 账号夹
// 三种加法都必须命中，账号名取真实账号夹名；默认位置零加根不回归。
// QQ NT 夹具按公开实测调研（四源互证）：nt_qq 长在经典账号夹内，
// nt_data 按月分夹；nt_db 的 *.db 零删除入口（规则本身三档零目标）。
Console.WriteLine("[v0.3.21.0 StructureCompletion]");

// ---- 新规则形状与归属 ----
var ntImg = rules.First(r => r.Id == "qq.nt.images");
var ntVid = rules.First(r => r.Id == "qq.nt.videos");
Check("nt-clean-shape", ntImg.Tier == Tier.One && ntImg.DefaultChecked && string.IsNullOrEmpty(ntImg.Special)
    && ntImg.Targets.Count == 1 && ntImg.Targets[0].Sub == @"Tencent Files\*\nt_qq\nt_data\Pic"
    && ntVid.Tier == Tier.Two && !ntVid.DefaultChecked && string.IsNullOrEmpty(ntVid.Special)
    && ntVid.Targets.Count == 1 && ntVid.Targets[0].Sub == @"Tencent Files\*\nt_qq\nt_data\Video"
    && ShaderCache.IsShaderRule("qq.nt.images") && ShaderCache.IsShaderRule("qq.nt.videos"));
Check("nt-report-shape", new[] { "qq.nt.files", "qq.nt.voices", "qq.nt.emoji", "qq.nt.databases", "qq.audio" }
        .All(id => { var r = rules.First(x => x.Id == id); return r.Tier == Tier.Three && r.Special != null && r.Targets.Count == 0; })
    && ExtraRoots.QqReportSpecials.Length == 9
    && new[] { "qq-nt-files-report", "qq-nt-voices-report", "qq-nt-emoji-report", "qq-nt-databases-report", "qq-audio-report" }
        .All(s => ExtraRoots.QqReportSpecials.Contains(s))
    && ChatDataFamily.QqReportIds.Contains("qq.nt.databases") && ChatDataFamily.QqReportIds.Contains("qq.audio")
    && ChatDataFamily.QqCleanIds.Contains("qq.nt.images") && ChatDataFamily.QqCleanIds.Contains("qq.nt.videos"));
Check("wx-report-shape", new[] { "wechat.migrate", "wechat.backup" }
        .All(id => { var r = rules.First(x => x.Id == id); return r.Tier == Tier.Three && r.Special != null && r.Targets.Count == 0; })
    && ExtraRoots.WechatReportSpecials.Length == 2
    && ExtraRoots.WechatReportSpecials.Contains("wechat-migrate-report")
    && ExtraRoots.WechatReportSpecials.Contains("wechat-backup-report")
    && ChatDataFamily.WechatReportIds.Contains("wechat.migrate") && ChatDataFamily.WechatReportIds.Contains("wechat.backup")
    && ExtraRoots.FamilyOf("wechat.migrate", rules).Contains("wechat.chat.images")
    && ExtraRoots.FamilyOf("wechat.backup", rules).Contains("wechat.files"));
// NT 数据库零删除入口的引擎面：三档＋零目标（Cleaner 不可能拿到文件）
Check("nt-db-no-delete-entry", rules.First(r => r.Id == "qq.nt.databases").Targets.Count == 0
    && !ChatDataFamily.QqCleanIds.Contains("qq.nt.databases"));

// ---- 展开候选纯函数 ----
// 真实语义（ExtraRoots.ExpansionSubs）：[余段, 完整 Sub, 余段去掉打头
// 通配段（AccountSelf=true，账号夹本身加法）]，去重后成列。
var wxImgT = rules.First(r => r.Id == "wechat.chat.images").Targets.First(t => t.Sub.Contains("xwechat_files"));
var wxCands = ExtraRoots.ExpansionSubs(wxImgT);
Check("expand-candidates-xwechat", wxCands.Count == 3
    && wxCands[0].Sub == @"*\msg\attach" && !wxCands[0].AccountSelf
    && wxCands[1].Sub == @"xwechat_files\*\msg\attach" && !wxCands[1].AccountSelf
    && wxCands[2].Sub == @"msg\attach" && wxCands[2].AccountSelf,
    string.Join(";", wxCands.Select(c => c.Sub)));
var qqGrpT = rules.First(r => r.Id == "qq.group.images").Targets[0];
var qqCands = ExtraRoots.ExpansionSubs(qqGrpT);
Check("expand-candidates-qq", qqCands.Count == 3
    && qqCands[0].Sub == @"*\Image\Group" && !qqCands[0].AccountSelf
    && qqCands[1].Sub == @"Tencent Files\*\Image\Group" && !qqCands[1].AccountSelf
    && qqCands[2].Sub == @"Image\Group" && qqCands[2].AccountSelf,
    string.Join(";", qqCands.Select(c => c.Sub)));

// ---- 微信双代结构夹具（照用户真机报告建） ----
var wxProfile29 = Path.Combine(fx, "x29", "profile");
var wxOuter = Path.Combine(fx, "x29", "WxRoot");            // 外层根（用户实际加法）
var wxLayer = Path.Combine(wxOuter, "xwechat_files");     // 层
var wxAcct = Path.Combine(wxLayer, "wxid_test_9f3a");     // 账号夹
XFile(wxAcct, @"msg\attach\2026-11\pic.jpg", 100, 96);
XFile(wxAcct, @"msg\video\2026-11\clip.mp4", 200, 96);
XFile(wxAcct, @"msg\file\2026-11\doc.pdf", 300, 96);
XFile(wxAcct, @"msg\migrate\File\2026-10\mig.bin", 400, 96);
XFile(wxOuter, @"xwechat_files\Backup\wxid_test_9f3a\files\1\bak.bin", 500, 96);
var wxOldAcct = Path.Combine(wxOuter, "WeChat Files", "wxid_old_88");
XFile(wxOldAcct, @"FileStorage\Image\2026-11\old.jpg", 150, 96);
XFile(wxOldAcct, @"FileStorage\File\2026-11\old.pdf", 250, 96);
// 默认位置（零加根）：%USERPROFILE%\xwechat_files\<账号>\msg\attach
XFile(wxProfile29, @"xwechat_files\wxid_home_1\msg\attach\2026-12\home.jpg", 60, 96);

var safetyWx29 = new PathSafety(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    ["USERPROFILE"] = wxProfile29,
    ["TEMP"] = Path.Combine(fx, "x29", "temp"),
    ["LocalAppData"] = Path.Combine(fx, "x29", "local"),
    ["SystemRoot"] = Path.Combine(fx, "x29", "win"),
});
CleanRule WxRule29(string id)
{
    var src = rules.First(r => r.Id == id);
    return new CleanRule { Id = src.Id, Tier = src.Tier, MinAgeHours = src.MinAgeHours, Targets = src.Targets.ToList() };
}
// 带根扫描专用 env：默认位置指向空目录——扫描对恒含默认一对，不隔离
// 的话默认位置的夹具文件会漏进带根扫描的结果里，计数就串了。
var safetyWxEmpty29 = new PathSafety(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    ["USERPROFILE"] = Path.Combine(fx, "x29", "emptyprofile"),
    ["TEMP"] = Path.Combine(fx, "x29", "temp"),
    ["LocalAppData"] = Path.Combine(fx, "x29", "local"),
    ["SystemRoot"] = Path.Combine(fx, "x29", "win"),
});
ItemScanResult WxScan29(string id, params string[] roots)
{
    // 替代根走 Scanner 构造器的 extraRoots 字典（按规则 id 挂），与宿主同口径
    var sc = roots.Length > 0
        ? new Scanner(safetyWxEmpty29, extraRoots: new Dictionary<string, IReadOnlyList<string>> { [id] = roots })
        : new Scanner(safetyWx29);
    return sc.ScanRule(WxRule29(id));
}

// 外层根加法：新代 attach/video/接收文件与老代图片/接收文件都命中
// （chat.images 一条规则两代目标同扫：100 新代＋150 老代）
var wxOuterScan = WxScan29("wechat.chat.images", wxOuter);
Check("wx-outer-images-hit", wxOuterScan.Files.Count == 2 && wxOuterScan.TotalSize == 250
    && wxOuterScan.Files.Any(f => f.Size == 100 && f.Account == "wxid_test_9f3a")
    && wxOuterScan.Files.Any(f => f.Size == 150 && f.Account == "wxid_old_88"),
    $"n={wxOuterScan.Files.Count} b={wxOuterScan.TotalSize}");
var wxOuterVideo = WxScan29("wechat.chat.videos", wxOuter);
Check("wx-outer-videos-hit", wxOuterVideo.Files.Count == 1 && wxOuterVideo.TotalSize == 200, $"n={wxOuterVideo.Files.Count}");
var wxOuterFiles = WxScan29("wechat.files", wxOuter);
Check("wx-outer-files-hit-both-gens", wxOuterFiles.Files.Count == 2 && wxOuterFiles.TotalSize == 550
    && wxOuterFiles.Files.Any(f => f.Account == "wxid_test_9f3a") && wxOuterFiles.Files.Any(f => f.Account == "wxid_old_88"),
    $"n={wxOuterFiles.Files.Count} b={wxOuterFiles.TotalSize}");
// 层加法与账号夹加法同样命中，账号名恒为真实账号夹名
var wxLayerScan = WxScan29("wechat.chat.images", wxLayer);
Check("wx-layer-images-hit", wxLayerScan.Files.Count == 1 && wxLayerScan.Files[0].Account == "wxid_test_9f3a", $"n={wxLayerScan.Files.Count}");
var wxAcctScan = WxScan29("wechat.chat.images", wxAcct);
Check("wx-account-images-hit", wxAcctScan.Files.Count == 1 && wxAcctScan.Files[0].Account == "wxid_test_9f3a", $"n={wxAcctScan.Files.Count}");
// 经典目标在账号夹加法下同样命中（FileStorage 落点）
var wxAcctOld = WxScan29("wechat.files", wxOldAcct);
Check("wx-account-old-files-hit", wxAcctOld.Files.Count == 1 && wxAcctOld.TotalSize == 250
    && wxAcctOld.Files[0].Account == "wxid_old_88", $"n={wxAcctOld.Files.Count}");
// 默认位置零加根不回归
var wxDefScan = WxScan29("wechat.chat.images");
Check("wx-default-noroot-hit", wxDefScan.Files.Count == 1 && wxDefScan.TotalSize == 60
    && wxDefScan.Files[0].Account == "wxid_home_1", $"n={wxDefScan.Files.Count}");

// ---- QQ NT 结构夹具（经典账号夹内 nt_qq） ----
var qqDocs29 = Path.Combine(fx, "x29", "qqdocs");
var qqAcct29 = Path.Combine(qqDocs29, "Tencent Files", "555666");
XFile(qqAcct29, @"nt_qq\nt_data\Pic\2026-11\Ori\a.jpg", 1000, 96);
XFile(qqAcct29, @"nt_qq\nt_data\Pic\2026-11\Thumb\b.jpg", 500, 96);
XFile(qqAcct29, @"nt_qq\nt_data\Video\2026-11\cover.jpg", 300, 96);
XFile(qqAcct29, @"nt_qq\nt_db\nt_msg.db", 9999, 96);   // 数据库本体：任何可清规则都不许碰到
XFile(qqAcct29, @"Audio\voice.amr", 700, 96);          // 经典语音：仅报告，不许进可清集
var safetyQq29 = new PathSafety(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    ["USERPROFILE"] = Path.Combine(fx, "x29", "qqprofile"),
    ["TEMP"] = Path.Combine(fx, "x29", "temp"),
    ["LocalAppData"] = Path.Combine(fx, "x29", "local"),
    ["SystemRoot"] = Path.Combine(fx, "x29", "win"),
});
var scannerQq29 = new Scanner(safetyQq29);
RuleTarget CopyT29(RuleTarget t, string root) => new()
{
    Root = root, Sub = t.Sub, Mode = t.Mode, FilePattern = t.FilePattern,
    ExcludeFilePattern = t.ExcludeFilePattern, MinAgeHours = t.MinAgeHours,
    KeepNewest = t.KeepNewest, KeepNewestDirs = t.KeepNewestDirs,
};
ItemScanResult QqScan29(string id)
{
    var src = rules.First(r => r.Id == id);
    // 目标深拷贝后改根：不许动加载器共享的规则对象（后面的全覆盖
    // fixture 还要用原规则）；根改到夹具文档根（绝对路径直通 Expand）
    var clone = new CleanRule
    {
        Id = src.Id, Tier = src.Tier, MinAgeHours = src.MinAgeHours,
        Targets = src.Targets.Select(t => CopyT29(t, qqDocs29)).ToList(),
    };
    return scannerQq29.ScanRule(clone);
}
var ntImgScan = QqScan29("qq.nt.images");
Check("nt-images-hit", ntImgScan.Files.Count == 2 && ntImgScan.TotalSize == 1500
    && ntImgScan.Files.All(f => f.Account == "555666"), $"n={ntImgScan.Files.Count} b={ntImgScan.TotalSize}");
var ntVidScan = QqScan29("qq.nt.videos");
Check("nt-videos-hit", ntVidScan.Files.Count == 1 && ntVidScan.TotalSize == 300
    && !ntVidScan.Files.Any(f => f.Path.EndsWith(".db")), $"n={ntVidScan.Files.Count}");
// 全可清规则横扫：nt_db 的 .db 与 Audio 语音永不出现在任何可清集里
var ntSweepClean = ChatDataFamily.QqCleanIds.Concat(ChatDataFamily.WechatCleanIds)
    .Select(id => rules.First(r => r.Id == id))
    .Where(r => string.IsNullOrEmpty(r.Special))
    .SelectMany(r =>
    {
        var clone = new CleanRule
        {
            Id = r.Id, Tier = r.Tier, MinAgeHours = r.MinAgeHours,
            Targets = r.Targets.Select(t => CopyT29(t, qqDocs29)).ToList(),
        };
        return scannerQq29.ScanRule(clone).Files;
    }).ToList();
Check("nt-db-voice-never-cleanable", ntSweepClean.All(f => !f.Path.EndsWith(".db") && !f.Path.EndsWith(".amr")),
    $"hits={ntSweepClean.Count(f => f.Path.EndsWith(".db") || f.Path.EndsWith(".amr"))}");

// ============ 10. 规则全覆盖 fixture（2026-12-07 验证基建） ============
// 217 条规则逐条造夹具（每条规则独立夹具根，互不串扰）：正例一遍——够老
// 的文件必命中，Tree 下钻、FilesOnly 不下钻、ChildDirs 整目录命中、
// KeepNewest/KeepNewestDirs 保留份数按语义验；反例一遍——太新、黑名单
// 文件名（Login Data）、office6\backup 与 OfflineCache 名字陷阱、符号
// 链接逃逸、通配不匹配，整条规则必须零文件命中。Special 规则扫描器按
// 设计跳过（宿主 switch 分发到专用处理器），这里只断言跳过成立。
Console.WriteLine("[RuleCoverageFixture]");
var rfx = Path.Combine(Path.GetTempPath(), "cleaner-rules-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(rfx);
Dictionary<string, string> RuleEnv(string baseDir) => new(StringComparer.OrdinalIgnoreCase)
{
    ["TEMP"] = Path.Combine(baseDir, "temp"),
    ["LocalAppData"] = Path.Combine(baseDir, "local"),
    ["AppData"] = Path.Combine(baseDir, "roaming"),
    ["SystemRoot"] = Path.Combine(baseDir, "win"),
    ["SystemDrive"] = Path.Combine(baseDir, "sysdrive"),
    ["ProgramData"] = Path.Combine(baseDir, "programdata"),
    ["ProgramFiles"] = Path.Combine(baseDir, "pf"),
    ["ProgramFiles(x86)"] = Path.Combine(baseDir, "pfx86"),
    ["USERPROFILE"] = Path.Combine(baseDir, "user"),
    ["Steam"] = Path.Combine(baseDir, "steam"),
};
string SampleName(string pattern) => string.IsNullOrEmpty(pattern) ? "payload.bin" : pattern.Replace("*", "sample").Replace("?", "x");
string FixtureDir(PathSafety safety, RuleTarget t)
{
    var dir = safety.Expand(t.Root)!;
    if (!string.IsNullOrWhiteSpace(t.Sub))
        foreach (var seg in t.Sub.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            dir = Path.Combine(dir, seg.Replace("*", "SampleSeg").Replace("?", "x"));
    return dir;
}
string MakeRFile(string dir, string name, double ageHours)
{
    Directory.CreateDirectory(dir);
    var p = Path.Combine(dir, name);
    File.WriteAllBytes(p, new byte[16]);
    File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddHours(-ageHours));
    return p;
}
static string NormKey(string p) => PathSafety.Normalize(p);

int fixtureCovered = 0;
foreach (var rule in rules)
{
    fixtureCovered++;
    var problems = new List<string>();
    var tag = rule.Id.Replace('.', '_');
    if (!string.IsNullOrEmpty(rule.Special))
    {
        var sr = new Scanner(new PathSafety(RuleEnv(Path.Combine(rfx, tag)))).ScanRule(rule);
        if (sr.Files.Count != 0 || sr.HitDirs.Count != 0) problems.Add("Special 规则未被扫描器跳过");
        Check($"fixture-{rule.Id}", problems.Count == 0, string.Join("; ", problems));
        continue;
    }
    // ---- 正例 ----
    var safety1 = new PathSafety(RuleEnv(Path.Combine(rfx, tag)));
    var rscan1 = new Scanner(safety1);
    var expectFiles = new List<string>();
    var expectDirs = new List<string>();
    var keptFiles = new List<string>();
    var keptDirs = new List<string>();
    foreach (var t in rule.Targets)
    {
        var dir = FixtureDir(safety1, t);
        var effAge = t.MinAgeHours ?? rule.MinAgeHours;
        var oldAge = effAge + 96;
        if (t.Mode == TargetMode.ChildDirs)
        {
            int childCount = t.KeepNewestDirs + 2;
            for (int i = 0; i < childCount; i++)
            {
                var child = Path.Combine(dir, $"child{i}");
                MakeRFile(child, SampleName(t.FilePattern), oldAge);
                Directory.SetLastWriteTimeUtc(child, DateTime.UtcNow.AddHours(-((childCount - i) * 10 + effAge)));
                if (i < childCount - t.KeepNewestDirs) expectDirs.Add(child); else keptDirs.Add(child);
            }
        }
        else if (t.KeepNewest > 0)
        {
            int n = t.KeepNewest + 2;
            for (int i = 0; i < n; i++)
            {
                // 份数变体名必须互不相同且仍匹配 FilePattern：* 采样段换编号、
                // ? 采样位换数字、无通配的固定名在扩展名前插编号
                var baseName = SampleName(t.FilePattern);
                string varName;
                if (baseName.Contains("sample")) varName = baseName.Replace("sample", $"sample{i}");
                else if (baseName.Contains('x'))
                {
                    var idx = baseName.LastIndexOf('x');
                    varName = baseName[..idx] + i + baseName[(idx + 1)..];
                }
                else
                {
                    var dot = baseName.LastIndexOf('.');
                    varName = dot > 0 ? baseName[..dot] + i + baseName[dot..] : baseName + i;
                }
                var p = MakeRFile(dir, varName, oldAge + (n - i) * 10);
                if (i < n - t.KeepNewest) expectFiles.Add(p); else keptFiles.Add(p);
            }
        }
        else
        {
            expectFiles.Add(MakeRFile(dir, SampleName(t.FilePattern), oldAge));
            if (t.Mode == TargetMode.Tree)
                expectFiles.Add(MakeRFile(Path.Combine(dir, "nested", "deep"), SampleName(t.FilePattern), oldAge));
        }
    }
    var pos = rscan1.ScanRule(rule);
    var hitSet = new HashSet<string>(pos.Files.Select(f => NormKey(f.Path)), StringComparer.OrdinalIgnoreCase);
    var hitDirSet = new HashSet<string>(pos.HitDirs.Select(NormKey), StringComparer.OrdinalIgnoreCase);
    foreach (var p in expectFiles) if (!hitSet.Contains(NormKey(p))) problems.Add($"正例未命中 {p}");
    foreach (var d in expectDirs) if (!hitDirSet.Contains(NormKey(d))) problems.Add($"正例子目录未命中 {d}");
    foreach (var p in keptFiles) if (hitSet.Contains(NormKey(p))) problems.Add($"保留文件被命中 {p}");
    foreach (var d in keptDirs) if (hitDirSet.Contains(NormKey(d))) problems.Add($"保留子目录被命中 {d}");
    // ---- 反例（独立根，整条规则零文件命中） ----
    var safety2 = new PathSafety(RuleEnv(Path.Combine(rfx, tag + "-neg")));
    var rscan2 = new Scanner(safety2);
    foreach (var t in rule.Targets)
    {
        var dir = FixtureDir(safety2, t);
        var effAge = t.MinAgeHours ?? rule.MinAgeHours;
        var oldAge = effAge + 96;
        var host = t.Mode == TargetMode.ChildDirs ? Path.Combine(dir, "negchild") : dir;
        if (effAge > 0) MakeRFile(host, SampleName(t.FilePattern).Replace("sample", "young"), effAge / 2);
        MakeRFile(host, "Login Data", oldAge);
        if (!string.IsNullOrEmpty(t.FilePattern) && t.Mode != TargetMode.ChildDirs)
            MakeRFile(dir, "zzzqqq.bin", oldAge);
        if (t.Mode == TargetMode.Tree)
        {
            MakeRFile(Path.Combine(dir, "office6", "backup"), "trap.bin", oldAge);
            MakeRFile(Path.Combine(dir, "OfflineCache"), "trap.bin", oldAge);
            var outside = Path.Combine(rfx, tag + "-outside");
            MakeRFile(outside, "secret.bin", oldAge);
            try { Directory.CreateDirectory(dir); File.CreateSymbolicLink(Path.Combine(dir, "linkdir"), outside); } catch { }
        }
        if (t.Mode == TargetMode.FilesOnly)
            MakeRFile(Path.Combine(dir, "subonly"), SampleName(t.FilePattern), oldAge);
    }
    var neg = rscan2.ScanRule(rule);
    if (neg.Files.Count != 0)
        problems.Add($"反例漏网 {neg.Files.Count} 个：{string.Join(",", neg.Files.Take(3).Select(f => f.Path))}");
    if (!rule.Targets.Any(t => t.Mode == TargetMode.ChildDirs) && neg.HitDirs.Count != 0)
        problems.Add($"反例子目录漏网 {neg.HitDirs.Count} 个");
    var detail = string.Join("; ", problems);
    Check($"fixture-{rule.Id}", problems.Count == 0, detail.Length > 400 ? detail[..400] : detail);
}
Check("fixture-coverage-count", fixtureCovered == rules.Count, $"covered={fixtureCovered} rules={rules.Count}");
try { Directory.Delete(rfx, true); } catch { }

// ============ v0.3.23.0 审计修复回归（A4/A5/A6/A7/A8/B1/B2/B13） ============
Console.WriteLine("[v0.3.23.0 audit fixes]");

// A4a：IsReparse 异常 fail-closed——属性读不到（不存在/无权限）按链接处理
Check("a4-isreparse-missing-failclosed", Scanner.IsReparse(Path.Combine(fx, "no-such-path-xyz-123")));
Check("a4-isreparse-normal-false", !Scanner.IsReparse(fx));

// A4b：分析根黑名单闸——黑名单根直接拒收（返回空），正常根照常遍历
Check("a4-walk-blacklist-root", DirectoryWalker.Walk(@"C:\Windows").Count == 0);
var a4Skipped = 0;
var a4Root = Path.Combine(fx, "a4tree");
MakeFile("a4tree/real/f.bin", 10, 1);
try { Directory.CreateSymbolicLink(Path.Combine(a4Root, "linkdir"), Path.Combine(a4Root, "real")); } catch { }
var a4Walked = DirectoryWalker.Walk(a4Root, onSkipped: _ => a4Skipped++);
Check("a4-walk-normal-root", a4Walked.Any(e => e.FullPath.EndsWith("f.bin")), $"walked={a4Walked.Count}");

// B13：Walk 跳过计数回传——链接子目录被跳过且计入 onSkipped（平台不支持建链时只验不回归）
if (Directory.Exists(Path.Combine(a4Root, "linkdir")) && File.Exists(Path.Combine(a4Root, "linkdir", "f.bin")))
    Check("b13-walk-skipped-counted", a4Skipped >= 1 && a4Walked.Count(e => e.FullPath.Contains("linkdir")) == 0,
        $"skipped={a4Skipped} walked={a4Walked.Count}");

// A5：8.3 短名——签名是「~＋数字」；真长名里的 ~ 不触发；触发后展开失败 fail-closed
Check("a5-longname-tilde-untouched",
    PathSafety.ExpandShortName(@"C:\$Windows.~BT\payload.bin") == PathSafety.Normalize(@"C:\$Windows.~BT\payload.bin"));
var a5Short = PathSafety.ExpandShortName(@"C:\PROGRA~1\x.bin");
Check("a5-shortname-expansion", OperatingSystem.IsWindows() ? a5Short != null : a5Short == null, $"got={a5Short ?? "<null>"}");
if (!OperatingSystem.IsWindows())
    Check("a5-blacklist-shortname-failclosed", PathSafety.IsBlacklisted(@"C:\PROGRA~1\x.bin", out _));

// A6：外置 rules.json 合法域（假环境注入，与生产同码）
var envA6 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    ["USERPROFILE"] = @"C:\Users\tester",
    ["SystemRoot"] = @"C:\Windows",
    ["ProgramFiles"] = @"C:\Program Files",
    ["ProgramFiles(x86)"] = @"C:\Program Files (x86)",
    ["ProgramData"] = @"C:\ProgramData",
    ["LocalAppData"] = @"C:\Users\tester\AppData\Local",
    ["AppData"] = @"C:\Users\tester\AppData\Roaming",
    ["TEMP"] = @"C:\Users\tester\AppData\Local\Temp",
    ["SystemDrive"] = "C:",
    ["Steam"] = @"D:\Steam",
};
var safetyA6 = new PathSafety(envA6);
CleanRule A6Rule(string id, string root, string sub = "", string special = "") => RuleLoader.Parse(
    $"[{{\"Id\":\"{id}\",\"Name\":\"n\",\"Tier\":1,\"Special\":\"{special}\",\"Targets\":[{{\"Root\":\"{root.Replace("\\", "\\\\")}\",\"Sub\":\"{sub.Replace("\\", "\\\\")}\",\"Mode\":\"Tree\"}}]}}]")[0];
bool A6Kept(CleanRule r) => RuleLoader.FilterExternal(new List<CleanRule> { r }, safetyA6, out _).Count == 1;
Check("a6-legit-cache-path", A6Kept(A6Rule("ok1", @"%LocalAppData%\Google\Chrome\User Data", "Cache")));
Check("a6-legit-temp-root", A6Kept(A6Rule("ok2", "%TEMP%"))); // 与内置 temp.user 同口径：TEMP 本身可
Check("a6-legit-below-shell-folder", A6Kept(A6Rule("ok3", "%USERPROFILE%", @"Documents\SomeApp\Cache")));
Check("a6-legit-systemroot-sub", A6Kept(A6Rule("ok4", "%SystemRoot%", "Temp")));
Check("a6-legit-known-special", A6Kept(A6Rule("ok5", @"%LocalAppData%\X", "", "big-logs")));
Check("a6-reject-profile-root", !A6Kept(A6Rule("bad1", "%USERPROFILE%")));
Check("a6-reject-shell-folder", !A6Kept(A6Rule("bad2", "%USERPROFILE%", "Documents")));
Check("a6-reject-drive-root", !A6Kept(A6Rule("bad3", @"C:\")));
Check("a6-reject-systemdrive-root", !A6Kept(A6Rule("bad4", "%SystemDrive%")));
Check("a6-reject-systemroot-itself", !A6Kept(A6Rule("bad5", "%SystemRoot%")));
Check("a6-reject-localappdata-itself", !A6Kept(A6Rule("bad6", "%LocalAppData%")));
Check("a6-reject-unknown-var", !A6Kept(A6Rule("bad7", @"%OneDrive%\x")));
Check("a6-reject-relative-root", !A6Kept(A6Rule("bad8", @"foo\bar")));
Check("a6-reject-unknown-special", !A6Kept(A6Rule("bad9", @"%LocalAppData%\X", "", "evil-special")));
var a6Many = RuleLoader.Parse("[{\"Id\":\"many\",\"Name\":\"n\",\"Tier\":1,\"Targets\":[" +
    string.Join(",", Enumerable.Range(0, 65).Select(i => $"{{\"Root\":\"%LocalAppData%\\\\X{i}\",\"Mode\":\"Tree\"}}")) + "]}]")[0];
Check("a6-reject-too-many-targets", !A6Kept(a6Many));
var a6KeptList = RuleLoader.FilterExternal(
    new List<CleanRule> { A6Rule("keep-me", @"%LocalAppData%\X"), A6Rule("drop-me", "%USERPROFILE%") },
    safetyA6, out var a6Rejected);
Check("a6-filter-keeps-good-drops-bad", a6KeptList.Count == 1 && a6KeptList[0].Id == "keep-me"
    && a6Rejected.Count == 1 && a6Rejected[0].Contains("drop-me"), string.Join(";", a6Rejected));
// 白名单变量在本机不可解析（env 里没有 Steam）＝运行时整体跳过，
// 不是宽域：保留、不拒收（与出厂 Steam 规则在未装 Steam 的机器上同语义）
var envA6NoSteam = new Dictionary<string, string>(envA6, StringComparer.OrdinalIgnoreCase);
envA6NoSteam.Remove("Steam");
bool A6KeptNoSteam(CleanRule r) => RuleLoader.FilterExternal(new List<CleanRule> { r }, new PathSafety(envA6NoSteam), out _).Count == 1;
Check("a6-steam-unresolvable-kept", A6KeptNoSteam(A6Rule("ok6", @"%Steam%\logs")));
// 出厂 rules.json 全量走外置路径必须零拒收（A6 不许误杀内置规则集；
// 状态 fixture 的 262 条断言在 Linux 侧靠「不可解析即保留」过，本条在
// Windows 形态 env 下钉死「可解析的也一条不拒」）
{
    var savedEnv = new Dictionary<string, string?>();
    var winEnv = new Dictionary<string, string>
    {
        ["USERPROFILE"] = @"C:\Users\Audit", ["LocalAppData"] = @"C:\Users\Audit\AppData\Local",
        ["AppData"] = @"C:\Users\Audit\AppData\Roaming", ["TEMP"] = @"C:\Users\Audit\AppData\Local\Temp",
        ["Steam"] = @"D:\Steam"
    };
    foreach (var kv in winEnv) { savedEnv[kv.Key] = Environment.GetEnvironmentVariable(kv.Key); Environment.SetEnvironmentVariable(kv.Key, kv.Value); }
    try
    {
        using var rs = typeof(RuleLoader).Assembly.GetManifestResourceStream("CleanerEngine.rules.json")!;
        using var sr = new StreamReader(rs);
        var tmpRules = Path.Combine(fx, "rules-external.json");
        File.WriteAllText(tmpRules, sr.ReadToEnd());
        var loaded = RuleLoader.Load(tmpRules, out _);
        Check("a6-real-rules-pass-external", loaded.Count == 271 && RuleLoader.LastExternalRejections.Count == 0, // v0.3.29.0 改判：265 → 271（新 Special 须同步 KnownSpecials 白名单，否则本条拒收）
            string.Join(";", RuleLoader.LastExternalRejections.Take(3)));
    }
    finally
    {
        foreach (var kv in savedEnv) Environment.SetEnvironmentVariable(kv.Key, kv.Value);
    }
}

// A7：隔离区取消——预取消整批不动；中途取消已移入落账、没轮到的不在账上
var storeA7 = new QuarantineStore(Path.Combine(fx, "q-a7"));
var batchA7 = storeA7.CreateBatch("a7");
var a7Src = MakeFile("a7-src/only.bin", 10, 1);
using (var ctsA7 = new CancellationTokenSource())
{
    ctsA7.Cancel();
    bool threwA7 = false;
    try { storeA7.MoveIn(batchA7, new[] { (a7Src, "r.a7", "A7") }, false, ctsA7.Token); }
    catch (OperationCanceledException) { threwA7 = true; }
    Check("a7-movein-precancel-throws", threwA7);
    Check("a7-movein-precancel-consistent", batchA7.Entries.Count == 0 && File.Exists(a7Src));
}
var storeA7b = new QuarantineStore(Path.Combine(fx, "q-a7b"));
var batchA7b = storeA7b.CreateBatch("a7b");
var a7F1 = MakeFile("a7b-src/f1.bin", 10, 1);
var a7F2 = MakeFile("a7b-src/f2.bin", 10, 1);
using (var ctsA7b = new CancellationTokenSource())
{
    IEnumerable<(string, string, string)> GenA7()
    {
        yield return (a7F1, "r.a7", "A7");
        ctsA7b.Cancel();
        yield return (a7F2, "r.a7", "A7");
    }
    bool threwA7b = false;
    try { storeA7b.MoveIn(batchA7b, GenA7(), false, ctsA7b.Token); }
    catch (OperationCanceledException) { threwA7b = true; }
    var listedA7b = storeA7b.ListBatches().FirstOrDefault(b => b.BatchId == batchA7b.BatchId);
    Check("a7-movein-midcancel-throws", threwA7b);
    Check("a7-movein-midcancel-ledger", listedA7b != null && listedA7b.Entries.Count == 1
        && listedA7b.Entries[0].Status == "Quarantined" && !File.Exists(a7F1) && File.Exists(a7F2),
        listedA7b == null ? "no batch" : $"entries={listedA7b.Entries.Count}");
    // 还原预取消：抛错且条目仍 Quarantined、副本还在
    using var ctsA7c = new CancellationTokenSource();
    ctsA7c.Cancel();
    bool threwA7c = false;
    try { storeA7b.Restore(listedA7b!, null, ctsA7c.Token); }
    catch (OperationCanceledException) { threwA7c = true; }
    Check("a7-restore-precancel-throws", threwA7c && listedA7b!.Entries[0].Status == "Quarantined" && !File.Exists(a7F1));
}

// A8：整批分流计入存量——可用额 = 上限 − 存量（与大日志判定同口径）
Check("a8-batch-used-fits", SpecialJudges.DecideBatchDisposal(10 * GiB, 20 * GiB, 5 * GiB) == SpecialJudges.BatchDisposal.Quarantine);
Check("a8-batch-used-exact", SpecialJudges.DecideBatchDisposal(15 * GiB, 20 * GiB, 5 * GiB) == SpecialJudges.BatchDisposal.Quarantine);
Check("a8-batch-used-over", SpecialJudges.DecideBatchDisposal(15 * GiB, 20 * GiB, 10 * GiB) == SpecialJudges.BatchDisposal.DirectDelete);
Check("a8-batch-used-full", SpecialJudges.DecideBatchDisposal(1, 20 * GiB, 20 * GiB) == SpecialJudges.BatchDisposal.DirectDelete);
Check("a8-batch-used-overfull", SpecialJudges.DecideBatchDisposal(1, 20 * GiB, 25 * GiB) == SpecialJudges.BatchDisposal.DirectDelete);

// B1：PagingFiles 原文行归属盘——\??\ 与 \\?\ 两种前缀都剥
Check("b1-driveof-nt-prefix", SystemSpaceLogic.DriveOfRawLine(@"\??\C:\pagefile.sys 0 0") == "C:");
Check("b1-driveof-dos-prefix", SystemSpaceLogic.DriveOfRawLine(@"\\?\D:\pagefile.sys 1024 4096") == "D:");

// B2：残留父链深度与 MFT 侧对齐（512）——100 层已删目录链要拼得出全路径
var deepDeleted = new List<DeletedMftRecord>();
for (int i = 0; i < 100; i++)
    deepDeleted.Add(new DeletedMftRecord { RecordNumber = 1000 + i, Name = $"D{i}", ParentRecord = i == 0 ? 5 : 1000 + i - 1, IsDirectory = true });
deepDeleted.Add(new DeletedMftRecord { RecordNumber = 2000, Name = "deep.bin", ParentRecord = 1099, HasSize = true, Size = 42 });
var deepResidue = DeletedResidueAnalyzer.Summarize(new List<MftEntry>(), deepDeleted, @"C:\");
Check("b2-residue-deep-chain", deepResidue.TopDirs.Any(d => d.DirPath.Contains("D50") && d.DirPath.EndsWith("D99")),
    deepResidue.TopDirs.Count > 0 ? string.Join(";", deepResidue.TopDirs.Select(d => d.DirPath)) : "empty");

// ============ 30. v0.3.24.0：MFT 提速双路对账 + purge 原子性 + 不删除模式 ============
Console.WriteLine("[v0.3.24.0 speedup / purge atomicity / mode-none]");

// ---- MFT 解析：$FILE_NAME 的 reparse 位（0x400）贯通到 MftEntry ----
var recPlain24 = MakeRecord(5, "plain.txt", false, 10, 4096);
var recLink24 = MakeRecord(5, "link.txt", false, 10, 4096);
BitConverter.GetBytes((uint)(0x20 | 0x400)).CopyTo(recLink24, 136); // $FILE_NAME 内容 +56 的属性字
var ePlain24 = MftParser.ParseRecord(recPlain24, 7);
var eLink24 = MftParser.ParseRecord(recLink24, 8);
Check("mft-reparse-flag-parsed", ePlain24 != null && !ePlain24.IsReparse && eLink24 != null && eLink24.IsReparse);

// ---- 双路对账夹具：真实目录树 + 由同一棵树合成的等价卷索引 ----
var dvRoot = Path.Combine(fx, "dualvol");
MakeFile("dualvol/root/a/old1.bin", 100, 100);
MakeFile("dualvol/root/a/old2.bin", 200, 100);
MakeFile("dualvol/root/a/new1.bin", 50, 1);
MakeFile("dualvol/root/a/sub/deep.bin", 300, 100);
MakeFile("dualvol/root/a/Login Data", 10, 100); // 黑名单文件名
MakeFile("dualvol/outside/secret.bin", 999, 100);
bool linkMade24 = false;
try { File.CreateSymbolicLink(Path.Combine(dvRoot, "root", "a", "linkdir"), Path.Combine(dvRoot, "outside")); linkMade24 = true; } catch { }
MakeFile("dualvol/root/logs2/l1.log", 10, 24 * 40);
MakeFile("dualvol/root/logs2/l2.log", 10, 24 * 39);
MakeFile("dualvol/root/logs2/l3.log", 10, 24 * 38);
MakeFile("dualvol/root/b/d1/f1.bin", 10, 100);
MakeFile("dualvol/root/b/d2/f2.bin", 20, 100);
MakeFile("dualvol/root/b/d3/f3.bin", 30, 100);
Directory.SetLastWriteTimeUtc(Path.Combine(dvRoot, "root", "b", "d1"), DateTime.UtcNow.AddDays(-30));
Directory.SetLastWriteTimeUtc(Path.Combine(dvRoot, "root", "b", "d2"), DateTime.UtcNow.AddDays(-20));
Directory.SetLastWriteTimeUtc(Path.Combine(dvRoot, "root", "b", "d3"), DateTime.UtcNow.AddDays(-10));
MakeFile("dualvol/root/prof1/Cache/x.bin", 42, 100);
MakeFile("dualvol/root/prof2/Cache/y.bin", 43, 100);

// 由真实树合成 RawEntry（自己的递归：链接只记条目不下钻，与 MFT 口径一致）
var dualEntries = new List<RawEntry>();
void HarvestDual(string dir)
{
    foreach (var p in Directory.EnumerateFileSystemEntries(dir))
    {
        bool isDir = Directory.Exists(p);
        bool isRep = Scanner.IsReparse(p);
        var fi = new FileInfo(p);
        dualEntries.Add(new RawEntry
        {
            FullPath = p,
            IsDir = isDir,
            Size = isDir ? 0 : fi.Length,
            LastWriteUtc = isDir ? Directory.GetLastWriteTimeUtc(p) : fi.LastWriteTimeUtc,
            IsReparse = isRep
        });
        if (isDir && !isRep) HarvestDual(p);
    }
}
HarvestDual(dvRoot);
var volRoot24 = Path.GetPathRoot(dvRoot)!;
var dualIndex = VolumeIndex.FromEntries(volRoot24, dualEntries);
var dualSafety = new PathSafety(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["DUAL"] = Path.Combine(dvRoot, "root") });
var dualProvider = new StaticIndexProvider(root => string.Equals(root, volRoot24, StringComparison.OrdinalIgnoreCase) ? dualIndex : null);

void CheckDual(string name, CleanRule rule)
{
    var walkRes = new Scanner(dualSafety).ScanRule(rule);
    var idxScanner = new Scanner(dualSafety, indexProvider: dualProvider);
    var idxRes = idxScanner.ScanRule(rule);
    var fa = walkRes.Files.Select(f => (Path.GetRelativePath(dvRoot, f.Path), f.Size)).OrderBy(x => x.Item1).ToList();
    var fb = idxRes.Files.Select(f => (Path.GetRelativePath(dvRoot, f.Path), f.Size)).OrderBy(x => x.Item1).ToList();
    Check(name + "-files", fa.SequenceEqual(fb), $"walk={fa.Count} idx={fb.Count}");
    Check(name + "-skips", walkRes.Skips.TooYoung == idxRes.Skips.TooYoung
        && walkRes.Skips.Blacklisted == idxRes.Skips.Blacklisted
        && walkRes.Skips.ReparseSkipped == idxRes.Skips.ReparseSkipped,
        $"walk(ty={walkRes.Skips.TooYoung},bl={walkRes.Skips.Blacklisted},rp={walkRes.Skips.ReparseSkipped}) idx(ty={idxRes.Skips.TooYoung},bl={idxRes.Skips.Blacklisted},rp={idxRes.Skips.ReparseSkipped})");
    Check(name + "-route", idxScanner.IndexVolumesUsed.Contains(volRoot24) && idxScanner.TraversalVolumesUsed.Count == 0,
        $"idx={string.Join(",", idxScanner.IndexVolumesUsed)} trav={string.Join(",", idxScanner.TraversalVolumesUsed)}");
}

CheckDual("dual-tree", new CleanRule { Id = "t24.tree", Tier = Tier.One, MinAgeHours = 48, Targets = { new RuleTarget { Root = "%DUAL%\\a", Mode = TargetMode.Tree } } });
CheckDual("dual-keepnewest", new CleanRule { Id = "t24.logs", Tier = Tier.One, MinAgeHours = 720, Targets = { new RuleTarget { Root = "%DUAL%\\logs2", Mode = TargetMode.FilesOnly, KeepNewest = 1 } } });
var dualChildRule = new CleanRule { Id = "t24.child", Tier = Tier.One, MinAgeHours = 0, Targets = { new RuleTarget { Root = "%DUAL%\\b", Mode = TargetMode.ChildDirs, KeepNewestDirs = 1 } } };
CheckDual("dual-childdirs", dualChildRule);
{
    var w = new Scanner(dualSafety).ScanRule(dualChildRule);
    var x = new Scanner(dualSafety, indexProvider: dualProvider).ScanRule(dualChildRule);
    Check("dual-childdirs-hitdirs", w.HitDirs.OrderBy(s => s).SequenceEqual(x.HitDirs.OrderBy(s => s)),
        $"walk={w.HitDirs.Count} idx={x.HitDirs.Count}");
}
CheckDual("dual-glob", new CleanRule { Id = "t24.glob", Tier = Tier.One, MinAgeHours = 0, Targets = { new RuleTarget { Root = "%DUAL%", Sub = "*\\Cache", Mode = TargetMode.Tree } } });
if (linkMade24)
    Check("dual-link-not-followed", !new Scanner(dualSafety, indexProvider: dualProvider)
        .ScanRule(new CleanRule { Id = "t24.tree2", Tier = Tier.One, MinAgeHours = 48, Targets = { new RuleTarget { Root = "%DUAL%\\a", Mode = TargetMode.Tree } } })
        .Files.Any(f => f.Path.Contains("secret.bin")));

// 回落：索引里没有这个根 → 全程遍历、结果与遍历一致、路线记遍历
var emptyIndex24 = VolumeIndex.FromEntries(volRoot24, new List<RawEntry>());
var fbScanner = new Scanner(dualSafety, indexProvider: new StaticIndexProvider(_ => emptyIndex24));
var fbRes = fbScanner.ScanRule(new CleanRule { Id = "t24.tree", Tier = Tier.One, MinAgeHours = 48, Targets = { new RuleTarget { Root = "%DUAL%\\a", Mode = TargetMode.Tree } } });
Check("dual-fallback-files", fbRes.Files.Count == 3, $"files={fbRes.Files.Count}");
Check("dual-fallback-route", fbScanner.IndexVolumesUsed.Count == 0 && fbScanner.TraversalVolumesUsed.Contains(volRoot24));

// 索引基本面：ContainsDir / 分组计数
Check("dual-index-contains", dualIndex.ContainsDir(Path.Combine(dvRoot, "root", "a")) && !dualIndex.ContainsDir(Path.Combine(dvRoot, "root", "nope")));
Check("dual-index-groups", dualIndex.FilesIn(Path.Combine(dvRoot, "root", "a")).Count == 4
    && dualIndex.DirsIn(Path.Combine(dvRoot, "root")).Count == 5,
    $"files={dualIndex.FilesIn(Path.Combine(dvRoot, "root", "a")).Count} dirs={dualIndex.DirsIn(Path.Combine(dvRoot, "root")).Count}");

// ---- purge 原子性：中途失败批次保留、按实况对账、重试可成 ----
var qRoot24 = Path.Combine(fx, "qstore24");
var qStore24 = new QuarantineStore(qRoot24);
string MakeSrc24(string rel, int size)
{
    var p = Path.Combine(fx, "src24", rel);
    Directory.CreateDirectory(Path.GetDirectoryName(p)!);
    File.WriteAllBytes(p, new byte[size]);
    return p;
}
var batchA24 = qStore24.CreateBatch("selftest24");
var srcA = new[] { MakeSrc24("pa/one.bin", 11), MakeSrc24("pb/two.bin", 22), MakeSrc24("pc/three.bin", 33) };
var moveA = qStore24.MoveIn(batchA24, srcA.Select(p => (p, "t24", "测试")));
Check("purge24-movein", moveA.Moved == 3 && moveA.Failed == 0, $"moved={moveA.Moved} failed={moveA.Failed}");
// 注入第二个文件的删除失败（模拟被占用/拒绝访问——测试容器以 root
// 运行、权限位与只读挂载都造不出真失败，用引擎的自测注入点，与
// MigrateTo 的 forceCopyPath 同款先例；病案的 Windows 真失败面由
// 下方只读文件用例与逐文件 try/catch 本身覆盖）
var victim24 = batchA24.Entries[1];
var victimStored = Path.Combine(batchA24.Dir, "files", victim24.StoredRelativePath);
var purgeFail = qStore24.Purge(batchA24, f =>
{
    if (string.Equals(f, victimStored, StringComparison.OrdinalIgnoreCase))
        throw new IOException("模拟删除被拒（自测注入）");
});
Check("purge24-partial-not-completed", !purgeFail.Completed && purgeFail.Errors.Count >= 1, $"errors={purgeFail.Errors.Count}");
Check("purge24-error-names-file", purgeFail.Errors.Any(e => e.Contains("two.bin")), string.Join("|", purgeFail.Errors));
var afterFail = qStore24.ListBatches().FirstOrDefault(b => b.BatchId == batchA24.BatchId);
Check("purge24-batch-kept", afterFail != null, "批次失败后从账上消失");
Check("purge24-ledger-matches-disk", afterFail != null
    && afterFail.Entries.Count(e => e.Status == "Quarantined") == 1
    && afterFail.Entries.Count(e => e.Status == "Purged") == 2
    && afterFail.TotalSize == 22,
    afterFail == null ? "null" : string.Join(",", afterFail.Entries.Select(e => e.Status)));
// 不再注入失败重试：整批删净、批次消失
var purgeRetry = qStore24.Purge(afterFail!);
Check("purge24-retry-completes", purgeRetry.Completed && !Directory.Exists(batchA24.Dir)
    && qStore24.ListBatches().All(b => b.BatchId != batchA24.BatchId));

// 只读文件：删前清属性，照常删净（病案原形）
var batchB24 = qStore24.CreateBatch("selftest24");
var moveB = qStore24.MoveIn(batchB24, new[] { (MakeSrc24("pd/ro.bin", 7), "t24", "测试") });
var roStored = Path.Combine(batchB24.Dir, "files", batchB24.Entries[0].StoredRelativePath);
try { File.SetAttributes(roStored, File.GetAttributes(roStored) | FileAttributes.ReadOnly); } catch { }
var purgeRo = qStore24.Purge(batchB24);
Check("purge24-readonly-cleared", moveB.Moved == 1 && purgeRo.Completed && !Directory.Exists(batchB24.Dir),
    $"completed={purgeRo.Completed} errors={string.Join("|", purgeRo.Errors)}");

// ---- 孤儿批次显形：无清单无 journal 的残存目录 ----
var orphanDir24 = Path.Combine(qRoot24, "batches", "20990101-000000-orphan");
Directory.CreateDirectory(Path.Combine(orphanDir24, "files", "x"));
File.WriteAllBytes(Path.Combine(orphanDir24, "files", "x", "y.bin"), new byte[44]);
var orphan24 = qStore24.ListBatches().FirstOrDefault(b => b.BatchId == "20990101-000000-orphan");
Check("purge24-orphan-surfaced", orphan24 != null && orphan24.IsOrphan && orphan24.TotalSize == 44
    && orphan24.Entries.Count == 1 && orphan24.Source.Contains("残留"),
    orphan24 == null ? "null" : $"{orphan24.TotalSize}/{orphan24.Entries.Count}/{orphan24.Source}");
var orphanRestore = qStore24.Restore(orphan24!);
Check("purge24-orphan-restore-blocked", orphanRestore.Restored == 0 && orphanRestore.Failed == 1
    && orphanRestore.Messages.Any(m => m.Contains("无记录")), string.Join("|", orphanRestore.Messages));
var purgeOrphan = qStore24.Purge(orphan24!);
Check("purge24-orphan-purged", purgeOrphan.Completed && !Directory.Exists(orphanDir24));

// ---- 不删除模式（第四种） ----
Check("mode24-none-parse", ShaderCache.ParseMode("none") == ShaderCache.Mode.None
    && ShaderCache.ParseMode("bogus") == ShaderCache.Mode.Age30);
var hits24 = new List<FileHit>
{
    new() { Path = "a", Size = 1, LastWriteUtc = DateTime.UtcNow.AddDays(-90) },
    new() { Path = "b", Size = 2, LastWriteUtc = DateTime.UtcNow }
};
Check("mode24-none-filter-empty", ShaderCache.Filter(hits24, ShaderCache.Mode.None, null, DateTime.UtcNow).Count == 0
    && ShaderCache.Filter(hits24, ShaderCache.Mode.All, null, DateTime.UtcNow).Count == 2);

// ============ 31. v0.3.25.0：混合扫描路线（遍历先行＋阈值升级 MFT）三路对账 ============
Console.WriteLine("[v0.3.25.0 hybrid scan route]");

// 夹具：一棵大树（单目录 600 文件）＋一棵小树（30 文件）＋ChildDirs 树
// （3 子目录 × 300 文件、修改时间各异）；索引由同一批真实文件合成。
for (int i = 0; i < 600; i++) MakeFile($"hybvol/root/big/f{i:D4}.bin", 10, 100);
for (int i = 0; i < 30; i++) MakeFile($"hybvol/root/small/s{i:D2}.bin", 10, 100);
for (int d = 1; d <= 3; d++)
{
    for (int i = 0; i < 300; i++) MakeFile($"hybvol/root/kids/d{d}/f{i:D4}.bin", 10, 100);
    Directory.SetLastWriteTimeUtc(Path.Combine(fx, "hybvol", "root", "kids", $"d{d}"), DateTime.UtcNow.AddDays(-10 * (4 - d)));
}
var hybRoot = Path.Combine(fx, "hybvol");
var hybEntries = new List<RawEntry>();
void HarvestHyb(string dir)
{
    foreach (var p in Directory.EnumerateFileSystemEntries(dir))
    {
        bool isDir = Directory.Exists(p);
        bool isRep = Scanner.IsReparse(p);
        var fi = new FileInfo(p);
        hybEntries.Add(new RawEntry
        {
            FullPath = p, IsDir = isDir, Size = isDir ? 0 : fi.Length,
            LastWriteUtc = isDir ? Directory.GetLastWriteTimeUtc(p) : fi.LastWriteTimeUtc,
            IsReparse = isRep
        });
        if (isDir && !isRep) HarvestHyb(p);
    }
}
HarvestHyb(hybRoot);
var hybVol = Path.GetPathRoot(hybRoot)!;
var hybIndex = VolumeIndex.FromEntries(hybVol, hybEntries);
var hybSafety = new PathSafety(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["HYB"] = Path.Combine(hybRoot, "root") });
var hybBigRule = new CleanRule { Id = "t25.big", Tier = Tier.One, MinAgeHours = 48, Targets = { new RuleTarget { Root = @"%HYB%\big", Mode = TargetMode.Tree } } };
var hybSmallRule = new CleanRule { Id = "t25.small", Tier = Tier.One, MinAgeHours = 48, Targets = { new RuleTarget { Root = @"%HYB%\small", Mode = TargetMode.Tree } } };
var hybKidsRule = new CleanRule { Id = "t25.kids", Tier = Tier.One, MinAgeHours = 0, Targets = { new RuleTarget { Root = @"%HYB%\kids", Mode = TargetMode.ChildDirs, KeepNewestDirs = 1 } } };

List<(string, long)> SigOf(ItemScanResult r) => r.Files.Select(f => (Path.GetRelativePath(hybRoot, f.Path), f.Size)).OrderBy(x => x.Item1).ToList();
bool SameSig(ItemScanResult a, ItemScanResult b) => SigOf(a).SequenceEqual(SigOf(b))
    && a.Skips.TooYoung == b.Skips.TooYoung && a.Skips.Blacklisted == b.Skips.Blacklisted
    && a.Skips.ReparseSkipped == b.Skips.ReparseSkipped && a.Skips.InUseOrDenied == b.Skips.InUseOrDenied;

// 纯遍历与纯 MFT 两条基准（与 §30 同口径）
var hybWalkBig = new Scanner(hybSafety).ScanRule(hybBigRule);
var hybMftBig = new Scanner(hybSafety, indexProvider: new StaticIndexProvider(_ => hybIndex)).ScanRule(hybBigRule);
Check("hyb-base-two-routes-equal", SameSig(hybWalkBig, hybMftBig) && hybWalkBig.Files.Count == 600,
    $"walk={hybWalkBig.Files.Count} mft={hybMftBig.Files.Count}");

// 小目标：全程遍历、绝不触发建索引（首页 25 s 病根的回归钉）
var lazySmall = new LazyIndexProvider(hybIndex);
var hybSmall = new Scanner(hybSafety, indexProvider: lazySmall, escalateFileThreshold: 50, escalateMsThreshold: 600_000).ScanRule(hybSmallRule);
Check("hyb-small-pure-walk", SameSig(hybSmall, new Scanner(hybSafety).ScanRule(hybSmallRule)) && hybSmall.Files.Count == 30);
var lazySmallScanner = new Scanner(hybSafety, indexProvider: lazySmall, escalateFileThreshold: 50, escalateMsThreshold: 600_000);
Check("hyb-small-no-escalation", lazySmallScanner.ScanRule(hybSmallRule).Files.Count == 30
    && lazySmallScanner.Escalations.Count == 0 && lazySmallScanner.IndexVolumesUsed.Count == 0
    && lazySmallScanner.TraversalVolumesUsed.Contains(hybVol) && lazySmall.Gets == 0,
    $"gets={lazySmall.Gets} esc={lazySmallScanner.Escalations.Count}");

// 大目标文件数阈值升级：三路（纯遍历/纯 MFT/混合）逐项全等
var lazyBig = new LazyIndexProvider(hybIndex);
var hybMixScanner = new Scanner(hybSafety, indexProvider: lazyBig, escalateFileThreshold: 100, escalateMsThreshold: 600_000);
var hybMixBig = hybMixScanner.ScanRule(hybBigRule);
Check("hyb-escalate-files-threequal", SameSig(hybMixBig, hybWalkBig) && SameSig(hybMixBig, hybMftBig),
    $"mix={hybMixBig.Files.Count} walk={hybWalkBig.Files.Count} mft={hybMftBig.Files.Count}");
Check("hyb-escalate-files-event", hybMixScanner.Escalations.Count == 1 && lazyBig.Gets == 1
    && hybMixScanner.IndexVolumesUsed.Contains(hybVol) && hybMixScanner.Escalations[0].RuleId == "t25.big"
    && hybMixScanner.Escalations[0].Visited >= 100,
    $"esc={hybMixScanner.Escalations.Count} gets={lazyBig.Gets}");

// 大目标耗时阈值升级：文件数阈值放到天上、耗时阈值 0 ms ——第一个
// 256 检查点必越线，升级照样发生且结果全等
var lazyMs = new LazyIndexProvider(hybIndex);
var hybMsScanner = new Scanner(hybSafety, indexProvider: lazyMs, escalateFileThreshold: 10_000_000, escalateMsThreshold: 0);
var hybMsBig = hybMsScanner.ScanRule(hybBigRule);
Check("hyb-escalate-ms-threequal", SameSig(hybMsBig, hybWalkBig) && hybMsScanner.Escalations.Count == 1 && lazyMs.Gets == 1,
    $"esc={hybMsScanner.Escalations.Count} gets={lazyMs.Gets} files={hybMsBig.Files.Count}");

// ChildDirs 模式升级：KeepNewestDirs 口径在升级前后一致（文件＋HitDirs）
var hybWalkKids = new Scanner(hybSafety).ScanRule(hybKidsRule);
var lazyKids = new LazyIndexProvider(hybIndex);
var hybMixKidsScanner = new Scanner(hybSafety, indexProvider: lazyKids, escalateFileThreshold: 100, escalateMsThreshold: 600_000);
var hybMixKids = hybMixKidsScanner.ScanRule(hybKidsRule);
Check("hyb-childdirs-threequal", SameSig(hybMixKids, hybWalkKids)
    && hybWalkKids.HitDirs.OrderBy(s => s).SequenceEqual(hybMixKids.HitDirs.OrderBy(s => s))
    && hybMixKidsScanner.Escalations.Count >= 1,
    $"walk={hybWalkKids.Files.Count} mix={hybMixKids.Files.Count} esc={hybMixKidsScanner.Escalations.Count}");

// 升级时索引建不出（Get 恒 null）：整目标回落全程遍历、数字与纯遍历
// 全等、路线只记遍历；升级事件仍留一条（发生过试探与回落）
var lazyDead = new LazyIndexProvider(null);
var hybDeadScanner = new Scanner(hybSafety, indexProvider: lazyDead, escalateFileThreshold: 100, escalateMsThreshold: 600_000);
var hybDead = hybDeadScanner.ScanRule(hybBigRule);
Check("hyb-dead-provider-fallback", SameSig(hybDead, hybWalkBig) && hybDeadScanner.IndexVolumesUsed.Count == 0
    && hybDeadScanner.TraversalVolumesUsed.Contains(hybVol) && hybDeadScanner.Escalations.Count == 1 && lazyDead.Gets == 1,
    $"esc={hybDeadScanner.Escalations.Count} gets={lazyDead.Gets} files={hybDead.Files.Count}");

// 取消穿透·遍历段：5000 文件全命中、tick 在 4096 处取消——Walk 的
// 256 节奏取消检查必须抛 OCE（不许等整树走完）
for (int i = 0; i < 5000; i++) MakeFile($"hybvol/root/huge/h{i:D5}.bin", 10, 100);
var hybHugeRule = new CleanRule { Id = "t25.huge", Tier = Tier.One, MinAgeHours = 48, Targets = { new RuleTarget { Root = @"%HYB%\huge", Mode = TargetMode.Tree } } };
using (var ctsWalk = new CancellationTokenSource())
{
    var s = new Scanner(hybSafety, tick: (d, t, f) => { if (f >= 4096) ctsWalk.Cancel(); });
    bool threw = false;
    try { s.ScanRule(hybHugeRule, ctsWalk.Token); } catch (OperationCanceledException) { threw = true; }
    Check("hyb-cancel-traversal", threw);
}
// 取消穿透·索引段：目录真实存在但为空，5000 条目全由索引供给——
// WalkIndexed 的 256 节奏检查同样抛 OCE
Directory.CreateDirectory(Path.Combine(fx, "hybvol", "root", "idxonly"));
var idxEntries = new List<RawEntry>
{
    new() { FullPath = Path.Combine(fx, "hybvol", "root", "idxonly"), IsDir = true, Size = 0, LastWriteUtc = DateTime.UtcNow.AddHours(-100), IsReparse = false }
};
for (int i = 0; i < 5000; i++)
    idxEntries.Add(new RawEntry { FullPath = Path.Combine(fx, "hybvol", "root", "idxonly", $"x{i:D5}.bin"), IsDir = false, Size = 10, LastWriteUtc = DateTime.UtcNow.AddHours(-100), IsReparse = false });
var idxOnlyIndex = VolumeIndex.FromEntries(hybVol, idxEntries);
var hybIdxRule = new CleanRule { Id = "t25.idx", Tier = Tier.One, MinAgeHours = 48, Targets = { new RuleTarget { Root = @"%HYB%\idxonly", Mode = TargetMode.Tree } } };
using (var ctsIdx = new CancellationTokenSource())
{
    var s = new Scanner(hybSafety, indexProvider: new StaticIndexProvider(_ => idxOnlyIndex),
                        tick: (d, t, f) => { if (f >= 4096) ctsIdx.Cancel(); });
    bool threw = false;
    try { s.ScanRule(hybIdxRule, ctsIdx.Token); } catch (OperationCanceledException) { threw = true; }
    Check("hyb-cancel-indexed", threw);
}
// 取消穿透·建索引段：升级时 Get 抛 OCE（模拟建索引中途被取消）——
// 不许被吞成「建不出→回落遍历」，必须直穿出 ScanRule
{
    var s = new Scanner(hybSafety, indexProvider: new ThrowingIndexProvider(), escalateFileThreshold: 100, escalateMsThreshold: 600_000);
    bool threw = false;
    try { s.ScanRule(hybBigRule); } catch (OperationCanceledException) { threw = true; }
    Check("hyb-cancel-build-propagates", threw);
}

// ============ 32. v0.3.26.0：升级阈值改整棵目标树累计（多小子目录树回归） ============
Console.WriteLine("[v0.3.26.0 hybrid escalation cumulative]");

// 夹具 A：一棵「多小子目录」树——1,500 个子目录 × 每目录 16 个文件
// ＝24,000 个文件。单目录文件数（16）远小于 .25 检查打点的 256 节奏，
// .25 口径下整树走不到任何一个检查点、永不升级（真机群图片 141 秒
// 的同形病根）；.26 累计口径下走满 1,000 个文件即应升级。
for (int d = 0; d < 1500; d++)
    for (int i = 0; i < 16; i++) MakeFile($"manyvol/root/many/g{d:D4}/f{i:D2}.bin", 10, 100);
// 夹具 B：两个账号目录（通配段解析出两个收集目录），每个 40 个子
// 目录 × 16 文件＝640，单个收集目录不够 1,000 阈值、两目录累计
// 1,280 才够——钉「计数跨收集目录不重置」。
for (int a = 1; a <= 2; a++)
    for (int d = 0; d < 40; d++)
        for (int i = 0; i < 16; i++) MakeFile($"manyvol/root/acct{a}/tree/g{d:D3}/f{i:D2}.bin", 10, 100);
var manyRoot = Path.Combine(fx, "manyvol");
var manyEntries = new List<RawEntry>();
void HarvestMany(string dir)
{
    foreach (var p in Directory.EnumerateFileSystemEntries(dir))
    {
        bool isDir = Directory.Exists(p);
        bool isRep = Scanner.IsReparse(p);
        var fi = new FileInfo(p);
        manyEntries.Add(new RawEntry
        {
            FullPath = p, IsDir = isDir, Size = isDir ? 0 : fi.Length,
            LastWriteUtc = isDir ? Directory.GetLastWriteTimeUtc(p) : fi.LastWriteTimeUtc,
            IsReparse = isRep
        });
        if (isDir && !isRep) HarvestMany(p);
    }
}
HarvestMany(manyRoot);
var manyVol = Path.GetPathRoot(manyRoot)!;
var manyIndex = VolumeIndex.FromEntries(manyVol, manyEntries);
var manySafety = new PathSafety(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["MNY"] = Path.Combine(manyRoot, "root") });
var manyRule = new CleanRule { Id = "t26.many", Tier = Tier.One, MinAgeHours = 48, Targets = { new RuleTarget { Root = @"%MNY%\many", Mode = TargetMode.Tree } } };
var acctRule = new CleanRule { Id = "t26.acct", Tier = Tier.One, MinAgeHours = 48, Targets = { new RuleTarget { Root = @"%MNY%", Sub = @"*\tree", Mode = TargetMode.Tree } } };
List<(string, long)> SigOfMany(ItemScanResult r) => r.Files.Select(f => (Path.GetRelativePath(manyRoot, f.Path), f.Size)).OrderBy(x => x.Item1).ToList();
bool SameSigMany(ItemScanResult a, ItemScanResult b) => SigOfMany(a).SequenceEqual(SigOfMany(b))
    && a.Skips.TooYoung == b.Skips.TooYoung && a.Skips.Blacklisted == b.Skips.Blacklisted
    && a.Skips.ReparseSkipped == b.Skips.ReparseSkipped && a.Skips.InUseOrDenied == b.Skips.InUseOrDenied;

// 夹具 A 基准：纯遍历 vs 纯 MFT 全等（24,000 文件）
var manyWalk = new Scanner(manySafety).ScanRule(manyRule);
var manyMft = new Scanner(manySafety, indexProvider: new StaticIndexProvider(_ => manyIndex)).ScanRule(manyRule);
Check("many-base-two-routes-equal", SameSigMany(manyWalk, manyMft) && manyWalk.Files.Count == 24000,
    $"walk={manyWalk.Files.Count} mft={manyMft.Files.Count}");
// 夹具 A 累计升级（文件数）：混合＝遍历＝MFT 三路全等、升级恰 1 次、
// 触发值是累计口径（≥1,000 且为 256 的整数倍打点）
var lazyMany = new LazyIndexProvider(manyIndex);
var manyMixScanner = new Scanner(manySafety, indexProvider: lazyMany, escalateFileThreshold: 1000, escalateMsThreshold: 600_000);
var manyMix = manyMixScanner.ScanRule(manyRule);
Check("many-cumulative-escalates", SameSigMany(manyMix, manyWalk) && SameSigMany(manyMix, manyMft)
    && manyMixScanner.Escalations.Count == 1 && lazyMany.Gets == 1
    && manyMixScanner.Escalations[0].RuleId == "t26.many"
    && manyMixScanner.Escalations[0].Visited >= 1000 && manyMixScanner.Escalations[0].Visited % 256 == 0
    && manyMixScanner.IndexVolumesUsed.Contains(manyVol),
    $"esc={manyMixScanner.Escalations.Count} gets={lazyMany.Gets} visited={(manyMixScanner.Escalations.Count > 0 ? manyMixScanner.Escalations[0].Visited : -1)} files={manyMix.Files.Count}");
// 夹具 A 累计升级（耗时）：文件数阈值放到天上、耗时阈值 0 ms——
// 累计打点第一次查（256 个文件处）必越线；.25 单目录打点下此树
// 同样永不触发，这是累计口径的第二条腿
var lazyManyMs = new LazyIndexProvider(manyIndex);
var manyMsScanner = new Scanner(manySafety, indexProvider: lazyManyMs, escalateFileThreshold: 10_000_000, escalateMsThreshold: 0);
var manyMs = manyMsScanner.ScanRule(manyRule);
Check("many-cumulative-ms-escalates", SameSigMany(manyMs, manyWalk) && manyMsScanner.Escalations.Count == 1 && lazyManyMs.Gets == 1,
    $"esc={manyMsScanner.Escalations.Count} gets={lazyManyMs.Gets} files={manyMs.Files.Count}");
// 夹具 B 跨收集目录累计：单目录只有 640、够不到 1,000 阈值，只有
// 跨目录累计才可能触发——升级恰 1 次且触发时累计值 ≥1,000（单目录
// 口径下这个数不可能出现），结果与纯遍历全等（目录枚举序不保证，
// 不对升级落在哪个账号目录下断言）
var acctWalk = new Scanner(manySafety).ScanRule(acctRule);
var lazyAcct = new LazyIndexProvider(manyIndex);
var acctMixScanner = new Scanner(manySafety, indexProvider: lazyAcct, escalateFileThreshold: 1000, escalateMsThreshold: 600_000);
var acctMix = acctMixScanner.ScanRule(acctRule);
Check("many-crossdir-cumulative", SameSigMany(acctMix, acctWalk) && acctWalk.Files.Count == 1280
    && acctMixScanner.Escalations.Count == 1 && lazyAcct.Gets == 1
    && acctMixScanner.Escalations[0].Visited >= 1000,
    $"esc={acctMixScanner.Escalations.Count} gets={lazyAcct.Gets} files={acctMix.Files.Count} visited={(acctMixScanner.Escalations.Count > 0 ? acctMixScanner.Escalations[0].Visited : -1)}");



// ============ 33. v0.3.28.0：时点还原报告判定（PitrLogic 纯逻辑） ============
Console.WriteLine("[PitrLogic]");
long GB = 1024L * 1024 * 1024;
Check("pitr-hit", PitrLogic.ShouldReport(26100, 256 * GB, 5 * GB));
Check("pitr-hit-newer-build", PitrLogic.ShouldReport(26200, 200 * GB, 1 * GB));
Check("pitr-old-build-quiet", !PitrLogic.ShouldReport(22631, 256 * GB, 5 * GB));
Check("pitr-small-drive-quiet", !PitrLogic.ShouldReport(26100, 128 * GB, 5 * GB));
Check("pitr-tiny-shadow-quiet", !PitrLogic.ShouldReport(26100, 256 * GB, 512L * 1024 * 1024));
Check("pitr-zero-shadow-quiet", !PitrLogic.ShouldReport(26100, 256 * GB, 0));
Check("pitr-cap-256g", PitrLogic.EstimatedCapBytes(256 * GB) == (long)(256 * GB * 0.02));
Check("pitr-cap-floor", PitrLogic.EstimatedCapBytes(64 * GB) == 2 * GB);
Check("pitr-cap-ceiling", PitrLogic.EstimatedCapBytes(8L * 1024 * GB) == 50 * GB);

// ============ 34. v0.3.28.3：下载目录盘点分组（DownloadsCensus 纯逻辑） ============
Console.WriteLine("[DownloadsCensus]");
var dcNow = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
FileNode DF(string name, long size, double ageDays) => new()
{
    Name = name,
    FullPath = @"C:\Users\u\Downloads\" + name,
    Size = size,
    LastWriteUtc = dcNow.AddDays(-ageDays)
};
// 归类：互斥且与 archives.forgotten 同口径（.iso 是镜像归压缩包、不算安装包）
Check("dl-kind-installer", DownloadsCensus.KindOf(".exe") == DownloadFileKind.Installers
    && DownloadsCensus.KindOf(".msi") == DownloadFileKind.Installers
    && DownloadsCensus.KindOf(".msix") == DownloadFileKind.Installers);
Check("dl-kind-archive-set", DownloadsCensus.KindOf(".zip") == DownloadFileKind.Archives
    && DownloadsCensus.KindOf(".iso") == DownloadFileKind.Archives
    && DownloadsCensus.KindOf(".wim") == DownloadFileKind.Archives);
Check("dl-kind-media-docs", DownloadsCensus.KindOf(".mp4") == DownloadFileKind.Videos
    && DownloadsCensus.KindOf(".mp3") == DownloadFileKind.Audio
    && DownloadsCensus.KindOf(".png") == DownloadFileKind.Images
    && DownloadsCensus.KindOf(".pdf") == DownloadFileKind.Documents);
Check("dl-kind-other", DownloadsCensus.KindOf(".xyz") == DownloadFileKind.Other
    && DownloadsCensus.KindOf("") == DownloadFileKind.Other
    && DownloadsCensus.KindOf(null) == DownloadFileKind.Other);
// 年龄档边界：30 天整仍算新、180 天整算老（与 IsForgottenArchive 的 ≥180 一致）
Check("dl-band-edges", DownloadsCensus.BandOf(dcNow.AddDays(-30), dcNow) == DownloadAgeBand.Recent
    && DownloadsCensus.BandOf(dcNow.AddDays(-30).AddSeconds(-1), dcNow) == DownloadAgeBand.Months
    && DownloadsCensus.BandOf(dcNow.AddDays(-180), dcNow) == DownloadAgeBand.HalfYear
    && DownloadsCensus.BandOf(dcNow.AddDays(1), dcNow) == DownloadAgeBand.Recent);
long MB = 1024L * 1024;
var dcFiles = new List<FileNode>
{
    DF("setup-new.exe", 100 * MB, 5),          // 安装包·新
    DF("setup-old.exe", 300 * MB, 200),        // 安装包·老（进老安装包堆）
    DF("driver.msi", 50 * MB, 400),            // 安装包·老
    DF("big.iso", 500 * MB, 200),              // 压缩包/镜像·老＋够大 → 被遗忘口径命中
    DF("small.zip", 10 * MB, 200),             // 压缩包·老但不够大 → 不进被遗忘口径
    DF("movie.mp4", 700 * MB, 100),            // 视频·30 天到半年
    DF("setup-old.exe", 999 * MB, 200),        // 同路径重复项：只算一次（先到为准）
};
var dc = DownloadsCensus.Build(dcFiles, dcNow);
Check("dl-total-once", dc.TotalFiles == 6 && dc.TotalSize == (100 + 300 + 50 + 500 + 10 + 700) * MB,
    $"n={dc.TotalFiles} size={dc.TotalSize}");
Check("dl-groups-sum", dc.Groups.Sum(g => g.Count) == dc.TotalFiles && dc.Groups.Sum(g => g.Size) == dc.TotalSize);
var dcInstOld = dc.Groups.First(g => g.Kind == DownloadFileKind.Installers && g.Band == DownloadAgeBand.HalfYear);
Check("dl-installer-old-group", dcInstOld.Count == 2 && dcInstOld.Size == 350 * MB);
Check("dl-old-installers", dc.OldInstallerCount == 2 && dc.OldInstallerSize == 350 * MB
    && dc.OldInstallers.Count == 2 && dc.OldInstallers[0].Name == "setup-old.exe");
Check("dl-forgotten-caliber", dc.ForgottenCount == 1 && dc.ForgottenSize == 500 * MB,
    $"n={dc.ForgottenCount} size={dc.ForgottenSize}");
var dcVideo = dc.Groups.First(g => g.Kind == DownloadFileKind.Videos);
Check("dl-group-topfiles", dcVideo.TopFiles.Count == 1 && dcVideo.TopFiles[0].Name == "movie.mp4");
var dcEmpty = DownloadsCensus.Build(new List<FileNode>(), dcNow);
Check("dl-empty", dcEmpty.TotalFiles == 0 && dcEmpty.Groups.Count == 0 && dcEmpty.OldInstallerCount == 0);

// ============ 35. v0.3.29.0：规则八件（VS 升档/CapCut 并入/新增 6 条） ============
Console.WriteLine("[v0.3.29.0 Rule Batch Eight]");
// ① VS 安装包缓存升二档：普通 Targets、无 Special、需管理员、默认不勾，
// 名字与文案不再有「仅报告」
var vsPkg = rules.First(r => r.Id == "dev.vs.packages");
Check("v29-vs-packages-tier2", vsPkg.Tier == Tier.Two && !vsPkg.DefaultChecked && vsPkg.NeedsAdmin
    && string.IsNullOrEmpty(vsPkg.Special)
    && vsPkg.Targets.Count == 1 && vsPkg.Targets[0].Mode == TargetMode.Tree
    && vsPkg.Targets[0].Root == @"%ProgramData%\Microsoft\VisualStudio\Packages" && vsPkg.Targets[0].Sub == ""
    && !vsPkg.Name.Contains("仅报告") && !vsPkg.NameEn.Contains("report only")
    && vsPkg.Description.Contains("照常用") && vsPkg.Cost.Contains("重新下载") && vsPkg.Cost.Contains("管理员")
    && vsPkg.DescriptionEn.Contains("keeps working") && vsPkg.CostEn.Contains("administrator"));
// ② CapCut 并入 versions.old：文案补 CapCut，判定器口径不变（完整代最高者为现行）
var verOld = rules.First(r => r.Id == "versions.old");
Check("v29-versions-old-capcut-copy", verOld.Description.Contains("CapCut") && verOld.DescriptionEn.Contains("CapCut")
    && verOld.Special == "app-versions");
Check("v29-capcut-judge-highest", SpecialJudges.JudgeOldVersionDirsByHighest(new[]
        { ("9.6.0.4093", true), ("9.8.0.4212", true), ("8.4.0.3555", true), ("User Data", false) })
    .OrderBy(x => x).SequenceEqual(new[] { "8.4.0.3555", "9.6.0.4093" }));
Check("v29-capcut-judge-single-gen", SpecialJudges.JudgeOldVersionDirsByHighest(new[] { ("9.8.0.4212", true) }).Count == 0);
// ③�⑤⑦ 新增三条仅报告：三档 + Special 对位 + 零路径目标 + 默认不勾
var report29 = new Dictionary<string, string>
{
    ["dev.codex.runtime.report"] = "codex-runtime-report",
    ["app.lightroom.previews.report"] = "lightroom-previews-report",
    ["sys.sandbox.containers.report"] = "windows-sandbox-report",
};
foreach (var (id, special) in report29)
{
    var r = rules.First(x => x.Id == id);
    Check($"v29-{id}-shape", r.Tier == Tier.Three && r.Special == special && r.Targets.Count == 0 && !r.DefaultChecked
        && r.Name.Contains("仅报告") && r.DescriptionEn.Length > 0 && r.CostEn.Length > 0 && r.Source.Length > 0);
}
// Codex 运行时与已有两条缓存不重叠（文案明说）；沙盒文案警告手删＋指路关功能
var codexRt = rules.First(r => r.Id == "dev.codex.runtime.report");
Check("v29-codex-runtime-no-overlap-copy", codexRt.Description.Contains("不重叠") && codexRt.Description.Contains("codex-runtimes"));
var sandbox = rules.First(r => r.Id == "sys.sandbox.containers.report");
Check("v29-sandbox-copy", sandbox.Description.Contains("不要手工删") && sandbox.Description.Contains("Windows 功能")
    && sandbox.Description.Contains("DISM") && sandbox.Cost.Contains("绝不要手工删除"));
var lrPrev = rules.First(r => r.Id == "app.lightroom.previews.report");
Check("v29-lightroom-copy", lrPrev.Description.Contains("Previews.lrdata") && lrPrev.Description.Contains("放弃 1:1 预览"));
// ④ Kodi 缩略图：二档默认不勾、单目标、kodi.exe 进程守卫
var kodi = rules.First(r => r.Id == "app.kodi.thumbnails");
Check("v29-kodi-shape", kodi.Tier == Tier.Two && !kodi.DefaultChecked && string.IsNullOrEmpty(kodi.Special)
    && kodi.Targets.Count == 1 && kodi.Targets[0].Mode == TargetMode.Tree
    && kodi.Targets[0].Root == @"%AppData%\kodi\userdata\Thumbnails"
    && kodi.SkipIfProcessRunning.Contains("kodi.exe")
    && kodi.Description.Contains("只增不减") && kodi.Description.Contains("自动重建"));
// ⑥ Camera Raw 缓存：二档默认不勾、单目标
var camRaw = rules.First(r => r.Id == "app.cameraraw.cache");
Check("v29-cameraraw-shape", camRaw.Tier == Tier.Two && !camRaw.DefaultChecked && string.IsNullOrEmpty(camRaw.Special)
    && camRaw.Targets.Count == 1 && camRaw.Targets[0].Mode == TargetMode.Tree
    && camRaw.Targets[0].Root == @"%LocalAppData%\Adobe\CameraRaw\Cache");
// ⑧ Autodesk 安装解压目录：二档默认不勾、系统盘根目标、需管理员（同 drivers.residue 口径）
var autodesk = rules.First(r => r.Id == "app.autodesk.installer");
Check("v29-autodesk-shape", autodesk.Tier == Tier.Two && !autodesk.DefaultChecked && autodesk.NeedsAdmin
    && string.IsNullOrEmpty(autodesk.Special)
    && autodesk.Targets.Count == 1 && autodesk.Targets[0].Mode == TargetMode.Tree
    && autodesk.Targets[0].Root == @"%SystemDrive%\Autodesk"
    && autodesk.Description.Contains("安装介质") && autodesk.Cost.Contains("重新下载"));
// Special 白名单一致性：全部规则的 Special 都须过外置合法域（a6 全量条已钉
// 零拒收）；本批三条新 Special 单独点名，防止白名单漏同步时被全量条掩盖归因
foreach (var (id, special) in report29)
    Check($"v29-{id}-whitelist", A6Kept(A6Rule("ok29-" + id, @"%LocalAppData%\X", "", special)));
// 总量口径：271 = 103 / 97 / 71
Check("v29-total", rules.Count == 271
    && rules.Count(r => r.Tier == Tier.One) == 103
    && rules.Count(r => r.Tier == Tier.Two) == 97
    && rules.Count(r => r.Tier == Tier.Three) == 71, $"n={rules.Count}");

Console.WriteLine();
Console.WriteLine($"==== {passed} passed, {failures.Count} failed ====");
if (failures.Count > 0) { Console.WriteLine("FAILED: " + string.Join(", ", failures)); return 1; }
try { Directory.Delete(fx, true); } catch { }
return 0;

/// <summary>同步收集进度的 IProgress（v0.3.8.6 迁移自测用）：Progress&lt;T&gt; 的
/// 回调是异步投递的，断言时可能还没到；这个实现当场记账，测得准。</summary>
internal sealed class SyncProgress : IProgress<string>
{
    public List<string> Lines { get; } = new();
    public void Report(string value) { lock (Lines) Lines.Add(value); }
}

/// <summary>预建索引供给（§30/§31 自测用）：索引在构造时即「已建好」，
/// Get 与 Peek 都直接返回它（.24 的 Func 供给等价迁移到 IScanIndexProvider）。</summary>
internal sealed class StaticIndexProvider : IScanIndexProvider
{
    private readonly Func<string, VolumeIndex?> _f;
    public StaticIndexProvider(Func<string, VolumeIndex?> f) { _f = f; }
    public VolumeIndex? Get(string volumeRoot, CancellationToken ct) => _f(volumeRoot);
    public VolumeIndex? Peek(string volumeRoot) => _f(volumeRoot);
}

/// <summary>懒建索引供给（§31 混合路线自测用）：Peek 在首次 Get 之前恒
/// null（模拟索引未建），Get 计数并自此让 Peek 命中——复现宿主
/// ScanIndexCache 的未建/已建两态；构造传 null 即「建不出」的死供给。</summary>
internal sealed class LazyIndexProvider : IScanIndexProvider
{
    private readonly VolumeIndex? _index;
    public int Gets;
    public LazyIndexProvider(VolumeIndex? index) { _index = index; }
    public VolumeIndex? Get(string volumeRoot, CancellationToken ct) { Gets++; return _index; }
    public VolumeIndex? Peek(string volumeRoot) => Gets > 0 ? _index : null;
}

/// <summary>建索引即取消的供给（§31 自测用）：Get 抛 OCE，模拟用户在
/// 整卷读 $MFT 途中点取消——Scanner 必须直穿、不许吞成回落遍历。</summary>
internal sealed class ThrowingIndexProvider : IScanIndexProvider
{
    public VolumeIndex? Get(string volumeRoot, CancellationToken ct) => throw new OperationCanceledException(ct);
    public VolumeIndex? Peek(string volumeRoot) => null;
}

/// <summary>涓流 Stream（F30 自测用）：每次 Read 至多吐 maxChunk 字节，模拟驱动层短读；
/// Seek/Position/length 全部委托内层流，与整读的结果必须逐项一致。</summary>
internal sealed class TrickleStream : Stream
{
    private readonly Stream _inner;
    private readonly int _maxChunk;
    public TrickleStream(Stream inner, int maxChunk) { _inner = inner; _maxChunk = maxChunk; }
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position { get => _inner.Position; set => _inner.Position = value; }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, _maxChunk));
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
