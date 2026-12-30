using Microsoft.EntityFrameworkCore;
using TelegramPanel.Data;

namespace TelegramPanel.Web.Services;

internal static class ChannelGroupTaskQueries
{
    public static async Task<int[]> SelectedAccountsAsync(AppDbContext db, List<int> categoryIds,
        List<int> accountNumbers, CancellationToken cancellationToken)
    {
        var categories = categoryIds.Where(id => id > 0).Distinct().ToArray();
        var numbers = accountNumbers.Where(number => number > 0).Distinct().ToArray();
        var ids = await db.Accounts.Where(a => a.IsActive && a.UserId > 0
                && (a.Category == null || !a.Category.ExcludeFromOperations)
                && ((a.CategoryId.HasValue && categories.Contains(a.CategoryId.Value)) || numbers.Contains(a.DisplayNumber)))
            .OrderBy(a => a.DisplayNumber).ThenBy(a => a.Id)
            .Select(a => a.Id).ToArrayAsync(cancellationToken);
        if (ids.Length == 0)
            throw new InvalidOperationException("所选账号分类或账号编号下没有可用账号");
        return ids;
    }

    public static Task<Dictionary<int, int>> CountByCreatorAsync(AppDbContext db, int[] accounts, bool channels,
        bool publicOnly, CancellationToken cancellationToken)
    {
        var creators = channels
            ? db.Channels.Where(c => c.IsBroadcast && c.CreatorAccountId.HasValue && accounts.Contains(c.CreatorAccountId.Value))
                .Where(c => publicOnly ? !string.IsNullOrWhiteSpace(c.Username) : c.SystemCreatedAtUtc.HasValue)
                .Select(c => c.CreatorAccountId!.Value)
            : db.Groups.Where(g => g.CreatorAccountId.HasValue && accounts.Contains(g.CreatorAccountId.Value))
                .Where(g => publicOnly ? !string.IsNullOrWhiteSpace(g.Username) : g.SystemCreatedAtUtc.HasValue)
                .Select(g => g.CreatorAccountId!.Value);
        return creators.GroupBy(id => id).Select(g => new { Id = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Id, g => g.Count, cancellationToken);
    }
}
