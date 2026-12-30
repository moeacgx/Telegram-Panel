using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;

namespace TelegramPanel.Web.OpenApi;

// 管理接口只交换面板群主键或私聊用户 ID，群身份快照仅在服务端生成和保存。
[JsonNumberHandling(JsonNumberHandling.Strict)]
internal sealed record OpenMessageTargetDto(int AccountId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? GroupId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserId = null);

internal static class OpenMessageAccess
{
    internal static async Task<OpenMessageTarget[]?> BindAsync(AppDbContext db,
        IReadOnlyDictionary<int, OpenAccountIdentity> accounts, string[] scopes,
        OpenMessageTargetDto[]? targets, OpenReplyPolicy? policy, CancellationToken ct)
    {
        var groups = scopes.Contains(MessageScopes.Groups);
        var direct = scopes.Contains(MessageScopes.Direct);
        var send = scopes.Contains(MessageScopes.Send);
        var reply = scopes.Contains(MessageScopes.Reply);
        if (targets is not { Length: > 0 })
        {
            if (groups || direct || send || reply)
                throw OpenCall.Invalid("消息权限需要选择至少一个授权目标和对应的读取权限");
            return null;
        }

        if (targets.Any(t => t == null || !HasSingleTarget(t.GroupId, t.UserId)))
            throw OpenCall.Invalid("每个消息目标必须且只能指定一个有效群组或私聊用户");
        if (groups != targets.Any(t => t.GroupId.HasValue) || direct != targets.Any(t => t.UserId != null))
            throw OpenCall.Invalid("群组和私聊目标必须分别与对应的专用读取权限一起选择");
        if (scopes.Any(s => s is OpenPanelOperations.Scope or "messages:send" or "groups:send" or "channels:post"))
            throw OpenCall.Invalid("消息目标权限不能与面板业务管理、通用发送或频道发帖权限同时授予");
        if (direct && scopes.Any(s => s is "messages:read" or "chats:read"))
            throw OpenCall.Invalid("受限私聊不能与查看全部私聊列表或读取私聊历史同时授予");
        if (send && reply) throw OpenCall.Invalid("指定目标发送和受限自动回复只能选择一种");
        if (reply && policy != null && (policy.MaxLength is < 1 or > 4096 || policy.MinIntervalSeconds is < 1 or > 86400
            || policy.MaxPerHour is < 1 or > 1000 || policy.HumanPauseMinutes is < 1 or > 1440))
            throw OpenCall.Invalid("自动回复长度应为 1 至 4096，间隔 1 至 86400 秒，每小时 1 至 1000 条，人工接管暂停 1 至 1440 分钟");

        var selected = targets.Distinct().ToArray();
        foreach (var target in selected)
        {
            if (!accounts.TryGetValue(target.AccountId, out var account) || !account.CanOperate)
                throw OpenCall.Invalid("消息目标必须属于已选择、已启用且未排除操作的账号");
            if (target.UserId != null) ParseUserId(target.UserId, account.UserId);
        }

        var groupTargets = selected.Where(t => t.GroupId.HasValue).ToArray();
        Dictionary<(int AccountId, int GroupId), GroupSnapshot> snapshots = groups
            ? await ReadGroupsAsync(db, groupTargets.Select(t => t.AccountId).Distinct().ToArray(),
                groupTargets.Select(t => t.GroupId!.Value).Distinct().ToArray(), ct)
            : [];
        var result = new List<OpenMessageTarget>(selected.Length);
        foreach (var target in selected)
        {
            if (target.GroupId is not int groupId)
            {
                result.Add(new(target.AccountId, UserId: target.UserId));
                continue;
            }
            if (!snapshots.TryGetValue((target.AccountId, groupId), out var snapshot))
                throw OpenCall.Invalid("所选群组已变化，或指定账号不是群组成员或创建者");
            result.Add(new(target.AccountId, groupId, GroupTelegramId: snapshot.TelegramId, Supergroup: snapshot.Supergroup));
        }
        return result.ToArray();
    }

    public static int[] GroupIds(OpenCall call)
    {
        var token = ActiveToken(call);
        if (!token.Scopes.Contains(MessageScopes.Groups) || token.MessageTargets == null) return [];
        return token.MessageTargets.Where(t => t.AccountId == call.AccountId && t.UserId == null
                && t.GroupId > 0 && t.GroupTelegramId > 0 && t.Supergroup.HasValue)
            .Select(t => t.GroupId!.Value).Distinct().ToArray();
    }

    public static async Task<AgentPeer> ResolveAsync(OpenCall call, int? group, string? userId)
    {
        if (!HasSingleTarget(group, userId))
            throw OpenCall.Invalid("请在 group 和 user_id 中指定一个有效目标");
        var token = ActiveToken(call);
        var accountId = call.AccountId;
        var ownerId = token.Bindings![accountId];
        var scope = group.HasValue ? MessageScopes.Groups : MessageScopes.Direct;
        if (!token.Scopes.Contains(scope)) throw new OpenApiException(403, "insufficient_scope", $"缺少权限 {scope}");
        var peerId = userId == null ? 0 : ParseUserId(userId, ownerId);
        var target = token.MessageTargets?.FirstOrDefault(t => t.AccountId == accountId && t.GroupId == group && t.UserId == userId)
            ?? throw new OpenApiException(403, "target_denied", "该账号未获授权访问此消息目标");

        var db = call.Get<AppDbContext>();
        var ct = call.CancellationToken;
        AgentPeer peer;
        if (group is int groupId)
        {
            var current = await ReadGroupsAsync(db, [accountId], [groupId], ct);
            if (!current.TryGetValue((accountId, groupId), out var snapshot)
                || target.GroupTelegramId != snapshot.TelegramId || target.Supergroup != snapshot.Supergroup)
                throw new OpenApiException(403, "target_denied", "群组身份或账号成员关系已变化，请重新授权");
            var kind = snapshot.Supergroup ? AgentPeerKind.Supergroup : AgentPeerKind.Group;
            peer = new AgentPeer(accountId, ownerId, kind, snapshot.TelegramId, groupId, snapshot.Title);
        }
        else
        {
            peer = new AgentPeer(accountId, ownerId, AgentPeerKind.User, peerId, null, userId!);
        }

        // 排队期间本账号可能已从授权中移除，其余账号仍能继续使用。
        var authorization = await call.Get<OpenTokenStore>().AuthorizeAsync(token, db, ct);
        if (authorization == null) throw new OpenApiException(401, "unauthorized", "授权账号已变化或令牌已撤销，请重新授权");
        if (!authorization.Accounts.TryGetValue(accountId, out var account))
            throw new OpenApiException(403, "account_denied", "账号未授权");
        if (!account.CanOperate)
            throw new OpenApiException(409, "account_unavailable", "账号不可用或已排除操作");
        return peer;
    }

    private static OpenToken ActiveToken(OpenCall call)
    {
        var token = call.Get<OpenTokenStore>().Active(call.TokenId)
            ?? throw new OpenApiException(401, "unauthorized", "令牌已撤销");
        if (token.Bindings == null || !token.Bindings.TryGetValue(call.AccountId, out var ownerId) || ownerId <= 0)
            throw new OpenApiException(403, "account_denied", "账号未授权");
        if (!token.Scopes.Contains("accounts:read"))
            throw new OpenApiException(403, "insufficient_scope", "缺少权限 accounts:read");
        return token;
    }

    private static bool HasSingleTarget(int? group, string? userId) =>
        (group, userId) is (> 0, null) or (null, not null);

    private static long ParseUserId(string value, long ownerId)
    {
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || !AccountTelegramToolsService.IsAgentDirectTarget(id, ownerId) || id.ToString(CultureInfo.InvariantCulture) != value)
            throw OpenCall.Invalid("请填写普通私聊用户的数字 ID，排除自己和 Telegram 系统账号");
        return id;
    }

    private sealed record GroupSnapshot(long TelegramId, bool Supergroup, string Title);

    private static Task<Dictionary<(int AccountId, int GroupId), GroupSnapshot>> ReadGroupsAsync(
        AppDbContext db, int[] accountIds, int[] groupIds, CancellationToken ct)
    {
        var members = db.AccountGroups.AsNoTracking()
            .Where(m => accountIds.Contains(m.AccountId) && groupIds.Contains(m.GroupId))
            .Select(m => new { m.AccountId, m.GroupId });
        var creators = db.Groups.AsNoTracking()
            .Where(g => g.CreatorAccountId.HasValue && accountIds.Contains(g.CreatorAccountId.Value) && groupIds.Contains(g.Id))
            .Select(g => new { AccountId = g.CreatorAccountId!.Value, GroupId = g.Id });
        var matches = from link in members.Union(creators)
                      join g in db.Groups.AsNoTracking() on link.GroupId equals g.Id
                      where g.TelegramId > 0
                      select new { link.AccountId, link.GroupId, g.TelegramId, Supergroup = g.AccessHash.HasValue, g.Title };
        return matches.ToDictionaryAsync(g => (g.AccountId, g.GroupId),
            g => new GroupSnapshot(g.TelegramId, g.Supergroup, g.Title), ct);
    }
}
