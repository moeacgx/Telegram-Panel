using System.Text;
using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Web.Services;

internal sealed record ChatOperationTarget(int Id, long TelegramId, string Title, int? AccountId)
{
    public static Task<Dictionary<int, ChatOperationTarget>> LoadSelectedAsync(AppDbContext db, bool groups,
        IReadOnlyList<int> ids, int? preferredAccountId, CancellationToken cancellationToken)
    {
        if (preferredAccountId is <= 0) preferredAccountId = null;
        var targets = groups
            ? ForGroups(db.Groups.Where(g => ids.Contains(g.Id)), preferredAccountId)
            : ForChannels(db.Channels.Where(c => ids.Contains(c.Id)), preferredAccountId);
        return targets.ToDictionaryAsync(t => t.Id, cancellationToken);
    }

    public static IQueryable<ChatOperationTarget> ForChannels(IQueryable<Channel> channels, int? preferredAccountId) =>
        channels.Select(c => new ChatOperationTarget(c.Id, c.TelegramId, c.Title, preferredAccountId ?? c.CreatorAccountId
            ?? c.AccountChannels.Where(m => m.IsAdmin).OrderByDescending(m => m.IsCreator)
                .ThenByDescending(m => m.SyncedAt).Select(m => (int?)m.AccountId).FirstOrDefault()));

    public static IQueryable<ChatOperationTarget> ForGroups(IQueryable<Group> groups, int? preferredAccountId) =>
        groups.Select(g => new ChatOperationTarget(g.Id, g.TelegramId, g.Title, preferredAccountId ?? g.CreatorAccountId
            ?? g.AccountGroups.Where(m => m.IsAdmin).OrderByDescending(m => m.IsCreator)
                .ThenByDescending(m => m.SyncedAt).Select(m => (int?)m.AccountId).FirstOrDefault()));
}

internal static class ChatInviteExport
{
    internal static long[]? ParseIds(string raw, bool botApi = false) =>
        string.IsNullOrWhiteSpace(raw) ? null : raw.Split(',', StringSplitOptions.TrimEntries)
            .Select(s => long.TryParse(s, out var id) ? id : 0)
            .Where(id => botApi ? id != 0 : id > 0).Distinct().ToArray();

    internal static Task<List<ChatOperationTarget>> LoadTargetsAsync(AppDbContext db, bool groups, long[]? ids,
        int? preferredAccountId, CancellationToken cancellationToken)
    {
        if (groups)
        {
            var query = db.Groups.AsNoTracking();
            query = ids == null
                ? query.Where(g => g.TelegramId > 0 && (g.CreatorAccountId != null || g.AccountGroups.Any()))
                : query.Where(g => ids.Contains(g.TelegramId));
            return ChatOperationTarget.ForGroups(query.OrderByDescending(g => g.SyncedAt).ThenByDescending(g => g.Id), preferredAccountId)
                .ToListAsync(cancellationToken);
        }

        var channels = db.Channels.AsNoTracking();
        channels = ids == null
            ? channels.Where(c => c.TelegramId > 0 && c.IsBroadcast)
            : channels.Where(c => ids.Contains(c.TelegramId));
        return ChatOperationTarget.ForChannels(channels.OrderByDescending(c => c.SyncedAt).ThenByDescending(c => c.Id), preferredAccountId)
            .ToListAsync(cancellationToken);
    }

    public static async Task<IResult> DownloadAsync(HttpContext http, AppDbContext db, bool groups,
        Func<int, long, Task<string>> export, CancellationToken cancellationToken)
    {
        var ids = ParseIds(http.Request.Query["ids"].ToString());
        int? preferred = int.TryParse(http.Request.Query["accountId"], out var accountId) && accountId > 0 ? accountId : null;
        var targets = await LoadTargetsAsync(db, groups, ids, preferred, cancellationToken);
        var byId = targets.ToDictionary(target => target.TelegramId);
        var kind = groups ? "群组" : "频道";
        var lines = new List<string> { $"# ExportedAtUtc: {DateTime.UtcNow:O}", "# Format: <TelegramId>\t<Title>\t<Link>", "" };
        var succeeded = 0;
        var skipped = 0;
        string? limit = null;
        foreach (var id in ids ?? targets.Select(target => target.TelegramId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!byId.TryGetValue(id, out var target))
            {
                lines.Add($"{id}\t(unknown)\t({kind}不存在)");
                continue;
            }
            var prefix = $"{id}\t{target.Title}\t";
            if (target.AccountId is not > 0 || limit != null)
            {
                skipped++;
                lines.Add(prefix + (limit == null ? "(无可用执行账号)" : "(已限流，未执行)"));
                continue;
            }
            try
            {
                var link = await export(target.AccountId.Value, id);
                lines.Add(prefix + link);
                succeeded++;
            }
            catch (Exception ex) when (ex.GetBaseException() is TL.RpcException flood && TelegramRpcErrorTranslator.IsFloodWait(flood))
            {
                limit = TelegramRpcErrorTranslator.FloodWaitMessage("导出链接", flood);
                lines.Add(prefix + $"({limit})");
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                lines.Add(prefix + "(无法生成/不可见/无权限)");
            }
        }

        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Invite-Succeeded"] = succeeded.ToString();
        http.Response.Headers["X-Invite-Skipped"] = skipped.ToString();
        var fileName = $"telegram-panel-{(groups ? "group" : "channel")}-invites-{DateTime.UtcNow:yyyyMMdd-HHmmss}.txt";
        return Results.File(Encoding.UTF8.GetBytes(string.Join(Environment.NewLine, lines)), "text/plain; charset=utf-8", fileName);
    }
}
