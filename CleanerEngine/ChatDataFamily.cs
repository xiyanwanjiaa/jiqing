namespace CleanerEngine;

/// <summary>
/// QQ/微信「专清族」的单一事实源（v0.3.19.0）：QQ 与个人微信的聊天数据
/// 规则自成一族——不进首页扫描（不扫、不计数、不留入口），只活在侧边栏
/// 的「QQ/微信专清」页里、由用户自己选根、自己点扫描（用户 2026-12-08
/// 逐条定型）。族的划分只认规则 Id 前缀 qq. / wechat.：腾讯系其它产品
/// （企业微信 social.wxwork、QQ 音乐、QQ 浏览器、腾讯视频、电脑管家、
/// WeGame、腾讯会议）不是聊天数据根，不入族、仍留在首页。
/// 分区名单是呈现口径：可清区（带卡面日期三模式的聊天图片/视频等）与
/// 仅报告区（聊天数据库、消息备份、接收文件、群文件——只报大小、永不
/// 给删除入口）分开摆。名单完整性由自测钉死：现行规则里每个专清族成员
/// 必须恰好落在一个分区里，不许有规则被漏在族外或两区重复。
/// </summary>
public static class ChatDataFamily
{
    /// <summary>是否专清族成员：规则 Id 以 qq. 或 wechat. 开头。</summary>
    public static bool IsFamily(string ruleId) =>
        ruleId.StartsWith("qq.", StringComparison.OrdinalIgnoreCase)
        || ruleId.StartsWith("wechat.", StringComparison.OrdinalIgnoreCase);

    /// <summary>QQ 可清区成员（专清页 QQ 分区合并成一张卡，呈现顺序即此序）。
    /// v0.3.21.0 补 NT 版图片/视频（长在经典账号夹的 nt_qq 内，同一数据根）。</summary>
    public static readonly string[] QqCleanIds =
        { "qq.cache", "qq.chat.images", "qq.chat.videos", "qq.thumbnails", "qq.group.images", "qq.group.videos",
          "qq.nt.images", "qq.nt.videos" };

    /// <summary>QQ 仅报告区成员（各自单独成卡，只报大小、永不给删除入口）。
    /// v0.3.21.0 补 NT 版文件/语音/表情/数据库与经典版语音——全是聊天内容
    /// 本体或唯一副本，只有 NT 图片/视频两个例外进可清区。</summary>
    public static readonly string[] QqReportIds =
        { "qq.group.files", "qq.files", "qq.msgbackup", "qq.databases",
          "qq.nt.files", "qq.nt.voices", "qq.nt.emoji", "qq.nt.databases", "qq.audio" };

    /// <summary>微信可清区成员（专清页微信分区合并成一张卡）。</summary>
    public static readonly string[] WechatCleanIds =
        { "wechat.cache", "wechat.chat.images", "wechat.chat.videos", "wechat.files" };

    /// <summary>微信仅报告成员（各自单独成卡摆在微信分区）：迁移数据与
    /// 备份（v0.3.21.0 按用户真机结构新立）、小程序运行时 radium 压尾。</summary>
    public static readonly string[] WechatReportIds =
        { "wechat.migrate", "wechat.backup", "wechat.radium" };

    /// <summary>全族成员（分区名单的并集，顺序＝QQ 可清＋QQ 报告＋微信可清＋微信报告）。</summary>
    public static readonly string[] AllIds =
        QqCleanIds.Concat(QqReportIds).Concat(WechatCleanIds).Concat(WechatReportIds).ToArray();

    /// <summary>
    /// 按账号裁剪文件清单（v0.3.29.0 账号可勾选）：用户在卡面上勾了哪
    /// 几个账号，清理就只碰这几个号。selectedNames 为 null（没选过）或
    /// 覆盖了清单里全部账号（全选）时原样返回全量——含无账号归属的
    /// 文件，与旧整行清理口径一致；子集时只留 Account 在选中集合内的
    /// 文件，无账号归属的文件一律不清理（宁可少删：说不清是哪个号的，
    /// 不许顺手带走）。空选＝空集。账号名按原样精确匹配（前端回传的
    /// 就是扫描下发的账号名，不做大小写折叠，免得两个号串账）。
    /// </summary>
    public static List<FileHit> FilterByAccounts(IEnumerable<FileHit> files, IReadOnlyCollection<string>? selectedNames)
    {
        var list = files as List<FileHit> ?? files.ToList();
        if (selectedNames == null) return new List<FileHit>(list);
        var set = new HashSet<string>(selectedNames, StringComparer.Ordinal);
        var accounts = new HashSet<string>(
            list.Where(f => f.Account.Length > 0).Select(f => f.Account), StringComparer.Ordinal);
        // 全选（且清单里确实有账号归属）＝没做账号过滤，原样全量；
        // 清单里一个账号都没有却传了选择，说明选择已对不上本次扫描，
        // 按子集口径宁可不清，不许把无归属文件整行带走。
        if (accounts.Count > 0 && accounts.IsSubsetOf(set)) return new List<FileHit>(list);
        return list.Where(f => f.Account.Length > 0 && set.Contains(f.Account)).ToList();
    }
}
