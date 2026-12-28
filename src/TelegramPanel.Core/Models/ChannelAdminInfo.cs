namespace TelegramPanel.Core.Models;

public record ChannelAdminInfo(
    long UserId,
    string? Username,
    string? FirstName,
    string? LastName,
    bool IsCreator,
    string? Rank
)
{
    // 仅供服务端按管理员列表中的本人访问头像，不向面板传输 Telegram 访问凭据。
    internal TL.User? AvatarPeer { get; init; }

    public string DisplayName
    {
        get
        {
            var full = $"{FirstName} {LastName}".Trim();
            if (!string.IsNullOrWhiteSpace(full))
                return full;
            if (!string.IsNullOrWhiteSpace(Username))
                return $"@{Username}";
            return UserId.ToString();
        }
    }
}

