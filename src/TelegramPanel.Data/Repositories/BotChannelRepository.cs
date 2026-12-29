using Microsoft.EntityFrameworkCore;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Data.Repositories;

public class BotChannelRepository : Repository<BotChannel>, IBotChannelRepository
{
    public BotChannelRepository(AppDbContext context) : base(context)
    {
    }

    private IQueryable<BotChannel> BuildQuery(int botId, int? categoryId, bool broadcastOnly, string? search, int statusFilter)
    {
        // 兼容旧模块/旧 UI 约定：categoryId=0 表示“不筛选分类”
        if (categoryId == 0)
            categoryId = null;

        IQueryable<BotChannel> query = _dbSet
            .AsNoTracking()
            .Include(x => x.Category);

        query = botId > 0
            ? query.Where(x => x.Members.Any(m => m.BotId == botId))
            : query.Where(x => x.Members.Any());

        // 约定：categoryId = -1 表示“未分类”（CategoryId == null）
        if (categoryId.HasValue)
        {
            if (categoryId.Value == -1)
                query = query.Where(x => x.CategoryId == null);
            else
                query = query.Where(x => x.CategoryId == categoryId.Value);
        }

        if (broadcastOnly)
            query = query.Where(x => x.IsBroadcast);

        // 频道状态筛选：
        // 0=全部，1=正常，2=异常，3=未检测
        query = statusFilter switch
        {
            1 => query.Where(x => x.ChannelStatusOk == true),
            2 => query.Where(x => x.ChannelStatusOk == false),
            3 => query.Where(x => x.ChannelStatusOk == null),
            _ => query
        };

        search = (search ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var like = $"%{search}%";
            query = query.Where(x =>
                EF.Functions.Like(x.Title, like)
                || (x.Username != null && EF.Functions.Like(x.Username, like)));
        }

        return query.OrderByDescending(x => x.SyncedAt).ThenByDescending(x => x.Id);
    }

    public async Task<IReadOnlyList<BotChannel>> GetByIdsAsync(
        int botId, IReadOnlyCollection<int> ids, CancellationToken cancellationToken)
    {
        return await BuildQuery(botId, null, false, null, 0)
            .Where(channel => ids.Contains(channel.Id))
            .ToListAsync(cancellationToken);
    }

    public Task<int> SetCategoriesAsync(IReadOnlyCollection<int> ids, int? categoryId, CancellationToken cancellationToken) =>
        ExecuteUpdateWithSqliteLockRetryAsync(token => _dbSet
            .Where(c => ids.Contains(c.Id) && c.CategoryId != categoryId)
            .ExecuteUpdateAsync(update => update.SetProperty(c => c.CategoryId, categoryId), token), cancellationToken);

    public async Task<BotChannel?> GetByTelegramIdAsync(int botId, long telegramId)
    {
        return await _dbSet
            .Include(x => x.Category)
            .FirstOrDefaultAsync(x => x.TelegramId == telegramId && x.Members.Any(m => m.BotId == botId));
    }

    public Task<Dictionary<long, string?>> GetInviteTargetsAsync(
        int botId, IReadOnlyList<long>? telegramIds, CancellationToken cancellationToken)
    {
        var query = _dbSet.AsNoTracking().Where(c => c.Members.Any(m => m.BotId == botId));
        query = telegramIds == null ? query.Where(c => c.IsBroadcast) : query.Where(c => telegramIds.Contains(c.TelegramId));
        return query.OrderByDescending(c => c.SyncedAt).ThenByDescending(c => c.Id)
            .Select(c => new { c.TelegramId, c.Username })
            .ToDictionaryAsync(c => c.TelegramId, c => c.Username, cancellationToken);
    }

    public async Task<IEnumerable<BotChannel>> GetForBotAsync(int botId, int? categoryId = null)
    {
        // 兼容旧模块/旧 UI 约定：categoryId=0 表示“不筛选分类”
        if (categoryId == 0)
            categoryId = null;

        IQueryable<BotChannel> query = _dbSet
            .Include(x => x.Category);

        query = botId > 0
            ? query.Where(x => x.Members.Any(m => m.BotId == botId))
            : query.Where(x => x.Members.Any());

        // 约定：categoryId = -1 表示“未分类”（CategoryId == null）
        if (categoryId.HasValue)
        {
            if (categoryId.Value == -1)
                query = query.Where(x => x.CategoryId == null);
            else
                query = query.Where(x => x.CategoryId == categoryId.Value);
        }

        return await query
            .OrderByDescending(x => x.SyncedAt)
            .ToListAsync();
    }

    public async Task<BotChannel?> GetGlobalByTelegramIdAsync(long telegramId)
    {
        return await _dbSet
            .Include(x => x.Category)
            .FirstOrDefaultAsync(x => x.TelegramId == telegramId);
    }

    public async Task<(IReadOnlyList<BotChannel> Items, int TotalCount)> QueryPagedAsync(
        int botId,
        int? categoryId,
        bool broadcastOnly,
        string? search,
        int statusFilter,
        int pageIndex,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        if (pageIndex < 0) pageIndex = 0;
        if (pageSize <= 0) pageSize = 20;
        if (pageSize > 500) pageSize = 500;

        var query = BuildQuery(botId, categoryId, broadcastOnly, search, statusFilter);
        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .Skip(pageIndex * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return (items, total);
    }
}
