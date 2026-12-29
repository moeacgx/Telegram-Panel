using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.Services;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TelegramPanel.Modules;
using TelegramPanel.Web.Modules;

namespace TelegramPanel.Web.Services;

/// <summary>
/// Cron 计划任务后台调度器。
/// </summary>
public sealed class ScheduledTaskBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ScheduledTaskBackgroundService> _logger;

    public ScheduledTaskBackgroundService(
        IServiceScopeFactory scopeFactory,
        ILogger<ScheduledTaskBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "计划任务调度循环执行失败");
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    private async Task ProcessOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var scheduledTaskService = scope.ServiceProvider.GetRequiredService<ScheduledTaskService>();
        var batchTaskManagement = scope.ServiceProvider.GetRequiredService<BatchTaskManagementService>();
        var contributions = scope.ServiceProvider.GetRequiredService<ModuleContributionRegistry>();

        var nowUtc = DateTime.UtcNow;
        var validTypes = contributions.TaskTypeToDefinition
            .Where(pair => pair.Value.Module.BuiltIn && string.Equals(pair.Value.Definition.ExecutionKind,
                ModuleTaskExecutionKinds.Batch, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Key).ToArray();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pending = await GetDispatchCandidatesAsync(db, validTypes, nowUtc, cancellationToken);
        foreach (var scheduledTask in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!contributions.TaskTypeToDefinition.TryGetValue(scheduledTask.TaskType, out var registered)
                || !registered.Module.BuiltIn
                || !string.Equals(
                    registered.Definition.ExecutionKind,
                    ModuleTaskExecutionKinds.Batch,
                    StringComparison.OrdinalIgnoreCase))
            {
                await scheduledTaskService.PauseAsync(scheduledTask.Id, cancellationToken);
                _logger.LogWarning(
                    "Paused schedule without a built-in batch owner: schedule={ScheduledTaskId}, taskType={TaskType}",
                    scheduledTask.Id,
                    scheduledTask.TaskType);
                continue;
            }

            var nextRunAtUtc = scheduledTask.NextRunAtUtc;
            if (!nextRunAtUtc.HasValue)
            {
                await scheduledTaskService.AdvanceNextRunAsync(scheduledTask.Id, nowUtc, cancellationToken);
                continue;
            }

            if (nextRunAtUtc.Value > nowUtc)
                continue;

            if (scheduledTask.LastBatchTaskId.HasValue)
            {
                var status = await db.BatchTasks.Where(t => t.Id == scheduledTask.LastBatchTaskId.Value)
                    .Select(t => t.Status).FirstOrDefaultAsync(cancellationToken);
                if (status is "pending" or "running" or "pausing" or "paused")
                {
                    _logger.LogInformation(
                        "计划任务 {ScheduledTaskName}（{ScheduledTaskId}）上次执行尚未结束，本轮跳过",
                        scheduledTask.Name,
                        scheduledTask.Id);
                    await scheduledTaskService.AdvanceNextRunAsync(scheduledTask.Id, nowUtc, cancellationToken);
                    continue;
                }
            }

            var task = new BatchTask
            {
                Name = NormalizeBatchTaskName(scheduledTask.Name),
                TaskType = scheduledTask.TaskType,
                OwnerModuleId = registered.Module.Id,
                ExecutionKind = registered.Definition.ExecutionKind,
                Total = Math.Max(0, scheduledTask.Total),
                Completed = 0,
                Failed = 0,
                Config = TaskAssetScopeHelper.RemoveAssetScopeId(scheduledTask.ConfigJson)
            };

            var created = await batchTaskManagement.CreateTaskAsync(task);
            _logger.LogInformation(
                "计划任务触发：name={ScheduledTaskName}, schedule={ScheduledTaskId}, batch={BatchTaskId}, type={TaskType}",
                scheduledTask.Name,
                scheduledTask.Id,
                created.Id,
                created.TaskType);
            await scheduledTaskService.MarkTriggeredAsync(scheduledTask.Id, nowUtc, created.Id, cancellationToken);
        }
    }

    // 每五秒仅加载到期、需要初始化或失去执行器的计划，避免反复读取未来计划的配置正文。
    internal static Task<List<ScheduledTask>> GetDispatchCandidatesAsync(AppDbContext db, string[] validTypes,
        DateTime nowUtc, CancellationToken cancellationToken) =>
        db.ScheduledTasks.Where(t => t.Status == ScheduledTaskStatuses.Enabled
                && (t.NextRunAtUtc == null || t.NextRunAtUtc <= nowUtc || !validTypes.Contains(t.TaskType)))
            .OrderBy(t => t.NextRunAtUtc ?? DateTime.MaxValue).ThenBy(t => t.Id).ToListAsync(cancellationToken);

    private static string? NormalizeBatchTaskName(string? name)
    {
        var value = (name ?? string.Empty).Trim();
        return value.Length == 0 ? null : value;
    }
}
