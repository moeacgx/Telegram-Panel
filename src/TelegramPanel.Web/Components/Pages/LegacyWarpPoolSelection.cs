using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Proxy;
using TelegramPanel.Data.Entities;
using TelegramPanel.Web.Services;

namespace TelegramPanel.Web.Components.Pages;

/// <summary>为旧 Razor 兼容页面复用轻量 WARP 的运行态领取资格。</summary>
internal static class LegacyWarpPoolSelection
{
    public static async Task WatchAsync(IServiceScopeFactory scopes, Func<bool> locked,
        Action<IReadOnlyList<ProxyManagementService.ProxyListItem>, WgcfEnvironmentDto> apply, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                if (locked()) continue;
                // 单独的作用域避免轮询和同一 Blazor 会话中的登录、导入共用数据库上下文。
                await using var scope = scopes.CreateAsyncScope();
                IReadOnlyList<ProxyManagementService.ProxyListItem> proxies = [];
                WgcfEnvironmentDto environment;
                try
                {
                    var service = scope.ServiceProvider.GetRequiredService<ProxyManagementService>();
                    // 只需要绑定数量，避免每次刷新都读入整批账号和会话信息。
                    proxies = await service.ListWithCountsAsync(null, null, ct);
                    environment = await scope.ServiceProvider.GetRequiredService<WgcfWarpService>().ListAsync(ct);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    environment = new(false, "代理状态读取失败，正在自动重试。", []);
                }
                if (!ct.IsCancellationRequested && !locked()) apply(proxies, environment);
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public static bool CanSelectExisting(OutboundProxy proxy, WgcfEnvironmentDto? environment) =>
        proxy.IsEnabled && proxy.Kind != OutboundProxyKinds.Warp
        && (proxy.ManagedWgcfProfile == null
            || environment is { Available: true }
            && environment.Profiles.Any(profile => profile.ShareEligible
                && profile.ProxyId == proxy.Id && profile.Profile == proxy.ManagedWgcfProfile));

    public static int Count(
        IReadOnlyList<ProxyManagementService.ProxyListItem> proxies,
        WgcfEnvironmentDto? environment,
        int? globallySelectedProxyId)
    {
        if (environment is not { Available: true })
            return 0;

        var eligibleProfiles = environment.Profiles
            .Where(x => x.PoolEligible && x.ProxyId is > 0)
            .ToDictionary(x => x.Profile, x => x.ProxyId!.Value, StringComparer.Ordinal);

        return proxies.Where(item => item.AccountCount == 0).Select(item => item.Proxy).Count(proxy =>
            proxy.IsEnabled
            && proxy.Kind == OutboundProxyKinds.WireGuardWarp
            && proxy.ManagedWgcfProfile is { Length: > 0 } profile
            && eligibleProfiles.TryGetValue(profile, out var eligibleProxyId)
            && eligibleProxyId == proxy.Id
            && proxy.Id != globallySelectedProxyId
            && proxy.TestStatus == "ok"
            && !string.IsNullOrWhiteSpace(proxy.EgressIp));
    }
}
