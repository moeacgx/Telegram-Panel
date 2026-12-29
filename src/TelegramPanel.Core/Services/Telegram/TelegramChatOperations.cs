using TL;
using WTelegram;

namespace TelegramPanel.Core.Services.Telegram;

internal static class TelegramChatOperations
{
    // 只复用定位凭据，公开链接、权限及是否已退出都以 Telegram 的本次响应为准。
    public static async Task<ChatBase?> RefreshAsync(Client client, long id, long? accessHash)
    {
        try
        {
            var result = accessHash is long hash
                ? await client.Channels_GetChannels([new InputChannel(id, hash)])
                : await client.Messages_GetChats([id]);
            return result.chats.TryGetValue(id, out var chat) && chat.IsActive ? chat : null;
        }
        catch (RpcException ex) when (ex.Message is "CHANNEL_INVALID" or "CHANNEL_PRIVATE" or "CHAT_ID_INVALID")
        {
            // 凭据失效时由调用方回查当前账号的对话列表。限流和网络异常直接上报。
            return null;
        }
    }

    public static async Task<bool> SetVisibilityAsync(Client client, Channel channel, bool isPublic,
        string? username, string? expectedUsername = null)
    {
        var kind = channel.IsChannel ? "频道" : "群组";
        var target = isPublic ? (username ?? string.Empty).Trim().TrimStart('@') : string.Empty;
        if (isPublic && target.Length == 0)
            throw new ArgumentException($"公开{kind}需要设置用户名", nameof(username));
        if (!isPublic && channel.usernames?.Any(x => x.flags.HasFlag(Username.Flags.active) && !x.flags.HasFlag(Username.Flags.editable)) == true)
            throw new ChannelAccessException($"{kind}有其他已启用的公开别名，请先在 Telegram 中停用别名再转私密");
        var current = channel.MainUsername ?? string.Empty;
        if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
            return true;
        if (expectedUsername != null && !string.Equals(current, expectedUsername, StringComparison.OrdinalIgnoreCase))
            throw new ChannelAccessException($"{kind}公开链接已变化，请先同步{kind}并重新预览");

        // 写入本身会检查占用，额外预查不能保证提交时用户名仍可用。
        try
        {
            return await client.Channels_UpdateUsername(channel, target);
        }
        catch (RpcException ex) when (ex.Message == "USERNAME_NOT_MODIFIED")
        {
            return true;
        }
        catch (RpcException ex) when (TelegramRpcErrorTranslator.IsFloodWait(ex))
        {
            var operation = isPublic ? "设置公开用户名" : "清除公开用户名";
            throw new ChannelAccessException(TelegramRpcErrorTranslator.FloodWaitMessage(operation, ex), ex);
        }
    }

    public static async Task ApplyChangeAsync(Func<Task> change)
    {
        try
        {
            await change();
        }
        catch (RpcException ex) when (ex.Message is "CHAT_NOT_MODIFIED" or "CHAT_ABOUT_NOT_MODIFIED")
        {
            // 仅跳过已生效的这一步，让同一次保存中的其他修改继续执行。
        }
    }
}
