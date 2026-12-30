using Microsoft.EntityFrameworkCore;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Data.Repositories;

/// <summary>
/// 数据字典项仓储实现。
/// </summary>
public sealed class DataDictionaryItemRepository : Repository<DataDictionaryItem>, IDataDictionaryItemRepository
{
    public DataDictionaryItemRepository(AppDbContext context) : base(context)
    {
    }

    private IQueryable<DataDictionaryItem> AvailableItems(bool image)
    {
        var query = _dbSet.AsNoTracking().Where(item => item.IsEnabled);
        return image ? query.Where(item => !string.IsNullOrWhiteSpace(item.AssetPath))
            : query.Where(item => !string.IsNullOrWhiteSpace(item.TextValue));
    }

    public Task<DataDictionaryReadInfo?> GetReadInfoAsync(string name, bool image, CancellationToken cancellationToken)
    {
        var available = AvailableItems(image);
        return _context.DataDictionaries.AsNoTracking().Where(d => d.Name == name)
            .Select(d => new DataDictionaryReadInfo(d.Id, d.Name, d.Type, d.IsEnabled, d.ReadMode, d.NextIndex,
                available.Count(item => item.DataDictionaryId == d.Id)))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public Task<DataDictionaryItem?> GetAvailableAtAsync(int dictionaryId, bool image, int index, CancellationToken cancellationToken) =>
        AvailableItems(image).Where(item => item.DataDictionaryId == dictionaryId)
            .OrderBy(item => item.SortOrder).ThenBy(item => item.Id)
            .Skip(index).FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<DataDictionaryItem>> GetByDictionaryIdAsync(int dictionaryId, CancellationToken cancellationToken = default)
    {
        return await _dbSet
            .Where(x => x.DataDictionaryId == dictionaryId)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task DeleteByDictionaryIdAsync(int dictionaryId, CancellationToken cancellationToken = default)
    {
        var items = await _dbSet
            .Where(x => x.DataDictionaryId == dictionaryId)
            .ToListAsync(cancellationToken);

        if (items.Count == 0)
            return;

        _dbSet.RemoveRange(items);
        await SaveChangesWithSqliteLockRetryAsync(cancellationToken);
    }
}
