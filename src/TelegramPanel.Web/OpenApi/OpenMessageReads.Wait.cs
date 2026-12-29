using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Telegram;

namespace TelegramPanel.Web.OpenApi;

internal static partial class OpenMessageReads
{
    private static Task<object> WaitAsync(OpenCall call) => WaitForNewAsync(call, () => ResolveAsync(call));

    internal static async Task<object> WaitForNewAsync(OpenCall call, Func<Task<AgentPeer>> resolve)
    {
        var subscription = call.Text("subscription");
        if (string.IsNullOrWhiteSpace(subscription) || subscription.Length > 128)
            throw OpenCall.Invalid("subscription 必须为 1 至 128 个字符");
        var timeout = call.Number("timeout", 15);
        if (timeout is < 0 or > 20) throw OpenCall.Invalid("timeout 必须在 0 至 20 秒之间");
        var limit = Limit(call, 100);
        var since = Time(call, "since");
        var peer = await resolve();
        var cursor = new Cursor(call, "wait", new { target = Identity(peer), subscription });
        var saved = cursor.Read<Position>();
        if (saved != null && since.HasValue && since != saved.Since) throw Cursor.Invalid();
        since ??= saved?.Since;

        Task<Page> ReadHistoryAsync(int after) => ReadPageAsync(call, peer,
            new(AgentReadMode.History, limit, AfterId: after, OldestFirst: true, Since: since), incomingOnly: true);

        var observedAt = DateTimeOffset.UtcNow;
        var deadline = observedAt.AddSeconds(timeout);
        Page page;
        if (saved == null && !since.HasValue)
        {
            // 首次只定位到会话末尾，包含自己发的消息，避免按时间截断同一秒的新消息。
            var latest = await ReadPageAsync(call, peer, new(AgentReadMode.History, 1));
            page = new Page([], latest.Boundary, false);
        }
        else
        {
            page = await ReadHistoryAsync(saved?.Id ?? 0);
        }

        var timedOut = false;
        var missingAnchor = page.MissingAnchor;
        while (page.Messages.Count == 0 && timeout > 0)
        {
            // 更新中心只负责唤醒。等待期间可能断线、变更授权或发生账号换绑。
            var remaining = deadline - DateTimeOffset.UtcNow;
            var update = remaining > TimeSpan.Zero
                ? await call.Get<TelegramAccountUpdateHub>().WaitForAsync(peer.AccountId,
                    item => MatchesUpdate(item, peer, page.Boundary), observedAt, remaining, call.CancellationToken)
                : null;
            call.CancellationToken.ThrowIfCancellationRequested();
            var current = await resolve();
            if (Identity(current) != Identity(peer))
                throw new OpenApiException(403, "target_changed", "等待期间账号或会话已变化，请重新授权");
            peer = current;
            observedAt = DateTimeOffset.UtcNow;
            page = await ReadHistoryAsync(page.Boundary);
            missingAnchor ??= page.MissingAnchor;
            if (update == null)
            {
                timedOut = page.Messages.Count == 0;
                break;
            }
        }

        var next = new Position(page.Boundary, since);
        return new
        {
            messages = page.Messages.OrderBy(m => m.Date).ThenBy(m => m.Id).Select(m => Message(peer, m)).ToArray(),
            next_cursor = next == saved ? call.Text("cursor") : cursor.Write(next),
            partial = false, errors = Array.Empty<object>(), timed_out = timedOut, has_more = page.HasMore,
            history_gap = missingAnchor is int anchor ? new
            {
                reason = "anchor_unavailable", anchor_message_id = anchor,
                first_returned_message_id = page.Messages.FirstOrDefault()?.Id
            } : null
        };
    }

    private static bool MatchesUpdate(TelegramAccountMessageUpdate update, AgentPeer peer, int after)
    {
        if (update.IsEdited || update.Message.id <= after || update.SenderUserId == peer.OwnerId
            || update.Message.flags.HasFlag(TL.Message.Flags.out_)) return false;
        return (peer.Kind, update.Message.peer_id) switch
        {
            (AgentPeerKind.User, TL.PeerUser user) => user.user_id == peer.PeerId,
            (AgentPeerKind.Group, TL.PeerChat chat) => chat.chat_id == peer.PeerId,
            (AgentPeerKind.Supergroup, TL.PeerChannel channel) => channel.channel_id == peer.PeerId,
            _ => false
        };
    }
}
