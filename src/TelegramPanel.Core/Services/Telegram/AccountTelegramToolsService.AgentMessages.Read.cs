using TL;

namespace TelegramPanel.Core.Services.Telegram;

public partial class AccountTelegramToolsService
{
    internal sealed partial class AgentDialog
    {
        private const int BatchSize = 100;

        internal async Task<AgentMessagePage> ReadAsync(AgentMessageQuery query)
        {
            if (query.Limit <= 0 || query.AfterId < 0 || query.BeforeId < 0)
                throw new AgentMessageException("invalid_query", "消息数量或消息编号无效");

            var unread = query.Mode == AgentReadMode.UnreadMentions;
            // 私聊的普通回复不一定带 Telegram 的提及标记，按收件箱已读位置取未读历史。
            if (unread && _target is InputPeerUser)
                query = query with { AfterId = Math.Max(query.AfterId, _readInboxMaxId) };

            var items = new List<AgentMessage>();
            var cursor = await StartCursorAsync(query);
            var ascending = query.OldestFirst;
            // 等待期间可能收到新消息，不用对话快照的 top_message 截断历史。
            while (ascending ? cursor < int.MaxValue : cursor == 0 || cursor > query.AfterId + 1L)
            {
                if (ascending && query.BeforeId > 0 && cursor + 1 >= query.BeforeId) break;

                var source = await ReadBatchAsync(query, cursor);
                var previous = cursor;
                var candidates = new List<AgentMessage>();
                var pastEnd = false;
                var ordered = ascending ? source.Messages.OrderBy(m => m.ID) : source.Messages.OrderByDescending(m => m.ID);
                foreach (var raw in ordered)
                {
                    // 先跳过重叠，再按原始 ID 前进。服务消息、空洞和不匹配的正文也消耗偏移。
                    if (raw.ID <= 0 || (ascending ? raw.ID <= cursor : cursor > 0 && raw.ID >= cursor)) continue;
                    cursor = raw.ID;
                    if (cursor <= query.AfterId || query.BeforeId > 0 && cursor >= query.BeforeId)
                    {
                        pastEnd = true;
                        break;
                    }
                    if (raw is not Message message || !IsSamePeer(_target, message.peer_id)) continue;

                    var item = MapMessage(message, source);
                    if (ascending ? item.Date >= query.Until : item.Date < query.Since)
                    {
                        pastEnd = true;
                        break;
                    }
                    if (item.Date < query.Since || item.Date >= query.Until
                        || query.SenderId is long senderId && item.SenderUserId != senderId
                        || !item.Text.Contains(query.Query, StringComparison.OrdinalIgnoreCase)
                        || unread && (item.Outgoing || !item.Mentioned && item.ReplyToMessageId == null))
                        continue;

                    candidates.Add(item);
                    if (!unread && items.Count + candidates.Count > query.Limit) break;
                }

                await MarkRepliesAsync(candidates, source);
                foreach (var item in candidates)
                {
                    if (unread && !item.Mentioned && !item.ReplyToMe) continue;
                    // 只有再找到一条符合全部条件的消息，才能确认还有下一页。
                    if (items.Count == query.Limit) return new AgentMessagePage(items, true);
                    items.Add(item);
                }
                if (pastEnd || previous == cursor) break;
            }
            return new AgentMessagePage(items, false);
        }

        private async Task<int> StartCursorAsync(AgentMessageQuery query)
        {
            if (!query.OldestFirst) return query.BeforeId;
            if (query.AfterId > 0 || query.Since is not { } since) return query.AfterId;

            // 只用严格早于起点的消息作锚。与 Since 同一秒的消息可能跨越多页。
            var date = DateHint(since, 0);
            if (date == default) return 0;
            var history = await RequestAsync(() => _client.Messages_GetHistory(_target, offset_date: date, limit: 1));
            var anchor = history.Messages.FirstOrDefault();
            return anchor is { ID: > 0 } && anchor.Date != default && ToUtcDateTimeOffset(anchor.Date) < since
                && IsSamePeer(_target, anchor.Peer) ? anchor.ID : 0;
        }

        private Task<Messages_MessagesBase> ReadBatchAsync(AgentMessageQuery query, int cursor)
        {
            // Telegram 从 offset_id 之前倒取。反向移满一页，得到紧邻游标之后的最早一批。
            // 零起点也必须传 1，否则 offset_id=0 会从最新一页开始，跳过积压。
            var offset = query.OldestFirst ? cursor + 1 : cursor;
            var add = query.OldestFirst ? -BatchSize : 0;
            if (query.Mode == AgentReadMode.UnreadMentions && _target is not InputPeerUser)
                return RequestAsync(() => _client.Messages_GetUnreadMentions(_target,
                    offset_id: offset, add_offset: add, limit: BatchSize));

            var until = DateHint(query.Until, 1);
            if (query.Mode == AgentReadMode.Search && query.Query.Length > 0)
                return RequestAsync(() => _client.Messages_Search(_target, query.Query,
                    min_date: DateHint(query.Since, -1), max_date: until,
                    offset_id: offset, add_offset: add, limit: BatchSize));

            return RequestAsync(() => _client.Messages_GetHistory(_target,
                offset_id: offset, offset_date: offset == 0 ? until : default, add_offset: add, limit: BatchSize));
        }

        // Telegram 的日期参数只有秒精度，服务端只做粗筛，最终以原始时间边界为准。
        private static DateTime DateHint(DateTimeOffset? value, int seconds)
        {
            if (!value.HasValue) return default;
            var timestamp = value.Value.ToUnixTimeSeconds() + seconds;
            return timestamp is > 0 and <= int.MaxValue ? DateTimeOffset.FromUnixTimeSeconds(timestamp).UtcDateTime : default;
        }

        private async Task MarkRepliesAsync(IList<AgentMessage> items, Messages_MessagesBase source)
        {
            var missing = items.Select(m => m.ReplyToMessageId).OfType<int>().ToHashSet();
            if (missing.Count == 0) return;

            var mine = new HashSet<int>();
            void Collect(Messages_MessagesBase batch)
            {
                foreach (var message in batch.Messages.OfType<Message>())
                {
                    if (!IsSamePeer(_target, message.peer_id) || !missing.Remove(message.id)) continue;
                    if (IsMessageFromCurrentAccount(message, _peer.OwnerId)) mine.Add(message.id);
                }
            }

            Collect(source);
            if (missing.Count > 0) Collect(await GetByIdsAsync(missing));
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i].ReplyToMessageId is int parent && mine.Contains(parent))
                    items[i] = items[i] with { ReplyToMe = true };
            }
        }

        private AgentMessage MapMessage(Message message, Messages_MessagesBase source)
        {
            var outgoing = IsMessageFromCurrentAccount(message, _peer.OwnerId);
            var sender = message.from_id;
            if (sender == null && outgoing) sender = new PeerUser { user_id = _peer.OwnerId };
            if (sender == null && _target is InputPeerUser) sender = message.peer_id;
            var senderId = (sender as PeerUser)?.user_id;
            var senderName = source.UserOrChat(sender) switch
            {
                User user => BuildPrivateUserDisplayName(user, NormalizePrivateChatUsername(user.username)),
                ChatBase chat => chat.Title,
                _ when senderId == _peer.OwnerId && _client.User is { } self =>
                    BuildPrivateUserDisplayName(self, NormalizePrivateChatUsername(self.username)),
                _ when _target is InputPeerUser && senderId == _peer.PeerId => _peer.Name,
                _ => null
            };

            // 跨会话及定时消息引用使用不同的 ID 空间，不作为本会话的回复依据。
            var header = message.ReplyHeader;
            int? replyId = header is { reply_to_msg_id: > 0 } && !header.flags.HasFlag(MessageReplyHeader.Flags.reply_to_scheduled)
                && (header.reply_to_peer_id == null || IsSamePeer(_target, header.reply_to_peer_id))
                ? header.reply_to_msg_id : null;
            var mentioned = message.flags.HasFlag(Message.Flags.mentioned)
                || message.entities?.OfType<MessageEntityMentionName>().Any(m => m.user_id == _peer.OwnerId) == true;
            return new AgentMessage(message.id, ToUtcDateTimeOffset(message.Date), message.message ?? string.Empty,
                outgoing, senderId, senderName, replyId, MediaType(message.media), mentioned, ReplyToMe: false);
        }

        private static string? MediaType(MessageMedia? media) => media switch
        {
            MessageMediaDocument doc when doc.flags.HasFlag(MessageMediaDocument.Flags.voice) => "voice",
            MessageMediaDocument doc when doc.flags.HasFlag(MessageMediaDocument.Flags.round) => "video_note",
            MessageMediaDocument doc when doc.flags.HasFlag(MessageMediaDocument.Flags.video) => "video",
            MessageMediaDocument { document: Document file } when file.GetAttribute<DocumentAttributeSticker>() != null => "sticker",
            MessageMediaDocument { document: Document file } when file.GetAttribute<DocumentAttributeAudio>() != null => "audio",
            MessageMediaWebPage => "webpage",
            MessageMediaContact => "contact",
            MessageMediaGeo or MessageMediaGeoLive or MessageMediaVenue => "location",
            MessageMediaPoll => "poll",
            MessageMediaDice => "dice",
            _ => DescribePrivateMessageMedia(media)
        };
    }
}
