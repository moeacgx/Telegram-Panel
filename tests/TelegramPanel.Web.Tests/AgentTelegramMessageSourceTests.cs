using TelegramPanel.Core.Services.Telegram;
using TL;
using TL.Methods;
using WTelegram;
using Xunit;
using AgentDialog = TelegramPanel.Core.Services.Telegram.AccountTelegramToolsService.AgentDialog;

namespace TelegramPanel.Web.Tests;

public sealed class AgentTelegramMessageSourceTests
{
    private static readonly AgentPeer Group = new(1, 11, AgentPeerKind.Group, 77, 2, "授权时的群名");
    private static readonly AgentPeer Direct = new(1, 11, AgentPeerKind.User, 77, null, "旧昵称");
    private static readonly DateTime Start = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    // 只截获实际构造的 TL 请求，任何额外操作（包括标记已读）都由用例拒绝。
    private sealed class LocalClient(Func<IObject, object> respond)
        : Client(key => key == "api_id" ? "1" : new string('0', 32), new MemoryStream())
    {
        public override Task<T> Invoke<T>(IMethod<T> query) => Task.FromResult((T)respond(query));
    }

    private static AgentDialog Open(Client client, AgentPeer? peer = null, ChatBase? chat = null,
        User? user = null, Peer? address = null, int readThrough = 0)
    {
        peer ??= Group;
        chat ??= new Chat { id = 77, title = "当前群名" };
        var dialogs = new Messages_Dialogs
        {
            dialogs = [new Dialog { peer = address ?? new PeerChat { chat_id = 77 }, top_message = 2, read_inbox_max_id = readThrough }],
            chats = new() { [chat.ID] = chat },
            users = user == null ? new() : new() { [user.id] = user }
        };
        return new AgentDialog(client, peer, dialogs, TimeSpan.FromSeconds(5), CancellationToken.None);
    }

    private static Message Row(int id, long sender = 22, string text = "正文", int? reply = null) => new()
    {
        id = id,
        message = text,
        date = Start.AddSeconds(id),
        peer_id = new PeerChat { chat_id = 77 },
        from_id = new PeerUser { user_id = sender },
        reply_to = reply is int parent ? new MessageReplyHeader { reply_to_msg_id = parent } : null
    };

    private static Messages_Messages Page(params MessageBase[] rows) => new()
    {
        messages = rows,
        users = new() { [22] = new User { id = 22, first_name = "小张" } },
        chats = new()
    };

    [Fact]
    public async Task 升序从零开始跨页取完积压且不受旧顶端消息限制()
    {
        var history = Enumerable.Range(1, 325).Where(id => id != 81)
            .Select(id => id == 82 ? (MessageBase)new MessageService { id = id } : Row(id))
            .Reverse().ToArray();
        using var client = new LocalClient(request =>
        {
            var get = Assert.IsType<Messages_GetHistory>(request);
            Assert.IsType<InputPeerChat>(get.peer);
            var start = history.TakeWhile(m => m.ID >= get.offset_id).Count();
            return Page(history.Skip(Math.Max(0, start + get.add_offset)).Take(get.limit).ToArray());
        });
        var dialog = Open(client);
        var expected = history.OfType<Message>().Select(m => m.id).Order().Chunk(80).ToArray();
        var query = new AgentMessageQuery(AgentReadMode.History, 80, OldestFirst: true);
        for (var index = 0; index < expected.Length; index++)
        {
            var page = await dialog.ReadAsync(query);
            Assert.Equal(expected[index], page.Messages.Select(m => m.Id));
            Assert.Equal(index < expected.Length - 1, page.HasMore);
            query = query with { AfterId = page.Messages[^1].Id };
        }
        Assert.Empty((await dialog.ReadAsync(query)).Messages);
    }

    [Fact]
    public async Task 首次增量从时间边界前定位并保留同秒的最早消息()
    {
        using var client = new LocalClient(request =>
        {
            var get = Assert.IsType<Messages_GetHistory>(request);
            if (get.offset_date != default)
            {
                Assert.Equal(Start.AddSeconds(10), get.offset_date);
                return Page(Row(9));
            }
            Assert.Equal(10, get.offset_id);
            Assert.Equal(-get.limit, get.add_offset);
            var sameSecond = Row(11);
            sameSecond.date = Start.AddSeconds(10);
            return Page(Row(12), sameSecond, Row(10), Row(9));
        });
        var page = await Open(client).ReadAsync(new AgentMessageQuery(AgentReadMode.History, 1, OldestFirst: true,
            Since: new DateTimeOffset(Start.AddSeconds(10)).ToOffset(TimeSpan.FromHours(8))));
        Assert.Equal(10, Assert.Single(page.Messages).Id);
        Assert.True(page.HasMore);
    }

    [Fact]
    public async Task 倒序搜索在限定会话内复核时间发送人关键词和两侧编号()
    {
        using var client = new LocalClient(request =>
        {
            var search = Assert.IsType<Messages_Search>(request);
            Assert.Equal(77L, Assert.IsType<InputPeerChat>(search.peer).chat_id);
            Assert.Equal("abc", search.q);
            Assert.Equal(11, search.offset_id);
            var other = Row(6, text: "abc");
            other.peer_id = new PeerChannel { channel_id = 77 };
            var photo = Row(9, text: "ABC 图片");
            photo.media = new MessageMediaPhoto();
            return Page(Row(11, text: "abc"), Row(10, text: "abc"), photo, Row(8, 33, "abc"),
                Row(7), other, new MessageEmpty { id = 5 }, Row(4, text: "abc"), Row(3, text: "abc"));
        });
        var page = await Open(client).ReadAsync(new AgentMessageQuery(AgentReadMode.Search, 2, BeforeId: 11, AfterId: 3,
            Since: Start.AddSeconds(4), Until: Start.AddSeconds(10), Query: "abc", SenderId: 22));
        Assert.Equal(new[] { 9, 4 }, page.Messages.Select(m => m.Id));
        Assert.False(page.HasMore);
        Assert.Equal(TimeSpan.Zero, page.Messages[0].Date.Offset);
        Assert.Equal("小张", page.Messages[0].SenderName);
        Assert.Equal("photo", page.Messages[0].MediaType);
    }

    [Fact]
    public async Task 未读提及批量核实原消息且拒绝跨会话回复()
    {
        var mention = Row(6);
        mention.flags = Message.Flags.mentioned;
        var foreign = Row(3, sender: 11);
        foreign.peer_id = new PeerUser { user_id = 77 };
        var external = Row(5, reply: 4);
        external.ReplyHeader.reply_to_peer_id = new PeerChat { chat_id = 55 };
        using var client = new LocalClient(request => request switch
        {
            Messages_GetUnreadMentions { offset_id: 0 } => Page(Row(8, reply: 4), Row(7, reply: 3), mention, external),
            Messages_GetUnreadMentions { offset_id: 5 } => Page(),
            Messages_GetMessages { id.Length: 2 } => Page(Row(4, sender: 11), foreign),
            _ => throw new InvalidOperationException()
        });
        var page = await Open(client).ReadAsync(new AgentMessageQuery(AgentReadMode.UnreadMentions, 2));
        Assert.Equal(new[] { 8, 6 }, page.Messages.Select(m => m.Id));
        Assert.True(page.Messages[0].ReplyToMe);
        Assert.True(page.Messages[1].Mentioned);
        Assert.False(page.HasMore);
    }

    [Fact]
    public async Task 私聊收件箱只返回未读回复并从对话恢复缺省发送人()
    {
        var address = new PeerUser { user_id = 77 };
        var incoming = Row(9, reply: 4);
        incoming.from_id = null;
        incoming.peer_id = address;
        var parent = Row(4, sender: 11);
        parent.peer_id = address;
        using var client = new LocalClient(request => request switch
        {
            Messages_GetHistory { peer: InputPeerUser { user_id: 77 } } => Page(incoming, parent),
            Users_GetFullUser => new Users_UserFull { full_user = new UserFull { id = 77 } },
            _ => throw new InvalidOperationException()
        });
        var dialog = Open(client, Direct, user: new User { id = 77, first_name = "新昵称", access_hash = 10 },
            address: address, readThrough: 8);
        Assert.Equal("新昵称", (await dialog.InspectSendTargetAsync()).Name);
        var page = await dialog.ReadAsync(new AgentMessageQuery(AgentReadMode.UnreadMentions, 1));
        var item = Assert.Single(page.Messages);
        Assert.Equal(77L, item.SenderUserId);
        Assert.True(item.ReplyToMe);
        Assert.False(page.HasMore);
    }

    [Theory]
    [InlineData(11L, (User.Flags)0)]
    [InlineData(777000L, (User.Flags)0)]
    [InlineData(489000L, (User.Flags)0)]
    [InlineData(77L, User.Flags.bot)]
    [InlineData(77L, User.Flags.support)]
    [InlineData(77L, User.Flags.deleted)]
    public void 自身系统用户和机器人不能成为私聊目标(long id, User.Flags flags)
    {
        using var client = new LocalClient(_ => throw new InvalidOperationException());
        var user = new User { id = id, access_hash = 12, flags = flags };
        var error = Assert.Throws<AgentMessageException>(() => Open(client, Direct with { PeerId = id },
            user: user, address: new PeerUser { user_id = id }));
        Assert.Equal("peer_unavailable", error.Code);
    }

    [Fact]
    public async Task 单条查询拒绝同号异类会话和已删除消息且不可据此发送()
    {
        var foreign = Row(6);
        foreign.peer_id = new PeerUser { user_id = 77 };
        using var client = new LocalClient(request =>
        {
            var get = Assert.IsType<Messages_GetMessages>(request);
            var id = Assert.IsType<InputMessageID>(Assert.Single(get.id)).id;
            return id == 6 ? Page(foreign, Row(999)) : Page(new MessageEmpty { id = id });
        });
        var dialog = Open(client);
        Assert.Null(await dialog.GetAsync(6));
        Assert.Null(await dialog.GetAsync(7));
        var error = await Assert.ThrowsAsync<AgentMessageException>(() => dialog.PrepareSendAsync("回复", 6));
        Assert.Equal("message_not_found", error.Code);
    }

    [Fact]
    public async Task 预览核对实际群名和发言权限并拒绝频道及无权会话()
    {
        using var client = new LocalClient(_ => throw new InvalidOperationException());
        Assert.Equal("当前群名", (await Open(client).InspectSendTargetAsync()).Name);
        var peer = Group with { Kind = AgentPeerKind.Supergroup };
        var channel = new Channel { id = 77, access_hash = 9, flags = Channel.Flags.megagroup };
        var address = new PeerChannel { channel_id = 77 };
        Assert.Throws<AgentMessageException>(() => Open(client, Group, channel, address: address));
        Assert.Throws<AgentMessageException>(() => Open(client, peer, channel));
        channel.flags |= Channel.Flags.broadcast;
        Assert.Throws<AgentMessageException>(() => Open(client, peer, channel, address: address));
        channel.flags = Channel.Flags.megagroup;
        channel.banned_rights = new ChatBannedRights { flags = ChatBannedRights.Flags.view_messages };
        Assert.Throws<AgentMessageException>(() => Open(client, peer, channel, address: address));
        channel.banned_rights.flags = ChatBannedRights.Flags.send_plain;
        var restricted = Open(client, peer, channel, address: address);
        var denied = await Assert.ThrowsAsync<AgentMessageException>(() => restricted.InspectSendTargetAsync());
        Assert.Equal("write_forbidden", denied.Code);
        await Assert.ThrowsAsync<AgentMessageException>(() => restricted.PrepareSendAsync("消息", null));
    }

    [Fact]
    public async Task 超级群引用按频道查原文且只采用本次发送的回执()
    {
        var submitted = 0;
        var address = new PeerChannel { channel_id = 77 };
        using var client = new LocalClient(request =>
        {
            if (request is Channels_GetMessages get)
            {
                Assert.Equal(77L, Assert.IsType<InputChannel>(get.channel).channel_id);
                var original = Row(6);
                original.peer_id = address;
                return Page(original);
            }
            var send = Assert.IsType<Messages_SendMessage>(request);
            submitted++;
            Assert.Equal(77L, Assert.IsType<InputPeerChannel>(send.peer).channel_id);
            Assert.Equal(6, Assert.IsType<InputReplyToMessage>(send.reply_to).reply_to_msg_id);
            Assert.Equal("回复", send.message);
            return new Updates
            {
                updates = [new UpdateMessageID { random_id = ~send.random_id, id = 20 }, new UpdateMessageID { random_id = send.random_id, id = 21 }]
            };
        });
        var group = new Channel { id = 77, access_hash = 9, flags = Channel.Flags.megagroup, title = "当前群名" };
        var dialog = Open(client, Group with { Kind = AgentPeerKind.Supergroup }, group, address: address);
        var submit = await dialog.PrepareSendAsync("回复", 6);
        Assert.Equal(0, submitted);
        Assert.Equal(21, await submit());
        Assert.Equal(1, submitted);
    }

    [Theory]
    [InlineData("无回执")]
    [InlineData("超时")]
    [InlineData("断网")]
    [InlineData("取消")]
    [InlineData("服务端错误")]
    public async Task 提交后缺少可靠确认时结果未知且不会重发(string failure)
    {
        var submitted = 0;
        using var client = new LocalClient(request =>
        {
            Assert.IsType<Messages_SendMessage>(request);
            submitted++;
            return failure switch
            {
                "超时" => throw new TimeoutException(),
                "断网" => throw new IOException(),
                "取消" => throw new OperationCanceledException(),
                "服务端错误" => throw new RpcException(500, "INTERNAL"),
                _ => new Updates { updates = [] }
            };
        });
        var submit = await Open(client).PrepareSendAsync("消息", null);
        var error = await Assert.ThrowsAsync<AgentMessageException>(() => submit());
        Assert.Equal("outcome_unknown", error.Code);
        Assert.Equal(1, submitted);
    }

    [Fact]
    public async Task 明确限流保留原始等待秒数()
    {
        var wait = new RpcException(420, "FLOOD_WAIT_X", 42);
        using var client = new LocalClient(_ => throw wait);
        var submit = await Open(client).PrepareSendAsync("消息", null);
        Assert.Same(wait, await Assert.ThrowsAsync<RpcException>(() => submit()));
    }

    [Fact]
    public async Task 明确拒绝与短回执分别返回禁言和实际编号()
    {
        using var rejected = new LocalClient(_ => throw new RpcException(403, "CHAT_WRITE_FORBIDDEN"));
        var submitRejected = await Open(rejected).PrepareSendAsync("消息", null);
        var error = await Assert.ThrowsAsync<AgentMessageException>(() => submitRejected());
        Assert.Equal("write_forbidden", error.Code);

        using var accepted = new LocalClient(_ => new UpdateShortSentMessage { id = 31 });
        var submitAccepted = await Open(accepted).PrepareSendAsync("消息", null);
        Assert.Equal(31, await submitAccepted());
    }
}
