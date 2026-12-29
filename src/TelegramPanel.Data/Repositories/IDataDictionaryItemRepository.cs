using TelegramPanel.Data.Entities;

namespace TelegramPanel.Data.Repositories;

public sealed record DataDictionaryReadInfo(int Id, string Name, string Type, bool IsEnabled,
    string ReadMode, int NextIndex, int AvailableCount);

/// <summary>
/// 数据字典项仓储接口。
/// </summary>
public interface IDataDictionaryItemRepository : IRepository<DataDictionaryItem>
{
    Task<DataDictionaryReadInfo?> GetReadInfoAsync(string name, bool image, CancellationToken cancellationToken);
    Task<DataDictionaryItem?> GetAvailableAtAsync(int dictionaryId, bool image, int index, CancellationToken cancellationToken);
    Task<IReadOnlyList<DataDictionaryItem>> GetByDictionaryIdAsync(int dictionaryId, CancellationToken cancellationToken = default);
    Task DeleteByDictionaryIdAsync(int dictionaryId, CancellationToken cancellationToken = default);
}
