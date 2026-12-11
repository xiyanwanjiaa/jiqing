using CleanerEngine;

namespace CleanerWeb;

/// <summary>
/// 扫描结果 → 卡片 DTO：由 WPF 版 CleanCards.CardCatalog 平移（分组、专项卡合并、排序、默认勾选口径逐项一致），
/// 图标改字符串大类、徽标文案按 v0.1.6 现代化口径（一档=放心清、二档=需确认、三档=仅报告）。
/// </summary>
public static class CardCatalog
{
    // 组序按行内 Group 文案匹配：双语模式下 RowDto.Group 已本地化，故中英两套
    // 组名都列进来（v0.3.9.0），排名语义不变。
    private static readonly string[] GroupOrder =
        { "微信", "QQ", "影音娱乐", "显卡缓存", "系统", "系统更新", "浏览器", "应用缓存", "应用", "开发缓存", "残留", "手动清理",
          "WeChat", "Media & Entertainment", "GPU Cache", "System", "Windows Update", "Browsers", "App Cache", "Apps", "Developer Cache", "Leftovers", "Manual" };

    public static string BadgeOf(int tier) => tier switch
    {
        1 => Loc.T("放心清", "Safe to clean"),
        2 => Loc.T("需确认", "Check first"),
        _ => Loc.T("仅报告", "Report only")
    };

    /// <summary>
    /// 「对应程序正在运行」的判定（v0.2.0.4 立、v0.3.17.0 改基）：旧口径靠解析
    /// 扫描跳过的警告文本；看删分离后扫描不再跳过，改读引擎 RunningGuards
    /// 名单——语义也随之变：不再是「已被跳过」，而是「清理时若仍在运行将
    /// 跳过」。仅供扫描历史汇总计数用；卡面行不再进跳过态（清单照常显示）。
    /// </summary>
    public static bool IsProcessSkipped(ItemScanResult item, out string procName)
    {
        procName = item.RunningGuards.Count > 0 ? item.RunningGuards[0] : "";
        return item.RunningGuards.Count > 0;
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

        void Special(string title, string titleEn, string desc, string descEn, string icon, string appKey, params string[] ids)
        {
            var members = ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
            if (members.Count == 0) return;
            foreach (var m in members) used.Add(m);
            cards.Add(MakeCard(Loc.T(title, titleEn), Loc.T(desc, descEn), icon, appKey, members, reportBytes));
        }

        // QQ/微信专项卡自 v0.3.19.0 起不在首页出现：专清族在扫描层就被
        // 排除（WebCleanerService.ScanSetAsync），本方法永远收不到它们；
        // 这里也不再留合并调用——专清页走 BuildChat，两边结构上彻底分开，
        // 不许靠「扫了但藏起来」假装切割。
        Special("显卡着色器缓存", "GPU shader cache", "NVIDIA、Intel、AMD 与 DirectX 的着色器缓存，删后首次启动重新编译、短时卡顿。",
            "Shader caches for NVIDIA, Intel, AMD and DirectX. They recompile on the next launch — briefly slower.",
            "gpu", "", "gpu.nvidia.cache", "gpu.intel.cache", "gpu.d3d.cache", "gpu.amd.cache");
        Special("驱动安装残留", "Driver installer leftovers", "驱动安装程序解压在系统盘根目录的残留文件夹，不是驱动本体。",
            "Folders driver installers extracted at the system drive root — leftovers, not the drivers themselves.",
            "chip", "", "drivers.residue", "gpu.nvidia.downloader");
        Special("网易云音乐", "NetEase Cloud Music", "在线播放缓存；你下载的歌曲不在这里。",
            "Streaming playback cache; songs you downloaded are not here.",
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

    /// <summary>
    /// 专清页卡片构建（v0.3.19.0）：只吃专清族的扫描结果（LastChatScan），
    /// 按引擎 ChatDataFamily 的分区名单分三区——QQ 可清合并成一张卡（行
    /// 带卡面日期三模式、按账号出数，与首页时代的专项卡同形态）；仅报告
    /// 四项（群文件、接收文件、消息备份、聊天数据库）各自单独成卡进报告
    /// 区，与可清卡分开摆；微信可清合并成一张卡、radium 报告卡单跟其后。
    /// 行 DTO 与首页共用 ToRow（替代根、账号、三模式下发同一口径）。
    /// </summary>
    public static ChatCardsDto BuildChat(List<ItemScanResult> scan)
    {
        var rows = scan.Select(item => ToRow(item, includeFiles: false)).ToList();
        var reportBytes = scan.Where(i => i.ReportBytes > 0)
            .ToDictionary(i => i.Rule.Id, i => i.ReportBytes);
        var byId = rows.ToDictionary(r => r.RuleId, r => r);
        var dto = new ChatCardsDto();

        List<RowDto> Members(string[] ids) => ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();

        var qqClean = Members(ChatDataFamily.QqCleanIds);
        if (qqClean.Count > 0)
            dto.QqCards.Add(MakeCard(
                Loc.T("QQ", "QQ"),
                Loc.T("缓存与缩略图一档清，私聊/群图片视频二档单独确认（卡面可按月挑）；聊天记录永不碰。",
                      "Cache and thumbnails are tier 1; private/group images and videos are tier 2 with separate confirmation (pick by month on the card). Chat history is never touched."),
                "chat", "qq", qqClean, reportBytes));

        foreach (var id in ChatDataFamily.QqReportIds)
        {
            if (!byId.TryGetValue(id, out var row)) continue;
            dto.ReportCards.Add(MakeCard(row.Name, row.Desc,
                IconForRule(row.RuleId) ?? IconForGroup(row.Group),
                AppKeyForRule(row.RuleId) ?? "", new List<RowDto> { row }, reportBytes));
        }

        var wxClean = Members(ChatDataFamily.WechatCleanIds);
        if (wxClean.Count > 0)
            dto.WechatCards.Add(MakeCard(
                Loc.T("微信", "WeChat"),
                Loc.T("聊天缓存一档清，聊天图片、视频与接收文件二档单独确认；聊天记录永不碰。",
                      "Chat cache is tier 1; chat images, videos and received files are tier 2 with separate confirmation. Chat history is never touched."),
                "chat", "wechat", wxClean, reportBytes));
        foreach (var id in ChatDataFamily.WechatReportIds)
        {
            if (!byId.TryGetValue(id, out var row)) continue;
            dto.WechatCards.Add(MakeCard(row.Name, row.Desc,
                IconForRule(row.RuleId) ?? IconForGroup(row.Group),
                AppKeyForRule(row.RuleId) ?? "", new List<RowDto> { row }, reportBytes));
        }

        int next = 0;
        foreach (var c in dto.QqCards.Concat(dto.ReportCards).Concat(dto.WechatCards)) c.Id = next++;
        return dto;
    }

    private static CardDto MakeCard(string title, string desc, string icon, string appKey, List<RowDto> members,
        IReadOnlyDictionary<string, long>? reportBytes = null)
    {
        var card = new CardDto { Title = title, Desc = desc, Icon = icon, AppKey = appKey, Rows = members };
        // 卡级按账号汇总（v0.3.18.0）：各行账号量按名合并、字节降序。
        // Age30/月份桶一并合并（v0.3.29.0）免得卡级账号行丢字段；但
        // 「账号×模式」交集的权威口径在行级（卡里混着非四模式行时
        // 卡级 Age30 只是四模式行那部分），前端合计只认行级。
        card.Accounts = members.SelectMany(r => r.Accounts)
            .GroupBy(a => a.Name)
            .Select(g => new AccountDto
            {
                Name = g.Key,
                Bytes = g.Sum(a => a.Bytes),
                Count = g.Sum(a => a.Count),
                SizeText = Format.Bytes(g.Sum(a => a.Bytes)),
                Age30Bytes = g.Sum(a => a.Age30Bytes),
                Age30Count = g.Sum(a => a.Age30Count),
                Buckets = g.SelectMany(a => a.Buckets)
                    .GroupBy(b => b.Key)
                    .Select(bg => new ShaderBucketDto
                    {
                        Key = bg.Key,
                        Label = bg.First().Label,
                        Count = bg.Sum(b => b.Count),
                        Bytes = bg.Sum(b => b.Bytes),
                        SizeText = Format.Bytes(bg.Sum(b => b.Bytes)),
                    })
                    .OrderByDescending(b => b.Key, StringComparer.Ordinal).ToList(),
            })
            .OrderByDescending(a => a.Bytes).ToList();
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
            card.SizeText = Loc.T("已跳过", "Skipped");
            card.SkipText = members.First(r => r.Skipped).SkipText;
        }
        else card.SizeText = Loc.T("干净", "Clean");
        card.Visible = members.Any(r => r.HasContent);
        card.FoldClean = card.TotalSize == 0 && !card.HasSkipped
            && members.All(r => r.Note == null && r.DisabledReason == null && r.ReportLines.Count == 0);
        return card;
    }

    private static RowDto ToRow(ItemScanResult item, bool includeFiles)
    {
        var rule = item.Rule;
        bool canCheck = rule.Tier != Tier.Three && item.DisabledReason == null && (item.Files.Count > 0 || item.Note != null);
        // 看删分离（v0.3.17.0）：行不再有「进程跳过」态——清单照常显示，
        // RunningGuards 只经 Warnings 人话行呈现，跳过发生在清理执行时。
        bool skipped = false;
        // 缩略图缓存的占用说明（呈现层补注，规则数据不动）：thumbcache_*.db 常年被
        // Explorer 锁着，删不掉的那部分走「占用跳过」，把这件事在项说明里讲清。
        string? note = item.DisabledReason ?? item.Note;
        if (rule.Id == "thumbcache")
            note = (note == null ? "" : note + " ") + Loc.T("缩略图缓存由系统占用时会自动跳过，不影响使用。",
                "Thumbnail cache files locked by the system are skipped automatically — no impact on use.");
        // 按账号出数（v0.3.18.0）：命中按引擎标好的账号归属聚合。
        // v0.3.29.0：四模式规则的每个账号另算自己子集的 Age30 量与
        // 月份桶随行下发——前端算「选中账号×当前模式」交集必须精确，
        // 判定与整行 ShaderDto 同走引擎 ShaderCache，不许两处漂移。
        bool shaderRule = ShaderCache.IsShaderRule(rule.Id);
        var utcNow = DateTime.UtcNow;
        var accounts = item.Files.Where(f => f.Account.Length > 0)
            .GroupBy(f => f.Account)
            .Select(g =>
            {
                var sub = g.ToList();
                var dto = new AccountDto
                {
                    Name = g.Key,
                    Bytes = sub.Sum(f => f.Size),
                    Count = sub.Count,
                    SizeText = Format.Bytes(sub.Sum(f => f.Size)),
                };
                if (shaderRule)
                {
                    var age30 = ShaderCache.Filter(sub, ShaderCache.Mode.Age30, null, utcNow);
                    dto.Age30Bytes = age30.Sum(f => f.Size);
                    dto.Age30Count = age30.Count;
                    dto.Buckets = ShaderCache.Bucketize(sub).Select(b => new ShaderBucketDto
                    {
                        Key = b.Key,
                        Label = ShaderMonthLabel(b.Key),
                        Count = b.Count,
                        Bytes = b.Bytes,
                        SizeText = Format.Bytes(b.Bytes),
                    }).ToList();
                }
                return dto;
            })
            .OrderByDescending(a => a.Bytes).ToList();
        var row = new RowDto
        {
            RuleId = rule.Id,
            Name = Loc.Pick(rule.Name, rule.NameEn),
            Group = Loc.Pick(rule.Group, rule.GroupEn),
            Tier = (int)rule.Tier,
            BadgeText = BadgeOf((int)rule.Tier),
            TotalSize = item.TotalSize,
            // 三档只报告项的大小走 ReportBytes 纯展示口径（v0.3.7）：TotalSize
            // 保持 0，「可清理」总数一字节都不许混进报告项的量
            SizeText = item.TotalSize > 0 ? Format.Bytes(item.TotalSize)
                : item.ReportBytes > 0 ? Format.Bytes(item.ReportBytes) : Loc.T("干净", "Clean"),
            FileCount = item.Files.Count,
            CountText = item.Files.Count > 0 ? Loc.T($"{item.Files.Count} 个文件", $"{item.Files.Count} file(s)") : "",
            CanCheck = canCheck,
            Checked = rule.DefaultChecked && canCheck,
            HasContent = item.Files.Count > 0 || item.ReportLines.Count > 0 || item.Note != null || item.DisabledReason != null || item.Warnings.Count > 0,
            Skipped = skipped,
            SkipText = null,
            Note = note,
            DisabledReason = item.DisabledReason,
            Desc = Loc.Pick(rule.Description, rule.DescriptionEn),
            Cost = Loc.Pick(rule.Cost, rule.CostEn),
            NeedsAdmin = rule.NeedsAdmin,
            SeparateConfirm = rule.SeparateConfirm,
            NoQuarantine = rule.NoQuarantine,
            Warnings = item.Warnings.ToList(),
            ReportLines = item.ReportLines.Take(200).ToList(),
            // 路径三件呈现数据（v0.3.17.0）：默认路径不存在打标、用户已添加
            // 的替代根清单、是否允许添加（普通规则＋QQ 数据根报告组——它们
            // 的处理器同样认添加路径；其余 Special 自带落点逻辑，不开放
            // 以免填了不生效。v0.3.18.0 起报告组由引擎 QqReportSpecials 统管）
            PathsMissing = item.NoTargetDirFound,
            ExtraRoots = ExtraRootSharing.UnionRoots(rule.Id),
            CanAddPath = string.IsNullOrEmpty(rule.Special) || ExtraRoots.QqReportSpecials.Contains(rule.Special),
            Accounts = accounts,
        };
        // 日期三模式（v0.3.9.0 着色器立、v0.3.10.0 扩 QQ 群文件）：分桶与
        // 默认模式子集量随行下发，前端按当前所选模式渲染大小；清理时
        // 回传模式，宿主同口径裁剪。名单以引擎 ShaderCache.RuleIds 为准。
        if (ShaderCache.IsShaderRule(rule.Id) && item.Files.Count > 0)
            row.Shader = BuildShaderDto(item);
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
            parts.Add(Loc.T($"以下文件进极.后悔箱（保留 {WebState.Settings.RetentionDays} 天，期间可还原）：\n" + string.Join("\n", q),
                $"These files go to Ji Regret Box (kept {WebState.Settings.RetentionDays} days, restorable):\n" + string.Join("\n", q)));
        if (d.Count > 0)
            parts.Add(Loc.T($"以下文件超过极.后悔箱上限（{WebState.Settings.QuarantineCapGB:F0} GB）的可收范围，将直接删除、不进极.后悔箱、不可恢复：\n" + string.Join("\n", d),
                $"These files exceed what the Ji Regret Box cap ({WebState.Settings.QuarantineCapGB:F0} GB) can hold and will be deleted directly — not held in the Ji Regret Box, not recoverable:\n" + string.Join("\n", d)));
        return string.Join("\n\n", parts);
    }

    /// <summary>着色器缓存行 DTO（v0.3.9.0）：月份桶（本地年月、大小降序口径见
    /// 引擎 Bucketize）＋默认模式（仅删 30 天前）的子集量；前端据此算展示大小。</summary>
    private static ShaderDto BuildShaderDto(ItemScanResult item)
    {
        var utcNow = DateTime.UtcNow;
        var age30 = ShaderCache.Filter(item.Files, ShaderCache.Mode.Age30, null, utcNow);
        // 上次选定的模式随 DTO 下发（v0.3.18.0）：前端无会话态时以此播种，
        // 选过一次就记住，不再每次回默认。
        WebState.Settings.ShaderModes.TryGetValue(item.Rule.Id, out var pref);
        return new ShaderDto
        {
            SavedMode = pref?.Mode ?? "",
            SavedMonths = pref?.Months.ToList() ?? new List<string>(),
            Buckets = ShaderCache.Bucketize(item.Files).Select(b => new ShaderBucketDto
            {
                Key = b.Key,
                Label = ShaderMonthLabel(b.Key),
                Count = b.Count,
                Bytes = b.Bytes,
                SizeText = Format.Bytes(b.Bytes),
            }).ToList(),
            Age30Bytes = age30.Sum(f => f.Size),
            Age30Count = age30.Count,
            TotalBytes = item.TotalSize,
            TotalCount = item.Files.Count,
        };
    }

    /// <summary>月份键 yyyy-MM 的人话标签：中文「2026年11月」/ 英文「Nov 2026」。</summary>
    private static string ShaderMonthLabel(string key)
    {
        if (key.Length != 7 || !int.TryParse(key.AsSpan(0, 4), out var y) || !int.TryParse(key.AsSpan(5, 2), out var m))
            return key;
        if (!Loc.En) return $"{y}年{m}月";
        string[] months = { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };
        return m is >= 1 and <= 12 ? $"{months[m - 1]} {y}" : key;
    }

    /// <summary>
    /// 分组兜底图标（v0.3.7.1 图标统一）：一组一图、按内容对位——系统=齿轮、
    /// 浏览器=地球、缓存=盒子、显卡=显卡、游戏=手柄、社交=气泡；不再出现
    /// 「浏览器顶着文件图标」「游戏/显卡/应用缓存全落文件夹」的错位。
    /// </summary>
    private static string IconForGroup(string group) => group switch
    {
        "系统" or "系统更新" or "System" or "Windows Update" => "system",
        "浏览器" or "Browsers" => "globe",
        "开发缓存" or "Developer Cache" => "code",
        "影音娱乐" or "Media & Entertainment" => "music",
        "显卡缓存" or "GPU Cache" => "gpu",
        "游戏" or "Games" => "game",
        "应用缓存" or "App Cache" => "box",
        "应用" or "Apps" => "app",
        "残留" or "Leftovers" => "hidden",
        "微信" or "QQ" or "Discord" or "LINE" or "Slack" or "Teams" or "Telegram"
            or "WhatsApp" or "企业微信" or "钉钉" or "飞书"
            or "WeChat" or "WeCom" or "DingTalk" or "Feishu" => "chat",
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
