using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data.Entities;
using TelegramPanel.Web.OpenApi;
using Xunit;

namespace TelegramPanel.Web.Tests;

public sealed partial class OpenApiTests
{
    private const string Tokens = "/api/panel/access-tokens";
    private const string AccountApi = "/api/v1/accounts/{account}";
    private const string GroupContext = AccountApi + "/groups/{group}/messages/{message_id}/context";

    [Fact]
    public async Task MessageGrantsBindOneAccountAndGroupAcrossHttpAndMcp()
    {
        var source = new MessageSource();
        await using var panel = new TestPanel(messages: source);
        panel.Db.Groups.Add(new Group { Id = 5, TelegramId = 3007, Title = "售后群", CreatorAccountId = 7, AccessHash = 99 });
        await panel.Db.SaveChangesAsync();
        var targets = new[] { new { accountId = 7, groupId = 5 } };
        var denied = await panel.Call("POST", Tokens, "", new
        {
            name = "越权", accountIds = new[] { 7 }, messageTargets = targets,
            scopes = new[] { "accounts:read", MessageScopes.Groups, "groups:send" }
        }, admin: true, csrf: true);
        Assert.Equal(400, denied.Status);
        var issue = await panel.Call("POST", Tokens, "", new
        {
            name = "只看售后群", accountIds = new[] { 7 }, messageTargets = targets,
            scopes = new[] { "accounts:read", MessageScopes.Groups }
        }, admin: true, csrf: true);
        Assert.True(issue.Status == 200, issue.Body.ToString());
        var token = issue.Body.GetProperty("token").GetString()!;
        var full = await panel.Call("GET", "/api/v1/context", token);
        Assert.Equal(5, full.Body.GetProperty("message_targets")[0].GetProperty("group").GetInt32());
        Assert.DoesNotContain("telegram_group_send", full.Body.ToString());
        var compact = await panel.Call("GET", "/api/v1/context", token, query: "?compact=true");
        Assert.Equal(3, compact.Body.EnumerateObject().Count());
        foreach (var name in new[] { "accounts", "account_ids", "scopes" })
            Assert.Equal(full.Body.GetProperty(name).ToString(), compact.Body.GetProperty(name).ToString());

        var http = await panel.Call("GET", GroupContext, token, account: "7", group: "5", messageId: "42", query: "?around=0");
        Assert.True(http.Status == 200, http.Body.ToString());
        var message = Assert.Single(http.Body.GetProperty("messages").EnumerateArray());
        Assert.Equal("售后群", message.GetProperty("group_name").GetString());
        Assert.Equal("原文", message.GetProperty("text").GetString());
        var mcp = await CallTool(panel, token, "telegram_group_message_context",
            new { account = 7, group = 5, message_id = 42, around = 0 });
        Assert.Equal(http.Body.ToString(), mcp.GetProperty("structuredContent").ToString());
        Assert.Equal(404, (await panel.Call("GET", GroupContext, token, account: "7", group: "5", messageId: "43")).Status);
        var other = await CallTool(panel, token, "telegram_group_message_context", new { account = 7, group = 6, message_id = 42 });
        Assert.True(other.GetProperty("isError").GetBoolean());
        Assert.Equal("target_denied", other.GetProperty("structuredContent").GetProperty("error").GetString());
        await panel.Db.Groups.ExecuteUpdateAsync(s => s.SetProperty(g => g.TelegramId, 3010L));
        Assert.Equal(403, (await panel.Call("GET", GroupContext, token, account: "7", group: "5", messageId: "42")).Status);
        var legacy = panel.Store.Create("群资料", new() { [7] = 1007 }, ["accounts:read", "groups:read"]);
        Assert.Equal(403, (await panel.Call("GET", GroupContext, legacy, account: "7", group: "5", messageId: "42")).Status);
        Assert.Equal(3, source.ReadCount);
    }

    [Fact]
    public async Task DirectReadPropagatesTheSameFloodWaitAcrossHttpAndMcp()
    {
        var source = new MessageSource { Limited = true };
        await using var panel = new TestPanel(messages: source);
        var token = DirectToken(panel, MessageScopes.Send);
        const string route = AccountApi + "/direct/{user_id}/messages/search";
        var forbidden = await panel.Call("GET", route, token, account: "7", userId: "99");
        Assert.Equal(403, forbidden.Status);
        Assert.Equal(0, source.ReadCount);
        var http = await panel.Call("GET", route, token, account: "7", userId: "12345");
        Assert.Equal(429, http.Status);
        Assert.Equal("flood_wait", http.Body.GetProperty("error").GetString());
        Assert.True(http.Body.GetProperty("retryable").GetBoolean());
        Assert.Equal(30, http.Body.GetProperty("retry_after").GetInt32());
        var mcp = await CallTool(panel, token, "telegram_direct_messages_search", new { account = 7, user_id = "12345" });
        Assert.True(mcp.GetProperty("isError").GetBoolean());
        Assert.Equal(http.Body.ToString(), mcp.GetProperty("structuredContent").ToString());
    }

    [Fact]
    public async Task PreviewDoesNotReserveTheRequestOrDiscloseDraftInReceipt()
    {
        var source = new MessageSource();
        await using var panel = new TestPanel(messages: source);
        var token = DirectToken(panel, MessageScopes.Send);
        var draft = new { user_id = "12345", text = "草稿正文", reply_to = 42, request_id = "msg-01" };
        var preview = await panel.Call("POST", AccountApi + "/messages/preview", token, draft, "7");
        Assert.True(preview.Status == 200, preview.Body.ToString());
        Assert.True(preview.Body.GetProperty("allowed").GetBoolean());
        Assert.Equal("草稿正文", preview.Body.GetProperty("text").GetString());
        Assert.Equal("原文", preview.Body.GetProperty("original").GetProperty("text").GetString());
        Assert.Equal(0, source.Sends);
        var sent = await panel.Call("POST", AccountApi + "/messages/send-target", token, draft, "7");
        Assert.True(sent.Status == 200, sent.Body.ToString());
        Assert.False(sent.Body.TryGetProperty("text", out _));
        Assert.False(sent.Body.TryGetProperty("original", out _));
        var retry = await CallTool(panel, token, "telegram_message_send_target",
            new { account = 7, user_id = "12345", text = "草稿正文", reply_to = 42, request_id = "msg-01" });
        Assert.Equal(sent.Body.ToString(), retry.GetProperty("structuredContent").ToString());
        Assert.Equal(1, source.Sends);
    }

    [Fact]
    public async Task DifferentTokensCannotReplyToTheSameIncomingMessageDuringOrAfterSubmission()
    {
        var receipt = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new MessageSource { PendingReceipt = receipt.Task };
        await using var panel = new TestPanel(messages: source);
        var first = DirectToken(panel, MessageScopes.Reply);
        var second = DirectToken(panel, MessageScopes.Reply);
        var send = panel.Call("POST", AccountApi + "/messages/reply", first,
            new { user_id = "12345", text = "甲", reply_to = 42, request_id = "first" }, "7");
        Task<JsonElement> TryReply(string key) => CallTool(panel, second, "telegram_guarded_reply",
            new { account = 7, user_id = "12345", text = "乙", reply_to = 42, request_id = key });
        JsonElement during;
        try
        {
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            during = await TryReply("while-pending");
        }
        finally
        {
            receipt.SetResult(43);
        }
        Assert.Equal(200, (await send).Status);
        Assert.Equal("outcome_unknown", during.GetProperty("structuredContent").GetProperty("error").GetString());
        var after = await TryReply("after-confirmed");
        Assert.Equal("already_replied", after.GetProperty("structuredContent").GetProperty("error").GetString());
        Assert.Equal(1, source.Sends);
    }

    [Fact]
    public async Task PausingAfterPreviewBlocksGuardedReplyAndIsVisibleOnReload()
    {
        var source = new MessageSource();
        await using var panel = new TestPanel(messages: source);
        var token = DirectToken(panel, MessageScopes.Reply);
        var draft = new { user_id = "12345", text = "收到", reply_to = 42, request_id = "rep-01" };
        var preview = await panel.Call("POST", AccountApi + "/messages/reply-preview", token, draft, "7");
        Assert.True(preview.Status == 200, preview.Body.ToString());
        Assert.True(preview.Body.GetProperty("allowed").GetBoolean());
        var pause = await panel.Call("POST", Tokens + "/reply-pause", "", new { paused = true }, admin: true, csrf: true);
        Assert.Equal(200, pause.Status);
        Assert.True(panel.ReloadStore().ReplyPaused);
        var again = await panel.Call("POST", AccountApi + "/messages/reply-preview", token, draft, "7");
        Assert.Equal("reply_globally_paused", again.Body.GetProperty("rule").GetString());
        var blocked = await panel.Call("POST", AccountApi + "/messages/reply", token, draft, "7");
        Assert.Equal(409, blocked.Status);
        Assert.Equal("reply_globally_paused", blocked.Body.GetProperty("error").GetString());
        Assert.Equal(0, source.Sends);
    }

    private static string DirectToken(TestPanel panel, string scope) => panel.Store.Create("私聊助手",
        new() { [7] = 1007 }, ["accounts:read", MessageScopes.Direct, scope], [new(7, UserId: "12345")]);

    private static async Task<JsonElement> CallTool(TestPanel panel, string token, string name, object arguments)
    {
        var result = await panel.Call("POST", "/mcp", token, new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments }
        });
        return result.Body.GetProperty("result");
    }

    // 只替代 Telegram 网络边界，管理端、路由、授权、回执与回复规则都走实际实现。
    private sealed class MessageSource : IAgentMessageSource
    {
        private readonly AgentMessage _original = new(42, DateTimeOffset.UtcNow.AddMinutes(-1), "原文", false,
            12345, "小周", null, null, true, false);
        public bool Limited { get; init; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<int>? PendingReceipt { get; init; }
        public int ReadCount { get; private set; }
        public int Sends { get; private set; }

        public Task<AgentMessagePage> ReadAsync(AgentPeer peer, AgentMessageQuery query, CancellationToken ct)
        {
            ReadCount++;
            if (Limited) throw new TL.RpcException(420, "FLOOD_WAIT_30");
            return Task.FromResult(new AgentMessagePage(query.AfterId < 42 ? [_original] : [], false));
        }

        public Task<AgentMessage?> GetAsync(AgentPeer peer, int messageId, CancellationToken ct)
        {
            ReadCount++;
            return Task.FromResult(messageId == 42 ? _original : null);
        }

        public Task<AgentPeer> InspectSendTargetAsync(AgentPeer peer, CancellationToken ct) => Task.FromResult(peer);

        public Task<SubmitAgentMessage> PrepareSendAsync(AgentPeer peer, string text, int? replyTo, CancellationToken ct)
        {
            return Task.FromResult<SubmitAgentMessage>(() =>
            {
                Sends++;
                Started.TrySetResult();
                return Sends == 1 && PendingReceipt != null ? PendingReceipt : Task.FromResult(43);
            });
        }
    }
}
