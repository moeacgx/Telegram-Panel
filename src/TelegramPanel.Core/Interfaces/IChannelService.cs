using TelegramPanel.Core.Models;

namespace TelegramPanel.Core.Interfaces;

/// <summary>
/// 频道服务接口
/// </summary>
public interface IChannelService
{
    /// <summary>
    /// 获取账号创建的所有频道
    /// </summary>
    Task<List<ChannelInfo>> GetOwnedChannelsAsync(int accountId);

    /// <summary>
    /// 获取账号作为创建者/管理员的频道（包含“非本系统创建”的频道）
    /// </summary>
    Task<List<ChannelInfo>> GetAdminedChannelsAsync(int accountId);

    /// <summary>
    /// 获取账号当前可见的全部频道（创建者/管理员/普通成员）
    /// </summary>
    Task<List<ChannelInfo>> GetVisibleChannelsAsync(int accountId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 创建新频道
    /// </summary>
    Task<ChannelInfo> CreateChannelAsync(int accountId, string title, string about, bool isPublic = false);

    /// <summary>
    /// 设置频道公开/私密
    /// </summary>
    Task<bool> SetChannelVisibilityAsync(int accountId, long channelId, bool isPublic, string? username = null);

    /// <summary>按预览时的原用户名核对远端状态，防止批量操作覆盖新链接。</summary>
    Task<bool> SetChannelVisibilityAsync(int accountId, long channelId, bool isPublic, string? username, string? expectedUsername);

    /// <summary>
    /// 邀请用户到频道
    /// </summary>
    Task<InviteResult> InviteUserAsync(int accountId, long channelId, string username);

    Task<InviteResult> InviteUserAsync(int accountId, long channelId, string username, CancellationToken cancellationToken) =>
        InviteUserAsync(accountId, channelId, username);

    /// <summary>
    /// 批量邀请用户
    /// </summary>
    Task<List<InviteResult>> BatchInviteUsersAsync(int accountId, long channelId, List<string> usernames, int delayMs = 2000);

    /// <summary>
    /// 设置管理员
    /// </summary>
    Task<bool> SetAdminAsync(int accountId, long channelId, string username, AdminRights rights, string title = "Admin");

    /// <summary>按指定权限授权，返回 Telegram 实际可核实的权限及头衔。</summary>
    Task<AdminGrant> SetAdminAndVerifyAsync(int accountId, long channelId, string username, AdminRights? rights, string? title);

    /// <summary>
    /// 批量设置管理员
    /// </summary>
    Task<List<SetAdminResult>> BatchSetAdminsAsync(int accountId, long channelId, List<AdminRequest> requests);

    /// <summary>
    /// 设置是否允许转发（关闭后为“保护内容”，禁止转发/保存）
    /// </summary>
    Task<bool> SetForwardingAllowedAsync(int accountId, long channelId, bool allowed);

    /// <summary>
    /// 退出频道或取消订阅。
    /// </summary>
    Task<bool> LeaveChannelAsync(int accountId, long channelId);

    /// <summary>
    /// 解散频道（需要频道创建者权限）。
    /// </summary>
    Task<bool> DisbandChannelAsync(int accountId, long channelId);

    /// <summary>
    /// 转让频道所有权（需要当前创建者执行，并提供当前创建者的二级密码）。
    /// </summary>
    Task<bool> TransferOwnershipAsync(int accountId, long channelId, string targetUsername, string password);

    /// <summary>
    /// 导出频道加入链接：公开频道返回 t.me 链接；私密频道导出邀请链接（需要权限）。
    /// </summary>
    Task<string> ExportJoinLinkAsync(int accountId, long channelId);

    /// <summary>
    /// 获取频道管理员列表
    /// </summary>
    Task<List<ChannelAdminInfo>> GetAdminsAsync(int accountId, long channelId);

    /// <summary>
    /// 编辑频道信息（标题/简介）
    /// </summary>
    Task<bool> UpdateChannelInfoAsync(int accountId, long channelId, string? title, string? about);

    /// <summary>
    /// 设置频道头像。
    /// </summary>
    Task<bool> SetChannelPhotoAsync(int accountId, long channelId, Stream fileStream, string fileName, CancellationToken cancellationToken = default);

    /// <summary>
    /// 从频道踢出用户（通过 username），可选是否永久封禁
    /// </summary>
    Task<bool> KickUserAsync(int accountId, long channelId, string username, bool permanentBan = false);

    /// <summary>
    /// 从频道踢出用户（通过 userId），可选是否永久封禁
    /// </summary>
    Task<bool> KickUserByUserIdAsync(int accountId, long channelId, long userId, bool permanentBan = false);
}

/// <summary>
/// 邀请结果
/// </summary>
public record InviteResult(string Username, bool Success, string? Error = null);

/// <summary>
/// 设置管理员结果
/// </summary>
public record SetAdminResult(string Username, bool Success, string? Error = null);

/// <summary>
/// 管理员请求
/// </summary>
public record AdminRequest(string Username, AdminRights Rights, string Title = "Admin");

/// <summary>
/// 管理员权限
/// </summary>
[Flags]
public enum AdminRights
{
    None = 0,
    ChangeInfo = 1,
    PostMessages = 2,
    EditMessages = 4,
    DeleteMessages = 8,
    BanUsers = 16,
    InviteUsers = 32,
    PinMessages = 64,
    ManageCall = 128,
    AddAdmins = 256,
    Anonymous = 512,
    ManageTopics = 1024,

    // 常用组合
    BasicAdmin = ChangeInfo | PostMessages | EditMessages | DeleteMessages | BanUsers | InviteUsers | PinMessages,
    FullAdmin = BasicAdmin | ManageCall | AddAdmins
}

public sealed record AdminGrant(AdminRights? Rights, string? Title);

public sealed class UnsupportedChatOptionException(string message) : ArgumentException(message);
