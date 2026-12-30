using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Proxy;

namespace TelegramPanel.Web.Services;

/// <summary>
/// 普通代理轻量巡检和内置 WARP 出口验证独立调度，避免一类慢探针拖延另一类。
/// </summary>
public sealed class ProxyEgressMaintenanceBackgroundService : BackgroundService
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(10);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly WgcfWarpService _warp;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ProxyEgressMaintenanceBackgroundService> _logger;

    public ProxyEgressMaintenanceBackgroundService(
        IServiceScopeFactory scopeFactory,
        WgcfWarpService warp,
        IConfiguration configuration,
        ILogger<ProxyEgressMaintenanceBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _warp = warp;
        _configuration = configuration;
        _logger = logger;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(
            RunAsync(RefreshNonWarpAsync, stoppingToken),
            RunAsync(ct => _warp.MaintainEgressAsync(ct), stoppingToken,
                ct => _warp.MaintainEgressAsync(ct, failedOnly: true)));

    private async Task RunAsync(Func<CancellationToken, Task> sweep, CancellationToken stoppingToken,
        Func<CancellationToken, Task>? retry = null)
    {
        var options = ProxyEgressMaintenanceOptions.From(_configuration);
        var nextSweep = DateTime.UtcNow.AddSeconds(options.InitialDelaySeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!options.Enabled && retry == null) return;
            // 两次全量巡检之间只复查失败档案。同一轮调度串行等待，避免两个循环同时重启同一出口。
            var delay = nextSweep - DateTime.UtcNow;
            var retryOnly = retry != null && (!options.Enabled || delay > RetryInterval);
            if (retryOnly) delay = RetryInterval;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, stoppingToken);

            options = ProxyEgressMaintenanceOptions.From(_configuration);
            if (!options.Enabled && !retryOnly) continue;
            try
            {
                if (retryOnly) await retry!(stoppingToken);
                else await sweep(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Proxy egress maintenance sweep failed");
            }

            if (!retryOnly) nextSweep = DateTime.UtcNow.AddMinutes(options.IntervalMinutes);
        }
    }

    private async Task RefreshNonWarpAsync(CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ProxyManagementService>();
        var result = await service.RefreshAllNonWarpProxyEgressAsync(ct);
        if (result.Failed > 0)
        {
            _logger.LogWarning(
                "Proxy egress maintenance completed with {Failed}/{Checked} failures",
                result.Failed,
                result.Checked);
        }
        else if (result.Checked > 0)
        {
            _logger.LogInformation(
                "Proxy egress maintenance refreshed {Succeeded}/{Checked} proxies",
                result.Succeeded,
                result.Checked);
        }
    }
}
