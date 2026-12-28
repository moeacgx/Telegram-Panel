using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services;
using TelegramPanel.Core.Services.Proxy;
using TelegramPanel.Data.Repositories;
using TL;
using WTelegram;

namespace TelegramPanel.Core.Services.Telegram;

// 仅携带可供面板展示的执行账号或频道访问提示，底层异常留给日志和重连判断。
internal sealed class ChannelAccessException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException)
{
}

/// <summary>
/// 频道服务实现
/// </summary>
public class ChannelService : IChannelService
{
    private readonly ITelegramClientPool _clientPool;
    private readonly AccountManagementService _accountManagement;
    private readonly IConfiguration _configuration;
    private readonly IAccountProxyResolver _proxyResolver;
    private readonly ILogger<ChannelService> _logger;
    private readonly ISessionPathResolver _sessionPathResolver;
    private readonly TelegramAvatarCache _avatars;
    private readonly IChannelRepository _channels;

    public ChannelService(
        ITelegramClientPool clientPool,
        AccountManagementService accountManagement,
        IConfiguration configuration,
        IAccountProxyResolver proxyResolver,
        ILogger<ChannelService> logger,
        ISessionPathResolver sessionPathResolver,
        TelegramAvatarCache avatars,
        IChannelRepository channels)
    {
        _clientPool = clientPool;
        _accountManagement = accountManagement;
        _configuration = configuration;
        _proxyResolver = proxyResolver;
        _logger = logger;
        _sessionPathResolver = sessionPathResolver;
        _avatars = avatars;
        _channels = channels;
    }

    public async Task<List<ChannelInfo>> GetOwnedChannelsAsync(int accountId)
    {
        var client = await GetOrCreateConnectedClientAsync(accountId);

        var channels = new List<ChannelInfo>();
        var dialogs = await client.Messages_GetAllDialogs();

        foreach (var (_, chat) in dialogs.chats)
        {
            if (chat is not Channel channel || !channel.IsActive || !channel.IsChannel)
                continue;

            try
            {
                var isCreator =
                    ReadBool(channel, "creator", "Creator", "is_creator", "IsCreator")
                    || ReadFlagsHas(channel, flagName: "creator", memberNames: new[] { "flags", "Flags" });
                if (!isCreator)
                    continue;

                var memberCount = ReadInt(channel, 0, "participants_count", "ParticipantsCount", "participantsCount", "memberCount", "MemberCount");
                string? about = null;
                try
                {
                    var fullChannel = await client.Channels_GetFullChannel(channel);
                    memberCount = fullChannel.full_chat.ParticipantsCount;
                    about = (fullChannel.full_chat as ChannelFull)?.about;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to get full channel info for {ChannelId}", channel.id);
                }

                channels.Add(new ChannelInfo
                {
                    TelegramId = channel.id,
                    AccessHash = channel.access_hash,
                    Title = channel.title,
                    Username = channel.MainUsername,
                    IsBroadcast = channel.IsChannel,
                    MemberCount = memberCount,
                    About = about,
                    CreatorAccountId = accountId,
                    IsCreator = true,
                    IsAdmin = true,
                    CreatedAt = channel.date,
                    SyncedAt = DateTime.UtcNow
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to get owned channel info for {ChannelId}", channel.id);
            }
        }

        _logger.LogInformation("Found {Count} owned channels for account {AccountId}", channels.Count, accountId);
        return channels;
    }

    public async Task<List<ChannelInfo>> GetAdminedChannelsAsync(int accountId)
    {
        var client = await GetOrCreateConnectedClientAsync(accountId);

        var channels = new List<ChannelInfo>();
        var dialogs = await client.Messages_GetAllDialogs();

        foreach (var (_, chat) in dialogs.chats)
        {
            if (chat is not Channel channel || !channel.IsActive || !channel.IsChannel)
                continue;

            try
            {
                // 先用 dialogs 里自带的权限信息过滤，避免对“非管理员频道”调用管理员接口导致 400 CHAT_ADMIN_REQUIRED
                // （也能大幅提升同步速度）
                var isCreator =
                    ReadBool(channel, "creator", "Creator", "is_creator", "IsCreator")
                    || ReadFlagsHas(channel, flagName: "creator", memberNames: new[] { "flags", "Flags" });
                var adminRights = ReadObject(channel, "admin_rights", "AdminRights", "adminRights");
                var isAdmin = isCreator || adminRights != null;
                if (!isAdmin)
                    continue;

                var memberCount = ReadInt(channel, 0, "participants_count", "ParticipantsCount", "participantsCount", "memberCount", "MemberCount");
                string? about = null;
                try
                {
                    var fullChannel = await client.Channels_GetFullChannel(channel);
                    memberCount = fullChannel.full_chat.ParticipantsCount;
                    about = (fullChannel.full_chat as ChannelFull)?.about;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to get full channel info for {ChannelId}", channel.id);
                }

                channels.Add(new ChannelInfo
                {
                    TelegramId = channel.id,
                    AccessHash = channel.access_hash,
                    Title = channel.title,
                    Username = channel.MainUsername,
                    IsBroadcast = channel.IsChannel,
                    MemberCount = memberCount,
                    About = about,
                    CreatorAccountId = isCreator ? accountId : null,
                    IsCreator = isCreator,
                    IsAdmin = true,
                    CreatedAt = channel.date,
                    SyncedAt = DateTime.UtcNow
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to get channel info for {ChannelId}", channel.id);
            }
        }

        _logger.LogInformation("Found {Count} admined channels for account {AccountId}", channels.Count, accountId);
        return channels;
    }

    public async Task<List<ChannelInfo>> GetVisibleChannelsAsync(int accountId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var client = await GetOrCreateConnectedClientAsync(accountId, cancellationToken);

        var channels = new List<ChannelInfo>();
        var startedAt = DateTime.UtcNow;
        var dialogs = await ExecuteTelegramRequestAsync(
            accountId,
            "拉取频道/群组对话列表",
            () => client.Messages_GetAllDialogs(),
            cancellationToken,
            resetClientOnTimeout: true);
        _avatars.RememberDialogs(accountId, dialogs.chats.Values, startedAt);

        foreach (var (_, chat) in dialogs.chats)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (chat is not Channel channel || !channel.IsActive || !channel.IsChannel)
                continue;

            try
            {
                var isCreator =
                    ReadBool(channel, "creator", "Creator", "is_creator", "IsCreator")
                    || ReadFlagsHas(channel, flagName: "creator", memberNames: new[] { "flags", "Flags" });
                var adminRights = ReadObject(channel, "admin_rights", "AdminRights", "adminRights");
                var isAdmin = isCreator || adminRights != null;

                var memberCount = ReadInt(channel, 0, "participants_count", "ParticipantsCount", "participantsCount", "memberCount", "MemberCount");
                string? about = null;
                try
                {
                    var fullChannel = await ExecuteTelegramRequestAsync(
                        accountId,
                        $"拉取频道详情({channel.id})",
                        () => client.Channels_GetFullChannel(channel),
                        cancellationToken,
                        resetClientOnTimeout: false);
                    memberCount = fullChannel.full_chat.ParticipantsCount;
                    about = (fullChannel.full_chat as ChannelFull)?.about;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to get full visible channel info for {ChannelId}", channel.id);
                }

                channels.Add(new ChannelInfo
                {
                    TelegramId = channel.id,
                    AccessHash = channel.access_hash,
                    Title = channel.title,
                    Username = channel.MainUsername,
                    IsBroadcast = channel.IsChannel,
                    MemberCount = memberCount,
                    About = about,
                    CreatorAccountId = isCreator ? accountId : null,
                    IsCreator = isCreator,
                    IsAdmin = isAdmin,
                    CreatedAt = channel.date,
                    SyncedAt = DateTime.UtcNow
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to get visible channel info for {ChannelId}", channel.id);
            }
        }

        _logger.LogInformation("Found {Count} visible channels for account {AccountId}", channels.Count, accountId);
        return channels;
    }

    private static bool ReadBool(object obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryReadMember(obj, name, out var value) && value is bool b)
                return b;
        }
        return false;
    }

    private static bool ReadFlagsHas(object obj, string flagName, string[] memberNames)
    {
        foreach (var memberName in memberNames)
        {
            if (!TryReadMember(obj, memberName, out var value) || value == null)
                continue;

            // 1) flags 直接就是枚举（最常见）
            if (value is Enum enumValue)
            {
                var flagEnum = TryGetEnumFlag(enumValue.GetType(), flagName);
                if (flagEnum != null)
                    return enumValue.HasFlag(flagEnum);
                continue;
            }

            // 2) flags 是 int/long 等基础类型（少见），尝试用嵌套 Flags 枚举来解码
            if (value is int intFlags)
                return ReadNumericFlagsHas(obj, flagName, intFlags);
            if (value is long longFlags)
                return ReadNumericFlagsHas(obj, flagName, longFlags);
        }

        return false;
    }

    private static bool ReadNumericFlagsHas(object obj, string flagName, long flagsValue)
    {
        var flagsType = obj.GetType().GetNestedType("Flags");
        if (flagsType == null || !flagsType.IsEnum)
            return false;

        var flagEnum = TryGetEnumFlag(flagsType, flagName);
        if (flagEnum == null)
            return false;

        var flagValue = Convert.ToInt64(flagEnum);
        return (flagsValue & flagValue) == flagValue;
    }

    private static Enum? TryGetEnumFlag(Type enumType, string flagName)
    {
        var names = Enum.GetNames(enumType);
        var match = names.FirstOrDefault(n => string.Equals(n, flagName, StringComparison.OrdinalIgnoreCase));
        if (match == null)
            return null;

        return (Enum)Enum.Parse(enumType, match);
    }

    private static int ReadInt(object obj, int fallback, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryReadMember(obj, name, out var value))
            {
                if (value is int i) return i;
                if (value is long l) return unchecked((int)l);
                if (value is short s) return s;
                if (value is byte by) return by;
            }
        }
        return fallback;
    }

    private static object? ReadObject(object obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryReadMember(obj, name, out var value) && value != null)
                return value;
        }
        return null;
    }

    private static bool TryReadMember(object obj, string name, out object? value)
    {
        var type = obj.GetType();

        var prop = type.GetProperty(name);
        if (prop != null && prop.CanRead)
        {
            value = prop.GetValue(obj);
            return true;
        }

        var field = type.GetField(name);
        if (field != null)
        {
            value = field.GetValue(obj);
            return true;
        }

        value = null;
        return false;
    }

    public async Task<ChannelInfo> CreateChannelAsync(int accountId, string title, string about, bool isPublic = false)
    {
        var client = await GetOrCreateConnectedClientAsync(accountId);

        _logger.LogInformation("Creating channel '{Title}' for account {AccountId}", title, accountId);

        UpdatesBase updates;
        try
        {
            updates = await client.Channels_CreateChannel(
                title: title,
                about: about,
                broadcast: true  // true=频道, false=超级群组
            );
        }
        catch (RpcException ex) when (ex.Code == 420 && string.Equals(ex.Message, "FROZEN_METHOD_INVALID", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Telegram 返回 FROZEN_METHOD_INVALID：当前 ApiId/ApiHash 或账号被 Telegram 限制调用创建频道接口。" +
                "建议：在【系统设置】更换全局 ApiId/ApiHash（推荐使用你自己在 my.telegram.org 申请的），" +
                "并重新导入/重新登录生成 session 后再试。",
                ex);
        }

        var channel = updates.Chats.Values.OfType<Channel>().FirstOrDefault()
            ?? throw new InvalidOperationException("Channel creation failed");

        return new ChannelInfo
        {
            TelegramId = channel.id,
            AccessHash = channel.access_hash,
            Title = channel.title,
            IsBroadcast = true,
            CreatorAccountId = accountId,
            IsCreator = true,
            IsAdmin = true,
            CreatedAt = channel.date,
            SyncedAt = DateTime.UtcNow
        };
    }

    public Task<bool> SetChannelVisibilityAsync(int accountId, long channelId, bool isPublic, string? username = null)
        => SetChannelVisibilityAsync(accountId, channelId, isPublic, username, null);

    public async Task<bool> SetChannelVisibilityAsync(int accountId, long channelId, bool isPublic, string? username, string? expectedUsername)
    {
        var (client, channel) = await FindChannelAsync(accountId, channelId, forEdit: true);
        if (channel == null) return false;

        var target = isPublic ? (username ?? string.Empty).Trim().TrimStart('@') : string.Empty;
        if (isPublic && target.Length == 0)
            throw new ArgumentException("公开频道需要设置用户名", nameof(username));
        if (!isPublic && channel.usernames?.Any(x => x.flags.HasFlag(Username.Flags.active) && !x.flags.HasFlag(Username.Flags.editable)) == true)
            throw new ChannelAccessException("频道有其他已启用的公开别名，请先在 Telegram 中停用别名再转私密");
        var current = channel.MainUsername ?? string.Empty;
        if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
            return true;
        if (expectedUsername != null && !string.Equals(current, expectedUsername, StringComparison.OrdinalIgnoreCase))
            throw new ChannelAccessException("频道公开链接已变化，请先同步频道并重新预览");

        // 写入本身会检查占用，额外预查不能保证提交时用户名仍可用。
        try
        {
            return await client.Channels_UpdateUsername(channel, target);
        }
        catch (RpcException ex) when (ex.Message == "USERNAME_NOT_MODIFIED")
        {
            return true;
        }
        catch (RpcException ex) when (ex.Message.StartsWith("FLOOD_WAIT", StringComparison.Ordinal))
        {
            var operation = isPublic ? "设置公开用户名" : "清除公开用户名";
            throw new ChannelAccessException(TelegramRpcErrorTranslator.FloodWaitMessage(operation, ex), ex);
        }
    }

    public Task<InviteResult> InviteUserAsync(int accountId, long channelId, string username) =>
        InviteUserAsync(accountId, channelId, username, CancellationToken.None);

    public async Task<InviteResult> InviteUserAsync(int accountId, long channelId, string username, CancellationToken cancellationToken)
    {
        Client client;
        Channel channel;
        try
        {
            (client, channel) = await GetRequiredChannelAsync(accountId, channelId, cancellationToken);
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogWarning(ex, "执行账号 {AccountId} 准备频道 {ChannelId} 邀请失败", accountId, channelId);
            var reason = ex switch
            {
                ChannelAccessException => ex.Message,
                RpcException => $"读取频道失败（{ex.Message}）",
                _ => $"加载会话或读取频道失败（{AccountTelegramToolsService.MapTelegramException(ex).summary}）"
            };
            return new InviteResult(username, false, $"执行账号 #{accountId} {reason}，尚未发出邀请");
        }

        // 仅连接和读取频道可以重试。发出邀请后若连接中断，无法确定 Telegram 是否已处理。
        var submitted = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resolved = await client.Contacts_ResolveUsername(username);
            var user = new InputUser(resolved.User.id, resolved.User.access_hash);
            cancellationToken.ThrowIfCancellationRequested();
            submitted = true;
            await client.Channels_InviteToChannel(channel, user);

            _logger.LogInformation("Successfully invited @{Username} to channel {ChannelId}", username, channelId);
            return new InviteResult(username, true);
        }
        catch (RpcException ex)
        {
            _logger.LogWarning("Failed to invite @{Username}: {Error}", username, ex.Message);

            // 目标是 Bot：频道里通常不能以“邀请成员”的方式添加 bot（需要通过“设置管理员”添加）
            if (ex.Message.Contains("USER_BOT", StringComparison.OrdinalIgnoreCase))
                return new InviteResult(username, false, "目标是 Bot：请用“设置管理员”把 Bot 加为管理员（不能用邀请成员）");

            if (ex.Message.Contains("USER_ALREADY_PARTICIPANT", StringComparison.OrdinalIgnoreCase))
                return new InviteResult(username, true);

            if (ex.Message.Contains("RIGHT_FORBIDDEN", StringComparison.OrdinalIgnoreCase))
                return new InviteResult(username, false, $"RIGHT_FORBIDDEN：执行账号 #{accountId} 缺少邀请权限，或该频道限制邀请");

            return new InviteResult(username, false, ex.Message);
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogError(ex, "执行账号 {AccountId} 邀请用户到频道 {ChannelId} 失败", accountId, channelId);
            var reason = submitted ? "邀请结果未知，请先核对频道成员" : "查询用户名失败，尚未发出邀请";
            return new InviteResult(username, false, $"执行账号 #{accountId} {reason}");
        }
    }

    public async Task<List<InviteResult>> BatchInviteUsersAsync(int accountId, long channelId, List<string> usernames, int delayMs = 2000)
    {
        var results = new List<InviteResult>();

        foreach (var username in usernames)
        {
            var result = await InviteUserAsync(accountId, channelId, username);
            results.Add(result);

            // 防风控延迟
            if (usernames.IndexOf(username) < usernames.Count - 1)
            {
                await Task.Delay(delayMs + Random.Shared.Next(500, 1500)); // 添加随机延迟
            }
        }

        var successCount = results.Count(r => r.Success);
        _logger.LogInformation("Batch invite completed: {Success}/{Total} successful", successCount, results.Count);

        return results;
    }

    public async Task<bool> SetAdminAsync(int accountId, long channelId, string username, Interfaces.AdminRights rights, string title = "Admin")
    {
        await SetAdminCoreAsync(accountId, channelId, username, rights, title, strict: false);
        return true;
    }

    public Task<AdminGrant> SetAdminAndVerifyAsync(int accountId, long channelId, string username, Interfaces.AdminRights? rights, string? title)
        => SetAdminCoreAsync(accountId, channelId, username, rights, title ?? "Admin", strict: true);

    private async Task<AdminGrant> SetAdminCoreAsync(int accountId, long channelId, string username, Interfaces.AdminRights? rights, string title, bool strict)
    {
        var (client, channel) = await GetRequiredChannelAsync(accountId, channelId);

        var resolved = await client.Contacts_ResolveUsername(username);

        var desired = rights ?? Interfaces.AdminRights.BasicAdmin;
        var requestedRights = SanitizeRequestedAdminRights(channel, resolved.User, desired);
        if (requestedRights != desired && (requestedRights == Interfaces.AdminRights.None || (strict && rights.HasValue)))
            throw new UnsupportedChatOptionException("频道或目标用户不支持指定权限，请调整 rights");
        var effectiveRights = requestedRights;
        if (requestedRights != desired)
        {
            _logger.LogInformation(
                "Admin rights sanitized for channel {ChannelId} target @{Username}: requested={Requested} sanitized={Sanitized}",
                channelId, username, desired, requestedRights);
        }

        async Task PromoteAsync(Interfaces.AdminRights toGrant)
        {
            var chatAdminRights = ConvertAdminRights(toGrant);
            await client.Channels_EditAdmin(channel, resolved.User, chatAdminRights, title);
        }

        async Task<Interfaces.AdminRights?> TryGetExecutorAdminRightsAsync()
        {
            try
            {
                var meId = client.User?.id ?? 0;
                if (meId <= 0)
                    return null;
                return (await ReadAdminGrantAsync(client, channel, meId)).Rights;
            }
            catch
            {
                return null;
            }
        }

        static bool IsAdminsLimitError(string? message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;

            return message.Contains("ADMINS_TOO_MUCH", StringComparison.OrdinalIgnoreCase)
                || message.Contains("USERS_TOO_MUCH", StringComparison.OrdinalIgnoreCase);
        }

        async Task<bool> TryPromoteWithFallbackAsync(Interfaces.AdminRights toGrant)
        {
            try
            {
                await PromoteAsync(toGrant);
                effectiveRights = toGrant;
                return true;
            }
            catch (RpcException ex) when (!strict && ex.Message.Contains("RIGHT_FORBIDDEN", StringComparison.OrdinalIgnoreCase))
            {
                // 如果执行账号能“提升管理员”，但不能授予某些权限（比如 add_admins/anonymous/manage_topics），则交集降级后重试一次
                var executorRights = await TryGetExecutorAdminRightsAsync();
                if (!executorRights.HasValue)
                    throw;

                var reduced = toGrant & executorRights.Value;
                if (reduced == toGrant || reduced == Interfaces.AdminRights.None)
                    throw;

                _logger.LogInformation(
                    "Promote rights downgraded for channel {ChannelId}: requested={Requested} executor={Executor} effective={Effective}",
                    channelId, requestedRights, executorRights.Value, reduced);

                await PromoteAsync(reduced);
                effectiveRights = reduced;
                return true;
            }
        }

        async Task TryPromoteOrReuseExistingAdminAsync(Interfaces.AdminRights toGrant)
        {
            try
            {
                await TryPromoteWithFallbackAsync(toGrant);
            }
            catch (RpcException ex) when (IsAdminsLimitError(ex.Message))
            {
                var granted = (await ReadAdminGrantAsync(client, channel, resolved.User.id)).Rights;
                if (!granted.HasValue)
                    throw;

                if (granted.Value == toGrant)
                {
                    effectiveRights = toGrant;
                    _logger.LogInformation(
                        "EditAdmin hit admins-limit error but target already has requested rights, treat as success: channel={ChannelId} user={UserId} error={Error}",
                        channelId, resolved.User.id, ex.Message);
                    return;
                }

                var missing = toGrant & ~granted.Value;
                var extra = granted.Value & ~toGrant;
                var missingText = missing == Interfaces.AdminRights.None ? "无" : FormatAdminRights(missing);
                var extraText = extra == Interfaces.AdminRights.None ? "无" : FormatAdminRights(extra);
                throw new InvalidOperationException(
                    $"目标已是管理员，但权限未对齐（缺少：{missingText}；多余：{extraText}）。Telegram 返回：{ex.Message}", ex);
            }
        }

        try
        {
            await TryPromoteOrReuseExistingAdminAsync(requestedRights);
        }
        catch (RpcException ex) when (ex.Message.Contains("USER_NOT_PARTICIPANT", StringComparison.OrdinalIgnoreCase))
        {
            // 目标用户不在频道：先尝试邀请进频道，再提升权限（邀请可能会因缺少 invite 权限而失败）
            try
            {
                await client.Channels_InviteToChannel(channel, new InputUser(resolved.User.id, resolved.User.access_hash));
            }
            catch (RpcException inviteEx) when (inviteEx.Message.Contains("USER_ALREADY_PARTICIPANT", StringComparison.OrdinalIgnoreCase))
            {
                // ignore
            }
            catch (RpcException inviteEx) when (inviteEx.Message.Contains("USER_BOT", StringComparison.OrdinalIgnoreCase))
            {
                // 目标是 Bot：邀请成员可能不被允许，继续尝试提升
                _logger.LogDebug(inviteEx, "Invite bot as member is not allowed for channel {ChannelId}, continue promoting", channelId);
            }
            catch (RpcException inviteEx) when (inviteEx.Message.Contains("RIGHT_FORBIDDEN", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "目标用户不在频道，且执行账号缺少“邀请用户”权限，无法先邀请再设置管理员。", inviteEx);
            }

            try
            {
                await TryPromoteOrReuseExistingAdminAsync(requestedRights);
            }
            catch (RpcException ex2) when (ex2.Message.Contains("RIGHT_FORBIDDEN", StringComparison.OrdinalIgnoreCase))
            {
                var executor = await TryGetExecutorAdminRightsAsync();
                var executorHint = executor.HasValue ? $"执行账号可授予：{FormatAdminRights(executor.Value)}。" : "";
                throw new InvalidOperationException(
                    $"RIGHT_FORBIDDEN：执行账号无权设置管理员，或请求授予的权限超出可授予范围。{executorHint}", ex2);
            }
        }
        catch (RpcException ex) when (ex.Message.Contains("RIGHT_FORBIDDEN", StringComparison.OrdinalIgnoreCase))
        {
            var executor = await TryGetExecutorAdminRightsAsync();
            var executorHint = executor.HasValue ? $"执行账号可授予：{FormatAdminRights(executor.Value)}。" : "";
            throw new InvalidOperationException(
                $"RIGHT_FORBIDDEN：执行账号无权设置管理员，或请求授予的权限超出可授予范围。{executorHint}", ex);
        }

        var grant = await VerifyAdminAsync(client, channel, resolved.User.id, _logger);
        if (!strict && grant.Rights is { } granted)
        {
            var missing = effectiveRights & ~granted;
            if (missing != Interfaces.AdminRights.None)
                throw new InvalidOperationException($"已设置管理员，但部分权限未生效：{FormatAdminRights(missing)}。请确认执行账号的授权权限。");
        }

        _logger.LogInformation("Set @{Username} as admin in channel {ChannelId}", username, channelId);
        return grant;
    }

    internal static async Task<AdminGrant> VerifyAdminAsync(Client client, Channel channel, long userId, ILogger logger)
    {
        try
        {
            return await ReadAdminGrantAsync(client, channel, userId);
        }
        catch (Exception ex)
        {
            // 授权已提交。回读失败时保留未知状态，不能把申请值当作实授值。
            logger.LogDebug(ex, "无法核实频道或群组 {ChannelId} 的管理员权限", channel.id);
            return new(null, null);
        }
    }

    private static Interfaces.AdminRights SanitizeRequestedAdminRights(Channel channel, User targetUser, Interfaces.AdminRights rights)
    {
        var sanitized = rights;

        // 频道（broadcast）不支持“管理话题”；仅 forum 超级群才有话题
        if (!channel.flags.HasFlag(Channel.Flags.megagroup) || !channel.flags.HasFlag(Channel.Flags.forum))
            sanitized &= ~Interfaces.AdminRights.ManageTopics;

        // Bot 在频道内的可授予权限有额外限制（例如 invite_users 常见会被拒绝）
        if (targetUser.IsBot)
        {
            sanitized &= ~Interfaces.AdminRights.InviteUsers;
            sanitized &= ~Interfaces.AdminRights.Anonymous;
            sanitized &= ~Interfaces.AdminRights.ManageTopics;
        }

        return sanitized;
    }

    public async Task<List<SetAdminResult>> BatchSetAdminsAsync(int accountId, long channelId, List<AdminRequest> requests)
    {
        var results = new List<SetAdminResult>();

        foreach (var request in requests)
        {
            try
            {
                await SetAdminAsync(accountId, channelId, request.Username, request.Rights, request.Title);
                results.Add(new SetAdminResult(request.Username, true));
            }
            catch (Exception ex)
            {
                results.Add(new SetAdminResult(request.Username, false, ex.Message));
            }

            // 延迟
            if (requests.IndexOf(request) < requests.Count - 1)
            {
                await Task.Delay(1000 + Random.Shared.Next(500, 1000));
            }
        }

        return results;
    }

    public async Task<bool> SetForwardingAllowedAsync(int accountId, long channelId, bool allowed)
    {
        var (client, channel) = await GetRequiredChannelAsync(accountId, channelId);

        // messages.toggleNoForwards: true 表示“保护内容”（禁止转发/保存）
        await ApplyChannelChangeAsync(() => client.Messages_ToggleNoForwards(channel, !allowed));
        return true;
    }

    public async Task<bool> LeaveChannelAsync(int accountId, long channelId)
    {
        try
        {
            var (client, channel) = await GetRequiredChannelAsync(accountId, channelId);

            await ExecuteTelegramRequestAsync(
                accountId,
                $"退出频道({channel.id})",
                () => client.LeaveChat(channel.ToInputPeer()),
                CancellationToken.None,
                resetClientOnTimeout: false);

            return true;
        }
        catch (RpcException ex) when (ex.Code == 400 && string.Equals(ex.Message, "USER_NOT_PARTICIPANT", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
    }

    public async Task<bool> DisbandChannelAsync(int accountId, long channelId)
    {
        var (client, channel) = await GetRequiredChannelAsync(accountId, channelId);

        var input = new InputChannel(channel.id, channel.access_hash);
        await ExecuteTelegramRequestAsync(
            accountId,
            $"解散频道({channel.id})",
            () => client.Channels_DeleteChannel(input),
            CancellationToken.None,
            resetClientOnTimeout: false);

        return true;
    }

    public async Task<bool> TransferOwnershipAsync(int accountId, long channelId, string targetUsername, string password)
    {
        var (client, channel) = await GetRequiredChannelAsync(accountId, channelId);

        var user = await ResolveTransferTargetUserAsync(client, targetUsername);
        var srp = await BuildOwnershipTransferPasswordCheckAsync(client, password);

        try
        {
            await client.Messages_EditChatCreator(channel.ToInputPeer(), user, srp);
            _logger.LogInformation("Transferred channel {ChannelId} ownership to @{Username} by account {AccountId}", channelId, targetUsername.Trim().TrimStart('@'), accountId);
            return true;
        }
        catch (RpcException ex)
        {
            throw new InvalidOperationException(TranslateOwnershipTransferError(ex.Message), ex);
        }
    }

    public async Task<string> ExportJoinLinkAsync(int accountId, long channelId)
    {
        var (client, channel) = await GetRequiredChannelAsync(accountId, channelId);

        if (!string.IsNullOrWhiteSpace(channel.MainUsername))
            return $"https://t.me/{channel.MainUsername}";

        var invite = await client.Messages_ExportChatInvite(channel);
        var link = invite switch
        {
            ChatInviteExported e => e.link,
            _ => null
        };

        if (string.IsNullOrWhiteSpace(link))
            throw new InvalidOperationException("无法导出邀请链接（可能无权限）");

        return link;
    }

    public async Task<List<ChannelAdminInfo>> GetAdminsAsync(int accountId, long channelId)
    {
        var (client, channel) = await GetRequiredChannelAsync(accountId, channelId);

        var participants = await client.Channels_GetParticipants(channel, new ChannelParticipantsAdmins());

        var list = new List<ChannelAdminInfo>();
        foreach (var p in participants.participants)
        {
            long userId;
            string? rank = null;
            var isCreator = p is ChannelParticipantCreator;

            if (p is ChannelParticipantAdmin admin)
            {
                userId = admin.user_id;
                rank = string.IsNullOrWhiteSpace(admin.rank) ? null : admin.rank;
            }
            else if (p is ChannelParticipantCreator creator)
            {
                userId = creator.user_id;
                rank = string.IsNullOrWhiteSpace(creator.rank) ? null : creator.rank;
            }
            else
            {
                continue;
            }

            participants.users.TryGetValue(userId, out var u);
            list.Add(new ChannelAdminInfo(
                UserId: userId,
                Username: u?.MainUsername,
                FirstName: u?.first_name,
                LastName: u?.last_name,
                IsCreator: isCreator,
                Rank: rank
            ) { AvatarPeer = u });
        }

        return list
            .OrderByDescending(x => x.IsCreator)
            .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<bool> UpdateChannelInfoAsync(int accountId, long channelId, string? title, string? about)
    {
        var (client, channel) = await GetRequiredChannelAsync(accountId, channelId, forEdit: true);

        if (title != null)
        {
            title = title.Trim();
            if (title.Length == 0)
                throw new ArgumentException("频道标题不能为空", nameof(title));

            if (!string.Equals(channel.title, title, StringComparison.Ordinal))
                await ApplyChannelChangeAsync(() => client.Channels_EditTitle(channel, title));
        }

        // null 表示保留原简介，空字符串表示用户主动清空。
        if (about != null)
            await ApplyChannelChangeAsync(() => client.Messages_EditChatAbout(channel, about.Trim()));

        return true;
    }

    private static async Task ApplyChannelChangeAsync(Func<Task> change)
    {
        try
        {
            await change();
        }
        catch (RpcException ex) when (ex.Message is "CHAT_NOT_MODIFIED" or "CHAT_ABOUT_NOT_MODIFIED")
        {
            // 仅跳过已生效的这一步，让同一次保存中的其他修改继续执行。
        }
    }

    public async Task<bool> SetChannelPhotoAsync(
        int accountId,
        long channelId,
        Stream fileStream,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        var (client, channel) = await GetRequiredChannelAsync(accountId, channelId, cancellationToken, forEdit: true);

        if (fileStream == null)
            throw new ArgumentException("头像文件为空", nameof(fileStream));

        fileName = (fileName ?? "channel_photo.jpg").Trim();
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = "channel_photo.jpg";

        try
        {
            await using var encoded = await TelegramImageProcessor.PrepareAvatarJpegAsync(fileStream, cancellationToken);
            var uploaded = await client.UploadFileAsync(encoded, fileName);
            if (uploaded == null)
                throw new InvalidOperationException("频道头像上传失败：上传结果为空");

            await ApplyChannelChangeAsync(() => client.Channels_EditPhoto(channel, new InputChatUploadedPhoto
            {
                flags = InputChatUploadedPhoto.Flags.has_file,
                file = uploaded
            }));
            _avatars.Uploaded(TelegramAvatarCache.ChatKey(channel.id, group: false), encoded, chat: true);

            return true;
        }
        catch (SixLabors.ImageSharp.UnknownImageFormatException)
        {
            throw new InvalidOperationException("不支持的图片格式（建议使用 JPG/PNG）");
        }
    }

    public async Task<bool> KickUserAsync(int accountId, long channelId, string username, bool permanentBan = false)
    {
        var (client, channel) = await GetRequiredChannelAsync(accountId, channelId);

        username = (username ?? string.Empty).Trim().TrimStart('@');
        if (string.IsNullOrWhiteSpace(username))
            throw new ArgumentException("请输入要踢出的用户名", nameof(username));

        var resolved = await client.Contacts_ResolveUsername(username);
        var user = resolved.User;
        if (user.access_hash == 0)
            throw new InvalidOperationException("无法获取用户 access_hash，无法执行踢人");

        var peer = new InputPeerUser(user.id, user.access_hash);
        var rights = BuildKickRights(permanentBan);

        await client.Channels_EditBanned(channel, peer, rights);
        return true;
    }

    public async Task<bool> KickUserByUserIdAsync(int accountId, long channelId, long userId, bool permanentBan = false)
    {
        var (client, channel) = await GetRequiredChannelAsync(accountId, channelId);

        if (userId <= 0)
            throw new ArgumentException("请输入要踢出的用户 ID", nameof(userId));

        var peer = new InputPeerUser(userId, 0);
        var rights = BuildKickRights(permanentBan);

        try
        {
            await client.Channels_EditBanned(channel, peer, rights);
            return true;
        }
        catch (RpcException ex) when (
            ex.Message.Contains("USER_ID_INVALID", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("PEER_ID_INVALID", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("该用户 ID 无法直接解析，请改用 @username 执行账号踢人。", ex);
        }
    }

    #region Private Methods

    private static async Task<InputUser> ResolveTransferTargetUserAsync(Client client, string targetUsername)
    {
        var username = (targetUsername ?? string.Empty).Trim().TrimStart('@');
        if (string.IsNullOrWhiteSpace(username))
            throw new ArgumentException("请填写新所有者用户名", nameof(targetUsername));
        if (long.TryParse(username, out _))
            throw new ArgumentException("转让所有权需要填写目标用户的 @username，不能只填数字用户 ID。", nameof(targetUsername));

        try
        {
            var resolved = await client.Contacts_ResolveUsername(username);
            var user = resolved.User;
            if (user == null || user.access_hash == 0)
                throw new InvalidOperationException("无法解析目标用户，请确认用户名正确，且执行账号能访问该用户。");

            return new InputUser(user.id, user.access_hash);
        }
        catch (RpcException ex)
        {
            throw new InvalidOperationException(TranslateOwnershipTransferError(ex.Message), ex);
        }
    }

    private static async Task<InputCheckPasswordSRP> BuildOwnershipTransferPasswordCheckAsync(Client client, string password)
    {
        password = (password ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("请输入当前创建者账号的二级密码", nameof(password));

        var accountPassword = await client.Account_GetPassword();
        if (accountPassword.current_algo == null)
            throw new InvalidOperationException("当前创建者账号未开启二级密码，Telegram 不允许直接转让所有权。请先为该账号开启二级密码后再操作。");

        try
        {
            return await WTelegram.Client.InputCheckPassword(accountPassword, password);
        }
        catch (RpcException ex)
        {
            throw new InvalidOperationException(TranslateOwnershipTransferError(ex.Message), ex);
        }
    }

    private static string TranslateOwnershipTransferError(string? message)
    {
        var text = message ?? string.Empty;
        if (text.Contains("PASSWORD_HASH_INVALID", StringComparison.OrdinalIgnoreCase))
            return "二级密码错误，请确认填写的是当前创建者账号的二级密码。";
        if (text.Contains("PASSWORD_MISSING", StringComparison.OrdinalIgnoreCase))
            return "当前账号未开启二级密码，Telegram 要求开启二级密码后才能转让所有权。";
        if (text.Contains("CHAT_ADMIN_REQUIRED", StringComparison.OrdinalIgnoreCase) || text.Contains("RIGHT_FORBIDDEN", StringComparison.OrdinalIgnoreCase))
            return "执行账号不是创建者，或没有转让所有权权限。请使用当前频道创建者账号执行。";
        if (text.Contains("USER_ID_INVALID", StringComparison.OrdinalIgnoreCase) || text.Contains("USERNAME_INVALID", StringComparison.OrdinalIgnoreCase) || text.Contains("USERNAME_NOT_OCCUPIED", StringComparison.OrdinalIgnoreCase))
            return "目标用户无效，请确认用户名正确。";
        if (text.Contains("USER_NOT_PARTICIPANT", StringComparison.OrdinalIgnoreCase))
            return "目标用户不在该频道内，请先邀请目标用户并设为管理员后再转让。";
        if (text.Contains("USER_NOT_MUTUAL_CONTACT", StringComparison.OrdinalIgnoreCase))
            return "目标用户隐私限制导致无法转让，请先互加联系人或让目标用户加入频道。";
        var waitError = TelegramRpcErrorTranslator.TranslateOwnershipTransferWaitError(text);
        if (waitError != null)
            return waitError;

        return string.IsNullOrWhiteSpace(text) ? "所有权转让失败" : text;
    }

    private static IReadOnlyList<long> GetCandidateChannelIds(long channelId)
    {
        // 兼容 Bot API 的 chat_id 形式：-100xxxxxxxxxx
        // 不同库对 channel_id 的表示可能存在 unsigned/signed 差异，这里同时尝试多个候选值匹配 dialogs 里的 Channel.id。
        var list = new List<long>(capacity: 3) { channelId };

        if (channelId <= -1000000000000L)
        {
            // Bot chat_id = -1000000000000 - channel_id
            var raw = (-channelId) - 1000000000000L;
            list.Add(raw);
            list.Add(unchecked((int)raw));
        }

        return list.Distinct().ToList();
    }

    private async Task<(Client Client, Channel Channel)> GetRequiredChannelAsync(
        int accountId, long channelId, CancellationToken cancellationToken = default, bool forEdit = false)
    {
        var (client, channel) = await FindChannelAsync(accountId, channelId, cancellationToken, forEdit);
        if (channel == null)
            throw new ChannelAccessException("找不到该频道，请同步频道并检查账号是否仍在频道内");
        return (client, channel);
    }

    private async Task<(Client Client, Channel? Channel)> FindChannelAsync(
        int accountId, long channelId, CancellationToken cancellationToken = default, bool forEdit = false)
    {
        long? accessHash = null;
        if (forEdit)
        {
            // 只复用当前账号的访问凭据，用户名等可变资料仍从 Telegram 读取。
            var key = TelegramAvatarCache.ChatKey(channelId, group: false);
            accessHash = _avatars.TryReadDialogs(accountId, key, out var peer) && peer is Channel { access_hash: not 0 } cached
                ? cached.access_hash
                : await _channels.GetAccessHashAsync(channelId);
        }
        // 只重试读取频道，确保后续写操作使用重连后的客户端且只执行一次。
        return await TelegramTransientConnectionRetry.ExecuteAsync(
            async () =>
            {
                var client = await GetOrCreateConnectedClientAsync(accountId, cancellationToken);
                try
                {
                    var channel = await GetChannelByIdAsync(client, accountId, channelId, accessHash);
                    return (client, channel);
                }
                catch (RpcException ex) when (ex.Message.StartsWith("FLOOD_WAIT", StringComparison.Ordinal))
                {
                    throw new ChannelAccessException(TelegramRpcErrorTranslator.FloodWaitMessage("读取频道", ex), ex);
                }
            },
            () => _clientPool.RemoveClientAsync(accountId),
            cancellationToken,
            ex => _logger.LogWarning(ex, "账号 {AccountId} 读取频道 {ChannelId} 时连接中断，重建连接后重试一次", accountId, channelId));
    }

    private async Task<Channel?> GetChannelByIdAsync(Client client, int accountId, long channelId, long? accessHash)
    {
        if (accessHash is long hash && hash != 0)
        {
            var id = channelId <= -1000000000000L ? -1000000000000L - channelId : channelId;
            try
            {
                var result = await client.Channels_GetChannels([new InputChannel(id, hash)]);
                if (result.chats.TryGetValue(id, out var chat) && chat is Channel channel)
                    return channel;
            }
            catch (RpcException ex) when (ex.Message is "CHANNEL_INVALID" or "CHANNEL_PRIVATE")
            {
                // 旧记录或其他账号同步的访问哈希可能不适用于当前会话，回到原有查找路径。
            }
        }

        var candidates = GetCandidateChannelIds(channelId);
        var candidateSet = candidates.Count == 1 ? null : candidates.ToHashSet();

        var startedAt = DateTime.UtcNow;
        var dialogs = await client.Messages_GetAllDialogs();
        _avatars.RememberDialogs(accountId, dialogs.chats.Values, startedAt, syncAvatars: false);
        return dialogs.chats.Values
            .OfType<Channel>()
            .FirstOrDefault(c => candidateSet?.Contains(c.id) ?? c.id == channelId);
    }

    private Task<Client> GetOrCreateConnectedClientAsync(int accountId, CancellationToken cancellationToken = default)
        => TelegramClientConnection.GetOrConnectAsync(_clientPool, accountId,
            () => ConnectAccountAsync(accountId, cancellationToken), cancellationToken);

    private async Task<Client> ConnectAccountAsync(int accountId, CancellationToken cancellationToken)
    {
        var account = await _accountManagement.GetAccountAsync(accountId)
            ?? throw new InvalidOperationException($"账号不存在：{accountId}");

        var apiId = ResolveApiId(account);
        var apiHash = ResolveApiHash(account);
        var sessionKey = ResolveSessionKey(account, apiHash);

        if (string.IsNullOrWhiteSpace(account.SessionPath))
            throw new InvalidOperationException("账号缺少 SessionPath，无法创建 Telegram 客户端");

        var absoluteSessionPath = _sessionPathResolver.Resolve(account.SessionPath);
        // 先释放可能仍会保存旧 Session 的客户端，避免其在转换完成后覆盖新文件。
        await _clientPool.RemoveClientAsync(accountId);
        if (File.Exists(absoluteSessionPath) && LooksLikeSqliteSession(absoluteSessionPath))
        {
            var proxyResolution = await _proxyResolver.ResolveAsync(accountId, cancellationToken);
            var proxy = proxyResolution.Proxy
                ?? (proxyResolution.UseGlobalProxy
                    ? throw new InvalidOperationException(
                        "全局代理路由未在 Session 转换前解析，已阻止降级为直连")
                    : null);

            var converted = await SessionDataConverter.TryConvertSqliteSessionFromJsonAsync(
                phone: account.Phone,
                apiId: apiId,
                apiHash: apiHash,
                sqliteSessionPath: absoluteSessionPath,
                logger: _logger,
                proxy: proxy,
                cancellationToken: cancellationToken
            );

            if (!converted.Ok)
            {
                throw new InvalidOperationException(
                    $"该账号的 Session 文件为 SQLite 格式：{account.SessionPath}，本项目无法直接复用。" +
                    "已尝试从本地 json（例如 sessions/<手机号>.json 或 session数据/<手机号>/*.json）读取 session_string 自动转换但失败；" +
                    $"原因：{converted.Reason}。请到【账号-手机号登录】重新登录生成新的 sessions/*.session 后再操作。");
            }
        }

        var client = await _clientPool.GetOrCreateClientAsync(accountId, apiId, apiHash, absoluteSessionPath, sessionKey, account.Phone, account.UserId, account.DeviceProfileKey);

        try
        {
            await ExecuteTelegramRequestAsync(
                accountId,
                "连接 Telegram",
                () => client.ConnectAsync(),
                cancellationToken,
                resetClientOnTimeout: true);

            if (client.User == null && (client.UserId != 0 || account.UserId != 0))
            {
                await ExecuteTelegramRequestAsync(
                    accountId,
                    "恢复 Telegram 登录状态",
                    () => client.LoginUserIfNeeded(reloginOnFailedResume: false),
                    cancellationToken,
                    resetClientOnTimeout: true);
            }
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (LooksLikeSessionApiMismatchOrCorrupted(ex))
            {
                throw new ChannelAccessException(
                    $"该账号的 Session 文件无法解析（通常是 ApiId/ApiHash 与生成 session 时不一致，或 session 文件已损坏）。" +
                    "请到【账号-手机号登录】重新登录生成新的 sessions/*.session 后再操作。",
                    ex);
            }

            if (TelegramTransientConnectionRetry.ShouldRetry(ex, cancellationToken))
            {
                var failure = ex.GetBaseException() is TimeoutException or OperationCanceledException ? "超时" : "中断";
                var hint = account.Proxy switch
                {
                    { Kind: OutboundProxyKinds.WireGuardWarp } proxy => $"请检查轻量 WARP 代理 #{proxy.Id}",
                    { } proxy => $"请检查代理 #{proxy.Id}",
                    null when account.UseGlobalProxy => "请检查全局代理",
                    _ => "请检查网络连接"
                };
                throw new ChannelAccessException($"连接 Telegram {failure}，{hint}", ex);
            }

            throw new InvalidOperationException($"Telegram 会话加载失败：{ex.Message}", ex);
        }

        if (client.User == null)
            throw new InvalidOperationException("账号未登录或 session 已失效，请重新登录生成新的 session");

        return client;
    }

    private TimeSpan GetTelegramRequestTimeout()
    {
        var seconds = int.TryParse(_configuration["Telegram:RequestTimeoutSeconds"], out var parsedSeconds)
            ? parsedSeconds
            : 90;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 15, 600));
    }

    private async Task ExecuteTelegramRequestAsync(
        int accountId,
        string operation,
        Func<Task> action,
        CancellationToken cancellationToken,
        bool resetClientOnTimeout)
    {
        var timeout = GetTelegramRequestTimeout();

        try
        {
            await action().WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "Telegram request timed out after {TimeoutSeconds}s for account {AccountId}: {Operation}",
                timeout.TotalSeconds,
                accountId,
                operation);

            if (resetClientOnTimeout)
                await _clientPool.RemoveClientAsync(accountId);

            throw new TimeoutException($"Telegram 请求超时：{operation} 超过 {timeout.TotalSeconds:0} 秒，可能是 Session 失效、账号受限、网络异常或代理异常");
        }
    }

    private async Task<T> ExecuteTelegramRequestAsync<T>(
        int accountId,
        string operation,
        Func<Task<T>> action,
        CancellationToken cancellationToken,
        bool resetClientOnTimeout)
    {
        var timeout = GetTelegramRequestTimeout();

        try
        {
            return await action().WaitAsync(timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "Telegram request timed out after {TimeoutSeconds}s for account {AccountId}: {Operation}",
                timeout.TotalSeconds,
                accountId,
                operation);

            if (resetClientOnTimeout)
                await _clientPool.RemoveClientAsync(accountId);

            throw new TimeoutException($"Telegram 请求超时：{operation} 超过 {timeout.TotalSeconds:0} 秒，可能是 Session 失效、账号受限、网络异常或代理异常");
        }
    }

    private int ResolveApiId(TelegramPanel.Data.Entities.Account account)
    {
        if (account.ApiId > 0)
            return account.ApiId;
        if (int.TryParse(_configuration["Telegram:ApiId"], out var globalApiId) && globalApiId > 0)
            return globalApiId;
        throw new InvalidOperationException("账号缺少 ApiId，且未配置全局 ApiId");
    }

    private string ResolveApiHash(TelegramPanel.Data.Entities.Account account)
    {
        if (!string.IsNullOrWhiteSpace(account.ApiHash))
            return account.ApiHash.Trim();
        var global = _configuration["Telegram:ApiHash"];
        if (!string.IsNullOrWhiteSpace(global))
            return global.Trim();
        throw new InvalidOperationException("账号缺少 ApiHash，且未配置全局 ApiHash");
    }

    private static string ResolveSessionKey(TelegramPanel.Data.Entities.Account account, string apiHash)
    {
        // session 文件加密 key（session_key）必须与生成该 session 的 key 一致
        // 这里优先使用账号自带 ApiHash（导入时保存的），否则退回 apiHash（全局）
        return !string.IsNullOrWhiteSpace(account.ApiHash) ? account.ApiHash.Trim() : apiHash.Trim();
    }

    private static bool LooksLikeSessionApiMismatchOrCorrupted(Exception ex)
    {
        var msg = ex.Message ?? string.Empty;
        return msg.Contains("Can't read session block", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Use the correct api_hash", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Use the correct api_hash/id/key", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeSqliteSession(string filePath)
    {
        return SessionDataConverter.LooksLikeSqliteSession(filePath);
    }

    private static ChatBannedRights BuildKickRights(bool permanentBan)
    {
        // 非永久：用短时间 ban 达到“踢出但可再加入”的效果
        var until = permanentBan ? DateTime.UtcNow.AddYears(100) : DateTime.UtcNow.AddSeconds(60);
        return new ChatBannedRights
        {
            flags = ChatBannedRights.Flags.view_messages,
            until_date = until
        };
    }

    internal static ChatAdminRights ConvertAdminRights(Interfaces.AdminRights rights)
    {
        // 注意：不要默认带上 unknown/other flag。某些情况下会导致服务端“净化/削减”你请求的权限。
        ChatAdminRights.Flags flags = 0;

        if (rights.HasFlag(Interfaces.AdminRights.ChangeInfo))
            flags |= ChatAdminRights.Flags.change_info;
        if (rights.HasFlag(Interfaces.AdminRights.PostMessages))
            flags |= ChatAdminRights.Flags.post_messages;
        if (rights.HasFlag(Interfaces.AdminRights.EditMessages))
            flags |= ChatAdminRights.Flags.edit_messages;
        if (rights.HasFlag(Interfaces.AdminRights.DeleteMessages))
            flags |= ChatAdminRights.Flags.delete_messages;
        if (rights.HasFlag(Interfaces.AdminRights.BanUsers))
            flags |= ChatAdminRights.Flags.ban_users;
        if (rights.HasFlag(Interfaces.AdminRights.InviteUsers))
            flags |= ChatAdminRights.Flags.invite_users;
        if (rights.HasFlag(Interfaces.AdminRights.PinMessages))
            flags |= ChatAdminRights.Flags.pin_messages;
        if (rights.HasFlag(Interfaces.AdminRights.ManageCall))
            flags |= ChatAdminRights.Flags.manage_call;
        if (rights.HasFlag(Interfaces.AdminRights.AddAdmins))
            flags |= ChatAdminRights.Flags.add_admins;
        if (rights.HasFlag(Interfaces.AdminRights.Anonymous))
            flags |= ChatAdminRights.Flags.anonymous;
        if (rights.HasFlag(Interfaces.AdminRights.ManageTopics))
            flags |= ChatAdminRights.Flags.manage_topics;

        return new ChatAdminRights { flags = flags };
    }

    private static Interfaces.AdminRights ConvertAdminRights(ChatAdminRights rights)
    {
        var r = Interfaces.AdminRights.None;
        var flags = rights.flags;

        if (flags.HasFlag(ChatAdminRights.Flags.change_info))
            r |= Interfaces.AdminRights.ChangeInfo;
        if (flags.HasFlag(ChatAdminRights.Flags.post_messages))
            r |= Interfaces.AdminRights.PostMessages;
        if (flags.HasFlag(ChatAdminRights.Flags.edit_messages))
            r |= Interfaces.AdminRights.EditMessages;
        if (flags.HasFlag(ChatAdminRights.Flags.delete_messages))
            r |= Interfaces.AdminRights.DeleteMessages;
        if (flags.HasFlag(ChatAdminRights.Flags.ban_users))
            r |= Interfaces.AdminRights.BanUsers;
        if (flags.HasFlag(ChatAdminRights.Flags.invite_users))
            r |= Interfaces.AdminRights.InviteUsers;
        if (flags.HasFlag(ChatAdminRights.Flags.pin_messages))
            r |= Interfaces.AdminRights.PinMessages;
        if (flags.HasFlag(ChatAdminRights.Flags.manage_call))
            r |= Interfaces.AdminRights.ManageCall;
        if (flags.HasFlag(ChatAdminRights.Flags.add_admins))
            r |= Interfaces.AdminRights.AddAdmins;
        if (flags.HasFlag(ChatAdminRights.Flags.anonymous))
            r |= Interfaces.AdminRights.Anonymous;
        if (flags.HasFlag(ChatAdminRights.Flags.manage_topics))
            r |= Interfaces.AdminRights.ManageTopics;

        return r;
    }

    private static async Task<AdminGrant> ReadAdminGrantAsync(Client client, Channel channel, long userId)
    {
        // 取管理员列表（通常很小）。若频道管理员非常多，仍可能只返回一部分；这种场景下校验只作为“尽力而为”。
        var participants = await client.Channels_GetParticipants(channel, new ChannelParticipantsAdmins());
        foreach (var p in participants.participants)
        {
            if (p is ChannelParticipantCreator creator && creator.user_id == userId)
            {
                // 创建者权限视为 FullAdmin（至少包含本系统可表达的权限）
                return new(Interfaces.AdminRights.FullAdmin | Interfaces.AdminRights.Anonymous | Interfaces.AdminRights.ManageTopics, creator.rank);
            }

            if (p is ChannelParticipantAdmin admin && admin.user_id == userId)
            {
                return new(admin.admin_rights == null ? Interfaces.AdminRights.None : ConvertAdminRights(admin.admin_rights), admin.rank);
            }
        }

        return new(null, null);
    }

    private static string FormatAdminRights(Interfaces.AdminRights rights)
    {
        if (rights == Interfaces.AdminRights.None)
            return "无";

        var parts = new List<string>();
        void Add(Interfaces.AdminRights r, string label)
        {
            if (rights.HasFlag(r))
                parts.Add(label);
        }

        Add(Interfaces.AdminRights.ChangeInfo, "修改信息");
        Add(Interfaces.AdminRights.PostMessages, "发消息");
        Add(Interfaces.AdminRights.EditMessages, "编辑消息");
        Add(Interfaces.AdminRights.DeleteMessages, "删除消息");
        Add(Interfaces.AdminRights.BanUsers, "封禁用户");
        Add(Interfaces.AdminRights.InviteUsers, "邀请用户");
        Add(Interfaces.AdminRights.PinMessages, "置顶消息");
        Add(Interfaces.AdminRights.ManageCall, "管理语音/直播");
        Add(Interfaces.AdminRights.AddAdmins, "添加管理员");
        Add(Interfaces.AdminRights.Anonymous, "匿名管理员");
        Add(Interfaces.AdminRights.ManageTopics, "管理话题");

        return parts.Count == 0 ? rights.ToString() : string.Join("、", parts);
    }

    #endregion
}
