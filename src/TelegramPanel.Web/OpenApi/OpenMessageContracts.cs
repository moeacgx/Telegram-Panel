namespace TelegramPanel.Web.OpenApi;

internal static class MessageScopes
{
    public const string Groups = "groups:messages:read";
    public const string Direct = "messages:direct:read";
    public const string Send = "messages:target:send";
    public const string Reply = "messages:reply";
}

// 群用面板主键，私聊用 Telegram 用户 ID 字符串。保存授权时由服务端补齐群的身份快照。
internal sealed record OpenMessageTarget(int AccountId, int? GroupId = null, string? UserId = null,
    long? GroupTelegramId = null, bool? Supergroup = null);

internal sealed record OpenReplyPolicy(int MaxLength = 500, int MinIntervalSeconds = 60,
    int MaxPerHour = 20, int HumanPauseMinutes = 30, bool MentionsOnly = true, bool Paused = false);
