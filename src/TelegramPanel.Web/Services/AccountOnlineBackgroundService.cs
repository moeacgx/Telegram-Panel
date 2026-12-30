using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using RpcException = TL.RpcException;

namespace TelegramPanel.Web.Services;

/// <summary>独立于频道和群组同步，按 Telegram 下发的周期续报账号在线状态。</summary>
internal sealed class AccountOnlineBackgroundService(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    ITelegramClientPool clientPool,
    ILogger<AccountOnlineBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _connections = new(4, 4);
    private readonly SemaphoreSlim _renewals = new(8, 8);

    private bool IsResident => AccountOnlineMode.Read(configuration) == AccountOnlineMode.Resident;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 每个账号只保留一次在途请求或它返回的下次上报时间，慢代理不会阻塞整轮续报。
        var reports = new Dictionary<int, Task<DateTime>>();
        using var timer = new PeriodicTimer(ScanInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    if (!IsResident && reports.Count == 0)
                        continue;

                    var active = IsResident ? await GetActiveIdsAsync(stoppingToken) : new HashSet<int>();
                    foreach (var id in reports.Keys)
                    {
                        if (!active.Contains(id) && reports[id].IsCompleted)
                            reports.Remove(id);
                    }

                    var now = DateTime.UtcNow;
                    foreach (var id in active)
                    {
                        if (reports.TryGetValue(id, out var report) && (!report.IsCompleted || await report > now))
                            continue;

                        reports[id] = ReportAsync(id, stoppingToken);
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "读取常驻在线账号失败");
                }
            }
        }
        finally
        {
            await Task.WhenAll(reports.Values);
        }
    }

    private static IQueryable<Account> ActiveAccounts(IServiceProvider services) =>
        services.GetRequiredService<AppDbContext>().Accounts.AsNoTracking()
            .Where(a => a.IsActive && (a.Category == null || !a.Category.ExcludeFromOperations));

    private async Task<HashSet<int>> GetActiveIdsAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var ids = await ActiveAccounts(scope.ServiceProvider).Select(a => a.Id).ToListAsync(cancellationToken);
        return ids.ToHashSet();
    }

    private async Task<DateTime> ReportAsync(int accountId, CancellationToken cancellationToken)
    {
        var gate = clientPool.GetClient(accountId) is { User: not null, Disconnected: false }
            ? _renewals : _connections;
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!IsResident)
                return DateTime.MinValue;

            // 排队期间账号可能被停用、重新登录或移入排除分类，执行时再取当前会话。
            using var scope = scopeFactory.CreateScope();
            var account = await ActiveAccounts(scope.ServiceProvider)
                .SingleOrDefaultAsync(a => a.Id == accountId, cancellationToken);
            if (account == null || string.IsNullOrWhiteSpace(account.SessionPath)
                || DataSyncService.HasUnusableSession(account)
                || account.TelegramStatusSummary?.Contains("账号被封禁", StringComparison.Ordinal) == true)
                return DateTime.UtcNow.Add(RetryDelay);

            var tools = scope.ServiceProvider.GetRequiredService<AccountTelegramToolsService>();
            var interval = await tools.ReportOnlineAsync(account, cancellationToken);
            if (interval > TimeSpan.Zero)
                logger.LogDebug("账号 {AccountId} 常驻在线上报成功，下次上报间隔 {Interval}", accountId, interval);
            return DateTime.UtcNow.Add(interval);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var error = ex.GetBaseException();
            var delay = RetryDelay;
            if (error is RpcException { X: > 0 } rpc && rpc.Message.Contains("FLOOD_WAIT", StringComparison.Ordinal))
                delay = TimeSpan.FromSeconds(Math.Max(RetryDelay.TotalSeconds, rpc.X));
            else if (error is RpcException { Code: 401 } || error is InvalidOperationException)
                delay = TimeSpan.FromMinutes(5);

            var reason = error is RpcException rpcError
                ? rpcError.Message
                : AccountTelegramToolsService.MapTelegramException(ex).summary;
            logger.LogWarning("账号 {AccountId} 常驻在线上报失败，{Delay} 后重试，原因 {Reason}",
                accountId, delay, reason);
            return DateTime.UtcNow.Add(delay);
        }
        finally
        {
            gate.Release();
        }
    }
}
