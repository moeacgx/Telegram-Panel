using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using TL;
using WTelegram;

namespace TelegramPanel.Core.Services.Telegram;

public enum PrivateChatErrorKind
{
    None,
    InvalidChat,
    InvalidText,
    ChatNotFound,
    NotUser,
    Upstream
}

public sealed record PrivateUserChatTarget(InputPeerUser Peer, long UserId, string? Username, string DisplayName, bool IsBot);

public sealed record PrivateUserChatSummary(
    long UserId,
    string? Username,
    string FirstName,
    string LastName,
    string DisplayName,
    bool IsBot,
    int UnreadCount,
    int LastMessageId);

public sealed record PrivateUserChatMessage(
    int MessageId,
    DateTime? DateUtc,
    string Text,
    bool Outgoing,
    long? SenderUserId,
    int? ReplyToMessageId,
    string? MediaType);

public partial class AccountTelegramToolsService
{
    private static readonly Regex PrivateChatUsernameRegex =
        new("^[A-Za-z][A-Za-z0-9_]{4,31}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// 列出指定账号的普通用户私聊会话（仅 PeerUser，不包含群组和频道）。
    /// </summary>
    public async Task<(PrivateChatErrorKind Error, string? Message, IReadOnlyList<PrivateUserChatSummary> Chats)> GetPrivateUserChatsAsync(
        int accountId,
        bool unreadOnly,
        int limit,
        string? query,
        CancellationToken cancellationToken = default)
    {
        var filter = (query ?? string.Empty).Trim().TrimStart('@');

        try
        {
            var chats = await TelegramTransientConnectionRetry.ExecuteAsync<IReadOnlyList<PrivateUserChatSummary>>(
                async () =>
                {
                    var client = await GetOrCreateConnectedClientAsync(accountId, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();

                    var dialogs = await ExecuteTelegramRequestAsync(
                        accountId,
                        "读取私聊会话列表",
                        () => client.Messages_GetAllDialogs(),
                        cancellationToken,
                        resetClientOnTimeout: false);
                    cancellationToken.ThrowIfCancellationRequested();

                    var selfId = client.User?.id ?? 0;
                    var result = new List<PrivateUserChatSummary>();
                    foreach (var dialog in dialogs.Dialogs.OfType<TL.Dialog>())
                    {
                        if (dialog.peer is not PeerUser peerUser || peerUser.user_id == 777000)
                            continue;

                        var userId = peerUser.user_id;
                        if (userId <= 0 || userId == selfId)
                            continue;

                        if (!dialogs.users.TryGetValue(userId, out var userBase) || userBase is not User user)
                            continue;

                        if (user.IsBot || user.flags.HasFlag(User.Flags.deleted))
                            continue;

                        var unreadCount = Math.Max(0, dialog.unread_count);
                        if (unreadOnly && unreadCount <= 0)
                            continue;

                        var username = NormalizePrivateChatUsername(user.username);
                        var firstName = (user.first_name ?? string.Empty).Trim();
                        var lastName = (user.last_name ?? string.Empty).Trim();
                        var displayName = BuildPrivateUserDisplayName(user, username);

                        if (filter.Length > 0
                            && !displayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                            && !(username != null && username.Contains(filter, StringComparison.OrdinalIgnoreCase))
                            && !userId.ToString(CultureInfo.InvariantCulture).Contains(filter, StringComparison.Ordinal))
                            continue;

                        result.Add(new PrivateUserChatSummary(
                            userId,
                            username,
                            firstName,
                            lastName,
                            displayName,
                            user.IsBot,
                            unreadCount,
                            Math.Max(0, dialog.top_message)));
                    }

                    return result.Take(limit).ToList();
                },
                () => _clientPool.RemoveClientAsync(accountId),
                cancellationToken,
                ex => _logger.LogWarning(
                    "Transient Telegram connection failure while reading private chats for account {AccountId}; rebuilding client once ({ErrorType})",
                    accountId,
                    ex.GetBaseException().GetType().Name));

            return (PrivateChatErrorKind.None, null, chats);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex) when (!TelegramRpcErrorTranslator.IsFloodWait(ex))
        {
            var (summary, details) = MapTelegramException(ex);
            _logger.LogWarning(ex, "GetPrivateUserChatsAsync failed for account {AccountId}", accountId);
            return (PrivateChatErrorKind.Upstream, BuildErrorMessage(summary, details), Array.Empty<PrivateUserChatSummary>());
        }
    }

    /// <summary>
    /// 解析私聊对象：仅接受明确的 @username（或纯 username）和当前账号私聊会话中可解析的 Telegram 用户 ID。
    /// 群组、频道、Bot 链接和负 ID 均会被拒绝，避免误发到群组/频道。
    /// </summary>
    public async Task<(PrivateChatErrorKind Error, string? Message, PrivateUserChatTarget? Target)> ResolvePrivateUserChatAsync(
        int accountId,
        string chat,
        CancellationToken cancellationToken = default)
    {
        var raw = (chat ?? string.Empty).Trim();
        if (raw.Length == 0)
            return (PrivateChatErrorKind.InvalidChat, "chat 不能为空，请使用 @username 或 Telegram 用户 ID", null);

        if (raw.StartsWith("-", StringComparison.Ordinal)
            || raw.StartsWith("+", StringComparison.Ordinal)
            || raw.Contains("://", StringComparison.Ordinal)
            || raw.Contains('/', StringComparison.Ordinal)
            || raw.Contains('?', StringComparison.Ordinal)
            || raw.Contains(':', StringComparison.Ordinal)
            || raw.StartsWith("t.me", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("telegram.me", StringComparison.OrdinalIgnoreCase))
        {
            return (PrivateChatErrorKind.InvalidChat,
                "chat 仅支持 @username 或 Telegram 用户 ID，不支持群组/频道 ID、链接或邀请链接", null);
        }

        if (raw.StartsWith("@", StringComparison.Ordinal) || !IsAllDigits(raw))
            return await ResolvePrivateUserChatByUsernameAsync(accountId, raw, cancellationToken);

        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var userId) || userId <= 0)
            return (PrivateChatErrorKind.InvalidChat, "Telegram 用户 ID 无效", null);

        return await ResolvePrivateUserChatByIdAsync(accountId, userId, cancellationToken);
    }

    private async Task<(PrivateChatErrorKind Error, string? Message, PrivateUserChatTarget? Target)> ResolvePrivateUserChatByUsernameAsync(
        int accountId,
        string raw,
        CancellationToken cancellationToken)
    {
        var username = raw.StartsWith("@", StringComparison.Ordinal) ? raw[1..] : raw;
        username = username.Trim();
        if (!PrivateChatUsernameRegex.IsMatch(username))
        {
            return (PrivateChatErrorKind.InvalidChat,
                "chat 用户名格式无效，请使用 @username（字母、数字、下划线，5-32 位且以字母开头）", null);
        }

        try
        {
            var resolved = await TelegramTransientConnectionRetry.ExecuteAsync(
                async () =>
                {
                    var client = await GetOrCreateConnectedClientAsync(accountId, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    var peer = await ExecuteTelegramRequestAsync(
                        accountId,
                        "解析私聊用户",
                        () => client.Contacts_ResolveUsername(username),
                        cancellationToken,
                        resetClientOnTimeout: false);
                    return (peer.User, SelfId: client.User?.id);
                },
                () => _clientPool.RemoveClientAsync(accountId),
                cancellationToken,
                ex => _logger.LogWarning(
                    "Transient Telegram connection failure while resolving private chat username for account {AccountId}; rebuilding client once ({ErrorType})",
                    accountId,
                    ex.GetBaseException().GetType().Name));
            cancellationToken.ThrowIfCancellationRequested();

            var user = resolved.User;
            if (user == null || user.id <= 0 || user.id == resolved.SelfId || user.id == 777000 || user.IsBot || user.access_hash == 0)
                return (PrivateChatErrorKind.NotUser, "该用户名不是可私聊的 Telegram 用户（可能是群组或频道）", null);

            if (user.flags.HasFlag(User.Flags.deleted))
                return (PrivateChatErrorKind.ChatNotFound, "该 Telegram 用户已注销", null);

            return (PrivateChatErrorKind.None, null, BuildPrivateUserChatTarget(user));
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (RpcException ex) when (IsUsernameNotFoundRpc(ex))
        {
            return (PrivateChatErrorKind.ChatNotFound, "找不到该 Telegram 用户名对应的用户", null);
        }
        catch (Exception ex) when (!TelegramRpcErrorTranslator.IsFloodWait(ex))
        {
            var (summary, details) = MapTelegramException(ex);
            _logger.LogWarning(ex, "ResolvePrivateUserChatByUsernameAsync failed for account {AccountId}", accountId);
            return (PrivateChatErrorKind.Upstream, BuildErrorMessage(summary, details), null);
        }
    }

    private async Task<(PrivateChatErrorKind Error, string? Message, PrivateUserChatTarget? Target)> ResolvePrivateUserChatByIdAsync(
        int accountId,
        long userId,
        CancellationToken cancellationToken)
    {
        try
        {
            var target = await TelegramTransientConnectionRetry.ExecuteAsync<PrivateUserChatTarget?>(
                async () =>
                {
                    var client = await GetOrCreateConnectedClientAsync(accountId, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();

                    var selfId = client.User?.id ?? 0;
                    if (userId == selfId || userId == 777000)
                        return null;

                    var dialogs = await ExecuteTelegramRequestAsync(
                        accountId,
                        "读取私聊会话列表",
                        () => client.Messages_GetAllDialogs(),
                        cancellationToken,
                        resetClientOnTimeout: false);
                    cancellationToken.ThrowIfCancellationRequested();

                    foreach (var dialog in dialogs.Dialogs.OfType<TL.Dialog>())
                    {
                        if (dialog.peer is not PeerUser peerUser || peerUser.user_id != userId)
                            continue;

                        if (!dialogs.users.TryGetValue(userId, out var userBase) || userBase is not User user)
                            return null;

                        if (user.IsBot || user.access_hash == 0 || user.flags.HasFlag(User.Flags.deleted))
                            return null;

                        return BuildPrivateUserChatTarget(user);
                    }

                    return null;
                },
                () => _clientPool.RemoveClientAsync(accountId),
                cancellationToken,
                ex => _logger.LogWarning(
                    "Transient Telegram connection failure while resolving private chat user for account {AccountId}; rebuilding client once ({ErrorType})",
                    accountId,
                    ex.GetBaseException().GetType().Name));

            return target == null
                ? (PrivateChatErrorKind.ChatNotFound,
                    "未找到该 Telegram 用户的私聊会话（仅支持当前账号已有的私聊用户，且不能是当前账号自身）", null)
                : (PrivateChatErrorKind.None, null, target);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex) when (!TelegramRpcErrorTranslator.IsFloodWait(ex))
        {
            var (summary, details) = MapTelegramException(ex);
            _logger.LogWarning(ex, "ResolvePrivateUserChatByIdAsync failed for account {AccountId}", accountId);
            return (PrivateChatErrorKind.Upstream, BuildErrorMessage(summary, details), null);
        }
    }

    /// <summary>
    /// 读取与指定普通用户的私聊历史消息（最新消息在前）。
    /// </summary>
    public async Task<(PrivateChatErrorKind Error, string? Message, PrivateUserChatTarget? Target, IReadOnlyList<PrivateUserChatMessage> Messages)> GetPrivateUserChatMessagesAsync(
        int accountId,
        string chat,
        int limit,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 100);

        var resolved = await ResolvePrivateUserChatAsync(accountId, chat, cancellationToken);
        if (resolved.Error != PrivateChatErrorKind.None || resolved.Target == null)
            return (resolved.Error, resolved.Message, null, Array.Empty<PrivateUserChatMessage>());

        var target = resolved.Target;
        try
        {
            var messages = await TelegramTransientConnectionRetry.ExecuteAsync<IReadOnlyList<PrivateUserChatMessage>>(
                async () =>
                {
                    var client = await GetOrCreateConnectedClientAsync(accountId, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();

                    var history = await ExecuteTelegramRequestAsync(
                        accountId,
                        "读取私聊历史消息",
                        () => client.Messages_GetHistory(target.Peer, limit: limit),
                        cancellationToken,
                        resetClientOnTimeout: false);
                    cancellationToken.ThrowIfCancellationRequested();

                    var items = new List<PrivateUserChatMessage>();
                    if (history.Messages == null)
                        return items;

                    foreach (var messageBase in history.Messages)
                    {
                        if (messageBase is not Message message)
                            continue;

                        items.Add(MapPrivateUserChatMessage(message));
                    }

                    return items.Take(limit).ToList();
                },
                () => _clientPool.RemoveClientAsync(accountId),
                cancellationToken,
                ex => _logger.LogWarning(
                    "Transient Telegram connection failure while reading private chat history for account {AccountId}; rebuilding client once ({ErrorType})",
                    accountId,
                    ex.GetBaseException().GetType().Name));

            return (PrivateChatErrorKind.None, null, target, messages);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex) when (!TelegramRpcErrorTranslator.IsFloodWait(ex))
        {
            var (summary, details) = MapTelegramException(ex);
            _logger.LogWarning(ex, "GetPrivateUserChatMessagesAsync failed for account {AccountId}", accountId);
            return (PrivateChatErrorKind.Upstream, BuildErrorMessage(summary, details), target, Array.Empty<PrivateUserChatMessage>());
        }
    }

    /// <summary>
    /// 向已解析的普通用户发送私聊文本消息。发送不做自动重试，避免网络抖动导致重复发送。
    /// </summary>
    public async Task<(PrivateChatErrorKind Error, string? Message, PrivateUserChatTarget? Target, int? MessageId)> SendPrivateUserChatMessageAsync(
        int accountId,
        string chat,
        string text,
        int? replyToMessageId,
        CancellationToken cancellationToken = default)
    {
        var content = text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(content))
            return (PrivateChatErrorKind.InvalidText, "消息内容为空", null, null);

        var resolved = await ResolvePrivateUserChatAsync(accountId, chat, cancellationToken);
        if (resolved.Error != PrivateChatErrorKind.None || resolved.Target == null)
            return (resolved.Error, resolved.Message, null, null);

        var target = resolved.Target;
        try
        {
            var client = await GetOrCreateConnectedClientAsync(accountId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var sent = await ExecuteTelegramRequestAsync(
                accountId,
                "发送私聊消息",
                () => client.SendMessageAsync(target.Peer, content, null, replyToMessageId ?? 0),
                cancellationToken,
                resetClientOnTimeout: false);
            cancellationToken.ThrowIfCancellationRequested();

            if (sent == null || sent.id <= 0)
                return (PrivateChatErrorKind.Upstream, "Telegram 未返回发送后的消息 ID", target, null);

            return (PrivateChatErrorKind.None, null, target, sent.id);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex) when (!TelegramRpcErrorTranslator.IsFloodWait(ex))
        {
            var (summary, details) = MapTelegramException(ex);
            _logger.LogWarning(ex, "SendPrivateUserChatMessageAsync failed for account {AccountId}", accountId);
            return (PrivateChatErrorKind.Upstream, BuildErrorMessage(summary, details), target, null);
        }
    }

    private static PrivateUserChatTarget BuildPrivateUserChatTarget(User user)
    {
        var username = NormalizePrivateChatUsername(user.username);
        return new PrivateUserChatTarget(
            new InputPeerUser(user.id, user.access_hash),
            user.id,
            username,
            BuildPrivateUserDisplayName(user, username),
            user.IsBot);
    }

    private static string? NormalizePrivateChatUsername(string? username)
    {
        var value = (username ?? string.Empty).Trim().TrimStart('@');
        return value.Length == 0 ? null : value;
    }

    private static string BuildPrivateUserDisplayName(User user, string? username)
    {
        var parts = new[] { user.first_name, user.last_name }
            .Select(x => (x ?? string.Empty).Trim())
            .Where(x => x.Length > 0)
            .ToArray();
        if (parts.Length > 0)
            return string.Join(' ', parts);

        if (!string.IsNullOrWhiteSpace(username))
            return "@" + username;

        return "用户 " + user.id.ToString(CultureInfo.InvariantCulture);
    }

    private static PrivateUserChatMessage MapPrivateUserChatMessage(Message message)
    {
        var date = message.Date;
        var replyTo = message.ReplyHeader?.reply_to_msg_id ?? 0;
        long? senderUserId = message.from_id is PeerUser sender ? sender.user_id : null;

        return new PrivateUserChatMessage(
            message.id,
            date == default ? null : date.ToUniversalTime(),
            message.message ?? string.Empty,
            message.flags.HasFlag(Message.Flags.out_),
            senderUserId,
            replyTo > 0 ? replyTo : null,
            DescribePrivateMessageMedia(message.media));
    }

    private static string? DescribePrivateMessageMedia(object? media)
    {
        return media switch
        {
            null => null,
            MessageMediaPhoto => "photo",
            MessageMediaDocument => "document",
            _ => "other"
        };
    }

    private static bool IsAllDigits(string value)
    {
        if (value.Length == 0)
            return false;

        foreach (var c in value)
        {
            if (c is < '0' or > '9')
                return false;
        }

        return true;
    }

    private static bool IsUsernameNotFoundRpc(RpcException ex)
    {
        var message = ex.Message ?? string.Empty;
        return message.Contains("USERNAME_NOT_OCCUPIED", StringComparison.OrdinalIgnoreCase)
               || message.Contains("USERNAME_INVALID", StringComparison.OrdinalIgnoreCase)
               || message.Contains("USERNAME_NOT_FOUND", StringComparison.OrdinalIgnoreCase)
               || message.Contains("USERNAME_PURCHASE_AVAILABLE", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildErrorMessage(string summary, string details)
    {
        return string.IsNullOrWhiteSpace(details) ? summary : $"{summary}：{details}";
    }
}
