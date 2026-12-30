using Microsoft.EntityFrameworkCore;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Data.Repositories;

/// <summary>
/// 数据字典仓储实现。
/// </summary>
public sealed class DataDictionaryRepository : Repository<DataDictionary>, IDataDictionaryRepository
{
    public DataDictionaryRepository(AppDbContext context) : base(context)
    {
    }

    public override async Task<DataDictionary?> GetByIdAsync(int id)
    {
        return await GetWithItemsAsync(id);
    }

    public override async Task<IEnumerable<DataDictionary>> GetAllAsync()
    {
        return await GetAllWithItemsAsync();
    }

    public async Task<DataDictionary?> GetByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length == 0)
            return null;

        return await WithItems().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Name == name, cancellationToken);
    }

    private IQueryable<DataDictionary> WithItems() =>
        _dbSet.Include(x => x.Items.OrderBy(i => i.SortOrder).ThenBy(i => i.Id)).AsSplitQuery();

    public Task<DataDictionary?> GetWithItemsAsync(int id, CancellationToken cancellationToken = default) =>
        WithItems().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    public Task<DataDictionary?> GetForEditAsync(int id, CancellationToken cancellationToken) =>
        WithItems().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    public Task SaveWithItemsAsync(DataDictionary dictionary, CancellationToken cancellationToken)
    {
        if (dictionary.Id == 0) _dbSet.Add(dictionary);
        // 编辑时由跟踪的关联集合一次提交增删和元数据，任意条目失败会回滚整次保存。
        return SaveChangesWithSqliteLockRetryAsync(cancellationToken);
    }

    public async Task<bool> SetEnabledAsync(int id, bool enabled, CancellationToken cancellationToken) =>
        await ExecuteUpdateWithSqliteLockRetryAsync(ct => _dbSet.Where(d => d.Id == id).ExecuteUpdateAsync(
            update => update.SetProperty(d => d.IsEnabled, enabled).SetProperty(d => d.UpdatedAt, DateTime.UtcNow), ct),
            cancellationToken) > 0;

    public async Task<bool> SetNextIndexAsync(int id, int nextIndex, CancellationToken cancellationToken) =>
        await ExecuteUpdateWithSqliteLockRetryAsync(ct => _dbSet.Where(d => d.Id == id).ExecuteUpdateAsync(
            update => update.SetProperty(d => d.NextIndex, nextIndex).SetProperty(d => d.UpdatedAt, DateTime.UtcNow), ct),
            cancellationToken) > 0;

    public async Task<IReadOnlyList<DataDictionary>> GetAllWithItemsAsync(CancellationToken cancellationToken = default)
    {
        return await WithItems().AsNoTracking()
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DataDictionarySummary>> GetSummariesAsync(
        bool availableOnly, CancellationToken cancellationToken = default)
    {
        var query = _dbSet.AsNoTracking();
        if (availableOnly)
            query = query.Where(d => d.IsEnabled && d.Items.Any(item => item.IsEnabled));

        return await query
            .OrderByDescending(d => d.CreatedAt)
            .ThenByDescending(d => d.Id)
            .Select(d => new DataDictionarySummary(
                d.Id, d.Name, d.DisplayName, d.Description, d.Type, d.ReadMode, d.IsEnabled,
                d.NextIndex, d.Items.Count(item => item.IsEnabled), d.CreatedAt, d.UpdatedAt))
            .ToListAsync(cancellationToken);
    }

    public async Task<int> CountDictionariesAsync(CancellationToken cancellationToken = default)
    {
        return await _dbSet.AsNoTracking().CountAsync(cancellationToken);
    }
}
