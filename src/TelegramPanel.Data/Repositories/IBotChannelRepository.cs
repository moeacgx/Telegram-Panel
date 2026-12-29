using TelegramPanel.Data.Entities;

namespace TelegramPanel.Data.Repositories;

public interface IBotChannelRepository : IRepository<BotChannel>
{
    Task<BotChannel?> GetByTelegramIdAsync(int botId, long telegramId);
    Task<Dictionary<long, string?>> GetInviteTargetsAsync(int botId, IReadOnlyList<long>? telegramIds, CancellationToken cancellationToken);
    Task<IEnumerable<BotChannel>> GetForBotAsync(int botId, int? categoryId = null);
    Task<BotChannel?> GetGlobalByTelegramIdAsync(long telegramId);
    Task<int> SetCategoriesAsync(IReadOnlyCollection<int> ids, int? categoryId, CancellationToken cancellationToken);
    Task<IReadOnlyList<BotChannel>> GetByIdsAsync(
        int botId, IReadOnlyCollection<int> ids, CancellationToken cancellationToken);

    Task<(IReadOnlyList<BotChannel> Items, int TotalCount)> QueryPagedAsync(
        int botId,
        int? categoryId,
        bool broadcastOnly,
        string? search,
        int statusFilter,
        int pageIndex,
        int pageSize,
        CancellationToken cancellationToken = default);
}
