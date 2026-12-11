using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// 内置 AI 宿主服务（v0.3.0）：配置与 Key（DPAPI 加密落盘）、OpenAI 兼容接口
/// 调用、两个落点（扫描解读/选中行提问）的组装、用户文件区的枚举与解锁状态。
/// 纯逻辑（提示词/verdict/冲突检测）在引擎 AiAdvisor，本类只做 IO 与状态。
///
/// 红线落法：
/// - AI 只建议：本类没有任何删除/清理方法；用户文件「送去清理」也只是把文件
///   塞进 LastScan 变成一个普通手动项，后续照常走确认＋隔离区（见 SendUserFilesToClean）。
/// - 只传元数据：出门的内容全部由引擎 AiAdvisor 拼装（名称/路径/大小/计数/
///   类型/时间），路径按 AiRedactPaths 开关先过 RedactUserPaths；绝不读文件内容。
/// - 失败静默降级：ChatAsync 单次尝试、60 秒超时，任何失败都回人话 error，
///   不重试、不抛到界面层之外；无 Key/无网时调用方拿到明确的未配置/失败提示，
///   本体功能零影响。
/// </summary>
public static class AiService
{
    // ---------------- 配置与 Key ----------------

    public static bool HasKey => !string.IsNullOrWhiteSpace(WebState.Settings.AiApiKeyProtected);

    public static bool Configured => HasKey
        && !string.IsNullOrWhiteSpace(WebState.Settings.AiBaseUrl)
        && !string.IsNullOrWhiteSpace(WebState.Settings.AiModel);

    public static void SetKey(string plain)
    {
        WebState.Settings.AiApiKeyProtected = Protect(plain.Trim());
    }

    public static void ClearKey() => WebState.Settings.AiApiKeyProtected = "";

    private static string? GetKey()
    {
        var stored = WebState.Settings.AiApiKeyProtected;
        if (string.IsNullOrWhiteSpace(stored)) return null;
        try { return Unprotect(stored); } catch { return null; }
    }

    // DPAPI（当前用户范围）：直调 crypt32，不引额外包。加密结果只在本机本用户
    // 下能解开，settings.json 被拷走也读不出 Key。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DataBlob { public int CbData; public IntPtr PbData; }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr promptStruct, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, StringBuilder? description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr promptStruct, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    private const int CryptProtectUiForbidden = 0x1;

    private static string Protect(string plain)
    {
        var bytes = Encoding.UTF8.GetBytes(plain);
        var inBlob = new DataBlob { CbData = bytes.Length, PbData = Marshal.AllocHGlobal(bytes.Length) };
        try
        {
            Marshal.Copy(bytes, 0, inBlob.PbData, bytes.Length);
            if (!CryptProtectData(ref inBlob, "JiqingAiKey", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var outBlob))
                throw new InvalidOperationException(Loc.T("加密保存 Key 失败。", "Failed to save the key encrypted."));
            try
            {
                var enc = new byte[outBlob.CbData];
                Marshal.Copy(outBlob.PbData, enc, 0, outBlob.CbData);
                return Convert.ToBase64String(enc);
            }
            finally { LocalFree(outBlob.PbData); }
        }
        finally { Marshal.FreeHGlobal(inBlob.PbData); }
    }

    private static string Unprotect(string base64)
    {
        var bytes = Convert.FromBase64String(base64);
        var inBlob = new DataBlob { CbData = bytes.Length, PbData = Marshal.AllocHGlobal(bytes.Length) };
        try
        {
            Marshal.Copy(bytes, 0, inBlob.PbData, bytes.Length);
            if (!CryptUnprotectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var outBlob))
                throw new InvalidOperationException(Loc.T("Key 解密失败。", "Failed to decrypt the key."));
            try
            {
                var plain = new byte[outBlob.CbData];
                Marshal.Copy(outBlob.PbData, plain, 0, outBlob.CbData);
                return Encoding.UTF8.GetString(plain);
            }
            finally { LocalFree(outBlob.PbData); }
        }
        finally { Marshal.FreeHGlobal(inBlob.PbData); }
    }

    // ---------------- 接口调用 ----------------

    public sealed record CallResult(bool Ok, string Text, string Error);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>接口地址归一化：用户填到域名或 /v1 都行，末尾统一补 /chat/completions。</summary>
    public static string ChatUrlOf(string baseUrl)
    {
        var u = (baseUrl ?? "").Trim().TrimEnd('/');
        if (u.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return u;
        return u + "/chat/completions";
    }

    /// <summary>
    /// 单次调用、失败即回：不重试风暴。error 全是人话（未配置/连不上/接口报错/
    /// 回复看不懂），调用方直接展示，AI 挂了不拖累任何本体功能。
    /// </summary>
    public static async Task<CallResult> ChatAsync(string system, string user)
    {
        if (!Configured) return new CallResult(false, "", Loc.T("还没配置 AI：先去「设置 → AI 分析」填上接口地址和你的 API Key。", "AI is not configured yet: go to Settings → AI analysis and fill in the endpoint and your API key."));
        var key = GetKey();
        if (key == null) return new CallResult(false, "", Loc.T("保存的 API Key 读不出来了（可能换了 Windows 用户），请去设置里重新填一次。", "The saved API key can no longer be read (you may have switched Windows users) — please enter it again in Settings."));
        try
        {
            var payload = new
            {
                model = WebState.Settings.AiModel.Trim(),
                messages = new[]
                {
                    new { role = "system", content = system },
                    new { role = "user", content = user }
                },
                temperature = 0.3,
                stream = false
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, ChatUrlOf(WebState.Settings.AiBaseUrl));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                return new CallResult(false, "", Loc.T($"AI 接口返回了错误（HTTP {(int)resp.StatusCode}）。常见原因：Key 不对、模型名不对、或账户没余额。", $"The AI endpoint returned an error (HTTP {(int)resp.StatusCode}). Common causes: wrong key, wrong model name, or no balance left."));
            var text = AiAdvisor.ExtractContent(body);
            return text == null
                ? new CallResult(false, "", Loc.T("AI 回复的格式看不懂（接口可能不兼容 OpenAI 格式），换个接口或模型试试。", "The AI reply was in a format I cannot parse (the endpoint may not be OpenAI-compatible) — try another endpoint or model."))
                : new CallResult(true, text, "");
        }
        catch (TaskCanceledException)
        {
            return new CallResult(false, "", Loc.T("AI 接口超时了（60 秒没回应），网络或服务商那边的问题，稍后再试。", "The AI endpoint timed out (no reply in 60 seconds) — a network or provider issue; try again later."));
        }
        catch (HttpRequestException)
        {
            return new CallResult(false, "", Loc.T("连不上 AI 接口，检查一下网络和接口地址。", "Cannot reach the AI endpoint — check your network and the endpoint address."));
        }
        catch (Exception ex)
        {
            StartupLog.LogException("AI 调用失败", ex);
            return new CallResult(false, "", Loc.T("AI 调用出了问题，已记进诊断日志，本体功能不受影响。", "The AI call ran into a problem; it was written to the diagnostic log and the rest of the app is unaffected."));
        }
    }

    // ---------------- 落点 A：扫描解读 ----------------

    public sealed record InterpretResult(bool Ok, string Text, string Error, List<string> Conflicts);

    public static async Task<InterpretResult> InterpretScanAsync()
    {
        if (WebState.LastScan.Count == 0)
            return new InterpretResult(false, "", Loc.T("还没有扫描结果，先扫描一次再让 AI 解读。", "There is no scan result yet — run a scan first, then ask the AI to interpret it."), new());
        var (system, user) = AiAdvisor.BuildScanSummaryPrompt(WebState.LastScan, WebState.Settings.AiRedactPaths);
        var call = await ChatAsync(system, user);
        if (!call.Ok) return new InterpretResult(false, "", call.Error, new());
        // 冲突兜底：三档（仅报告）项的名字若被 AI 在同一句里建议清理，逐条标出
        var protectedNames = WebState.LastScan.Where(i => i.Rule.Tier == Tier.Three).Select(i => i.Rule.Name).ToList();
        var conflicts = AiAdvisor.CheckScanConflicts(call.Text, protectedNames);
        return new InterpretResult(true, call.Text, "", conflicts);
    }

    // ---------------- 落点 B：选中行提问 ----------------

    public sealed record AskResult(bool Ok, string Text, string Error, AiAdvisor.Verdict Verdict, bool Conflict, string ConflictNote);

    public static async Task<AskResult> AskRuleAsync(ItemScanResult item)
    {
        var verdict = AiAdvisor.VerdictForRule(item.Rule, item.DisabledReason);
        var samples = item.Files.Take(5).Select(f => f.Path).ToList();
        // 经验库条文（v0.3.4）：规则命中的条文拼进提示词，AI 照条文断案不自由发挥
        var experience = ExperienceRules.AdviceText(ExperienceRules.MatchForRule(item.Rule));
        var (system, user) = AiAdvisor.BuildAskRulePrompt(item, samples, WebState.Settings.AiRedactPaths, experience);
        var call = await ChatAsync(system, user);
        if (!call.Ok) return new AskResult(false, "", call.Error, verdict, false, "");
        bool conflict = AiAdvisor.CheckConflict(call.Text, verdict, out var note);
        return new AskResult(true, call.Text, "", verdict, conflict, note);
    }

    public static async Task<AskResult> AskPathAsync(string path, bool isDir, long size, int fileCount, int dirCount, string typeName, string timeText)
    {
        var verdict = AiAdvisor.VerdictForPath(path, isDir);
        // 经验库条文（v0.3.4）：路径命中的条文拼进提示词（如着色器代价话术、安装包缓存代价）
        var experience = ExperienceRules.AdviceText(ExperienceRules.Match(path));
        var (system, user) = AiAdvisor.BuildAskPathPrompt(path, isDir, size, fileCount, dirCount, typeName, timeText, WebState.Settings.AiRedactPaths, experience);
        var call = await ChatAsync(system, user);
        if (!call.Ok) return new AskResult(false, "", call.Error, verdict, false, "");
        bool conflict = AiAdvisor.CheckConflict(call.Text, verdict, out var note);
        return new AskResult(true, call.Text, "", verdict, conflict, note);
    }

    // ---------------- 空间分析整盘问 AI（v0.3.16.0） ----------------

    /// <summary>第一层总览：报告由 Bridge 从当前分析会话现取（BuildAiReport，
    /// 与导出报告同一份分层结构、同一脱敏口径），这里只拼提示词发一轮。
    /// 严禁在此拼全量文件清单——报告本身就是分层总览，量级受控。</summary>
    public static async Task<CallResult> AskAnalysisAsync(string reportMarkdown)
    {
        var (system, user) = AiAdvisor.BuildAnalysisOverviewPrompt(reportMarkdown, WebState.Settings.AiRedactPaths);
        return await ChatAsync(system, user);
    }

    /// <summary>下钻续问：只发点名那一项的明细报告（BuildItemReport）。</summary>
    public static async Task<CallResult> AskAnalysisDirAsync(string itemReportMarkdown)
    {
        var (system, user) = AiAdvisor.BuildAnalysisDrillPrompt(itemReportMarkdown, WebState.Settings.AiRedactPaths);
        return await ChatAsync(system, user);
    }

    // ---------------- 用户文件区 ----------------

    /// <summary>
    /// 本次解锁状态：AI 讲解成功后置 true，只活在进程内存里——关掉软件即失效，
    /// 下次打开要重新听一次讲解才能勾选（用户定版：按次授权、非永久开关）。
    /// </summary>
    public static bool UserFilesUnlocked { get; private set; }

    public sealed class UserFileEntry
    {
        public required string RootLabel { get; init; }
        public required string Path { get; init; }
        public required string Name { get; init; }
        public required bool IsDir { get; init; }
        public required long Size { get; init; }
        public string TimeText { get; init; } = "";
    }

    public sealed class UserFolderInfo
    {
        public required string Label { get; init; }
        public required string RootPath { get; init; }
        public required long TotalSize { get; init; }
        public List<UserFileEntry> Items { get; } = new();
    }

    /// <summary>照片/文档/下载三个系统已知文件夹；不存在的跳过（不编造路径）。</summary>
    public static List<(string Label, string Path)> UserFolderRoots()
    {
        var roots = new List<(string, string)>();
        void Add(string label, string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path)) roots.Add((label, path!));
        }
        Add(Loc.T("照片", "Photos"), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        Add(Loc.T("文档", "Documents"), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Add(Loc.T("下载", "Downloads"), DownloadsPath());
        return roots;
    }

    private static string? DownloadsPath()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            var v = key?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") as string;
            if (!string.IsNullOrWhiteSpace(v)) return Environment.ExpandEnvironmentVariables(v);
        }
        catch { }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return profile.Length > 0 ? Path.Combine(profile, "Downloads") : null;
    }

    /// <summary>
    /// 枚举三个文件夹的构成：引擎 DirectoryWalker 只读遍历＋BuildTree 聚合，
    /// 每夹取最大 25 项（子文件夹按总量、文件按大小）。纯元数据，不读内容。
    /// </summary>
    public static Task<List<UserFolderInfo>> ScanUserFoldersAsync() => Task.Run(() =>
    {
        var result = new List<UserFolderInfo>();
        foreach (var (label, root) in UserFolderRoots())
        {
            var info = new UserFolderInfo { Label = label, RootPath = root, TotalSize = 0 };
            try
            {
                var raw = DirectoryWalker.Walk(root);
                var tree = SpaceAnalyzer.BuildTree(root, raw);
                info = new UserFolderInfo { Label = label, RootPath = root, TotalSize = tree.TotalSize };
                var items = new List<UserFileEntry>();
                foreach (var d in tree.Children)
                    items.Add(new UserFileEntry
                    {
                        RootLabel = label, Path = d.FullPath, Name = d.Name, IsDir = true, Size = d.TotalSize,
                        TimeText = d.LastWriteUtc == DateTime.MinValue ? "" : d.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                    });
                foreach (var f in tree.Files)
                    items.Add(new UserFileEntry
                    {
                        RootLabel = label, Path = f.FullPath, Name = f.Name, IsDir = false, Size = f.Size,
                        TimeText = f.LastWriteUtc == DateTime.MinValue ? "" : f.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                    });
                info.Items.AddRange(items.OrderByDescending(i => i.Size).Take(25));
            }
            catch (Exception ex)
            {
                StartupLog.LogException($"用户文件区枚举失败（{label}）", ex);
            }
            result.Add(info);
        }
        return result;
    });

    /// <summary>用户文件讲解：成功才解锁本次勾选权限；失败只回人话、不解锁。</summary>
    public static async Task<CallResult> ExplainUserFilesAsync(List<UserFolderInfo> folders)
    {
        var data = folders.Select(f => (
            f.Label, f.RootPath, f.TotalSize,
            (IReadOnlyList<(string, bool, long, string)>)f.Items.Select(i => (i.Name, i.IsDir, i.Size, i.TimeText)).ToList()
        )).ToList();
        var (system, user) = AiAdvisor.BuildUserFilesPrompt(data, WebState.Settings.AiRedactPaths);
        var call = await ChatAsync(system, user);
        if (call.Ok) UserFilesUnlocked = true;
        return call;
    }

    /// <summary>
    /// 把用户勾选的文件/文件夹送去清理：不直接删——照空间分析「送去清理」的
    /// 同一口径，逐个过黑名单校验、收集文件、拼成一个手动清理项塞进 LastScan，
    /// 用户回首页勾选后照常走确认＋隔离区全流程。前置条件：本次已解锁。
    /// </summary>
    public static (bool Ok, string Error, int Count) SendUserFilesToClean(IReadOnlyList<string> paths)
    {
        if (!UserFilesUnlocked)
            return (false, Loc.T("先让 AI 讲一遍这些是什么，看完讲解这次才能勾选。", "Let the AI explain what these are first — after the explanation you can select them this time."), 0);
        var hits = new List<FileHit>();
        foreach (var path in paths)
        {
            if (PathSafety.IsBlacklisted(path, out var reason))
                return (false, Loc.T($"「{path}」在黑名单内，不能清理：{reason}", $"'{path}' is on the blacklist and cannot be cleaned: {reason}"), 0);
            if (Directory.Exists(path))
            {
                var (files, _) = Scanner.CollectTreeFiles(path);
                hits.AddRange(files);
            }
            else if (File.Exists(path))
            {
                var fi = new FileInfo(path);
                hits.Add(new FileHit { Path = path, Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc });
            }
        }
        if (hits.Count == 0) return (false, Loc.T("勾选的项里没有可清理的文件（可能已被移动或删除）。", "The selected items contain no cleanable files (they may have been moved or deleted)."), 0);
        var rule = new CleanRule
        {
            Id = "manual.userfiles", Name = Loc.T("手动选择（来自用户文件）", "Manually selected (from Your files)"), Group = Loc.T("手动清理", "Manual"), Tier = Tier.Two,
            DefaultChecked = true, Description = Loc.T("在「用户文件」区亲手挑出的文件/目录，照常走确认流程、先进极.后悔箱。", "Files/folders you picked by hand in the Your files area; they go through the usual confirmation flow and land in the Ji Regret Box first."),
            Cost = Loc.T("这些是你的个人文件，删前请再确认一遍确实不再需要。", "These are your personal files — before deleting, double-check that you really no longer need them.")
        };
        var item = new ItemScanResult { Rule = rule };
        item.Files.AddRange(hits);
        WebState.LastScan.RemoveAll(i => i.Rule.Id == "manual.userfiles");
        WebState.LastScan.Insert(0, item);
        return (true, "", hits.Count);
    }
}
