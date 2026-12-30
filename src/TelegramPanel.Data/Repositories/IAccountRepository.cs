using TelegramPanel.Data.Entities;

namespace TelegramPanel.Data.Repositories;

/// <summary>
/// 账号仓储接口
/// </summary>
public interface IAccountRepository : IRepository<Account>
{
    Task<Account?> GetForOperationAsync(int id, CancellationToken cancellationToken = default);
    Task<bool> TrySaveConfirmedWasteAsync(Account account, DateTime checkedAtUtc, string summary, string? details,
        CancellationToken cancellationToken);
    Task<int> SetCategoriesAsync(IReadOnlyCollection<int> ids, int? categoryId, bool replaceAssignments, CancellationToken cancellationToken);
    Task<Account?> GetByPhoneAsync(string phone);
    Task<Account?> GetByUserIdAsync(long userId);
    Task<IEnumerable<Account>> GetByCategoryAsync(int categoryId);
    Task<IEnumerable<Account>> GetActiveAccountsAsync();
    Task<(int Total, int Normal, int Limited, int Invalid)> CountDashboardAsync(CancellationToken cancellationToken = default);
    Task<int> CountActiveOperationAccountsAsync(CancellationToken cancellationToken = default);
    Task<(int Limited, int Banned)> CountTelegramStatusBucketsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Account>> GetTransientFailedStatusAccountsAsync(
        int count,
        TimeSpan minAge,
        CancellationToken cancellationToken = default);

    Task<(IReadOnlyList<Account> Items, int TotalCount)> QueryPagedAsync(
        int? categoryId,
        string? search,
        int pageIndex,
        int pageSize,
        bool onlyWaste = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Account>> QueryAsync(
        int? categoryId,
        string? search,
        bool onlyWaste = false,
        CancellationToken cancellationToken = default);
}
