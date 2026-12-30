using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using TL;
using WTelegram;

namespace TelegramPanel.Core.Services.Telegram;

public partial class AccountTelegramToolsService : IAgentMessageSource
{
    private sealed record AgentReadSnapshot(string RequestId, Client Client, long OwnerId, CancellationToken Token,
        Stopwatch Age, Task<Messages_Dialogs> Dialogs);

    private readonly Dictionary<int, AgentReadSnapshot> _agentReadSnapshots = new();

    // 授权和实际访问使用相同规则，排除自己与 Telegram 系统通知、验证码及回复汇总账号。
    internal static bool IsAgentDirectTarget(long id, long ownerId) => id > 0 && id != ownerId
        && id is not (TelegramSystemUserId or 333000 or 42777 or 489000 or 1271266957);

    Task<AgentMessagePage> IAgentMessageSource.ReadAsync(AgentPeer peer, AgentMessageQuery query, CancellationToken ct)
        => WithAgentDialogAsync(peer, ct, dialog => dialog.ReadAsync(query), reuseReadSnapshot: true);

    Task<AgentMessage?> IAgentMessageSource.GetAsync(AgentPeer peer, int messageId, CancellationToken ct)
        => WithAgentDialogAsync(peer, ct, dialog => dialog.GetAsync(messageId), reuseReadSnapshot: true);

    Task<AgentPeer> IAgentMessageSource.InspectSendTargetAsync(AgentPeer peer, CancellationToken ct)
        => WithAgentDialogAsync(peer, ct, dialog => dialog.InspectSendTargetAsync());

    Task<SubmitAgentMessage> IAgentMessageSource.PrepareSendAsync(AgentPeer peer, string text, int? replyTo, CancellationToken ct)
        => WithAgentDialogAsync(peer, ct, dialog => dialog.PrepareSendAsync(text, replyTo));

    private async Task<T> WithAgentDialogAsync<T>(AgentPeer peer, CancellationToken ct, Func<AgentDialog, Task<T>> action,
        bool reuseReadSnapshot = false)
    {
        try
        {
            var client = await GetOrCreateConnectedClientAsync(peer.AccountId, ct, resumeOnly: true);
            if (peer.OwnerId <= 0 || client.UserId != peer.OwnerId
                || client.User is not { IsActive: true, IsBot: false } self || self.id != peer.OwnerId)
                throw new AgentMessageException("account_changed", "当前登录用户与授权账号不一致");

            ct.ThrowIfCancellationRequested();
            var dialogs = await GetAgentDialogsAsync(client, peer, reuseReadSnapshot, ct);
            return await action(new AgentDialog(client, peer, dialogs, GetTelegramRequestTimeout(), ct));
        }
        catch (Exception ex) when (ex is not AgentMessageException)
        {
            // 恢复会话时连接层可能包装 RPC 异常，保留限流秒数供上层统一处理。
            if (ex.GetBaseException() is RpcException rpc)
            {
                if (IsAgentRateLimit(rpc)) ExceptionDispatchInfo.Throw(rpc);
                if (AgentRejection(rpc) is { } rejection) throw rejection;
            }

            ct.ThrowIfCancellationRequested();
            _logger.LogWarning("账号 {AccountId} 的消息操作失败，异常类型 {ErrorType}", peer.AccountId, ex.GetBaseException().GetType().Name);
            throw new AgentMessageException("telegram_error", "Telegram 消息操作失败，请核对账号连接和会话状态");
        }
    }

    private Task<Messages_Dialogs> GetAgentDialogsAsync(Client client, AgentPeer peer, bool reuseReadSnapshot, CancellationToken ct)
    {
        async Task<Messages_Dialogs> LoadAsync(Stopwatch? age = null)
        {
            var dialogs = await ExecuteTelegramRequestAsync(peer.AccountId, "核对消息会话",
                () => client.Messages_GetAllDialogs(), ct, resetClientOnTimeout: false);
            // 快照仅用于会话定位，不保留其他对话的消息正文。
            dialogs.messages = [];
            age?.Start();
            return dialogs;
        }

        // 同一请求的多群查询可共享正在拉取的列表。长轮询、预览和发送都要重新核对权限。
        var requestId = Activity.Current?.Id;
        lock (_agentReadSnapshots)
        {
            if (!reuseReadSnapshot || requestId == null)
            {
                _agentReadSnapshots.Remove(peer.AccountId);
                return LoadAsync();
            }

            if (_agentReadSnapshots.TryGetValue(peer.AccountId, out var snapshot)
                && snapshot.RequestId == requestId && snapshot.Token == ct && snapshot.OwnerId == peer.OwnerId
                && ReferenceEquals(snapshot.Client, client) && !snapshot.Dialogs.IsFaulted && !snapshot.Dialogs.IsCanceled
                && (!snapshot.Dialogs.IsCompleted || snapshot.Age.Elapsed < TimeSpan.FromSeconds(3)))
                return snapshot.Dialogs;

            var age = new Stopwatch();
            var load = LoadAsync(age);
            _agentReadSnapshots[peer.AccountId] = new AgentReadSnapshot(requestId, client, peer.OwnerId, ct, age, load);
            return load;
        }
    }

    private static bool IsAgentRateLimit(RpcException rpc) => rpc.Code is 420 or 429
        || rpc.Message.Contains("FLOOD", StringComparison.Ordinal) || rpc.Message.StartsWith("SLOWMODE_WAIT", StringComparison.Ordinal);

    private static AgentMessageException? AgentRejection(RpcException rpc) => rpc.Message switch
    {
        "CHAT_WRITE_FORBIDDEN" or "CHAT_SEND_PLAIN_FORBIDDEN" or "USER_BANNED_IN_CHANNEL" or "CHAT_RESTRICTED"
            or "USER_IS_BLOCKED" or "YOU_BLOCKED_USER" or "USER_PRIVACY_RESTRICTED" or "CHAT_ADMIN_REQUIRED"
            or "PREMIUM_ACCOUNT_REQUIRED" or "ALLOW_PAYMENT_REQUIRED_X" or "TOPIC_CLOSED" => AgentWriteForbidden(),
        "CHANNEL_PRIVATE" or "CHANNEL_INVALID" or "CHAT_ID_INVALID" or "USER_NOT_PARTICIPANT" or "PEER_ID_INVALID"
            or "USER_DEACTIVATED" or "INPUT_USER_DEACTIVATED" => AgentPeerUnavailable(),
        "REPLY_MESSAGE_ID_INVALID" or "REPLY_TO_INVALID" or "MESSAGE_ID_INVALID" or "MSG_ID_INVALID" => AgentReplyUnavailable(),
        "MESSAGE_TOO_LONG" or "MESSAGE_EMPTY" => new("invalid_text", "消息正文为空或过长"),
        _ when rpc.Code is 401 or 403 => new("telegram_forbidden", "Telegram 拒绝了当前账号的操作"),
        _ => null
    };

    private static AgentMessageException AgentPeerUnavailable()
        => new("peer_unavailable", "当前账号无法访问指定会话，请核对目标和会话权限");

    private static AgentMessageException AgentWriteForbidden()
        => new("write_forbidden", "当前账号无权在此会话发送文本消息");

    private static AgentMessageException AgentReplyUnavailable()
        => new("message_not_found", "引用消息已删除或不属于指定会话");

    internal sealed partial class AgentDialog
    {
        private readonly Client _client;
        private readonly AgentPeer _peer;
        private readonly InputPeer _target;
        private readonly ChatBase? _group;
        private readonly int _readInboxMaxId;
        private readonly TimeSpan _timeout;
        private readonly CancellationToken _ct;

        internal AgentDialog(Client client, AgentPeer peer, Messages_Dialogs dialogs, TimeSpan timeout, CancellationToken ct)
        {
            _client = client;
            _timeout = timeout;
            _ct = ct;
            if (peer.PeerId <= 0) throw AgentPeerUnavailable();
            if (peer.Kind == AgentPeerKind.User)
            {
                var user = ResolveUser(peer, dialogs);
                _target = user.ToInputPeer();
                _peer = peer with { Name = BuildPrivateUserDisplayName(user, NormalizePrivateChatUsername(user.username)) };
            }
            else
            {
                _group = ResolveGroup(peer, dialogs);
                _target = _group.ToInputPeer();
                _peer = peer with { Name = _group.Title };
            }

            // users/chats 还可能包含转发来源等附带对象，必须有同类型、同 ID 的实际对话。
            var dialog = dialogs.Dialogs.OfType<Dialog>().FirstOrDefault(d => IsSamePeer(_target, d.peer))
                ?? throw AgentPeerUnavailable();
            _readInboxMaxId = dialog.read_inbox_max_id;
        }

        private static User ResolveUser(AgentPeer peer, Messages_Dialogs dialogs)
        {
            var id = peer.PeerId;
            if (!IsAgentDirectTarget(id, peer.OwnerId)
                || !dialogs.users.TryGetValue(id, out var user) || user.id != id || user.access_hash == 0
                || user.IsBot || !user.IsActive || (user.flags & (User.Flags.self | User.Flags.support | User.Flags.min)) != 0)
                throw AgentPeerUnavailable();
            return user;
        }

        private static ChatBase ResolveGroup(AgentPeer peer, Messages_Dialogs dialogs)
        {
            if (!dialogs.chats.TryGetValue(peer.PeerId, out var chat) || chat.ID != peer.PeerId
                || !chat.IsActive || chat.IsChannel || IsRestricted(chat, ChatBannedRights.Flags.view_messages))
                throw AgentPeerUnavailable();

            if (peer.Kind == AgentPeerKind.Group && chat is Chat { migrated_to: null }) return chat;
            if (peer.Kind == AgentPeerKind.Supergroup && chat is Channel { access_hash: not 0 } group
                && group.flags.HasFlag(Channel.Flags.megagroup) && !group.flags.HasFlag(Channel.Flags.min)
                && !group.flags2.HasFlag(Channel.Flags2.monoforum))
                return group;
            throw AgentPeerUnavailable();
        }

        private static bool IsAdmin(ChatBase chat) => chat switch
        {
            Chat basic => basic.flags.HasFlag(Chat.Flags.creator) || basic.admin_rights != null,
            Channel group => group.flags.HasFlag(Channel.Flags.creator) || group.admin_rights != null,
            _ => false
        };

        private static bool IsRestricted(ChatBase chat, ChatBannedRights.Flags rights)
        {
            if (chat is Channel { banned_rights: { } personal } && (personal.flags & rights) != 0) return true;
            return !IsAdmin(chat) && chat.IsBanned(rights);
        }

        internal async Task<AgentPeer> InspectSendTargetAsync()
        {
            if (_target is InputPeerUser user)
            {
                var result = await RequestAsync(() => _client.Users_GetFullUser(new InputUser(user.user_id, user.access_hash)));
                var full = result.full_user;
                if (full.id != _peer.PeerId) throw AgentPeerUnavailable();
                if ((full.flags & (UserFull.Flags.blocked | UserFull.Flags.contact_require_premium)) != 0
                    || full.send_paid_messages_stars > 0)
                    throw AgentWriteForbidden();
            }

            const ChatBannedRights.Flags sendText = ChatBannedRights.Flags.send_messages | ChatBannedRights.Flags.send_plain;
            if (_group != null && IsRestricted(_group, sendText)) throw AgentWriteForbidden();
            if (_group is Channel channel)
            {
                if (channel.flags.HasFlag(Channel.Flags.gigagroup) && !IsAdmin(channel)) throw AgentWriteForbidden();
                if (channel.flags.HasFlag(Channel.Flags.slowmode_enabled) || channel.send_paid_messages_stars > 0)
                {
                    var result = await RequestAsync(() => _client.Channels_GetFullChannel(channel));
                    if (result.full_chat is not ChannelFull full || full.id != _peer.PeerId) throw AgentPeerUnavailable();
                    if (full.send_paid_messages_stars > 0 || full.slowmode_next_send_date > DateTime.UtcNow)
                        throw AgentWriteForbidden();
                }
            }
            return _peer;
        }

        private Task<T> RequestAsync<T>(Func<Task<T>> request)
        {
            _ct.ThrowIfCancellationRequested();
            return request().WaitAsync(_timeout, _ct);
        }

        private async Task<Messages_MessagesBase> GetByIdsAsync(IEnumerable<int> ids)
        {
            var inputs = ids.Select(id => (InputMessage)id).ToArray();
            try
            {
                return await RequestAsync(() => _target is InputPeerChannel channel
                    ? _client.Channels_GetMessages(new InputChannel(channel.channel_id, channel.access_hash), inputs)
                    : _client.Messages_GetMessages(inputs));
            }
            catch (RpcException ex) when (inputs.Length == 1 && ex.Message is "MESSAGE_ID_INVALID" or "MSG_ID_INVALID")
            {
                return new Messages_Messages { messages = [] };
            }
        }

        private async Task<(Message Message, Messages_MessagesBase Source)?> FindAsync(int id)
        {
            if (id <= 0) return null;
            var source = await GetByIdsAsync([id]);
            // 普通群和私聊共用账号级消息 ID 空间，按 ID 命中不代表消息属于授权会话。
            var message = source.Messages.OfType<Message>().FirstOrDefault(m => m.id == id && IsSamePeer(_target, m.peer_id));
            return message == null ? null : (message, source);
        }

        internal async Task<AgentMessage?> GetAsync(int id)
        {
            if (await FindAsync(id) is not { } found) return null;
            var message = MapMessage(found.Message, found.Source);
            if (message.ReplyToMessageId is not int parentId) return message;
            var parent = await FindAsync(parentId);
            return message with { ReplyToMe = parent is { } original && IsMessageFromCurrentAccount(original.Message, _peer.OwnerId) };
        }

        internal async Task<SubmitAgentMessage> PrepareSendAsync(string text, int? replyTo)
        {
            if (string.IsNullOrWhiteSpace(text)) throw new AgentMessageException("invalid_text", "消息正文不能为空");
            await InspectSendTargetAsync();
            if (replyTo is int id && await FindAsync(id) is null) throw AgentReplyUnavailable();
            return () => SubmitAsync(text, replyTo);
        }

        private async Task<int> SubmitAsync(string text, int? replyTo)
        {
            var randomId = WTelegram.Helpers.RandomLong();
            var reply = replyTo is int replyId ? new InputReplyToMessage { reply_to_msg_id = replyId } : null;
            _ct.ThrowIfCancellationRequested();
            try
            {
                // 只提交一次。中途取消也无法撤回请求，只有明确拒绝和本次发送的回执能确定结果。
                var updates = await _client.Messages_SendMessage(_target, text, randomId, reply_to: reply).WaitAsync(_timeout, _ct);
                var sentId = updates is UpdateShortSentMessage sent
                    ? sent.id
                    : updates?.UpdateList?.OfType<UpdateMessageID>().FirstOrDefault(update => update.random_id == randomId)?.id;
                if (sentId is > 0) return sentId.Value;
            }
            catch (RpcException rpc) when (rpc.Code is >= 400 and < 500)
            {
                if (IsAgentRateLimit(rpc)) throw;
                if (AgentRejection(rpc) is { } rejection) throw rejection;
            }
            catch (Exception)
            {
                // 超时、断网或服务端错误均可能发生在 Telegram 已接收消息之后。
            }
            throw new AgentMessageException("outcome_unknown", "发送结果未确认，请先核对会话中的实际消息，避免重复发送");
        }
    }
}
