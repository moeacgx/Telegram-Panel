using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using TelegramPanel.Core.Services.Telegram;

namespace TelegramPanel.Web.OpenApi;

internal static partial class OpenMessageReads
{
    // 会话改名不影响续读，登录身份、会话类型或任一实际 ID 改变则失效。
    private static AgentPeer Identity(AgentPeer peer) => peer with { Name = "" };

    private sealed record Position(int Id, DateTimeOffset? Since = null);

    private sealed class Cursor(OpenCall call, string operation, object filters)
    {
        // 使用面板已有的持久密钥。用途只包含条件摘要，避免将搜索词等写入日志。
        private readonly IDataProtector _protector = call.Get<IDataProtectionProvider>().CreateProtector(
            "TelegramPanel.OpenMessageReads.v1", operation, Convert.ToHexString(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(new { call.TokenId, call.AccountId, call.TelegramUserId, filters }))));

        public string Write<T>(T value) => _protector.Protect(JsonSerializer.Serialize(value));

        public T? Read<T>() where T : class
        {
            if (!call.Has("cursor")) return null;
            try
            {
                return JsonSerializer.Deserialize<T>(_protector.Unprotect(call.Text("cursor"))) ?? throw Invalid();
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
            {
                throw Invalid();
            }
        }

        public static OpenApiException Invalid() => new(400, "invalid_cursor", "游标无效或与当前授权、会话或查询条件不匹配");
    }

    private sealed record Page(IReadOnlyList<AgentMessage> Messages, int Boundary, bool HasMore, int? MissingAnchor = null);

    private static async Task<Page> ReadPageAsync(OpenCall call, AgentPeer peer, AgentMessageQuery query,
        bool incomingOnly = false)
    {
        var source = call.Get<IAgentMessageSource>();
        var limit = query.Limit;
        var messages = new List<AgentMessage>(limit);
        // 历史页的 HasMore 也可能只剩自己的消息。多看一条有效入站消息再报告 has_more。
        var lookAhead = incomingOnly && query.Mode == AgentReadMode.History;
        if (lookAhead) query = query with { Limit = Math.Min(limit + 1, 100) };
        var boundary = query.OldestFirst ? query.AfterId : query.BeforeId;
        // 私聊和普通群之间可交错分配 ID。仅检查上次确实见过的消息是否仍可见，不从编号空洞推断丢失。
        var checkAnchor = lookAhead && query.OldestFirst && boundary > 0;
        if (checkAnchor) query = query with { AfterId = boundary - 1 };
        int? missingAnchor = null;
        while (true)
        {
            call.CancellationToken.ThrowIfCancellationRequested();
            var previous = boundary;
            var page = await source.ReadAsync(peer, query, call.CancellationToken);
            if (checkAnchor)
            {
                if (!page.Messages.Any(m => m.Id == boundary)) missingAnchor = boundary;
                checkAnchor = false;
            }
            var ordered = query.OldestFirst ? page.Messages.OrderBy(m => m.Id) : page.Messages.OrderByDescending(m => m.Id);
            foreach (var message in ordered)
            {
                // 同一条消息可能既被提及又被回复。只跨过已交付或明确过滤的消息。
                if (query.OldestFirst ? message.Id <= boundary : boundary > 0 && message.Id >= boundary)
                    continue;
                if (!incomingOnly || (!message.Outgoing && message.SenderUserId != peer.OwnerId))
                {
                    if (messages.Count == limit) return new(messages, boundary, true, missingAnchor);
                    messages.Add(message);
                }
                boundary = message.Id;
            }

            if (!page.HasMore || (!lookAhead && messages.Count == limit))
                return new(messages, boundary, page.HasMore, missingAnchor);
            if (boundary == previous)
                throw new OpenApiException(502, "message_page_stalled", "消息源未返回可继续翻页的消息 ID", true);
            query = query.OldestFirst ? query with { AfterId = boundary } : query with { BeforeId = boundary };
            if (lookAhead) query = query with { Limit = Math.Min(100, limit - messages.Count + 1) };
        }
    }
}
