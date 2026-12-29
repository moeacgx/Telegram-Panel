using System.Collections.Concurrent;
using TelegramPanel.Data.Entities;
using TelegramPanel.Data.Repositories;

namespace TelegramPanel.Web.Services;

public sealed record DataDictionaryTextItemInput(string Value);
public sealed record DataDictionaryImageItemInput(string AssetPath, string FileName);

/// <summary>
/// 数据字典业务服务。
/// </summary>
public sealed class DataDictionaryService
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> QueueLocks = new();

    private readonly IDataDictionaryRepository _dictionaryRepository;
    private readonly IDataDictionaryItemRepository _itemRepository;
    private readonly ImageAssetStorageService _assetStorage;

    public DataDictionaryService(
        IDataDictionaryRepository dictionaryRepository,
        IDataDictionaryItemRepository itemRepository,
        ImageAssetStorageService assetStorage)
    {
        _dictionaryRepository = dictionaryRepository;
        _itemRepository = itemRepository;
        _assetStorage = assetStorage;
    }

    public async Task<IReadOnlyList<DataDictionary>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        return await _dictionaryRepository.GetAllWithItemsAsync(cancellationToken);
    }

    public Task<IReadOnlyList<DataDictionarySummary>> GetSummariesAsync(bool availableOnly, CancellationToken cancellationToken) =>
        _dictionaryRepository.GetSummariesAsync(availableOnly, cancellationToken);

    public async Task<int> CountAsync(CancellationToken cancellationToken = default)
    {
        return await _dictionaryRepository.CountDictionariesAsync(cancellationToken);
    }

    public async Task<DataDictionary?> GetAsync(int id, CancellationToken cancellationToken = default)
    {
        return await _dictionaryRepository.GetWithItemsAsync(id, cancellationToken);
    }

    public async Task<DataDictionary?> GetByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        return await _dictionaryRepository.GetByNameAsync(NormalizeName(name), cancellationToken);
    }

    public async Task<DataDictionary> SaveTextDictionaryAsync(
        int? id,
        string name,
        string displayName,
        string? description,
        string readMode,
        bool isEnabled,
        IReadOnlyList<DataDictionaryTextItemInput> items,
        CancellationToken cancellationToken = default)
    {
        name = NormalizeName(name);
        displayName = NormalizeDisplayName(displayName);
        description = NormalizeNullable(description);
        readMode = NormalizeReadMode(readMode);

        if (name.Length == 0)
            throw new InvalidOperationException("字典名称不能为空");
        if (displayName.Length == 0)
            throw new InvalidOperationException("显示名称不能为空");

        var values = (items ?? Array.Empty<DataDictionaryTextItemInput>())
            .Select(x => NormalizeNullable(x.Value))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!)
            .ToList();

        if (values.Count == 0)
            throw new InvalidOperationException("文本字典至少需要一条内容");

        await EnsureUniqueNameAsync(id, name, cancellationToken);

        var entity = await LoadOrCreateAsync(id, DataDictionaryTypes.Text, cancellationToken);
        entity.Name = name;
        entity.DisplayName = displayName;
        entity.Description = description;
        entity.Type = DataDictionaryTypes.Text;
        entity.ReadMode = readMode;
        entity.IsEnabled = isEnabled;
        entity.UpdatedAt = DateTime.UtcNow;
        var previous = entity.Items.OrderBy(item => item.SortOrder).ThenBy(item => item.Id).ToArray();
        var updated = new List<DataDictionaryItem>(values.Count);
        for (var index = 0; index < values.Count; index++)
        {
            var item = index < previous.Length ? previous[index] : new DataDictionaryItem();
            item.TextValue = values[index];
            item.SortOrder = index;
            item.IsEnabled = true;
            updated.Add(item);
        }
        entity.Items = updated;
        await _dictionaryRepository.SaveWithItemsAsync(entity, cancellationToken);
        return entity;
    }

    public async Task<DataDictionary> SaveImageDictionaryAsync(
        int? id,
        string name,
        string displayName,
        string? description,
        string readMode,
        bool isEnabled,
        IReadOnlyCollection<int> keepItemIds,
        IReadOnlyList<DataDictionaryImageItemInput> newImages,
        CancellationToken cancellationToken = default)
    {
        name = NormalizeName(name);
        displayName = NormalizeDisplayName(displayName);
        description = NormalizeNullable(description);
        readMode = NormalizeReadMode(readMode);

        if (name.Length == 0)
            throw new InvalidOperationException("字典名称不能为空");
        if (displayName.Length == 0)
            throw new InvalidOperationException("显示名称不能为空");

        await EnsureUniqueNameAsync(id, name, cancellationToken);

        var keepSet = (keepItemIds ?? Array.Empty<int>()).ToHashSet();
        var entity = await LoadOrCreateAsync(id, DataDictionaryTypes.Image, cancellationToken);
        var removed = entity.Items.Where(item => !keepSet.Contains(item.Id)).ToList();
        var retainedCount = entity.Items.Count - removed.Count;
        var incomingCount = newImages?.Count ?? 0;
        if (retainedCount + incomingCount == 0)
            throw new InvalidOperationException("图片字典至少需要一张图片");

        entity.Name = name;
        entity.DisplayName = displayName;
        entity.Description = description;
        entity.Type = DataDictionaryTypes.Image;
        entity.ReadMode = readMode;
        entity.IsEnabled = isEnabled;
        entity.UpdatedAt = DateTime.UtcNow;
        entity.Items = entity.Items.Where(item => keepSet.Contains(item.Id)).ToList();
        var nextOrder = entity.Items.Count == 0 ? 0 : entity.Items.Max(item => item.SortOrder) + 1;
        foreach (var image in newImages ?? Array.Empty<DataDictionaryImageItemInput>())
        {
            entity.Items.Add(new DataDictionaryItem
            {
                AssetPath = NormalizeNullable(image.AssetPath),
                FileName = NormalizeNullable(image.FileName),
                SortOrder = nextOrder++,
                IsEnabled = true
            });
        }

        await _dictionaryRepository.SaveWithItemsAsync(entity, cancellationToken);
        foreach (var item in removed)
            await _assetStorage.DeleteAssetAsync(item.AssetPath, CancellationToken.None);
        return entity;
    }

    public async Task SetEnabledAsync(int id, bool enabled, CancellationToken cancellationToken = default)
    {
        if (!await _dictionaryRepository.SetEnabledAsync(id, enabled, cancellationToken))
            throw new InvalidOperationException("字典不存在");
    }

    public async Task ResetQueueAsync(int id, CancellationToken cancellationToken = default)
    {
        if (!await _dictionaryRepository.SetNextIndexAsync(id, 0, cancellationToken))
            throw new InvalidOperationException("字典不存在");
    }

    public async Task DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var entity = await _dictionaryRepository.GetForEditAsync(id, cancellationToken);
        if (entity == null) return;
        var paths = entity.Items.Select(item => item.AssetPath).ToArray();
        await _dictionaryRepository.DeleteAsync(entity);
        foreach (var path in paths)
            await _assetStorage.DeleteAssetAsync(path, CancellationToken.None);
        await _assetStorage.DeleteScopeAsync($"dictionaries/{entity.Id}", CancellationToken.None);
    }

    internal Task<DataDictionaryReadInfo?> GetReadInfoAsync(string name, bool image, CancellationToken cancellationToken) =>
        _itemRepository.GetReadInfoAsync(NormalizeName(name), image, cancellationToken);

    public async Task<string> ResolveTextValueAsync(string name, CancellationToken cancellationToken = default)
    {
        var item = await ResolveItemAsync(name, false, cancellationToken);
        return item.TextValue!.Trim();
    }

    public async Task<StoredImageAssetInfo> ResolveImageValueAsync(string name, CancellationToken cancellationToken = default)
    {
        var item = await ResolveItemAsync(name, true, cancellationToken);
        return new StoredImageAssetInfo(item.AssetPath!, item.FileName ?? "image.jpg");
    }

    private async Task<DataDictionaryItem> ResolveItemAsync(string name, bool image, CancellationToken cancellationToken)
    {
        var info = await GetReadInfoAsync(name, image, cancellationToken)
            ?? throw new InvalidOperationException($"字典不存在：{name}");
        var gate = string.Equals(info.ReadMode, DataDictionaryReadModes.Queue, StringComparison.OrdinalIgnoreCase)
            ? QueueLocks.GetOrAdd(info.Id, _ => new SemaphoreSlim(1, 1)) : null;
        if (gate != null) await gate.WaitAsync(cancellationToken);
        try
        {
            // 排队期间游标可能变化，取到锁后重读最新位置，按序号只取一个词条。
            if (gate != null)
                info = await GetReadInfoAsync(name, image, cancellationToken)
                    ?? throw new InvalidOperationException($"字典不存在：{name}");
            if (!info.IsEnabled) throw new InvalidOperationException($"字典已停用：{info.Name}");
            var expectedType = image ? DataDictionaryTypes.Image : DataDictionaryTypes.Text;
            if (!string.Equals(info.Type, expectedType, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"字典不是{(image ? "图片" : "文本")}类型：{info.Name}");
            if (info.AvailableCount == 0)
                throw new InvalidOperationException($"字典没有可用{(image ? "图片" : "内容")}：{info.Name}");

            var index = gate == null ? Random.Shared.Next(info.AvailableCount) : Math.Max(0, info.NextIndex) % info.AvailableCount;
            var item = await _itemRepository.GetAvailableAtAsync(info.Id, image, index, cancellationToken)
                ?? throw new InvalidOperationException($"字典内容已变化，请重试：{info.Name}");
            if (gate != null && !await _dictionaryRepository.SetNextIndexAsync(info.Id, (index + 1) % info.AvailableCount, cancellationToken))
                throw new InvalidOperationException($"字典不存在：{name}");
            return item;
        }
        finally
        {
            gate?.Release();
        }
    }

    private async Task<DataDictionary> LoadOrCreateAsync(int? id, string type, CancellationToken cancellationToken)
    {
        if (!id.HasValue || id.Value <= 0)
            return new DataDictionary { Type = type, ReadMode = DataDictionaryReadModes.Random, IsEnabled = true };

        var entity = await _dictionaryRepository.GetForEditAsync(id.Value, cancellationToken)
            ?? throw new InvalidOperationException("字典不存在");
        if (!string.Equals(entity.Type, type, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("字典类型不匹配，不能跨类型修改");
        return entity;
    }

    private async Task EnsureUniqueNameAsync(int? id, string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (await _dictionaryRepository.CountAsync(d => d.Name == name && d.Id != id) > 0)
            throw new InvalidOperationException("字典名称已存在");
    }

    private static string NormalizeName(string? value)
    {
        return (value ?? string.Empty).Trim().ToLowerInvariant();
    }

    private static string NormalizeDisplayName(string? value)
    {
        return (value ?? string.Empty).Trim();
    }

    private static string NormalizeReadMode(string? value)
    {
        return string.Equals((value ?? string.Empty).Trim(), DataDictionaryReadModes.Queue, StringComparison.OrdinalIgnoreCase)
            ? DataDictionaryReadModes.Queue
            : DataDictionaryReadModes.Random;
    }

    private static string? NormalizeNullable(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        return text.Length == 0 ? null : text;
    }
}
