namespace TelegramPanel.Data.Entities;

/// <summary>
/// Bot 加入的频道（用于管理“非创建者频道”）
/// </summary>
public class BotChannel
{
    public const string PublicLinkLostCode = "PUBLIC_LINK_LOST";

    public int Id { get; set; }
    public long TelegramId { get; set; }
    public long? AccessHash { get; set; }
    public string Title { get; set; } = null!;
    public string? Username { get; set; }
    public bool IsBroadcast { get; set; }
    public int MemberCount { get; set; }
    public string? About { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime SyncedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// 最近一次有结论的检测：true=正常，false=需复核（含旧版异常），null=未检测。
    /// </summary>
    public bool? ChannelStatusOk { get; set; }

    /// <summary>
    /// 最近一次频道状态检测时间（UTC）
    /// </summary>
    public DateTime? ChannelStatusCheckedAtUtc { get; set; }

    /// <summary>
    /// 需复核的原因。旧版探测失败记录不代表公开链接已丢失。
    /// </summary>
    public string? ChannelStatusError { get; set; }

    public bool PublicLinkLost => ChannelStatusOk == false && ChannelStatusError == PublicLinkLostCode;

    public string? StatusDescription => PublicLinkLost
        ? "公开链接已变为数字链接，疑似封禁。转为私密或移除用户名也会出现这种情况。"
        : ChannelStatusError;

    public string? DirectLink
    {
        get
        {
            if (PublicUsername(Username) is { } username)
                return $"https://t.me/{Uri.EscapeDataString(username)}";

            // Bot API 的频道和超级群编号为 -1000000000000 - 原始编号。
            var id = TelegramId <= -1_000_000_000_000L ? -1_000_000_000_000L - TelegramId : TelegramId;
            return id > 0 ? $"https://t.me/c/{id}" : null;
        }
    }

    public static string? PublicUsername(string? value)
    {
        var name = value?.Trim().TrimStart('@');
        return string.IsNullOrEmpty(name) || name.All(char.IsAsciiDigit) ? null : name;
    }

    public int? CategoryId { get; set; }

    public BotChannelCategory? Category { get; set; }
    public ICollection<BotChannelMember> Members { get; set; } = new List<BotChannelMember>();
}
