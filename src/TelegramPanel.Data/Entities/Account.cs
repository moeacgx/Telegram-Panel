using System.ComponentModel.DataAnnotations.Schema;

namespace TelegramPanel.Data.Entities;

/// <summary>只有本次账号检测得到 Telegram 明确答复时才写入这些摘要。</summary>
public static class ConfirmedAccountStatus
{
    public const string Banned = "账号被封禁（Telegram 已确认）";
    public const string Deleted = "账号已注销（Telegram 已确认）";
}

/// <summary>
/// 账号实体
/// </summary>
public class Account
{
    public int Id { get; set; }
    /// <summary>
    /// 用户可见的账号编号。删除账号后编号可被后续新账号复用；内部执行仍使用 Id。
    /// </summary>
    public int DisplayNumber { get; set; }

    public string Phone { get; set; } = null!;

    private string? _displayPhone;

    /// <summary>
    /// 格式化后的手机号（用于 UI 展示，不持久化），格式如：+86 13800138000
    /// 如果未通过 AccountManagementService 设置，则回退到 Phone 的值
    /// </summary>
    [NotMapped]
    public string DisplayPhone
    {
        get => _displayPhone ?? Phone;
        set => _displayPhone = value;
    }

    public long UserId { get; set; }

    /// <summary>
    /// 账号昵称（Telegram 显示名称）
    /// </summary>
    public string? Nickname { get; set; }
    public string? Username { get; set; }
    public string? Remark { get; set; }
    public string SessionPath { get; set; } = null!;
    public int ApiId { get; set; }
    public string ApiHash { get; set; } = null!;
    /// <summary>
    /// 首次绑定时的画像来源。实际连接使用已经保存的参数快照。
    /// </summary>
    public string? DeviceProfileKey { get; set; }

    /// <summary>首次绑定的机型、系统、应用版本和语言。旧数据在启动时补齐。</summary>
    public string? DeviceProfileSnapshot { get; set; }
    public bool IsActive { get; set; } = true;
    public int? CategoryId { get; set; }
    public int? ProxyId { get; set; }
    public bool UseGlobalProxy { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime LastSyncAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// 通过 777000 系统通知最早消息时间估算的注册时间（非百分百准确）
    /// </summary>
    public DateTime? EstimatedRegistrationAt { get; set; }

    /// <summary>
    /// 最近一次尝试估算注册时间的时间（UTC）
    /// </summary>
    public DateTime? EstimatedRegistrationCheckedAtUtc { get; set; }

    /// <summary>
    /// 最后一次登录 Telegram 的时间（UTC），用于风控检查
    /// </summary>
    public DateTime? LastLoginAt { get; set; }

    /// <summary>
    /// Telegram 状态检测结果摘要（用于页面刷新后仍可展示上次检测结论）
    /// </summary>
    public string? TelegramStatusSummary { get; set; }

    /// <summary>
    /// Telegram 状态检测详情（错误码/原因等）
    /// </summary>
    public string? TelegramStatusDetails { get; set; }

    /// <summary>
    /// Telegram 状态检测是否成功（Ok）
    /// </summary>
    public bool? TelegramStatusOk { get; set; }

    /// <summary>
    /// Telegram 状态检测时间（UTC）
    /// </summary>
    public DateTime? TelegramStatusCheckedAtUtc { get; set; }

    /// <summary>
    /// 二级密码（两步验证密码），用于系统保存以便后续修改
    /// </summary>
    public string? TwoFactorPassword { get; set; }

    /// <summary>Telegram 已受理的二级密码重置申请截止时间，到期后仍需确认重置。</summary>
    public DateTimeOffset? TwoFactorResetUntilUtc { get; set; }

    /// <summary>Telegram 已完成重置，等待用户设置新二级密码。</summary>
    public bool TwoFactorResetReady { get; set; }

    /// <summary>
    /// 账号当前已同步的频道数量（用于列表展示，不持久化）
    /// </summary>
    [NotMapped]
    public int ChannelCount { get; set; }

    /// <summary>
    /// 账号当前已同步的群组数量（用于列表展示，不持久化）
    /// </summary>
    [NotMapped]
    public int GroupCount { get; set; }

    // 导航属性
    public AccountCategory? Category { get; set; }
    public OutboundProxy? Proxy { get; set; }
    public ICollection<Channel> Channels { get; set; } = new List<Channel>();
    public ICollection<AccountChannel> AccountChannels { get; set; } = new List<AccountChannel>();
    public ICollection<Group> Groups { get; set; } = new List<Group>();
    public ICollection<AccountGroup> AccountGroups { get; set; } = new List<AccountGroup>();
}
