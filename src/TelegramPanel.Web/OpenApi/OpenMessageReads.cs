using System.Globalization;
using System.Text.RegularExpressions;
using TelegramPanel.Core.Services.Telegram;

namespace TelegramPanel.Web.OpenApi;

internal static partial class OpenMessageReads
{
    public static IEnumerable<OpenOperation> All()
    {
        const string groups = "/accounts/{account}/groups/{group}/messages";
        const string direct = "/accounts/{account}/direct/{user_id}/messages";
        OpenField account = new("account", "integer", "授权账号 ID");
        OpenField group = new("group", "integer", "授权群组的面板 ID");
        OpenField user = new("user_id", "string", "授权私聊对象的 Telegram 用户 ID");
        OpenField since = new("since", "string", "起始时间（含），带时区的 ISO 8601 时间", false);
        OpenField until = new("until", "string", "截止时间（不含），带时区的 ISO 8601 时间", false);
        OpenField limit = new("limit", "integer", "每页 1 至 100 条，默认 50", false);
        OpenField cursor = new("cursor", "string", "上页的 next_cursor，续页时沿用原查询条件", false);
        OpenField[] context = [new("message_id", "integer", "原消息 ID"),
            new("around", "integer", "原文前后各取 0 至 20 条，默认 5，0 只取原文", false)];
        OpenField[] search = [new("query", "string", "搜索关键词，最多 256 个字符", false),
            new("sender_id", "string", "发送者的 Telegram 用户 ID", false), since, until, limit, cursor];
        OpenField[] wait = [new("subscription", "string", "本会话内的订阅标识，最多 128 个字符"),
            new("since", "string", "首次从此时间（含）补读，须带时区，省略时从当前最新消息之后开始", false),
            new("cursor", "string", "处理成功后保存的 next_cursor，重用旧游标可补读", false),
            new("limit", "integer", "每次 1 至 100 条，默认 100", false),
            new("timeout", "integer", "等待 0 至 20 秒，默认 15，0 立即返回", false)];

        yield return new("telegram_group_mentions", "GET", "/accounts/{account}/group-mentions", MessageScopes.Groups,
            "按时间从新到旧汇总授权群内的未读提及和回复", [account, group with { Required = false }, since, until, limit, cursor], MentionsAsync);
        yield return new("telegram_group_message_context", "GET", groups + "/{message_id}/context", MessageScopes.Groups,
            "按时间顺序查看群消息原文和上下文", [account, group, .. context], ContextAsync);
        yield return new("telegram_group_messages_search", "GET", groups + "/search", MessageScopes.Groups,
            "从新到旧搜索群消息", [account, group, .. search], SearchAsync);
        yield return new("telegram_direct_message_context", "GET", direct + "/{message_id}/context", MessageScopes.Direct,
            "按时间顺序查看私聊消息原文和上下文", [account, user, .. context], ContextAsync);
        yield return new("telegram_direct_messages_search", "GET", direct + "/search", MessageScopes.Direct,
            "从新到旧搜索私聊消息", [account, user, .. search], SearchAsync);
        yield return new("telegram_messages_wait_new", "GET", groups + "/wait-new", MessageScopes.Groups,
            "从早到晚补读或等待群内其他人发来的新消息", [account, group, .. wait], WaitAsync);
        yield return new("telegram_direct_messages_wait_new", "GET", direct + "/wait-new", MessageScopes.Direct,
            "从早到晚补读或等待对方发来的私聊消息", [account, user, .. wait], WaitAsync);
    }

    private static Task<AgentPeer> ResolveAsync(OpenCall call) => OpenMessageAccess.ResolveAsync(
        call, call.OptionalNumber("group"), call.Has("user_id") ? call.Text("user_id") : null);

    private static int Limit(OpenCall call, int fallback = 50)
    {
        var limit = call.Number("limit", fallback);
        if (limit is < 1 or > 100) throw OpenCall.Invalid("limit 必须在 1 至 100 之间");
        return limit;
    }

    private static DateTimeOffset? Time(OpenCall call, string name)
    {
        if (!call.Has(name)) return null;
        var text = call.Text(name);
        if (!Regex.IsMatch(text, @"\A\d{4}-\d\d-\d\dT\d\d:\d\d(:\d\d(\.\d{1,7})?)?(Z|[+-]\d\d:\d\d)\z")
            || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var time))
            throw OpenCall.Invalid($"{name} 必须是带时区的 ISO 8601 时间，例如 2026-01-01T09:00:00+08:00");
        return time;
    }

    private static (DateTimeOffset? Since, DateTimeOffset? Until) TimeRange(OpenCall call)
    {
        var since = Time(call, "since");
        var until = Time(call, "until");
        if (since >= until) throw OpenCall.Invalid("since 必须早于 until");
        return (since, until);
    }

    private static object Message(AgentPeer peer, AgentMessage message) => new
    {
        account = peer.AccountId,
        group = peer.GroupId,
        group_name = peer.GroupId.HasValue ? peer.Name : null,
        user_id = peer.Kind == AgentPeerKind.User ? peer.PeerId.ToString(CultureInfo.InvariantCulture) : null,
        message_id = message.Id,
        date = message.Date.UtcDateTime,
        text = message.Text,
        sender_user_id = message.SenderUserId?.ToString(CultureInfo.InvariantCulture),
        sender_name = message.SenderName,
        outgoing = message.Outgoing,
        reply_to_message_id = message.ReplyToMessageId,
        media_type = message.MediaType,
        reason = message.ReplyToMe ? "reply" : message.Mentioned ? "mention" : null
    };

    private static async Task<object> ContextAsync(OpenCall call)
    {
        var id = call.Number("message_id");
        var around = call.Number("around", 5);
        if (id <= 0) throw OpenCall.Invalid("message_id 必须是正整数");
        if (around is < 0 or > 20) throw OpenCall.Invalid("around 必须在 0 至 20 之间");

        var peer = await ResolveAsync(call);
        var target = await call.Get<IAgentMessageSource>().GetAsync(peer, id, call.CancellationToken);
        if (target == null || target.Id != id)
            throw new OpenApiException(404, "message_not_found", "该会话中找不到指定消息");

        var messages = new List<AgentMessage> { target };
        if (around > 0)
        {
            var before = await ReadPageAsync(call, peer, new(AgentReadMode.History, around, BeforeId: id));
            var after = await ReadPageAsync(call, peer, new(AgentReadMode.History, around, AfterId: id, OldestFirst: true));
            messages.AddRange(before.Messages);
            messages.AddRange(after.Messages);
        }
        return new
        {
            target_message_id = id,
            messages = messages.OrderBy(m => m.Date).ThenBy(m => m.Id).Select(m => Message(peer, m)).ToArray(),
            next_cursor = (string?)null, partial = false, errors = Array.Empty<object>()
        };
    }

    private static async Task<object> SearchAsync(OpenCall call)
    {
        var limit = Limit(call);
        var (since, until) = TimeRange(call);
        var query = call.Text("query").Trim();
        if (query.Length > 256) throw OpenCall.Invalid("query 最多 256 个字符");
        long? sender = null;
        if (call.Has("sender_id"))
        {
            if (!long.TryParse(call.Text("sender_id"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                throw OpenCall.Invalid("sender_id 必须是正整数形式的用户 ID 字符串");
            sender = id;
        }

        var peer = await ResolveAsync(call);
        var cursor = new Cursor(call, "search", new { target = Identity(peer), query, sender, since, until });
        var before = cursor.Read<Position>()?.Id ?? 0;
        var page = await ReadPageAsync(call, peer, new(AgentReadMode.Search, limit, BeforeId: before,
            Since: since, Until: until, Query: query, SenderId: sender));
        return new
        {
            messages = page.Messages.OrderByDescending(m => m.Date).ThenByDescending(m => m.Id)
                .Select(m => Message(peer, m)).ToArray(),
            next_cursor = page.HasMore ? cursor.Write(new Position(page.Boundary)) : null,
            partial = false, errors = Array.Empty<object>()
        };
    }
}
