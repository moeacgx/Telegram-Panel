using System.Runtime.ExceptionServices;
using TelegramPanel.Core.Services.Telegram;

namespace TelegramPanel.Web.OpenApi;

internal static partial class OpenMessageReads
{
    private static Task<object> MentionsAsync(OpenCall call)
    {
        var group = call.OptionalNumber("group");
        if (group is <= 0) throw OpenCall.Invalid("group 必须是正整数");
        int[] groups = group.HasValue ? [group.Value] : OpenMessageAccess.GroupIds(call).Distinct().Order().ToArray();
        if (groups.Length == 0) throw new OpenApiException(403, "target_denied", "当前账号没有授权群组");
        return ReadMentionsAsync(call, groups, id => OpenMessageAccess.ResolveAsync(call, id, null));
    }

    internal static async Task<object> ReadMentionsAsync(OpenCall call, int[] groups, Func<int, Task<AgentPeer>> resolve)
    {
        var limit = Limit(call);
        var (since, until) = TimeRange(call);
        var group = call.OptionalNumber("group");
        var targets = call.Token.MessageTargets?.Where(t => t.AccountId == call.AccountId && t.GroupId.HasValue
            && (!group.HasValue || t.GroupId == group)).OrderBy(t => t.GroupId);
        var cursor = new Cursor(call, "mentions", new { group, groups, targets, since, until });

        // 每群独立记录排他的消息 ID 上界。0 从最新开始，null 表示该群已读完。
        var before = cursor.Read<int?[]>() ?? Enumerable.Repeat<int?>(0, groups.Length).ToArray();
        var lastIds = new int[groups.Length];
        var candidates = new List<(int Index, AgentPeer Peer, AgentMessage Message)>();
        var errors = new List<object>();
        Exception? failure = null;
        var succeeded = false;
        for (var i = 0; i < groups.Length; i++)
        {
            if (before[i] is not int bound) continue;
            call.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                var peer = await resolve(groups[i]);
                var page = await ReadPageAsync(call, peer, new(AgentReadMode.UnreadMentions, limit,
                    BeforeId: bound, Since: since, Until: until), incomingOnly: true);
                succeeded = true;
                if (page.Messages.Count == 0)
                {
                    before[i] = null;
                    continue;
                }

                // 本页可能一条也排不进来。固定首次看到的上界，避免新消息插到续页中。
                if (bound == 0 && page.Messages[0].Id < int.MaxValue) before[i] = page.Messages[0].Id + 1;
                if (!page.HasMore) lastIds[i] = page.Messages[^1].Id;
                foreach (var message in page.Messages) candidates.Add((i, peer, message));
                // 每轮只保留全局前 limit 条。相同时间按群主键、群内消息 ID 定序。
                candidates = candidates.OrderByDescending(x => x.Message.Date).ThenBy(x => x.Index)
                    .ThenByDescending(x => x.Message.Id).Take(limit).ToList();
            }
            catch (Exception ex) when (groups.Length > 1 && IsGroupFailure(ex))
            {
                var flood = TelegramRpcErrorTranslator.IsFloodWait(ex) || ex is OpenApiException { Status: 429 }
                    or AgentMessageException { Code: "flood_wait" };
                if (flood) failure = ex.GetBaseException();
                else failure ??= ex;
                errors.Add(GroupError(groups[i], ex, flood));
            }
        }
        if (!succeeded && failure != null) ExceptionDispatchInfo.Throw(failure);

        // 只推进本页实际返回的消息，失败群保留原边界供重试。
        foreach (var item in candidates)
            before[item.Index] = item.Message.Id == lastIds[item.Index] ? null : item.Message.Id;

        return new
        {
            messages = candidates.Select(x => Message(x.Peer, x.Message)).ToArray(),
            next_cursor = before.Any(id => id.HasValue) ? cursor.Write(before) : null,
            partial = errors.Count > 0, errors
        };
    }

    private static bool IsGroupFailure(Exception ex) => ex is not OperationCanceledException
        and not OpenApiException { Status: 401 }
        and not OpenApiException { Code: "insufficient_scope" or "account_denied" or "account_unavailable" };

    private static object GroupError(int group, Exception exception, bool flood)
    {
        object Error(string error, string message, bool retryable, int? seconds = null) => seconds is > 0
            ? new { group, error, message, retryable, retry_after = seconds.Value }
            : new { group, error, message, retryable };

        if (flood && exception.GetBaseException() is TL.RpcException rpc)
            return Error("flood_wait", TelegramRpcErrorTranslator.FloodWaitMessage("读取群消息", rpc), true,
                TelegramRpcErrorTranslator.FloodWaitSeconds(rpc));
        if (exception is OpenApiException api)
        {
            var body = api.Body;
            bool? retryable = body.Retryable;
            return Error(flood ? "flood_wait" : api.Code, api.Message, flood || (retryable ?? api.Status >= 500), body.RetryAfter);
        }
        return exception switch
        {
            AgentMessageException e => Error(e.Code, e.Message, flood),
            _ => Error("operation_failed", "读取该群消息失败", true)
        };
    }
}
