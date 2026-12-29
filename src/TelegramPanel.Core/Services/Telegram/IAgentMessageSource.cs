namespace TelegramPanel.Core.Services.Telegram;

internal enum AgentPeerKind { User, Group, Supergroup }

// 同号的普通群与超级群是不同会话，执行时还要核对账号实际登录身份。
internal sealed record AgentPeer(int AccountId, long OwnerId, AgentPeerKind Kind, long PeerId, int? GroupId, string Name);

internal sealed record AgentMessage(int Id, DateTimeOffset Date, string Text, bool Outgoing,
    long? SenderUserId, string? SenderName, int? ReplyToMessageId, string? MediaType, bool Mentioned, bool ReplyToMe);

internal enum AgentReadMode { History, Search, UnreadMentions }

// 消息 ID 边界均为开区间，时间为左闭右开。增量读取从最早一条开始。
internal sealed record AgentMessageQuery(AgentReadMode Mode, int Limit, int BeforeId = 0, int AfterId = 0,
    bool OldestFirst = false, DateTimeOffset? Since = null, DateTimeOffset? Until = null,
    string Query = "", long? SenderId = null);

internal sealed record AgentMessagePage(IReadOnlyList<AgentMessage> Messages, bool HasMore);

// 完成 Telegram 侧的网络检查后，调用方复核面板授权并占位，最后才提交本次发送。
internal delegate Task<int> SubmitAgentMessage();

internal interface IAgentMessageSource
{
    Task<AgentMessagePage> ReadAsync(AgentPeer peer, AgentMessageQuery query, CancellationToken ct);
    Task<AgentMessage?> GetAsync(AgentPeer peer, int messageId, CancellationToken ct);
    Task<AgentPeer> InspectSendTargetAsync(AgentPeer peer, CancellationToken ct);
    Task<SubmitAgentMessage> PrepareSendAsync(AgentPeer peer, string text, int? replyTo, CancellationToken ct);
}

internal sealed class AgentMessageException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
