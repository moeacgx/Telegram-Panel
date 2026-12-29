using TelegramPanel.Data.Entities;

namespace TelegramPanel.Data.Repositories;

public sealed record DataDictionarySummary(
    int Id,
    string Name,
    string DisplayName,
    string? Description,
    string Type,
    string ReadMode,
    bool IsEnabled,
    int NextIndex,
    int EnabledItemCount,
    DateTime CreatedAt,
    DateTime UpdatedAt);

/// <summary>
/// 数据字典仓储接口。
/// </summary>
public interface IDataDictionaryRepository : IRepository<DataDictionary>
{
    Task<DataDictionary?> GetByNameAsync(string name, CancellationToken cancellationToken = default);
    Task<DataDictionary?> GetWithItemsAsync(int id, CancellationToken cancellationToken = default);
    Task<DataDictionary?> GetForEditAsync(int id, CancellationToken cancellationToken);
    Task SaveWithItemsAsync(DataDictionary dictionary, CancellationToken cancellationToken);
    Task<bool> SetEnabledAsync(int id, bool enabled, CancellationToken cancellationToken);
    Task<bool> SetNextIndexAsync(int id, int nextIndex, CancellationToken cancellationToken);
    Task<IReadOnlyList<DataDictionary>> GetAllWithItemsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DataDictionarySummary>> GetSummariesAsync(bool availableOnly, CancellationToken cancellationToken = default);
    Task<int> CountDictionariesAsync(CancellationToken cancellationToken = default);
}
