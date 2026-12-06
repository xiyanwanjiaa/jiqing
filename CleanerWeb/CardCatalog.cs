using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// 扫描结果 → 卡片 DTO：由 WPF 版 CleanCards.CardCatalog 平移（分组、专项卡合并、排序、默认勾选口径逐项一致），
/// 图标改字符串大类、徽标文案按 v0.1.6 现代化口径（一档=放心清、二档=需确认、三档=仅报告）。
/// </summary>
public static class CardCatalog
{
    private static readonly string[] GroupOrder =
        { "微信", "QQ", "影音娱乐", "显卡缓存", "系统", "系统更新", "浏览器", "应用缓存", "应用", "开发缓存", "残留", "手动清理" };

    public static string BadgeOf(int tier) => tier switch { 1 => "放心清", 2 => "需确认", _ => "仅报告" };

    /// <summary>
    /// 「因程序正在运行被整项跳过」的判定（v0.2.0.4 状态口径）：引擎跳过时 Files 为空
    /// 且 Warnings 里有一条「进程 X 正在运行，已跳过本项（关闭后可再扫）」。呈现层据此
    /// 把该项单独成态——跳过≠干净，卡面、折叠组与汇总计数都按此口径（引擎逻辑不动）。
    /// </summary>
    public static bool IsProcessSkipped(ItemScanResult item, out string procName)
    {
        procName = "";
        if (item.Files.Count > 0 || item.DisabledReason != null) return false;
        foreach (var w in item.Warnings)
        {
            var m = System.Text.RegularExpressions.Regex.Match(w, "^进程 (.+) 正在运行，已跳过本项");
            if (m.Success) { procName = m.Groups[1].Value; return true; }
        }
        return false;
    }

    public static List<CardDto> Build(List<ItemScanResult> scan, bool includeFiles)
    {
        var rows = scan.Select(item => ToRow(item, includeFiles)).ToList();
        // 三档只报告项的展示大小（v0.3.7）：按规则 Id 旁路传给 MakeCard，
        // 只喂卡面 SizeText，绝不进 TotalSize（那是「可清理」口径）
        var reportBytes = scan.Where(i => i.ReportBytes > 0)
            .ToDictionary(i => i.Rule.Id, i => i.ReportBytes);
        var byId = rows.ToDictionary(r => r.RuleId, r => r);
        var used = new HashSet<RowDto>();
        var cards = new List<CardDto>();

        void Special(string title, string desc, string icon, string appKey, params string[] ids)
        {
            var members = ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
            if (members.Count == 0) return;
            foreach (var m in members) used.Add(m);
            cards.Add(MakeCard(title, desc, icon, appKey, members, reportBytes));
        }

        Special("微信专项", "聊天缓存一档清，聊天图片视频与接收文件二档单独确认；聊天记录永不碰。",
            "chat", "wechat", "wechat.cache", "wechat.media", "wechat.files");
        Special("QQ专项", "聊天缓存一档清，聊天图片视频、群内容与接收文件二档单独确认；聊天记录永不碰。",
            "chat", "qq", "qq.cache", "qq.media", "qq.group", "qq.files");
        Special("显卡着色器缓存", "NVIDIA、Intel、AMD 与 DirectX 的着色器缓存，删后首次启动重新编译、短时卡顿。",
            "gpu", "", "gpu.nvidia.cache", "gpu.intel.cache", "gpu.d3d.cache", "gpu.amd.cache");
        Special("驱动安装残留", "驱动安装程序解压在系统盘根目录的残留文件夹，不是驱动本体。",
            "chip", "", "drivers.residue", "gpu.nvidia.downloader");
        Special("网易云音乐", "在线播放缓存；你下载的歌曲不在这里。",
            "music", "cloudmusic", "media.cloudmusic");

        foreach (var r in rows.Where(r => !used.Contains(r)))
            cards.Add(MakeCard(r.Name, r.Desc, IconForRule(r.RuleId) ?? IconForGroup(r.Group),
                AppKeyForRule(r.RuleId) ?? "", new List<RowDto> { r }, reportBytes));

        int GroupRank(CardDto c)
        {
            var g = c.Rows[0].Group;
            int i = Array.IndexOf(GroupOrder, g);
            return i < 0 ? 99 : i;
        }
        // 专项卡（多成员）在前，其余按组序 + 大小
        var ordered = cards
            .OrderByDescending(c => c.Rows.Count > 1)
            .ThenBy(GroupRank)
            .ThenByDescending(c => c.TotalSize)
            .ToList();
        for (int i = 0; i < ordered.Count; i++) ordered[i].Id = i;
        return ordered;
    }

    private static CardDto MakeCard(string title, string desc, string icon, string appKey, List<RowDto> members,
        IReadOnlyDictionary<string, long>? reportBytes = null)
    {
        var card = new CardDto { Title = title, Desc = desc, Icon = icon, AppKey = appKey, Rows = members };
        card.TotalSize = members.Sum(r => r.TotalSize);
        card.FileCount = members.Sum(r => r.FileCount);
        card.WorstTier = members.Where(r => r.HasContent).Select(r => r.Tier).DefaultIfEmpty(1).Max();
        card.BadgeText = BadgeOf(card.WorstTier);
        card.HasSkipped = members.Any(r => r.Skipped);
        // 只报告项的展示大小：仅当卡里没有可清理量时用来顶替「干净」二字
        long reportTotal = reportBytes == null ? 0
            : members.Sum(r => reportBytes.TryGetValue(r.RuleId, out var b) ? b : 0);
        if (card.TotalSize > 0) card.SizeText = Format.Bytes(card.TotalSize);
        else if (reportTotal > 0) card.SizeText = Format.Bytes(reportTotal);
        else if (card.HasSkipped && members.All(r => r.Skipped || !r.HasContent))
        {
            // 整卡没扫到东西且全是被跳过的：大字必须是跳过态，绝不许写「干净」
            card.SizeText = "已跳过";
            card.SkipText = members.First(r => r.Skipped).SkipText;
        }
        else card.SizeText = "干净";
        card.Visible = members.Any(r => r.HasContent);
        card.FoldClean = card.TotalSize == 0 && !card.HasSkipped
            && members.All(r => r.Note == null && r.DisabledReason == null && r.ReportLines.Count == 0);
        return card;
    }

    private static RowDto ToRow(ItemScanResult item, bool includeFiles)
    {
        var rule = item.Rule;
        bool canCheck = rule.Tier != Tier.Three && item.DisabledReason == null && (item.Files.Count > 0 || item.Note != null);
        bool skipped = IsProcessSkipped(item, out var proc);
        // 缩略图缓存的占用说明（呈现层补注，规则数据不动）：thumbcache_*.db 常年被
        // Explorer 锁着，删不掉的那部分走「占用跳过」，把这件事在项说明里讲清。
        string? note = item.DisabledReason ?? item.Note;
        if (rule.Id == "thumbcache")
            note = (note == null ? "" : note + " ") + "缩略图缓存由系统占用时会自动跳过，不影响使用。";
        var row = new RowDto
        {
            RuleId = rule.Id,
            Name = rule.Name,
            Group = rule.Group,
            Tier = (int)rule.Tier,
            BadgeText = BadgeOf((int)rule.Tier),
            TotalSize = item.TotalSize,
            // 三档只报告项的大小走 ReportBytes 纯展示口径（v0.3.7）：TotalSize
            // 保持 0，「可清理」总数一字节都不许混进报告项的量
            SizeText = item.TotalSize > 0 ? Format.Bytes(item.TotalSize)
                : item.ReportBytes > 0 ? Format.Bytes(item.ReportBytes) : "干净",
            FileCount = item.Files.Count,
            CountText = item.Files.Count > 0 ? $"{item.Files.Count} 个文件" : "",
            CanCheck = canCheck,
            Checked = rule.DefaultChecked && canCheck,
            HasContent = item.Files.Count > 0 || item.ReportLines.Count > 0 || item.Note != null || item.DisabledReason != null || item.Warnings.Count > 0,
            Skipped = skipped,
            SkipText = skipped ? $"已跳过 · {proc} 正在运行" : null,
            Note = note,
            DisabledReason = item.DisabledReason,
            Desc = rule.Description,
            Cost = rule.Cost,
            NeedsAdmin = rule.NeedsAdmin,
            SeparateConfirm = rule.SeparateConfirm,
            NoQuarantine = rule.NoQuarantine,
            Warnings = item.Warnings.ToList(),
            ReportLines = item.ReportLines.Take(200).ToList(),
        };
        if ((rule.Special is "big-logs" or "big-dumps") && item.Files.Count > 0)
            row.ConfirmNote = BuildBigLogConfirmNote(item);
        if (includeFiles)
            row.Files = item.Files.Take(200).Select(f => new FileSampleDto
            {
                Path = f.Path,
                SizeText = Format.Bytes(f.Size),
                Ext = Path.GetExtension(f.Path).ToLowerInvariant(),
                Icon = NodeOps.FileIconKind(Path.GetExtension(f.Path))
            }).ToList();
        return row;
    }

    /// <summary>
    /// 大日志单独确认的逐文件分流文案：口径与 WebCleanerService 清理执行严格
    /// 一致——used＝隔离区现有总量（确认时还没有本批新隔离，天然为 0 起算），
    /// 命中文件已按大小降序，逐个用引擎 DecideOversizedLogDisposal 判定并
    /// 累计隔离侧用量。两条清单分开列，直删侧逐个带路径与大小，不许含糊。
    /// </summary>
    private static string BuildBigLogConfirmNote(ItemScanResult item)
    {
        long cap = (long)(WebState.Settings.QuarantineCapGB * 1024d * 1024 * 1024);
        long used = WebState.Quarantine.TotalQuarantinedBytes();
        var q = new List<string>();
        var d = new List<string>();
        foreach (var f in item.Files)
        {
            if (SpecialJudges.DecideOversizedLogDisposal(f.Size, cap, used)
                == SpecialJudges.OversizedLogDisposal.Quarantine)
            { q.Add($"· {f.Path}（{Format.Bytes(f.Size)}）"); used += f.Size; }
            else d.Add($"· {f.Path}（{Format.Bytes(f.Size)}）");
        }
        var parts = new List<string>();
        if (q.Count > 0)
            parts.Add($"以下文件进隔离区（保留 {WebState.Settings.RetentionDays} 天，期间可还原）：\n" + string.Join("\n", q));
        if (d.Count > 0)
            parts.Add($"以下文件超过隔离区上限（{WebState.Settings.QuarantineCapGB:F0} GB）的可收范围，将直接删除、不进隔离区、不可恢复：\n" + string.Join("\n", d));
        return string.Join("\n\n", parts);
    }

    /// <summary>
    /// 分组兜底图标（v0.3.7.1 图标统一）：一组一图、按内容对位——系统=齿轮、
    /// 浏览器=地球、缓存=盒子、显卡=显卡、游戏=手柄、社交=气泡；不再出现
    /// 「浏览器顶着文件图标」「游戏/显卡/应用缓存全落文件夹」的错位。
    /// </summary>
    private static string IconForGroup(string group) => group switch
    {
        "系统" or "系统更新" => "system",
        "浏览器" => "globe",
        "开发缓存" => "code",
        "影音娱乐" => "music",
        "显卡缓存" => "gpu",
        "游戏" => "game",
        "应用缓存" => "box",
        "应用" => "app",
        "残留" => "hidden",
        "微信" or "QQ" or "Discord" or "LINE" or "Slack" or "Teams" or "Telegram"
            or "WhatsApp" or "企业微信" or "钉钉" or "飞书" => "chat",
        _ => "folder"
    };

    /// <summary>
    /// 单规则卡的对位语义图标（v0.2.2，用户点名「其他的也对应上」）：逐条规则给
    /// 与内容对应的图形，不再整组共用一个符号。未列出的回落分组图标。
    /// </summary>
    private static string? IconForRule(string ruleId) => ruleId switch
    {
        "temp.user" or "temp.system" => "temp",
        "logs.system" => "doc",
        "logs.oversized" => "doc",
        "dumps.oversized" => "memory",
        "prefetch" => "system",
        "wu.download" => "update",
        "deliveryopt" => "download",
        "dev.vscode.ipch" => "code",
        "app.adobe.mediacache" => "video",
        "app.jianying.cache" => "video",
        "app.capcut.cache" => "video",
        "app.crash" => "memory",
        "recyclebin" => "trash",
        "thumbcache" => "image",
        "shortcuts.invalid" => "link",
        "uninstall.orphans" => "app",
        "versions.old" => "history",
        "empty.dirs" => "folder",
        "windows.old" => "system",
        "sys.dumps" => "memory",
        "sys.fontcache" => "font",
        "sys.searchindex" => "search",
        "sys.rdpcache" => "monitor",
        "defender.history" or "defender.sigbackup" => "shield",
        "store.cache" or "store.localcache" => "store",
        "sys.dlprogfiles" => "download",
        "app.doubao.update" => "update",
        "app.lghub.depots" => "archive",
        "app.lghub.cache" => "box",
        // v0.3.6 吸收批：日志类 doc、远控类 monitor、播放/会议类 video，其余按内容对位
        "app.powertoys.logs" => "doc",
        // v0.3.7.1 图标统一补对位：视频站/视频应用归 video、日志归 doc，不再落组兜底
        "media.bilibili.cache" or "media.tencentvideo.cache" => "video",
        "media.spotify" => "music",
        "app.riot.logs" => "doc",
        "app.zoom.cache" => "video",
        "app.obs.logs" => "video",
        "app.vlc.cache" => "video",
        "app.teamviewer.logs" or "app.anydesk.logs" => "monitor",
        // v0.3.7.5 网盘/云存储成组归云朵：此前五条落应用缓存组盒子、两条
        // 顶 doc、两条顶 archive，用户点名「阿里云盘缓存」问网盘没图标。
        // 坚果云/OneDrive 虽是日志条目，产品身份是云盘，与同类同图优先于
        // 按文件形态归 doc；Dropbox/Google Drive 同理离 archive 归云朵。
        "app.aliyundrive.cache" or "app.quark.cache" or "app.quark.profilecache"
            or "app.baidunetdisk.cache" or "app.thunder.vodcache"
            or "app.onedrive.logs" or "app.nutstore.logs"
            or "app.dropbox.logs" or "app.googledrive.cache" => "cloud",
        // v0.3.7.5 WPS 归文档类：与 LibreOffice/Foxit/Sumatra 三条 doc 同组，
        // 不再单独落应用缓存组盒子（办公文档类自此全组同图）
        "app.wps.webcache" => "doc",
        "app.sumatra.cache" or "app.foxit.cache" or "app.libreoffice.cache" => "doc",
        "app.claudecode.cache" => "code",
        "app.samsungmagician.cache" => "drive",
        // v0.3.7.9 B 站狩猎批：会议类归 video（同 Zoom）、纯日志归 doc
        // （同 Riot/PowerToys 日志）；三条三档仅报告项不单列，走「残留」
        // 分组兜底，与 Dell 快照/模拟器数据两条先例一致
        "social.wemeet.logs" => "video",
        "app.davinci.logs" => "doc",
        "app.filmora.logs" => "video",
        // v0.3.8：QQ 拼音词库备份归 doc（词库文件）；WPS 云文档副本是三档
        // 仅报告项，不单列，走「残留」分组兜底（同 .7.9 三条先例）
        "app.qqpinyin.dictbackup" => "doc",
        _ => null
    };

    /// <summary>
    /// 单规则卡的应用品牌键（v0.2.2）：应用类卡带品牌键，前端据此懒取真图标；
    /// 开发组其余规则（npm/pnpm 等）没有面向用户的品牌图标，留空走语义图标。
    /// </summary>
    private static string? AppKeyForRule(string ruleId) => ruleId switch
    {
        _ when ruleId.StartsWith("wechat.") => "wechat",
        _ when ruleId.StartsWith("qq.") => "qq",
        "browser.chrome.cache" or "browser.chrome.privacy" => "chrome",
        "browser.edge.cache" or "browser.edge.privacy" => "edge",
        "browser.firefox.cache" or "browser.firefox.privacy" => "firefox",
        "browser.brave.cache" => "brave",
        "browser.vivaldi.cache" => "vivaldi",
        "browser.chromium.cache" => "chromium",
        "media.cloudmusic" => "cloudmusic",
        "media.qqmusic" => "qqmusic",
        "social.telegram" => "telegram",
        "social.whatsapp" => "whatsapp",
        "social.dingtalk" => "dingtalk",
        "social.feishu" => "feishu",
        "social.wxwork" => "wxwork",
        "social.line" => "line",
        "app.jianying.cache" => "jianying",
        "app.capcut.cache" => "capcut",
        "dev.vscode.ipch" => "vscode",
        _ => null
    };
}
