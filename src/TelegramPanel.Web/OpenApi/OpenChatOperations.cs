using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;

namespace TelegramPanel.Web.OpenApi;

internal static class OpenChatOperations
{
    public static IEnumerable<OpenOperation> All()
    {
        yield return new OpenOperation(
            "telegram_chats",
            "GET",
            "/accounts/{account}/chats",
            "chats:read",
            "列出账号的普通用户私聊会话（仅私聊用户，不含群组和频道）",
            [
                new OpenField("account", "integer", "授权账号 ID"),
                new OpenField("unread_only", "boolean", "仅返回有未读消息的会话", false),
                new OpenField("limit", "integer", "最多返回 100 条，默认 50", false),
                new OpenField("query", "string", "按用户名、昵称或用户 ID 筛选", false)
            ],
            ListChatsAsync);

        yield return new OpenOperation(
            "telegram_history",
            "GET",
            "/accounts/{account}/chats/{chat}/messages",
            "messages:read",
            "读取与指定用户的私聊历史消息（最新消息在前，仅普通用户私聊）",
            [
                new OpenField("account", "integer", "授权账号 ID"),
                new OpenField("chat", "string", "私聊对象：@username 或当前账号可解析的 Telegram 用户 ID"),
                new OpenField("limit", "integer", "最多返回 100 条，默认 30", false)
            ],
            HistoryAsync);

        yield return new OpenOperation(
            "telegram_send",
            "POST",
            "/accounts/{account}/messages",
            "messages:send",
            "向指定 Telegram 用户发送私聊文本消息",
            [
                new OpenField("account", "integer", "授权账号 ID"),
                new OpenField("chat", "string", "私聊对象：@username 或当前账号可解析的 Telegram 用户 ID"),
                new OpenField("text", "string", "消息文本，最多 4096 个字符"),
                new OpenField("reply_to", "integer", "回复的消息 ID（可选）", false)
            ],
            SendAsync);
    }

    private static async Task<object> ListChatsAsync(OpenCall call)
    {
        await CheckAccountAsync(call);
        var limit = call.Number("limit", 50);
        if (limit is < 1 or > 100)
            throw OpenCall.Invalid("limit 必须在 1 至 100 之间");

        var query = call.Text("query").Trim();
        if (query.Length > 64)
            throw OpenCall.Invalid("query 最多 64 个字符");

        var result = await call.Get<AccountTelegramToolsService>().GetPrivateUserChatsAsync(
            call.AccountId,
            call.Flag("unread_only"),
            limit,
            query,
            call.CancellationToken);
        ThrowIfFailed(result.Error, result.Message);

        return new
        {
            chats = result.Chats.Select(c => new
            {
                chat = FormatPrivateChatTarget(c.UserId, c.Username),
                user_id = c.UserId.ToString(CultureInfo.InvariantCulture),
                username = c.Username,
                first_name = c.FirstName,
                last_name = c.LastName,
                display_name = c.DisplayName,
                is_bot = c.IsBot,
                unread_count = c.UnreadCount,
                last_message_id = c.LastMessageId
            }).ToArray()
        };
    }

    private static async Task<object> HistoryAsync(OpenCall call)
    {
        await CheckAccountAsync(call);
        var limit = call.Number("limit", 30);
        if (limit is < 1 or > 100)
            throw OpenCall.Invalid("limit 必须在 1 至 100 之间");

        var chat = call.Text("chat").Trim();
        var result = await call.Get<AccountTelegramToolsService>().GetPrivateUserChatMessagesAsync(
            call.AccountId,
            chat,
            limit,
            call.CancellationToken);
        ThrowIfFailed(result.Error, result.Message);

        var target = result.Target
            ?? throw new OpenApiException(502, "telegram_error", "Telegram 未返回私聊对象信息");

        return new
        {
            chat = DescribeTarget(target),
            messages = result.Messages.Select(m => new
            {
                message_id = m.MessageId,
                date = m.DateUtc,
                text = m.Text,
                outgoing = m.Outgoing,
                sender_user_id = m.SenderUserId?.ToString(CultureInfo.InvariantCulture),
                reply_to_message_id = m.ReplyToMessageId,
                media_type = m.MediaType
            }).ToArray()
        };
    }

    private static async Task<object> SendAsync(OpenCall call)
    {
        await CheckAccountAsync(call);
        var chat = call.Text("chat").Trim();
        var text = call.Text("text");
        if (string.IsNullOrWhiteSpace(text))
            throw OpenCall.Invalid("text 不能为空");
        if (text.Length > 4096)
            throw OpenCall.Invalid("text 最多 4096 个字符");

        var replyTo = call.OptionalNumber("reply_to");
        if (replyTo is <= 0)
            throw OpenCall.Invalid("reply_to 必须为正整数");

        var result = await call.Get<AccountTelegramToolsService>().SendPrivateUserChatMessageAsync(
            call.AccountId,
            chat,
            text,
            replyTo,
            call.CancellationToken);
        ThrowIfFailed(result.Error, result.Message);

        var target = result.Target
            ?? throw new OpenApiException(502, "telegram_error", "Telegram 未返回私聊对象信息");

        return new
        {
            ok = true,
            message_id = result.MessageId,
            reply_to_message_id = replyTo,
            chat = DescribeTarget(target)
        };
    }

    private static async Task CheckAccountAsync(OpenCall call)
    {
        var account = await call.Get<AppDbContext>().Accounts.AsNoTracking().FirstOrDefaultAsync(
            a => a.Id == call.AccountId
                 && a.IsActive
                 && a.UserId == call.TelegramUserId
                 && (a.Category == null || !a.Category.ExcludeFromOperations),
            call.CancellationToken);
        if (account == null)
            throw new OpenApiException(409, "account_unavailable", "账号不可用或已排除操作");
    }

    private static void ThrowIfFailed(PrivateChatErrorKind error, string? message)
    {
        if (error == PrivateChatErrorKind.None)
            return;

        throw error switch
        {
            PrivateChatErrorKind.InvalidChat => new OpenApiException(400, "invalid_chat",
                message ?? "chat 参数无效，仅支持 @username 或 Telegram 用户 ID"),
            PrivateChatErrorKind.InvalidText => new OpenApiException(400, "invalid_arguments",
                message ?? "text 不能为空"),
            PrivateChatErrorKind.ChatNotFound => new OpenApiException(404, "chat_not_found",
                message ?? "找不到可私聊的 Telegram 用户"),
            PrivateChatErrorKind.NotUser => new OpenApiException(400, "chat_not_user",
                message ?? "目标不是普通用户私聊，仅支持 @username 或 Telegram 用户 ID"),
            _ => new OpenApiException(502, "telegram_error", "Telegram 操作失败，请核对账号连接和会话状态")
        };
    }

    private static Dictionary<string, object?> DescribeTarget(PrivateUserChatTarget target)
    {
        return new Dictionary<string, object?>
        {
            ["chat"] = FormatPrivateChatTarget(target.UserId, target.Username),
            ["user_id"] = target.UserId.ToString(CultureInfo.InvariantCulture),
            ["username"] = target.Username,
            ["display_name"] = target.DisplayName,
            ["is_bot"] = target.IsBot
        };
    }

    private static string FormatPrivateChatTarget(long userId, string? username)
    {
        return string.IsNullOrWhiteSpace(username)
            ? userId.ToString(CultureInfo.InvariantCulture)
            : "@" + username.TrimStart('@');
    }
}
