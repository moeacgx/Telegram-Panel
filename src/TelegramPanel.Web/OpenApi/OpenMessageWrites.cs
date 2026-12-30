using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.Services;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Web.OpenApi;

internal static class OpenMessageWrites
{
    public static IEnumerable<OpenOperation> All()
    {
        yield return Operation("telegram_message_preview", "preview", MessageScopes.Send,
            "预览向授权目标发送的文本、引用和账号风险", preview: true);
        yield return Operation("telegram_message_send_target", "send-target", MessageScopes.Send,
            "向指定的授权群组或私聊发送文本", preview: false);
        yield return Operation("telegram_reply_preview", "reply-preview", MessageScopes.Reply,
            "预览对指定来信的受限回复并检查回复规则", preview: true);
        yield return Operation("telegram_guarded_reply", "reply", MessageScopes.Reply,
            "按受限回复规则回复指定来信，同一条来信最多回复一次", preview: false);
    }

    private static OpenOperation Operation(string name, string path, string scope, string description, bool preview)
    {
        var guarded = scope == MessageScopes.Reply;
        return new OpenOperation(name, "POST", "/accounts/{account}/messages/" + path, scope, description,
        [
            new("account", "integer", "授权账号 ID"),
            new("group", "integer", "面板群组主键，与 user_id 二选一", false),
            new("user_id", "string", "私聊 Telegram 用户 ID，与 group 二选一", false),
            new("text", "string", "拟发送的文本，最多 4096 个字符，受限回复还需符合令牌字数限制"),
            new("reply_to", "integer", guarded ? "要回复的来信 ID" : "本会话内要引用的消息 ID", guarded),
            new("confirm_risk", "boolean", "确认在登录时长不足 24 小时的账号上继续操作", false)
        ], call => ExecuteAsync(call, guarded, preview))
        {
            Preview = preview,
            OutputSchema = OutputSchema(preview)
        };
    }

    private static async Task<object> ExecuteAsync(OpenCall call, bool guarded, bool preview)
    {
        var text = call.Text("text");
        if (string.IsNullOrWhiteSpace(text) || text.Length > 4096)
            throw OpenCall.Invalid("text 应为 1 至 4096 个字符的非空文本");
        var replyTo = call.OptionalNumber("reply_to");
        if (replyTo is <= 0 || (guarded && replyTo == null))
            throw OpenCall.Invalid("reply_to 必须为正整数");

        var group = call.OptionalNumber("group");
        var userId = call.Has("user_id") ? call.Text("user_id") : null;
        var peer = await OpenMessageAccess.ResolveAsync(call, group, userId);
        var source = call.Get<IAgentMessageSource>();
        if (preview)
            peer = await source.InspectSendTargetAsync(peer, call.CancellationToken);

        var ledger = call.Get<OpenReplyLedger>();
        var store = call.Get<OpenTokenStore>();
        var policy = guarded ? ActiveToken(store, call.TokenId).ReplyPolicy ?? throw MissingPolicy() : null;
        var denial = CheckPolicy(store, policy, text);
        if (!preview && denial != null) throw denial;

        AgentMessage? original = null;
        if (replyTo is int id)
        {
            original = await source.GetAsync(peer, id, call.CancellationToken);
            if (original?.Id != id)
            {
                original = null;
                denial ??= new OpenApiException(404, "message_not_found", "在目标会话内找不到引用消息");
            }
        }

        SubmitAgentMessage? submit = null;
        if (!preview)
        {
            if (denial != null) throw denial;
            submit = await source.PrepareSendAsync(peer, text, replyTo, call.CancellationToken);
        }
        if (policy != null && original != null && denial == null)
            denial = await CheckConversationAsync(source, ledger, peer, original, policy, call.CancellationToken);

        // 远端核验发言权限和引用期间可能发生换绑、撤权或暂停。占位后直接提交，避免再次等待网络核验。
        var current = await OpenMessageAccess.ResolveAsync(call, group, userId);
        if (current.AccountId != peer.AccountId || current.OwnerId != peer.OwnerId ||
            current.Kind != peer.Kind || current.PeerId != peer.PeerId)
            throw new OpenApiException(409, "target_changed", "账号或目标会话已变化，请重新确认");

        var account = await call.Get<AppDbContext>().Accounts.AsNoTracking()
            .Where(a => a.Id == peer.AccountId && a.UserId == peer.OwnerId)
            .Select(a => new Account
            {
                Id = a.Id, UserId = a.UserId, Nickname = a.Nickname, Username = a.Username,
                LastLoginAt = a.LastLoginAt, CreatedAt = a.CreatedAt, LastSyncAt = a.LastSyncAt
            }).SingleOrDefaultAsync(call.CancellationToken)
            ?? throw new OpenApiException(409, "account_unavailable", "账号身份已变化");
        var risk = call.Get<AccountRiskService>().CheckLoginDuration(account);
        if (risk.IsRisky && !call.Flag("confirm_risk"))
            denial ??= new OpenApiException(409, "account_risk_confirm_required",
                $"{risk.Message}。{risk.DetailedMessage}。如确需继续请传 confirm_risk=true");

        // 使用管理端最新暂停状态，不能依赖读请求体时取到的令牌快照。
        var active = ActiveToken(store, call.TokenId);
        if (guarded)
        {
            policy = active.ReplyPolicy ?? throw MissingPolicy();
            denial = CheckPolicy(store, policy, text) ?? denial;
        }
        if (active.Revision != call.Token.Revision && denial == null)
            throw new OpenApiException(409, "authorization_changed", "发送前令牌授权已变化，请重新核对权限");
        call.CancellationToken.ThrowIfCancellationRequested();
        long entryId = 0;
        if (denial == null)
            (entryId, denial) = ledger.CheckOrReserve(peer, replyTo, call.TokenId, policy, preview);

        if (submit == null)
            return Preview(peer, account, original, replyTo, text, risk, denial);
        if (denial != null) throw denial;

        var sentId = await SendAsync(submit, ledger, entryId, call.CancellationToken);
        // 通用写回执会持久化整个响应，只返回定位消息所需的编号。
        return new
        {
            ok = true, account = peer.AccountId, account_user_id = Id(peer.OwnerId),
            target = Target(peer), message_id = sentId, reply_to = replyTo
        };
    }

    private static OpenToken ActiveToken(OpenTokenStore store, string tokenId) =>
        store.Active(tokenId) ?? throw new OpenApiException(401, "unauthorized", "令牌已撤销");

    private static OpenApiException MissingPolicy() => new(403, "reply_policy_required", "令牌缺少受限回复策略");

    private static OpenApiException? CheckPolicy(OpenTokenStore store, OpenReplyPolicy? policy, string text)
    {
        if (policy == null) return null;
        if (store.ReplyPaused) return new(409, "reply_globally_paused", "管理员已暂停全局受限回复");
        if (policy.Paused) return new(409, "reply_paused", "管理员已暂停此令牌的受限回复");
        if (text.Length > policy.MaxLength)
            return new(400, "reply_too_long", $"受限回复最多 {policy.MaxLength} 个字符");
        return null;
    }

    internal static async Task<OpenApiException?> CheckConversationAsync(IAgentMessageSource source,
        OpenReplyLedger ledger, AgentPeer peer, AgentMessage original, OpenReplyPolicy policy, CancellationToken ct)
    {
        var direct = peer.Kind == AgentPeerKind.User;
        // Telegram 私聊可能省略发送者，此时以会话和收发方向为准。
        bool Incoming(AgentMessage message) => !message.Outgoing && message.SenderUserId != peer.OwnerId
            && (!direct || message.SenderUserId == null || message.SenderUserId == peer.PeerId);

        if (!Incoming(original))
            return new(409, "reply_not_incoming", "受限回复只允许回复对方来信");
        if (!direct && policy.MentionsOnly && !original.Mentioned && !original.ReplyToMe)
            return new(409, "reply_mention_required", "群组中只允许回复提及本账号或回复本账号的来信");

        // 既检查人工接管窗口，也要覆盖原消息之后的所有回复，避免繁忙群里只检查最新一页。
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-policy.HumanPauseMinutes);
        var since = original.Date < cutoff ? original.Date : cutoff;
        var before = 0;
        while (true)
        {
            var page = await source.ReadAsync(peer, new AgentMessageQuery(AgentReadMode.History, 100,
                BeforeId: before, Since: since), ct);
            var outgoing = page.Messages.Where(m => m.Outgoing || m.SenderUserId == peer.OwnerId).ToArray();
            if (outgoing.Any(m => m.ReplyToMessageId == original.Id)) return OpenReplyLedger.AlreadyReplied();
            var recent = outgoing.Where(m => m.Date > cutoff).ToArray();
            if (recent.Length > 0)
            {
                var known = ledger.SentIds(peer, recent.Min(m => m.Id), recent.Max(m => m.Id));
                if (recent.Any(m => !known.Contains(m.Id)))
                    return new(409, "human_takeover", "本会话近期有人工发言，仍在接管冷却期内");
            }
            if (direct && before == 0 && (page.Messages.MaxBy(m => (m.Date, m.Id)) is not { } latest || !Incoming(latest)))
                return new(409, "latest_not_incoming", "私聊中最新消息必须来自对方");
            if (!page.HasMore) return null;
            var next = page.Messages.MinBy(m => m.Id)?.Id ?? 0;
            if (next <= 0 || (before > 0 && next >= before))
                return new(409, "reply_history_incomplete", "无法核实人工接管和已有回复，请重新读取会话");
            before = next;
        }
    }

    private static async Task<int> SendAsync(SubmitAgentMessage submit, OpenReplyLedger ledger, long entryId,
        CancellationToken ct)
    {
        int sentId;
        try
        {
            sentId = await submit();
        }
        catch (TL.RpcException e) when (e.Code is >= 400 and < 500)
        {
            ledger.Finish(entryId, null);
            throw;
        }
        catch (AgentMessageException e)
        {
            if (e.Code != "outcome_unknown") ledger.Finish(entryId, null);
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw OpenReplyLedger.UnknownOutcome();
        }

        if (sentId <= 0) throw OpenReplyLedger.UnknownOutcome();
        ledger.Finish(entryId, sentId);
        return sentId;
    }

    private static string Id(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static object Target(AgentPeer peer) => new
    {
        kind = peer.Kind.ToString().ToLowerInvariant(), telegram_id = Id(peer.PeerId),
        group = peer.GroupId, user_id = peer.Kind == AgentPeerKind.User ? Id(peer.PeerId) : null
    };

    private static object Preview(AgentPeer peer, Account account, AgentMessage? original, int? replyTo,
        string text, RiskCheckResult risk, OpenApiException? denial) => new
    {
        preview = true, account = peer.AccountId, account_user_id = Id(peer.OwnerId),
        account_name = new OpenAccountIdentity(account.Id, account.UserId, account.Nickname, account.Username).DisplayName,
        target = Target(peer), target_name = peer.Name, reply_to = replyTo,
        original = original == null ? null : new
        {
            message_id = original.Id, date = original.Date.UtcDateTime, text = original.Text, outgoing = original.Outgoing,
            sender_user_id = original.SenderUserId?.ToString(CultureInfo.InvariantCulture),
            sender_name = original.SenderName, media_type = original.MediaType
        },
        text, risk = new { is_risky = risk.IsRisky, message = risk.Message },
        allowed = denial == null, rule = denial?.Code ?? "ok", message = denial?.Message ?? "允许发送",
        retry_after = denial?.Body.RetryAfter
    };

    private static object OutputSchema(bool preview)
    {
        var number = new { type = "integer" };
        var text = new { type = "string" };
        var flag = new { type = "boolean" };
        var optionalNumber = new { type = new[] { "integer", "null" } };
        var optionalText = new { type = new[] { "string", "null" } };
        var fields = new Dictionary<string, object>
        {
            ["account"] = number, ["account_user_id"] = text, ["reply_to"] = optionalNumber,
            ["target"] = new
            {
                type = "object",
                properties = new { kind = text, telegram_id = text, group = optionalNumber, user_id = optionalText }
            }
        };
        if (preview)
        {
            fields["preview"] = flag;
            fields["account_name"] = text;
            fields["target_name"] = text;
            fields["original"] = new
            {
                type = new[] { "object", "null" },
                properties = new
                {
                    message_id = number, date = text, text, outgoing = flag,
                    sender_user_id = optionalText, sender_name = optionalText, media_type = optionalText
                }
            };
            fields["text"] = text;
            fields["risk"] = new { type = "object", properties = new { is_risky = flag, message = text } };
            fields["allowed"] = flag;
            fields["rule"] = text;
            fields["message"] = text;
            fields["retry_after"] = optionalNumber;
        }
        else
        {
            fields["ok"] = flag;
            fields["message_id"] = number;
        }
        return new { type = "object", properties = fields, required = fields.Keys.ToArray() };
    }
}
