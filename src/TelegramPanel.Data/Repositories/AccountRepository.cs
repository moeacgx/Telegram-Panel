using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Data.Repositories;

/// <summary>
/// 账号仓储实现
/// </summary>
public class AccountRepository : Repository<Account>, IAccountRepository
{
    public AccountRepository(AppDbContext context) : base(context)
    {
    }

    public override Task UpdateAsync(Account entity)
    {
        // 同步和状态检测可能长时间等待 Telegram。已跟踪的账号只提交实际变更的列。
        return _context.Entry(entity).State == EntityState.Detached
            ? base.UpdateAsync(entity)
            : SaveChangesWithSqliteLockRetryAsync();
    }

    private IQueryable<Account> BuildQuery(int? categoryId, string? search, bool onlyWaste)
    {
        var query = _dbSet
            .AsNoTracking()
            .Include(a => a.Category)
            .Include(a => a.Proxy)
            .AsQueryable();

        if (categoryId.HasValue && categoryId.Value > 0)
            query = query.Where(a => a.CategoryId == categoryId.Value);

        search = (search ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(search))
        {
            // 注意：SQLite LIKE 在默认 collation 下对 ASCII 通常不区分大小写；这里用 Like 保持可翻译性与可读性
            var like = $"%{search}%";

            // 允许用户直接粘贴 “+86 138 0013 8000” 等格式，统一提取纯数字后匹配 Phone 字段
            var phoneDigits = NormalizeDigits(search);
            var phoneLike = phoneDigits.Length > 0 ? $"%{phoneDigits}%" : like;
            var normalizedNumberSearch = search.TrimStart('#');
            var hasDisplayNumber = int.TryParse(normalizedNumberSearch, out var displayNumber) && displayNumber > 0;
            var hasTelegramUserId = long.TryParse(search, out var uid) && uid > 0;
            query = query.Where(a =>
                (hasDisplayNumber && a.DisplayNumber == displayNumber)
                || (hasTelegramUserId && a.UserId == uid)
                || EF.Functions.Like(a.Phone, phoneLike)
                || (a.Nickname != null && EF.Functions.Like(a.Nickname, like))
                || (a.Username != null && EF.Functions.Like(a.Username, like))
                || (a.Remark != null && EF.Functions.Like(a.Remark, like)));
        }

        if (onlyWaste) query = FilterWaste(query);
        return query.OrderByDescending(a => a.Id);
    }

    // 只认复查写入的完整结论。重新登录之前的结果和诊断提示都不能计入废号。
    private static readonly Expression<Func<Account, bool>> IsConfirmedWaste = a =>
        a.TelegramStatusOk == false && a.TelegramStatusCheckedAtUtc != null
        && (a.LastLoginAt == null || a.LastLoginAt <= a.TelegramStatusCheckedAtUtc)
        && (a.TelegramStatusSummary == ConfirmedAccountStatus.Banned
            || a.TelegramStatusSummary == ConfirmedAccountStatus.Deleted);

    public static IQueryable<Account> FilterWaste(IQueryable<Account> query) => query.Where(IsConfirmedWaste);

    public async Task<bool> TrySaveConfirmedWasteAsync(Account account, DateTime checkedAtUtc, string summary, string? details,
        CancellationToken cancellationToken)
    {
        // 复查开始后可能已重新登录或完成另一次检测。判断与写入放在同一条 SQL 中。
        var updated = await ExecuteUpdateWithSqliteLockRetryAsync(token => _dbSet
            .Where(a => a.Id == account.Id && a.UserId == account.UserId && a.SessionPath == account.SessionPath
                && (a.LastLoginAt == null || a.LastLoginAt <= checkedAtUtc)
                && (a.TelegramStatusCheckedAtUtc == null || a.TelegramStatusCheckedAtUtc < checkedAtUtc))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(a => a.TelegramStatusOk, false)
                .SetProperty(a => a.TelegramStatusSummary, summary)
                .SetProperty(a => a.TelegramStatusDetails, details)
                .SetProperty(a => a.TelegramStatusCheckedAtUtc, checkedAtUtc), token), cancellationToken);

        // ExecuteUpdate 不会更新已跟踪的实体，同一页面再次检测时需要使用最新快照。
        await _context.Entry(account).ReloadAsync(cancellationToken);
        return updated == 1;
    }

    private static string NormalizeDigits(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        Span<char> buf = stackalloc char[text.Length];
        var n = 0;
        foreach (var ch in text)
        {
            if (ch is >= '0' and <= '9')
                buf[n++] = ch;
        }

        return n == 0 ? string.Empty : new string(buf[..n]);
    }

    public override async Task<Account?> GetByIdAsync(int id)
    {
        return await _dbSet
            .Include(a => a.Category)
            .Include(a => a.Proxy)
            .Include(a => a.Channels)
            .Include(a => a.Groups)
            .FirstOrDefaultAsync(a => a.Id == id);
    }

    public Task<Account?> GetForOperationAsync(int id, CancellationToken cancellationToken = default) =>
        _dbSet.Include(a => a.Category).Include(a => a.Proxy)
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken);

    public Task<int> SetCategoriesAsync(
        IReadOnlyCollection<int> ids, int? categoryId, bool replaceAssignments, CancellationToken cancellationToken)
    {
        // 绑定页会移出原分类里未勾选的账号，列表批量操作只处理勾选项。
        var selected = ids.ToArray();
        if (!replaceAssignments || categoryId == null)
        {
            return ExecuteUpdateWithSqliteLockRetryAsync(token => _dbSet
                .Where(a => selected.Contains(a.Id) && a.CategoryId != categoryId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(a => a.CategoryId, categoryId), token), cancellationToken);
        }

        var changed = _dbSet.Where(a => (selected.Contains(a.Id) && a.CategoryId != categoryId)
            || (a.CategoryId == categoryId && !selected.Contains(a.Id)));
        return ExecuteUpdateWithSqliteLockRetryAsync(token => changed.ExecuteUpdateAsync(setters => setters
            .SetProperty(a => a.CategoryId, a => selected.Contains(a.Id) ? categoryId : null), token), cancellationToken);
    }

    public override async Task<IEnumerable<Account>> GetAllAsync()
    {
        return await _dbSet
            .Include(a => a.Category)
            .Include(a => a.Proxy)
            .ToListAsync();
    }

    public async Task<Account?> GetByPhoneAsync(string phone)
    {
        return await _dbSet
            .Include(a => a.Category)
            .Include(a => a.Proxy)
            .FirstOrDefaultAsync(a => a.Phone == phone);
    }

    public async Task<Account?> GetByUserIdAsync(long userId)
    {
        return await _dbSet
            .Include(a => a.Category)
            .Include(a => a.Proxy)
            .FirstOrDefaultAsync(a => a.UserId == userId);
    }

    public async Task<IEnumerable<Account>> GetByCategoryAsync(int categoryId)
    {
        return await _dbSet
            .Include(a => a.Category)
            .Include(a => a.Proxy)
            .Where(a => a.CategoryId == categoryId)
            .ToListAsync();
    }

    public async Task<IEnumerable<Account>> GetActiveAccountsAsync()
    {
        return await _dbSet
            .Include(a => a.Category)
            .Include(a => a.Proxy)
            .Where(a => a.IsActive && (a.Category == null || !a.Category.ExcludeFromOperations))
            .ToListAsync();
    }

    public async Task<int> CountActiveOperationAccountsAsync(CancellationToken cancellationToken = default)
    {
        return await _dbSet
            .AsNoTracking()
            .CountAsync(a => a.IsActive && (a.Category == null || !a.Category.ExcludeFromOperations), cancellationToken);
    }

    public Task<(int Total, int Normal, int Limited, int Invalid)> CountDashboardAsync(CancellationToken cancellationToken = default) =>
        CountDashboardAsync(_dbSet, cancellationToken);

    public static async Task<(int Total, int Normal, int Limited, int Invalid)> CountDashboardAsync(
        IQueryable<Account> accounts, CancellationToken cancellationToken)
    {
        var counts = await accounts
            .AsNoTracking()
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                Normal = g.Count(a =>
                    a.IsActive
                    && (a.Category == null || !a.Category.ExcludeFromOperations)
                    && (
                        a.TelegramStatusOk == true
                        || a.TelegramStatusSummary == null
                        || a.TelegramStatusSummary == ""
                        || EF.Functions.Like(a.TelegramStatusSummary!, "%正常%")
                    )
                    && (
                        a.TelegramStatusSummary == null
                        || a.TelegramStatusSummary == ""
                        || !(
                            EF.Functions.Like(a.TelegramStatusSummary!, "%受限%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%冻结%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%Restricted%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%FROZEN_METHOD_INVALID%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%PEER_FLOOD%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%FLOOD_WAIT%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%创建频道接口被冻结%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%封禁%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%注销%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%停用%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%USER_DEACTIVATED%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%PHONE_NUMBER_BANNED%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%Session 失效%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%AUTH_KEY_UNREGISTERED%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%Session 冲突%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%AUTH_KEY_DUPLICATED%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%Session 已被撤销%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%SESSION_REVOKED%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%Session 无法读取%")
                            || EF.Functions.Like(a.TelegramStatusSummary!, "%Can't read session block%")
                        )
                    )),
                Limited = g.Count(a =>
                    a.TelegramStatusSummary != null
                    && a.TelegramStatusSummary != ""
                    && (
                        EF.Functions.Like(a.TelegramStatusSummary!, "%受限%")
                        || EF.Functions.Like(a.TelegramStatusSummary!, "%冻结%")
                        || EF.Functions.Like(a.TelegramStatusSummary!, "%Restricted%")
                        || EF.Functions.Like(a.TelegramStatusSummary!, "%FROZEN_METHOD_INVALID%")
                        || EF.Functions.Like(a.TelegramStatusSummary!, "%PEER_FLOOD%")
                        || EF.Functions.Like(a.TelegramStatusSummary!, "%FLOOD_WAIT%")
                        || EF.Functions.Like(a.TelegramStatusSummary!, "%创建频道接口被冻结%")
                    )),
                Invalid = g.AsQueryable().Count(IsConfirmedWaste)
            })
            .FirstOrDefaultAsync(cancellationToken);

        return counts == null
            ? (0, 0, 0, 0)
            : (counts.Total, counts.Normal, counts.Limited, counts.Invalid);
    }

    public async Task<(int Limited, int Banned)> CountTelegramStatusBucketsAsync(CancellationToken cancellationToken = default)
    {
        var counts = await CountDashboardAsync(cancellationToken);
        return (counts.Limited, counts.Invalid);
    }

    public async Task<IReadOnlyList<Account>> GetTransientFailedStatusAccountsAsync(
        int count,
        TimeSpan minAge,
        CancellationToken cancellationToken = default)
    {
        count = Math.Clamp(count, 1, 100);
        var cutoffUtc = DateTime.UtcNow - minAge;

        return await _dbSet
            .AsNoTracking()
            .Include(a => a.Category)
            .Include(a => a.Proxy)
            .Where(a => a.IsActive
                        && a.TelegramStatusOk == false
                        && a.TelegramStatusSummary != null
                        && (a.TelegramStatusCheckedAtUtc == null || a.TelegramStatusCheckedAtUtc <= cutoffUtc))
            .Where(a =>
                EF.Functions.Like(a.TelegramStatusSummary!, "%连接失败%")
                || EF.Functions.Like(a.TelegramStatusSummary!, "%请求超时%")
                || EF.Functions.Like(a.TelegramStatusSummary!, "%刷新失败%")
                || EF.Functions.Like(a.TelegramStatusSummary!, "%创建频道探测失败%")
                || EF.Functions.Like(a.TelegramStatusSummary!, "%无法获取账号资料%"))
            .OrderBy(a => a.TelegramStatusCheckedAtUtc ?? DateTime.MinValue)
            .ThenBy(a => a.Id)
            .Take(count)
            .ToListAsync(cancellationToken);
    }

    public async Task<(IReadOnlyList<Account> Items, int TotalCount)> QueryPagedAsync(
        int? categoryId,
        string? search,
        int pageIndex,
        int pageSize,
        bool onlyWaste,
        CancellationToken cancellationToken = default)
    {
        if (pageIndex < 0) pageIndex = 0;
        if (pageSize <= 0) pageSize = 20;
        if (pageSize > 500) pageSize = 500;

        var query = BuildQuery(categoryId, search, onlyWaste);
        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .Skip(pageIndex * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        await PopulateStatisticsAsync(items, cancellationToken);

        return (items, total);
    }

    public async Task<IReadOnlyList<Account>> QueryAsync(
        int? categoryId,
        string? search,
        bool onlyWaste,
        CancellationToken cancellationToken = default)
    {
        var query = BuildQuery(categoryId, search, onlyWaste);
        return await query.ToListAsync(cancellationToken);
    }

    private async Task PopulateStatisticsAsync(IReadOnlyList<Account> items, CancellationToken cancellationToken)
    {
        if (items.Count == 0)
            return;

        var accountIds = items
            .Select(x => x.Id)
            .Where(x => x > 0)
            .Distinct()
            .ToArray();

        if (accountIds.Length == 0)
            return;

        var linkedChannelPairs = _context.Set<AccountChannel>()
            .AsNoTracking()
            .Join(
                _context.Set<Channel>().AsNoTracking().Where(x => x.IsBroadcast),
                link => link.ChannelId,
                channel => channel.Id,
                (link, channel) => new { link.AccountId, link.ChannelId })
            .Where(x => accountIds.Contains(x.AccountId));

        var createdChannelPairs = _context.Set<Channel>()
            .AsNoTracking()
            .Where(x => x.IsBroadcast && x.CreatorAccountId.HasValue && accountIds.Contains(x.CreatorAccountId.Value))
            .Select(x => new { AccountId = x.CreatorAccountId!.Value, ChannelId = x.Id });

        // 同一账号可能既是创建者又有成员记录，先在数据库按账号和资源去重再计数。
        var channelCountMap = await linkedChannelPairs
            .Union(createdChannelPairs)
            .GroupBy(x => x.AccountId)
            .Select(g => new { AccountId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.AccountId, x => x.Count, cancellationToken);

        var linkedGroupPairs = _context.Set<AccountGroup>()
            .AsNoTracking()
            .Where(x => accountIds.Contains(x.AccountId))
            .Select(x => new { x.AccountId, x.GroupId });

        var createdGroupPairs = _context.Set<Group>()
            .AsNoTracking()
            .Where(x => x.CreatorAccountId.HasValue && accountIds.Contains(x.CreatorAccountId.Value))
            .Select(x => new { AccountId = x.CreatorAccountId!.Value, GroupId = x.Id });

        var groupCountMap = await linkedGroupPairs
            .Union(createdGroupPairs)
            .GroupBy(x => x.AccountId)
            .Select(g => new { AccountId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.AccountId, x => x.Count, cancellationToken);

        foreach (var account in items)
        {
            account.ChannelCount = channelCountMap.TryGetValue(account.Id, out var channelCount) ? channelCount : 0;
            account.GroupCount = groupCountMap.TryGetValue(account.Id, out var groupCount) ? groupCount : 0;
        }
    }

}
