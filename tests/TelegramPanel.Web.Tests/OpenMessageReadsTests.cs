using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Web.OpenApi;
using Xunit;

namespace TelegramPanel.Web.Tests;

public sealed class OpenMessageReadsTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string WaitTool = "telegram_messages_wait_new";
    private const string MentionTool = "telegram_group_mentions";

    [Fact]
    public async Task BackfillDeliversEarliestHundredThenFiftyAndReplaysOldCursor()
    {
        var rows = Enumerable.Range(1, 153).Select(Row).ToArray();
        rows[2] = rows[2] with { Outgoing = true };
        rows[4] = rows[4] with { SenderUserId = 1007 };
        using var services = Services(_ => rows);
        var first = await Wait(services, new { account = 7, group = 10, subscription = "助手", timeout = 0,
            since = "2026-01-01T08:00:02+08:00" });
        var expected = Enumerable.Range(2, 152).Where(id => id != 3 && id != 5).ToArray();
        Assert.Equal(expected.Take(100), Ids(first));
        Assert.True(first.GetProperty("has_more").GetBoolean());

        var cursor = first.GetProperty("next_cursor").GetString();
        var resume = new { account = 7, group = 10, subscription = "助手", timeout = 0, cursor };
        var second = await Wait(services, resume);
        Assert.Equal(expected.Skip(100), Ids(second));
        Assert.False(second.GetProperty("has_more").GetBoolean());
        Assert.Equal(Ids(second), Ids(await Wait(services, resume)));
    }

    [Fact]
    public async Task NewSubscriptionStartsAtLatestAndRejectsAnotherIdentityOrFilter()
    {
        var rows = new List<AgentMessage> { Row(1), Row(2) with { Outgoing = true } };
        using var services = Services(_ => rows);
        var start = await Wait(services, new { account = 7, group = 10, subscription = "甲", timeout = 0 });
        Assert.Empty(Ids(start));
        Assert.False(start.GetProperty("timed_out").GetBoolean());
        var cursor = start.GetProperty("next_cursor").GetString();
        var resume = new { account = 7, group = 10, subscription = "甲", timeout = 0, limit = 1, cursor };
        rows.Add(Row(3));
        rows.Add(Row(4) with { Outgoing = true });
        rows.Add(Row(5) with { SenderUserId = 1007 });
        var next = await Wait(services, resume);
        Assert.Equal(new[] { 3 }, Ids(next));
        Assert.False(next.GetProperty("has_more").GetBoolean());

        await InvalidCursor(() => Wait(services, resume, tokenId: "另一令牌"));
        await InvalidCursor(() => Wait(services, resume, peer: Group(10) with { OwnerId = 999 }));
        await InvalidCursor(() => Wait(services, resume, peer: Group(10) with { Kind = AgentPeerKind.Supergroup }));
        await InvalidCursor(() => Wait(services, resume with { subscription = "乙" }));
        await InvalidCursor(() => Wait(services, resume with { cursor = "bad" }));
        await InvalidCursor(() => Wait(services, new { account = 7, group = 10, subscription = "甲", timeout = 0,
            cursor, since = "2026-01-01T00:00:00Z" }));
    }

    [Fact]
    public async Task ReportsAnUnavailableAnchorButAllowsSparseMessageIds()
    {
        var rows = new List<AgentMessage> { Row(8) };
        using var services = Services(_ => rows);
        var start = await Wait(services, new { account = 7, group = 10, subscription = "恢复", timeout = 0 });
        var input = new { account = 7, group = 10, subscription = "恢复", timeout = 0, cursor = start.GetProperty("next_cursor").GetString() };
        rows.Add(Row(30));
        var continuous = await Wait(services, input);
        Assert.Equal(JsonValueKind.Null, continuous.GetProperty("history_gap").ValueKind);
        Assert.Equal(new[] { 30 }, Ids(continuous));
        rows.RemoveAt(0);
        var partial = await Wait(services, input);
        Assert.Equal(new[] { 30 }, Ids(partial));
        var gap = partial.GetProperty("history_gap");
        Assert.Equal(8, gap.GetProperty("anchor_message_id").GetInt32());
        Assert.Equal(30, gap.GetProperty("first_returned_message_id").GetInt32());
    }

    [Fact]
    public async Task WakeChecksAuthorizationBeforeReadingAgain()
    {
        using var services = Services(_ => [Row(1)]);
        var call = Call(services, WaitTool, new { account = 7, group = 10, subscription = "助手", timeout = 1 });
        var checks = 0;
        var waiting = OpenMessageReads.WaitForNewAsync(call, () => ++checks == 1
            ? Task.FromResult(Group(10))
            : throw new OpenApiException(401, "unauthorized", "令牌已撤销"));
        var message = new TL.Message { id = 2, peer_id = new TL.PeerChat { chat_id = Group(10).PeerId } };
        await services.GetRequiredService<TelegramAccountUpdateHub>().PublishAsync(new TelegramAccountMessageUpdate(
            7, DateTimeOffset.UtcNow, false, message, 99, null, false, null, null, null, null, null, []));
        var denied = await Assert.ThrowsAsync<OpenApiException>(() => waiting);
        Assert.Equal(401, denied.Status);
        Assert.Equal(1, ((History)services.GetRequiredService<IAgentMessageSource>()).Reads);
    }

    [Fact]
    public async Task MentionsResumeEachGroupAcrossTiesAndDuplicates()
    {
        var rows = new Dictionary<int, List<AgentMessage>>
        {
            [10] = [Row(4), Row(4), Row(3), Row(1)],
            [11] = [Row(4), Row(2)],
            [12] = [Row(3)]
        };
        using var services = Services(peer => rows[peer.GroupId!.Value]);
        var found = new List<(int Group, int Id)>();
        var input = new Dictionary<string, object> { ["account"] = 7, ["limit"] = 2 };
        for (var i = 0; i < 3; i++)
        {
            var call = Call(services, MentionTool, input);
            var page = JsonSerializer.SerializeToElement(await OpenMessageReads.ReadMentionsAsync(call,
                [10, 11, 12], id => Task.FromResult(Group(id))));
            foreach (var message in page.GetProperty("messages").EnumerateArray())
                found.Add((message.GetProperty("group").GetInt32(), message.GetProperty("message_id").GetInt32()));
            if (i == 0) rows[12].Add(Row(5));
            if (i == 2) Assert.Equal(JsonValueKind.Null, page.GetProperty("next_cursor").ValueKind);
            else input["cursor"] = page.GetProperty("next_cursor").GetString()!;
        }
        Assert.Equal(new[] { (10, 4), (11, 4), (10, 3), (12, 3), (11, 2), (10, 1) }, found);
    }

    [Fact]
    public async Task MentionsKeepPartialResultsButPropagateFloodWhenEveryGroupFails()
    {
        using var services = Services(_ => [Row(1)]);
        var call = Call(services, MentionTool, new { account = 7 });
        var denied = new OpenApiException(403, "target_denied", "群组不可用", false);
        var flood = new TL.RpcException(420, "FLOOD_WAIT_30");
        var result = JsonSerializer.SerializeToElement(await OpenMessageReads.ReadMentionsAsync(call, [10, 11, 12, 13],
            id => id switch
            {
                10 => throw denied,
                11 => throw flood,
                12 => throw new OpenApiException(429, "flood_wait", "请稍后再试", true, 0),
                _ => Task.FromResult(Group(id))
            }));
        Assert.True(result.GetProperty("partial").GetBoolean());
        var errors = result.GetProperty("errors");
        Assert.Equal(10, errors[0].GetProperty("group").GetInt32());
        Assert.False(errors[0].GetProperty("retryable").GetBoolean());
        Assert.Equal("flood_wait", errors[1].GetProperty("error").GetString());
        Assert.True(errors[1].GetProperty("retryable").GetBoolean());
        Assert.Equal(30, errors[1].GetProperty("retry_after").GetInt32());
        Assert.False(errors[2].TryGetProperty("retry_after", out _));
        Assert.Equal(new[] { 1 }, Ids(result));

        var error = await Assert.ThrowsAsync<TL.RpcException>(() => OpenMessageReads.ReadMentionsAsync(call, [10, 11],
            id => throw (id == 10 ? (Exception)denied : flood)));
        Assert.Same(flood, error);
    }

    private static async Task InvalidCursor(Func<Task> read) =>
        Assert.Equal("invalid_cursor", (await Assert.ThrowsAsync<OpenApiException>(read)).Code);

    private static int[] Ids(JsonElement result) => result.GetProperty("messages").EnumerateArray()
        .Select(m => m.GetProperty("message_id").GetInt32()).ToArray();

    private static AgentPeer Group(int id) => new(7, 1007, AgentPeerKind.Group, 2000 + id, id, $"群{id}");
    private static AgentMessage Row(int id) => new(id, Start.AddSeconds(id), $"消息{id}", false, 99, "成员", null, null, true, false);

    private static ServiceProvider Services(Func<AgentPeer, IEnumerable<AgentMessage>> rows) => new ServiceCollection()
        .AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
        .AddSingleton<TelegramAccountUpdateHub>()
        .AddSingleton<IAgentMessageSource>(new History(rows))
        .BuildServiceProvider();

    private static OpenCall Call(IServiceProvider services, string tool, object input, string tokenId = "测试令牌")
    {
        var op = OpenMessageReads.All().Single(op => op.Name == tool);
        var args = OpenCall.Parse(op, JsonSerializer.SerializeToElement(input));
        var token = new OpenToken(tokenId, "测试", "前缀", [], new() { [7] = 1007 }, [op.Scope], DateTime.UnixEpoch);
        return new OpenCall(services, token, new Dictionary<int, OpenAccountIdentity>(), args, CancellationToken.None);
    }

    private static async Task<JsonElement> Wait(IServiceProvider services, object input, string tokenId = "测试令牌",
        AgentPeer? peer = null) => JsonSerializer.SerializeToElement(await OpenMessageReads.WaitForNewAsync(
            Call(services, WaitTool, input, tokenId), () => Task.FromResult(peer ?? Group(10))));

    private sealed class History(Func<AgentPeer, IEnumerable<AgentMessage>> rows) : IAgentMessageSource
    {
        public int Reads { get; private set; }

        public Task<AgentMessagePage> ReadAsync(AgentPeer peer, AgentMessageQuery query, CancellationToken ct)
        {
            Reads++;
            var filtered = rows(peer).Where(m => m.Id > query.AfterId && (query.BeforeId == 0 || m.Id < query.BeforeId)
                && (query.Since == null || m.Date >= query.Since) && (query.Until == null || m.Date < query.Until));
            var ordered = query.OldestFirst ? filtered.OrderBy(m => m.Id) : filtered.OrderByDescending(m => m.Id);
            var page = ordered.Take(query.Limit + 1).ToArray();
            return Task.FromResult(new AgentMessagePage(page.Take(query.Limit).ToArray(), page.Length > query.Limit));
        }

        public Task<AgentMessage?> GetAsync(AgentPeer peer, int messageId, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentPeer> InspectSendTargetAsync(AgentPeer peer, CancellationToken ct) => throw new NotSupportedException();
        public Task<SubmitAgentMessage> PrepareSendAsync(AgentPeer peer, string text, int? replyTo, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
