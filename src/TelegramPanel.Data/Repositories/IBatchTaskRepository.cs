using TelegramPanel.Data.Entities;

namespace TelegramPanel.Data.Repositories;

/// <summary>
/// 批量任务仓储接口
/// </summary>
public interface IBatchTaskRepository : IRepository<BatchTask>
{
    Task<BatchTask?> GetFreshByIdAsync(int id);
    Task UpdateFreshAsync(BatchTask entity);
    Task<bool> TryStartAsync(int id, DateTime startedAt, CancellationToken cancellationToken = default);
    Task<bool> TryPauseAsync(int id, CancellationToken cancellationToken = default);
    Task<bool> TryBeginPauseAsync(int id, CancellationToken cancellationToken = default) =>
        TryPauseAsync(id, cancellationToken);
    Task<bool> TryConfirmPausedAsync(int id, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);
    Task<bool> TryResumeAsync(int id, CancellationToken cancellationToken = default);
    Task<bool> TryCancelAsync(int id, DateTime completedAt, CancellationToken cancellationToken = default);
    Task<bool> TryCompleteAsync(int id, bool success, DateTime completedAt, CancellationToken cancellationToken = default);
    Task<bool> TryCompletePersistentAsync(
        int id,
        int completed,
        int failed,
        string? runtimeMessage,
        DateTime completedAtUtc,
        CancellationToken cancellationToken = default) => Task.FromResult(false);
    Task<bool> TryRequeueAsync(int id, CancellationToken cancellationToken = default);
    Task<bool> TryDeferAsync(
        int id,
        DateTime nextEligibleAtUtc,
        string? runtimeMessage,
        DateTime heartbeatAtUtc,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
    Task<bool> TryActivateInitializedAsync(int id, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
    Task<bool> TryBeginEditableUpdateAsync(
        int id,
        int total,
        string? config,
        string? name,
        CancellationToken cancellationToken = default) => Task.FromResult(false);
    Task<bool> TryFinishEditableUpdateAsync(int id, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
    Task<bool> TryRollbackEditableUpdateAsync(
        int id,
        int total,
        string? config,
        string? name,
        string? runtimeMessage,
        DateTime heartbeatAtUtc,
        CancellationToken cancellationToken = default) => Task.FromResult(false);
    Task<bool> TryFailTransitionAsync(
        int id,
        string expectedStatus,
        string? runtimeMessage,
        DateTime failedAtUtc,
        CancellationToken cancellationToken = default) => Task.FromResult(false);
    Task UpdateProgressColumnsAsync(int id, int completed, int failed, CancellationToken cancellationToken = default);
    Task UpdateRuntimeStateColumnsAsync(
        int id,
        string? phase,
        string? message,
        DateTime? heartbeatAtUtc,
        bool requiresAttention,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task UpdateConfigColumnAsync(int id, string? config, CancellationToken cancellationToken = default);
    Task UpdateDraftColumnsAsync(int id, int total, string? config, CancellationToken cancellationToken = default);
    Task<bool> TryUpdateEditableDraftAsync(int id, int total, string? config, CancellationToken cancellationToken = default);
    Task<bool> TryUpdateEditableDraftAsync(int id, int total, string? config, string? name, CancellationToken cancellationToken = default);
    Task<IEnumerable<BatchTask>> GetByStatusAsync(string status);
    async Task<bool> IsRunningAsync(int id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return (await GetFreshByIdAsync(id))?.Status == "running";
    }
    async Task<IReadOnlyList<BatchTask>> GetEligibleBatchTasksAsync(DateTime eligibleAtUtc, CancellationToken cancellationToken) =>
        (await GetByStatusAsync("pending"))
            .Where(t => string.Equals(t.ExecutionKind, "batch", StringComparison.OrdinalIgnoreCase)
                && (t.NextEligibleAtUtc == null || t.NextEligibleAtUtc <= eligibleAtUtc))
            .OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToList();
    async Task<BatchTask?> FindActiveTaskAsync(string taskType, CancellationToken cancellationToken) =>
        (await GetActiveTasksAsync(cancellationToken))
            .Where(t => string.Equals(t.TaskType, taskType, StringComparison.OrdinalIgnoreCase)
                && t.Status is "running" or "pending" or "pausing" or "paused")
            .OrderBy(t => t.Status == "running" ? 0 : t.Status == "pending" ? 1 : 2)
            .ThenBy(t => t.CreatedAt).ThenBy(t => t.Id).FirstOrDefault();
    Task<IReadOnlyList<BatchTask>> GetEligiblePersistentTasksAsync(
        DateTime eligibleAtUtc,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<BatchTask>>(Array.Empty<BatchTask>());
    Task<IEnumerable<BatchTask>> GetRunningTasksAsync();
    Task<IReadOnlyList<BatchTask>> GetActiveTasksAsync(CancellationToken cancellationToken = default);
    async Task<IReadOnlyList<BatchTask>> GetActiveTaskPreviewAsync(int limit, CancellationToken cancellationToken) =>
        (await GetActiveTasksAsync(cancellationToken)).Take(limit).ToList();
    Task<IEnumerable<BatchTask>> GetRecentTasksAsync(int count = 20);
    Task<IReadOnlyList<BatchTask>> GetTaskCenterItemsAsync(int historyCount = 100, CancellationToken cancellationToken = default);
    Task<int> CountActiveTasksAsync(CancellationToken cancellationToken = default);
    Task<int> TrimHistoryTasksAsync(int keepCount, CancellationToken cancellationToken = default);
}
