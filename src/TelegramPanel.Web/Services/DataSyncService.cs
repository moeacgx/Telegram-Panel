using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TelegramPanel.Core.BatchTasks;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Web.Services;

/// <summary>
/// 数据同步服务（页面层复用：Home/Settings/Channels）
/// </summary>
public class DataSyncService
{
    private static readonly SemaphoreSlim SyncGate = new(1, 1);
    private static readonly SemaphoreSlim SyncTaskCreationGate = new(1, 1);
    private static readonly JsonSerializerOptions SyncTaskConfigJsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly AccountManagementService _accountManagement;
    private readonly IChannelService _channelService;
    private readonly IGroupService _groupService;
    private readonly AccountTelegramToolsService _telegramTools;
    private readonly BatchTaskManagementService _taskManagement;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly BatchTaskExecutionControlService _executionControl;
    private readonly BatchTaskStartupRecoveryService _startupRecovery;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<DataSyncService> _logger;

    public DataSyncService(
        AccountManagementService accountManagement,
        IChannelService channelService,
        IGroupService groupService,
        AccountTelegramToolsService telegramTools,
        BatchTaskManagementService taskManagement,
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<DataSyncService> logger,
        BatchTaskExecutionControlService executionControl,
        BatchTaskStartupRecoveryService startupRecovery,
        IHostApplicationLifetime lifetime)
    {
        _accountManagement = accountManagement;
        _channelService = channelService;
        _groupService = groupService;
        _telegramTools = telegramTools;
        _taskManagement = taskManagement;
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _logger = logger;
        _executionControl = executionControl;
        _startupRecovery = startupRecovery;
        _lifetime = lifetime;
    }

    public async Task<TrackedSyncResult> RunAllActiveAccountsTrackedAsync(string trigger, CancellationToken cancellationToken)
    {
        var (taskId, execution) = await TryClaimSyncAsync(trigger, manual: false, cancellationToken);
        if (execution == null)
            throw new InvalidOperationException($"账号数据同步已在运行，请到任务中心查看当前进度 #{taskId}");
        return await RunClaimedSyncAsync(execution, trigger);
    }

    public async Task<int> StartAllActiveAccountsTrackedInBackgroundAsync(string trigger, CancellationToken cancellationToken = default)
    {
        var (taskId, execution) = await TryClaimSyncAsync(trigger, manual: true, cancellationToken);
        if (execution == null) return taskId;

        var executionToken = execution.CancellationToken;
        _ = Task.Run(async () =>
        {
            try
            {
                await RunClaimedSyncAsync(execution, trigger);
            }
            catch (OperationCanceledException) when (executionToken.IsCancellationRequested)
            {
                _logger.LogInformation("账号同步任务 {TaskId} 已暂停、取消或随宿主停止", taskId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "账号同步任务 {TaskId} 执行失败", taskId);
            }
        });
        return taskId;
    }

    internal async Task<(int TaskId, BatchTaskExecutionLease? Execution)> TryClaimSyncAsync(
        string trigger, bool manual, CancellationToken cancellationToken)
    {
        // 先恢复上次停机的任务，防止启动初期新领取的同步被重新排队。
        await _startupRecovery.EnsureRecoveredAsync(cancellationToken);
        await SyncTaskCreationGate.WaitAsync(cancellationToken);
        try
        {
            var task = await _taskManagement.FindActiveTaskAsync(BatchTaskTypes.AccountAutoSync, cancellationToken);
            if (task != null && (!manual || task.Status != "pending")) return (task.Id, null);
            task ??= await CreateTrackedTaskAsync(trigger, cancellationToken);
            // 后台轮询也可能已经看到了 pending 记录，只有成功领取的一方可以执行和收尾。
            var stoppingToken = manual ? _lifetime.ApplicationStopping : cancellationToken;
            var execution = await _executionControl.TryStartExecutionAsync(task.Id, stoppingToken);
            return (task.Id, execution);
        }
        finally
        {
            SyncTaskCreationGate.Release();
        }
    }

    private async Task<TrackedSyncResult> RunClaimedSyncAsync(BatchTaskExecutionLease execution, string trigger)
    {
        using var context = _executionControl.EnterExecutionContext(execution);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var sync = scope.ServiceProvider.GetRequiredService<DataSyncService>();
            return await sync.ExecuteTrackedSyncAsync(execution.TaskId, trigger, execution.CancellationToken);
        }
        finally
        {
            await _executionControl.CompleteExecutionAsync(execution);
        }
    }

    private async Task<BatchTask> CreateTrackedTaskAsync(string trigger, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (accounts, skippedAccounts) = SplitSyncEligibleAccounts(await GetDistinctActiveAccountsAsync());

        return await _taskManagement.CreateTaskAsync(new BatchTask
        {
            TaskType = BatchTaskTypes.AccountAutoSync,
            Total = accounts.Count,
            Config = BuildSyncTaskConfig(
                trigger: trigger,
                totalAccounts: accounts.Count,
                processedAccounts: 0,
                failedAccounts: 0,
                totalChannelsSynced: 0,
                totalGroupsSynced: 0,
                failures: Array.Empty<SyncFailureItem>(),
                skippedAccounts: skippedAccounts.Select(ToSkippedItem).ToList(),
                error: null)
        });
    }

    public async Task<TrackedSyncResult> ExecuteTrackedSyncAsync(int taskId, string trigger, CancellationToken cancellationToken)
    {
        var gateEntered = false;
        var skippedBeforeSync = new List<SyncSkippedItem>();

        try
        {
            gateEntered = await SyncGate.WaitAsync(0, cancellationToken);
            if (!gateEntered)
                throw new InvalidOperationException("账号数据同步已在运行，请到任务中心查看当前进度");

            var (accounts, skippedAccounts) = SplitSyncEligibleAccounts(await GetDistinctActiveAccountsAsync());
            skippedBeforeSync.AddRange(skippedAccounts.Select(ToSkippedItem));
            await _taskManagement.UpdateTaskDraftAsync(
                taskId,
                accounts.Count,
                BuildSyncTaskConfig(
                    trigger: trigger,
                    totalAccounts: accounts.Count,
                    processedAccounts: 0,
                    failedAccounts: 0,
                    totalChannelsSynced: 0,
                    totalGroupsSynced: 0,
                    failures: Array.Empty<SyncFailureItem>(),
                    skippedAccounts: skippedBeforeSync,
                    error: null));

            var summary = await SyncAccountsAsync(
                accounts,
                cancellationToken,
                progressCallback: progress => _taskManagement.UpdateTaskProgressAsync(taskId, progress.ProcessedAccounts, progress.FailedAccounts));

            // 预筛掉的账号不会进入同步循环，收尾时需要一并保留其跳过原因。
            summary.SkippedAccounts.AddRange(skippedBeforeSync.Select(item => (item.AccountId, item.Phone, item.Reason)));
            await _taskManagement.UpdateTaskProgressAsync(taskId, summary.ProcessedAccounts, summary.FailedAccountsCount);
            await _taskManagement.UpdateTaskConfigAsync(
                taskId,
                BuildSyncTaskConfig(
                    trigger: trigger,
                    totalAccounts: summary.TotalAccounts,
                    processedAccounts: summary.ProcessedAccounts,
                    failedAccounts: summary.FailedAccountsCount,
                    totalChannelsSynced: summary.TotalChannelsSynced,
                    totalGroupsSynced: summary.TotalGroupsSynced,
                    failures: summary.AccountFailures.Select(ToFailureItem).ToList(),
                    skippedAccounts: summary.SkippedAccounts.Select(ToSkippedItem).ToList(),
                    error: null));
            await _taskManagement.CompleteTaskAsync(taskId, success: true);

            return new TrackedSyncResult(taskId, summary);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 宿主停机时保留 running 状态，交给 BatchTaskBackgroundService 下次启动恢复为 pending。
            // 否则容器重启会把正常中断的账号同步任务误标为失败。
            throw;
        }
        catch (Exception ex)
        {
            var snapshot = await _taskManagement.GetTaskAsync(taskId);
            await _taskManagement.UpdateTaskConfigAsync(
                taskId,
                BuildSyncTaskConfig(
                    trigger: trigger,
                    totalAccounts: snapshot?.Total ?? 0,
                    processedAccounts: snapshot?.Completed ?? 0,
                    failedAccounts: snapshot?.Failed ?? 0,
                    totalChannelsSynced: 0,
                    totalGroupsSynced: 0,
                    failures: Array.Empty<SyncFailureItem>(),
                    skippedAccounts: skippedBeforeSync,
                    error: ex.Message));
            await _taskManagement.CompleteTaskAsync(taskId, success: false);
            throw;
        }
        finally
        {
            if (gateEntered)
                SyncGate.Release();
        }
    }

    private async Task<List<Account>> GetDistinctActiveAccountsAsync()
    {
        return (await _accountManagement.GetActiveAccountsAsync())
            .GroupBy(x => x.Id)
            .Select(x => x.First())
            .ToList();
    }

    private static (List<Account> Eligible, List<Account> Skipped) SplitSyncEligibleAccounts(IEnumerable<Account> accounts)
    {
        var eligible = new List<Account>();
        var skipped = new List<Account>();

        foreach (var account in accounts.Where(x => x != null)
                     .GroupBy(x => x.Id)
                     .Select(x => x.First()))
        {
            if (HasUnusableSession(account))
                skipped.Add(account);
            else
                eligible.Add(account);
        }

        return (eligible, skipped);
    }

    internal static bool HasUnusableSession(Account account)
    {
        // 超时详情会列举“可能是 Session 失效”，资料详情还可能含用户自定义昵称。
        // 有检测摘要时只按摘要判断，避免把提示文字当成登录失败而停止后续同步。
        var summary = account.TelegramStatusSummary?.Trim();
        if (summary is ConfirmedAccountStatus.Banned or ConfirmedAccountStatus.Deleted or "未恢复登录")
            return true;
        if (summary?.StartsWith("连接失败", StringComparison.Ordinal) == true
            || summary?.StartsWith("请求超时", StringComparison.Ordinal) == true
            || summary?.StartsWith("刷新失败", StringComparison.Ordinal) == true)
            return false;

        var statusText = string.IsNullOrEmpty(summary) ? account.TelegramStatusDetails ?? string.Empty : summary;
        if (statusText.Length == 0)
            return false;

        var compact = statusText
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("　", string.Empty, StringComparison.Ordinal);

        return statusText.Contains("AUTH_KEY_UNREGISTERED", StringComparison.OrdinalIgnoreCase)
               || statusText.Contains("SESSION_REVOKED", StringComparison.OrdinalIgnoreCase)
               || statusText.Contains("AUTH_KEY_DUPLICATED", StringComparison.OrdinalIgnoreCase)
               || statusText.Contains("Can't read session block", StringComparison.OrdinalIgnoreCase)
               || compact.Contains("Session失效", StringComparison.OrdinalIgnoreCase)
               || compact.Contains("session已失效", StringComparison.OrdinalIgnoreCase)
               || compact.Contains("Session已被撤销", StringComparison.OrdinalIgnoreCase)
               || compact.Contains("Session无法读取", StringComparison.OrdinalIgnoreCase)
               || compact.Contains("Session冲突", StringComparison.OrdinalIgnoreCase)
               || compact.Contains("账号未登录", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<SyncSummary> SyncAllActiveAccountsAsync(
        CancellationToken cancellationToken,
        Func<SyncProgress, Task>? progressCallback = null)
    {
        var accounts = await _accountManagement.GetActiveAccountsAsync();
        return await SyncAccountsAsync(accounts, cancellationToken, progressCallback);
    }

    public async Task<SyncSummary> SyncAccountAsync(
        int accountId,
        CancellationToken cancellationToken,
        Func<SyncProgress, Task>? progressCallback = null)
    {
        var account = await _accountManagement.GetForOperationAsync(accountId, cancellationToken)
            ?? throw new InvalidOperationException($"账号不存在：{accountId}");

        return await SyncAccountsAsync(new[] { account }, cancellationToken, progressCallback);
    }

    public async Task<SyncSummary> SyncAccountsAsync(
        IEnumerable<Account> accounts,
        CancellationToken cancellationToken,
        Func<SyncProgress, Task>? progressCallback = null)
    {
        var summary = new SyncSummary();

        var accountList = accounts
            .Where(x => x != null)
            .GroupBy(x => x.Id)
            .Select(x => x.First())
            .ToList();

        summary.TotalAccounts = accountList.Count;

        var delayMs = _configuration.GetValue("Telegram:DefaultDelayMs", 2000);
        if (delayMs < 0) delayMs = 0;
        if (delayMs > 60000) delayMs = 60000;

        for (var index = 0; index < accountList.Count; index++)
        {
            var account = accountList[index];
            var accountFailed = false;
            cancellationToken.ThrowIfCancellationRequested();

            if (HasUnusableSession(account))
            {
                summary.SkippedAccounts.Add((account.Id, account.Phone, account.TelegramStatusSummary ?? "Session 不可用"));
                summary.ProcessedAccounts++;
                if (progressCallback != null)
                {
                    await progressCallback(new SyncProgress(
                        TotalAccounts: summary.TotalAccounts,
                        ProcessedAccounts: summary.ProcessedAccounts,
                        FailedAccounts: summary.FailedAccountsCount));
                }

                _logger.LogInformation(
                    "Skipping account data sync because session is not recoverable: {AccountId} {Phone} {Reason}",
                    account.Id,
                    account.Phone,
                    account.TelegramStatusSummary);
                continue;
            }

            _logger.LogInformation(
                "Syncing account {Index}/{Total}: {AccountId} {Phone}",
                index + 1,
                accountList.Count,
                account.Id,
                account.Phone);

            try
            {
                var (channelInfos, groupInfos) = await ReadVisibleChatsAsync(account.Id, cancellationToken);
                // 将跟踪实体限制在单个账号内，后续账号保存时无需重新扫描前面所有关系。
                await using (var scope = _scopeFactory.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    await ChatSyncPersistence.SaveAsync(db, account.Id, channelInfos, groupInfos, cancellationToken);
                }
                summary.TotalChannelsSynced += channelInfos.Count;
                summary.TotalGroupsSynced += groupInfos.Count;

                if (!account.EstimatedRegistrationAt.HasValue && !account.EstimatedRegistrationCheckedAtUtc.HasValue)
                    await _telegramTools.EnsureEstimatedRegistrationAsync(account.Id, cancellationToken);

                await MarkAccountSyncSucceededAsync(account);
            }
            catch (Exception ex) when (ex.GetBaseException() is TL.RpcException flood && TelegramRpcErrorTranslator.IsFloodWait(flood))
            {
                cancellationToken.ThrowIfCancellationRequested();
                accountFailed = true;
                var message = TelegramRpcErrorTranslator.FloodWaitMessage("同步频道和群组", flood);
                summary.AccountFailures.Add((account.Id, account.Phone, message));
                _logger.LogWarning("账号 {AccountId} {Reason}", account.Id, message);
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    throw;

                accountFailed = true;
                _logger.LogDebug(ex, "Account sync failed (debug details): {AccountId}", account.Id);
                summary.AccountFailures.Add((account.Id, account.Phone, ex.Message));

                // 单个 Telegram 请求被取消通常只是本次网络/代理请求中断，不能据此把账号标记为失效。
                // 只有整个同步任务的取消令牌已触发时，才由上层任务执行器负责中断和恢复。
                if (IsTransientRequestCancellation(ex, cancellationToken))
                {
                    _logger.LogWarning(
                        ex,
                        "Account sync request was canceled transiently; preserving Telegram status: {AccountId} {Phone}",
                        account.Id,
                        account.Phone);
                }
                else
                {
                    // 其他同步失败仍更新账号的 Telegram 状态
                    try
                    {
                        var (statusSummary, statusDetails) = AccountTelegramToolsService.MapTelegramException(ex);
                        _logger.LogWarning("Account sync failed: {Phone} {Summary}", account.Phone, statusSummary);

                        // FLOOD_WAIT 之类属于“限流/临时状态”，不代表账号异常：避免把正常账号标红。
                        // 同理：某些群组接口不支持也不应影响账号状态。
                        var shouldPersistStatus = true;
                        if (statusSummary.Contains("FLOOD_WAIT", StringComparison.OrdinalIgnoreCase)
                            || statusSummary.Contains("CHANNEL_MONOFORUM_UNSUPPORTED", StringComparison.OrdinalIgnoreCase))
                        {
                            shouldPersistStatus = false;
                        }

                        var updatedByProbe = false;
                        if (string.Equals(statusSummary, "连接失败", StringComparison.OrdinalIgnoreCase))
                        {
                            // 同步操作里遇到的“连接失败”有可能是误判：这里做一次轻量探测（等同于“刷新账号状态”不勾深度探测），避免把存活账号标成掉线。
                            try
                            {
                                var probe = await _telegramTools.RefreshAccountStatusAsync(account.Id, probeCreateChannel: false, cancellationToken: cancellationToken);
                                if (!string.Equals(probe.Summary, "连接失败", StringComparison.OrdinalIgnoreCase)
                                    && !string.Equals(probe.Summary, "已取消", StringComparison.OrdinalIgnoreCase))
                                {
                                    // RefreshAccountStatusAsync 内部已持久化账号状态，这里避免覆盖回“连接失败”。
                                    updatedByProbe = true;
                                }
                            }
                            catch (Exception probeEx)
                            {
                                _logger.LogWarning(probeEx, "Account sync fallback status probe failed: {AccountId}", account.Id);
                            }
                        }

                        if (!updatedByProbe && shouldPersistStatus)
                        {
                            account.TelegramStatusOk = false;
                            account.TelegramStatusSummary = statusSummary;
                            account.TelegramStatusDetails = statusDetails;
                            account.TelegramStatusCheckedAtUtc = DateTime.UtcNow;
                            await _accountManagement.UpdateAccountAsync(account);
                        }
                    }
                    catch (Exception statusEx)
                    {
                        _logger.LogWarning(statusEx, "Failed to update Telegram status for account {AccountId}", account.Id);
                    }
                }
            }
            finally
            {
                summary.ProcessedAccounts++;
                if (!accountFailed)
                    summary.SucceededAccounts++;

                if (progressCallback != null)
                {
                    await progressCallback(new SyncProgress(
                        TotalAccounts: summary.TotalAccounts,
                        ProcessedAccounts: summary.ProcessedAccounts,
                        FailedAccounts: summary.FailedAccountsCount));
                }
            }

            // 降速：同步多个账号时插入延迟，降低触发 FLOOD_WAIT 的概率
            if (delayMs > 0 && index < accountList.Count - 1)
            {
                var jitter = Random.Shared.Next(0, Math.Min(500, delayMs + 1));
                await Task.Delay(delayMs + jitter, cancellationToken);
            }
        }

        return summary;
    }

    private async Task<(List<ChannelInfo> Channels, List<GroupInfo> Groups)> ReadVisibleChatsAsync(
        int accountId, CancellationToken cancellationToken)
    {
        if (_channelService is ChannelService channels && _groupService is GroupService groups)
            return await channels.GetVisibleChatsAsync(accountId, groups, cancellationToken);

        // 兼容自行实现频道或群组接口的宿主。
        return (await _channelService.GetVisibleChannelsAsync(accountId, cancellationToken),
            await _groupService.GetVisibleGroupsAsync(accountId, cancellationToken));
    }

    private static SyncFailureItem ToFailureItem((int AccountId, string Phone, string Error) failure)
    {
        return new SyncFailureItem(failure.AccountId, failure.Phone, failure.Error);
    }

    private static SyncSkippedItem ToSkippedItem((int AccountId, string Phone, string Reason) skipped)
    {
        return new SyncSkippedItem(skipped.AccountId, skipped.Phone, skipped.Reason);
    }

    private static SyncSkippedItem ToSkippedItem(Account account)
    {
        return new SyncSkippedItem(account.Id, account.Phone, account.TelegramStatusSummary ?? "Session 不可用");
    }

    internal static bool IsTransientRequestCancellation(Exception exception, CancellationToken syncCancellationToken)
    {
        return !syncCancellationToken.IsCancellationRequested
               && exception is OperationCanceledException;
    }

    internal static string BuildSyncTaskConfig(
        string trigger,
        int totalAccounts,
        int processedAccounts,
        int failedAccounts,
        int totalChannelsSynced,
        int totalGroupsSynced,
        IReadOnlyCollection<SyncFailureItem> failures,
        IReadOnlyCollection<SyncSkippedItem> skippedAccounts,
        string? error)
    {
        var payload = new
        {
            trigger = string.IsNullOrWhiteSpace(trigger) ? "manual" : trigger.Trim(),
            scope = "all_active_accounts",
            includes = new[]
            {
                "visible_channels_sync",
                "visible_groups_sync",
                "lightweight_telegram_status_refresh_on_sync_error",
                "successful_sync_clears_transient_telegram_status"
            },
            excludes = new[]
            {
                "deep_telegram_status_probe",
                "verification_code_collection"
            },
            progress = new
            {
                totalAccounts,
                processedAccounts,
                failedAccounts
            },
            result = new
            {
                totalChannelsSynced,
                totalGroupsSynced
            },
            failures = failures.Take(50).ToList(),
            skippedAccountCount = skippedAccounts.Count,
            skippedAccounts = skippedAccounts.Take(100).ToList(),
            error
        };

        return JsonSerializer.Serialize(payload, SyncTaskConfigJsonOptions);
    }

    private async Task MarkAccountSyncSucceededAsync(Account account)
    {
        if (ShouldMarkTelegramStatusOkAfterSuccessfulSync(account))
        {
            var now = DateTime.UtcNow;
            account.LastSyncAt = now;
            account.TelegramStatusOk = true;
            account.TelegramStatusSummary = "正常";
            account.TelegramStatusDetails = "后台自动同步成功：频道/群组同步已完成，账号可连接 Telegram；未执行深度探测。";
            account.TelegramStatusCheckedAtUtc = now;
            await _accountManagement.UpdateAccountAsync(account);
            return;
        }

        await _accountManagement.UpdateLastSyncTimeAsync(account.Id);
    }

    private static bool ShouldMarkTelegramStatusOkAfterSuccessfulSync(Account account)
    {
        var summary = (account.TelegramStatusSummary ?? string.Empty).Trim();
        if (summary.Length == 0)
            return true;

        if (string.Equals(summary, "正常", StringComparison.OrdinalIgnoreCase))
            return true;

        return summary.Contains("连接失败", StringComparison.OrdinalIgnoreCase)
               || summary.Contains("请求超时", StringComparison.OrdinalIgnoreCase)
               || summary.Contains("刷新失败", StringComparison.OrdinalIgnoreCase);
    }

    internal sealed record SyncFailureItem(
        [property: JsonPropertyName("accountId")] int AccountId,
        [property: JsonPropertyName("phone")] string Phone,
        [property: JsonPropertyName("error")] string Error);
    internal sealed record SyncSkippedItem(int AccountId, string Phone, string Reason);

    public sealed class SyncSummary
    {
        public int TotalAccounts { get; set; }
        public int ProcessedAccounts { get; set; }
        public int SucceededAccounts { get; set; }
        public int FailedAccountsCount => AccountFailures.Count;
        public int TotalChannelsSynced { get; set; }
        public int TotalGroupsSynced { get; set; }
        public List<(int AccountId, string Phone, string Error)> AccountFailures { get; } = new();
        public List<(int AccountId, string Phone, string Reason)> SkippedAccounts { get; } = new();
    }

    public readonly record struct SyncProgress(int TotalAccounts, int ProcessedAccounts, int FailedAccounts);

    public readonly record struct TrackedSyncResult(int TaskId, SyncSummary Summary);
}
