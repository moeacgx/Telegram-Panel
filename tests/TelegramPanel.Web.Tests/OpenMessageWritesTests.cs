using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Web.OpenApi;
using Xunit;

namespace TelegramPanel.Web.Tests;

public sealed class OpenMessageWritesTests
{
    private static readonly AgentPeer Peer = new(7, 1007, AgentPeerKind.User, 12345, null, "私聊");

    [Theory]
    [InlineData("telegram_message_preview", "preview", MessageScopes.Send, true)]
    [InlineData("telegram_message_send_target", "send-target", MessageScopes.Send, false)]
    [InlineData("telegram_reply_preview", "reply-preview", MessageScopes.Reply, true)]
    [InlineData("telegram_guarded_reply", "reply", MessageScopes.Reply, false)]
    public void ToolsKeepTheirRoutesAndOnlyGuardedRepliesRequireAnOriginal(string name, string path,
        string scope, bool preview)
    {
        var op = OpenCatalog.All.Single(o => o.Name == name);
        Assert.Equal("POST", op.Method);
        Assert.Equal("/accounts/{account}/messages/" + path, op.Path);
        Assert.Equal(scope, op.Scope);
        Assert.Equal(preview, op.Preview);
        Assert.Equal(scope == MessageScopes.Reply, op.Fields.Single(f => f.Name == "reply_to").Required);
        Assert.NotNull(op.OutputSchema);
    }

    [Fact]
    public async Task PreviewInspectsTheLiveNameWithoutSendingReservingOrCachingText()
    {
        await using var panel = new Panel();
        var input = new { account = 7, user_id = "12345", text = "拟发内容", reply_to = 10, request_id = "one" };
        var preview = await panel.Call("telegram_reply_preview", input);
        Assert.True(preview.GetProperty("allowed").GetBoolean());
        Assert.Equal("实际名称", preview.GetProperty("target_name").GetString());
        Assert.Equal("原文内容", preview.GetProperty("original").GetProperty("text").GetString());
        Assert.Equal("拟发内容", preview.GetProperty("text").GetString());
        Assert.Equal(0, panel.Source.Sends);
        Assert.False(File.Exists(Path.Combine(panel.Root, "reply-ledger.db")));
        Assert.False(Directory.Exists(Path.Combine(panel.Root, "requests")));

        var result = await panel.Call("telegram_guarded_reply", input);
        Assert.Equal(50, result.GetProperty("message_id").GetInt32());
        Assert.Equal(10, result.GetProperty("reply_to").GetInt32());
        Assert.False(result.TryGetProperty("original", out _));
        Assert.False(result.TryGetProperty("text", out _));
        await panel.Call("telegram_guarded_reply", input);
        Assert.Equal(1, panel.Source.Sends);
        Assert.Equal(1, panel.Source.Inspections);
    }

    [Fact]
    public async Task PreviewAndSendEnforceTheSameLengthLimit()
    {
        await using var panel = new Panel();
        var input = new { account = 7, user_id = "12345", text = new string('文', 501), reply_to = 10, request_id = "long" };
        var preview = await panel.Call("telegram_reply_preview", input);
        Assert.False(preview.GetProperty("allowed").GetBoolean());
        Assert.Equal("reply_too_long", preview.GetProperty("rule").GetString());
        var result = await panel.Call("telegram_guarded_reply", input);
        Assert.Equal("reply_too_long", result.GetProperty("error").GetString());
        Assert.Equal(0, panel.Source.Sends);
    }

    [Fact]
    public async Task TargetSendRechecksRiskAndRejectsAnAbsentReference()
    {
        await using var panel = new Panel();
        var preview = await panel.Call("telegram_message_preview",
            new { account = 7, user_id = "12345", text = "发送", request_id = "preview" });
        Assert.True(preview.GetProperty("allowed").GetBoolean());
        panel.Db.Accounts.Single().LastLoginAt = DateTime.UtcNow;
        await panel.Db.SaveChangesAsync();
        var risk = await panel.Call("telegram_message_send_target",
            new { account = 7, user_id = "12345", text = "发送", request_id = "risk" });
        Assert.Equal("account_risk_confirm_required", risk.GetProperty("error").GetString());
        var missing = await panel.Call("telegram_message_send_target",
            new { account = 7, user_id = "12345", text = "发送", reply_to = 99, confirm_risk = true, request_id = "absent" });
        Assert.Equal("message_not_found", missing.GetProperty("error").GetString());
        Assert.Equal(0, panel.Source.Sends);
        await panel.Call("telegram_message_send_target",
            new { account = 7, user_id = "12345", text = "发送", confirm_risk = true, request_id = "send" });
        Assert.Equal(1, panel.Source.Sends);
        Assert.Equal(1, panel.Source.Inspections);
    }

    [Theory]
    [InlineData(true, "reply_globally_paused")]
    [InlineData(false, "reply_paused")]
    public async Task PausingDuringHistoryReadStopsTheInflightReply(bool global, string rule)
    {
        await using var panel = new Panel();
        var token = panel.Store.ActiveTokens().Single(t => t.ReplyPolicy != null);
        panel.Source.OnRead = () =>
        {
            if (global) panel.Store.SetReplyPaused(true);
            else panel.Store.SetReplyPaused(token.Id, true);
        };
        var result = await panel.Call("telegram_guarded_reply",
            new { account = 7, user_id = "12345", text = "回复", reply_to = 10, request_id = "pause" });
        Assert.Equal(rule, result.GetProperty("error").GetString());
        Assert.Equal(0, panel.Source.Sends);
        Assert.False(File.Exists(Path.Combine(panel.Root, "reply-ledger.db")));
    }

    [Fact]
    public async Task PauseDuringTelegramPermissionCheckBlocksSubmissionBeforeReservation()
    {
        await using var panel = new Panel();
        panel.Source.OnPrepare = () => panel.Store.SetReplyPaused(true);
        var result = await panel.Call("telegram_guarded_reply",
            new { account = 7, user_id = "12345", text = "回复", reply_to = 10, request_id = "late-pause" });
        Assert.Equal("reply_globally_paused", result.GetProperty("error").GetString());
        Assert.Equal(0, panel.Source.Sends);
        Assert.False(File.Exists(Path.Combine(panel.Root, "reply-ledger.db")));
    }

    [Fact]
    public async Task RevokeDuringTargetPreparationBlocksUnquotedSend()
    {
        await using var panel = new Panel();
        var token = panel.Store.ActiveTokens().Single(t => t.Scopes.Contains(MessageScopes.Send));
        panel.Source.OnPrepare = () => panel.Store.Revoke(token.Id);
        var result = await panel.Call("telegram_message_send_target",
            new { account = 7, user_id = "12345", text = "发送", request_id = "late-revoke" });
        Assert.Equal("unauthorized", result.GetProperty("error").GetString());
        Assert.Equal(0, panel.Source.Sends);
        Assert.False(File.Exists(Path.Combine(panel.Root, "reply-ledger.db")));
    }

    [Fact]
    public async Task TimeoutBlocksTheNextRequestEvenWithADifferentRequestId()
    {
        await using var panel = new Panel();
        panel.Source.Timeout = true;
        foreach (var id in new[] { "initial", "retry" })
        {
            var result = await panel.Call("telegram_guarded_reply",
                new { account = 7, user_id = "12345", text = "回复", reply_to = 10, request_id = id });
            Assert.Equal("outcome_unknown", result.GetProperty("error").GetString());
        }
        Assert.Equal(1, panel.Source.Sends);
    }

    [Fact]
    public async Task FinalReceiptWriteFailureLeavesTheOriginalReservationInPlace()
    {
        await using var panel = new Panel();
        panel.Source.OnPrepare = () =>
        {
            // 模拟已保存占位、提交成功后，最终回执的暂存路径无法写入。
            var receipt = Directory.GetFiles(Path.Combine(panel.Root, "requests"), "*.json").Single();
            Directory.CreateDirectory(receipt + ".tmp");
        };
        var input = new { account = 7, user_id = "12345", text = "回复", reply_to = 10, request_id = "finalize" };
        var sent = await panel.Call("telegram_guarded_reply", input);
        Assert.Equal("outcome_unknown", sent.GetProperty("error").GetString());
        var replay = await panel.Call("telegram_guarded_reply", input);
        Assert.Equal("outcome_unknown", replay.GetProperty("error").GetString());
        Assert.Equal(1, panel.Source.Sends);
    }

    [Fact]
    public async Task RateLimitPreviewReturnsSecondsWithoutConsumingAnotherSlot()
    {
        await using var panel = new Panel();
        var token = panel.Store.ActiveTokens().Single(t => t.ReplyPolicy != null);
        var prior = panel.Ledger.CheckOrReserve(Peer, 9, token.Id, token.ReplyPolicy, false);
        panel.Ledger.Finish(prior.EntryId, 49);
        var input = new { account = 7, user_id = "12345", text = "稍后处理", reply_to = 10, request_id = "quota" };
        var preview = await panel.Call("telegram_reply_preview", input);
        Assert.Equal("reply_rate_limited", preview.GetProperty("rule").GetString());
        Assert.InRange(preview.GetProperty("retry_after").GetInt32(), 1, 60);
        var denied = await panel.Call("telegram_guarded_reply", input);
        Assert.Equal("reply_rate_limited", denied.GetProperty("error").GetString());
        Assert.InRange(denied.GetProperty("retry_after").GetInt32(), 1, 60);
        Assert.Equal(0, panel.Source.Sends);
    }

    [Fact]
    public async Task ReservationSurvivesRestartAndUsesTelegramIdentityAcrossTokens()
    {
        await using var panel = new Panel();
        var policy = new OpenReplyPolicy(MaxPerHour: 1);
        var ledger = panel.Ledger;
        var results = await Task.WhenAll(Enumerable.Range(1, 4).Select(i => Task.Run(() =>
            ledger.CheckOrReserve(Peer with { AccountId = i }, 10, $"token-{i}", policy, preview: false))));
        var accepted = Assert.Single(results, r => r.Denial == null);
        Assert.All(results.Where(r => r.Denial != null), r => Assert.Equal("outcome_unknown", r.Denial!.Code));
        var reloaded = new OpenReplyLedger(panel.App.Configuration, panel.App.Environment);
        Assert.Equal("outcome_unknown", reloaded.CheckOrReserve(Peer, 10, "other", policy, true).Denial?.Code);
        reloaded.Finish(accepted.EntryId, 50);
        Assert.Equal("already_replied", reloaded.CheckOrReserve(Peer, 10, "other", policy, false).Denial?.Code);
        Assert.Null(reloaded.CheckOrReserve(Peer with { OwnerId = 2007 }, 10, "other", policy, true).Denial);
        Assert.Null(reloaded.CheckOrReserve(Peer with { Kind = AgentPeerKind.Group }, 10, "other", policy, true).Denial);
        var reserved = reloaded.CheckOrReserve(Peer, 11, "other", policy, false);
        Assert.Null(reserved.Denial);
        Assert.Equal("reply_rate_limited", reloaded.CheckOrReserve(Peer, 12, "other", policy, true).Denial?.Code);
        reloaded.Finish(reserved.EntryId, null);
        Assert.Null(reloaded.CheckOrReserve(Peer, 11, "other", policy, true).Denial);
    }

    [Fact]
    public async Task ConversationChecksOlderPagesAndDistinguishesKnownAssistantMessagesFromPeople()
    {
        await using var panel = new Panel();
        var group = Peer with { Kind = AgentPeerKind.Supergroup, GroupId = 36 };
        var original = Incoming(10);
        var outgoing = Incoming(9) with { Outgoing = true, SenderUserId = Peer.OwnerId };
        var source = panel.Source;
        source.Messages = [original, outgoing];
        async Task<string?> Check(AgentPeer peer, AgentMessage message) => (await OpenMessageWrites.CheckConversationAsync(
            source, panel.Ledger, peer, message, new OpenReplyPolicy(), CancellationToken.None))?.Code;

        Assert.Equal("reply_mention_required", await Check(group, original));
        Assert.Equal("human_takeover", await Check(group, original with { Mentioned = true }));
        var entry = panel.Ledger.CheckOrReserve(group, null, "sender", null, false);
        panel.Ledger.Finish(entry.EntryId, outgoing.Id);
        Assert.Null(await Check(group, original with { ReplyToMe = true }));
        Assert.Equal("human_takeover", await Check(Peer, original));
        source.Messages = [Incoming(12), original];
        Assert.Null(await Check(Peer, original));
        source.Messages = [outgoing with { Id = 12 }, original];
        var known = panel.Ledger.CheckOrReserve(Peer, null, "sender", null, false);
        panel.Ledger.Finish(known.EntryId, 12);
        Assert.Equal("latest_not_incoming", await Check(Peer, original));
        Assert.Equal("reply_not_incoming", await Check(Peer, outgoing));

        var old = original with { Mentioned = true, Date = DateTimeOffset.UtcNow.AddHours(-3) };
        source.Messages = [Incoming(12), outgoing with { Id = 11, Date = old.Date.AddMinutes(1), ReplyToMessageId = old.Id }, old];
        Assert.Equal("already_replied", await Check(group, old));
    }

    private static AgentMessage Incoming(int id) => new(id, DateTimeOffset.UtcNow.AddMinutes(-1), "原文内容",
        false, Peer.PeerId, "对方", null, null, false, false);

    private sealed class MessageSource : IAgentMessageSource
    {
        public AgentMessage[] Messages { get; set; } = [Incoming(10)];
        public Action? OnRead { get; set; }
        public Action? OnPrepare { get; set; }
        public bool Timeout { get; set; }
        public int Sends { get; private set; }
        public int Inspections { get; private set; }

        public Task<AgentPeer> InspectSendTargetAsync(AgentPeer peer, CancellationToken ct)
        {
            Inspections++;
            return Task.FromResult(peer with { Name = "实际名称" });
        }

        public Task<AgentMessage?> GetAsync(AgentPeer peer, int messageId, CancellationToken ct) =>
            Task.FromResult(Messages.SingleOrDefault(m => m.Id == messageId));

        public Task<AgentMessagePage> ReadAsync(AgentPeer peer, AgentMessageQuery query, CancellationToken ct)
        {
            OnRead?.Invoke();
            var page = Messages.Where(m => (query.BeforeId == 0 || m.Id < query.BeforeId)
                && (query.Since == null || m.Date >= query.Since)).ToArray();
            return Task.FromResult(new AgentMessagePage(page.Take(1).ToArray(), page.Length > 1));
        }

        public Task<SubmitAgentMessage> PrepareSendAsync(AgentPeer peer, string text, int? replyTo, CancellationToken ct)
        {
            OnPrepare?.Invoke();
            return Task.FromResult<SubmitAgentMessage>(() =>
            {
                Sends++;
                if (Timeout) throw new TimeoutException();
                return Task.FromResult(50);
            });
        }
    }

    private sealed class Panel : IAsyncDisposable
    {
        private readonly OpenApiTests.TestPanel _panel;
        public string Root => Path.Combine(App.Environment.ContentRootPath, "open-api");
        public WebApplication App => _panel.App;
        public AppDbContext Db => _panel.Db;
        public OpenTokenStore Store => _panel.Store;
        public OpenReplyLedger Ledger => _panel.Services.GetRequiredService<OpenReplyLedger>();
        public MessageSource Source { get; } = new();

        public Panel()
        {
            _panel = new OpenApiTests.TestPanel(messages: Source);
            foreach (var scope in new[] { MessageScopes.Send, MessageScopes.Reply })
                Store.Create("测试", new() { [7] = 1007 }, ["accounts:read", MessageScopes.Direct, scope],
                    [new OpenMessageTarget(7, UserId: "12345")]);
        }

        public async Task<JsonElement> Call(string name, object body)
        {
            var op = OpenCatalog.All.Single(o => o.Name == name);
            var http = new DefaultHttpContext { RequestServices = _panel.Services };
            var token = Store.ActiveTokens().Single(t => t.Scopes.Contains(op.Scope));
            var accounts = await OpenTokenStore.ReadAccountsAsync(Db, token.AccountIds, CancellationToken.None);
            var response = await OpenApiEndpoints.InvokeAsync(http, token, accounts, op, JsonSerializer.SerializeToElement(body));
            return JsonSerializer.SerializeToElement(response.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }

        public ValueTask DisposeAsync() => _panel.DisposeAsync();
    }
}
