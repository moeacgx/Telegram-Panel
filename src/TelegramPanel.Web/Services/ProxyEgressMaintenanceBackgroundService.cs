using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Proxy;

namespace TelegramPanel.Web.Services;

/// <summary>
/// 普通代理轻量巡检和内置 WARP 出口验证独立调度，避免一类慢探针拖延另一类。
/// </summary>
public sealed class ProxyEgressMaintenanceBackgroundService : BackgroundService
{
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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = ProxyEgressMaintenanceOptions.From(_configuration);
        if (!options.Enabled)
        {
            _logger.LogInformation("Proxy egress maintenance is disabled");
            return;
        }

        if (options.InitialDelaySeconds > 0)
            await Task.Delay(TimeSpan.FromSeconds(options.InitialDelaySeconds), stoppingToken);

        await Task.WhenAll(
            RunAsync(RefreshNonWarpAsync, stoppingToken),
            RunAsync(_warp.MaintainEgressAsync, stoppingToken));
    }

    private async Task RunAsync(Func<CancellationToken, Task> sweep, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var options = ProxyEgressMaintenanceOptions.From(_configuration);
            if (!options.Enabled)
                return;

            try
            {
                await sweep(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Proxy egress maintenance sweep failed");
            }

            await Task.Delay(TimeSpan.FromMinutes(options.IntervalMinutes), stoppingToken);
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
