using System.Net;
using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Proxy;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Web.Services;

public sealed partial class WgcfWarpService
{
    public async Task<ProxyConnectionOptions?> RecoverAsync(int accountId, ProxyConnectionOptions failed,
        Func<ProxyConnectionOptions, CancellationToken, Task<bool>> tryConnect,
        Action closeOldConnections, CancellationToken cancellationToken)
    {
        if (UnavailableReason != null || failed.ManagedWgcfProfile is not { } profile) return null;
        using var claim = _claims.TryClaimManagedProfile(profile);
        if (claim == null || !_entries.TryGetValue(profile, out var entry) || entry.Phase != "ready"
            || entry.Deleting || entry.StopRequested || _pendingTemporary.ContainsKey(profile)) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ProxyManagementService>();
        var probe = scope.ServiceProvider.GetRequiredService<IProxyEgressProbeService>();
        var guard = scope.ServiceProvider.GetService<IWarpProxyUsageGuard>();
        using var maintenance = guard?.TryAcquireMaintenance(failed.ProxyId);
        if (guard != null && maintenance == null) return null;

        var global = GlobalTelegramProxyConfiguration.GetSelectedProxyId(_configuration) == failed.ProxyId;
        var current = await db.OutboundProxies.AsNoTracking()
            .Where(x => x.Id == failed.ProxyId && x.IsEnabled && x.ManagedWgcfProfile == profile
                        && x.Kind == OutboundProxyKinds.WireGuardWarp)
            .Select(x => new { Proxy = x, Count = x.Accounts.Count }).SingleOrDefaultAsync(ct);
        if (current == null || !ToDto(entry, current.Proxy).Desired) return null;
        if (!await db.Accounts.AnyAsync(x => x.Id == accountId && x.IsActive && (x.ProxyId == failed.ProxyId
                || (global && x.ProxyId == null && x.UseGlobalProxy)), ct)) return null;

        var original = current.Proxy;
        var previousIp = original.EgressIp ?? failed.EgressIp;
        var exclusive = !global && current.Count == 1;
        if (!exclusive)
        {
            // 共享出口上单个账号的断线不能打断其它仍正常使用的账号。
            if (!await SharedTunnelFailedAsync(original, probe, ct)) return null;
        }

        // 实际拨号或运行中的传输失败直接触发，独占路由无需先等故障出口的 Trace 超时。
        if (!await service.TrySaveProbeAsync(original, TelegramFailure(), ct)) return null;
        if (exclusive)
        {
            var profiles = await ListAsync(ct);
            using var search = CancellationTokenSource.CreateLinkedTokenSource(ct);
            search.CancelAfter(TimeSpan.FromSeconds(15));
            foreach (var item in profiles.Profiles.Where(x => x.PoolEligible && x.ProxyId.HasValue)
                         .OrderBy(x => SameAddress(previousIp, x.EgressIp)))
            {
                if (search.IsCancellationRequested) break;
                ManagedWarpProxyLease candidate;
                try { candidate = await AcquireAsync(item.ProxyId!.Value, search.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && search.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException) { continue; }

                using (candidate)
                using (var candidateGuard = guard?.TryAcquireMaintenance(candidate.Proxy.Id))
                {
                    if (guard != null && candidateGuard == null) continue;
                    var target = candidate.Proxy;
                    var route = await VerifyAsync(target, search.Token, requireNewIp: true);
                    if (route == null) continue;
                    if (!await service.TrySwitchManagedWgcfAsync(accountId, original, target, closeOldConnections, ct))
                        return null;
                    _logger.LogInformation("账号 {AccountId} 运行中连接中断，已从轻量 WARP {OldId} 切换到 {NewId}",
                        accountId, original.Id, target.Id);
                    return route;
                }
            }
        }

        await RestartTunnelAsync(profile, ct);
        var restored = await VerifyAsync(original, ct, requireNewIp: false);
        if (restored != null)
        {
            closeOldConnections();
            _logger.LogInformation("轻量 WARP {ProxyId} 已原位重连并确认 Telegram 可达", original.Id);
        }
        return restored;

        async Task<ProxyConnectionOptions?> VerifyAsync(OutboundProxy target, CancellationToken token, bool requireNewIp)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromSeconds(7));
            try
            {
                var result = await probe.VerifyWarpRouteAsync(target, attempt.Token);
                if (!result.Success || (requireNewIp && SameAddress(previousIp, result.Ip)))
                {
                    await service.TrySaveProbeAsync(target, result, ct);
                    return null;
                }

                var route = AccountProxyResolver.BuildConnectionOptions(target, $"tg_account_{accountId}")
                    with { EgressIp = result.Ip };
                if (!await tryConnect(route, attempt.Token))
                {
                    await service.TrySaveProbeAsync(target, TelegramFailure(), ct);
                    return null;
                }
                // 目标连通后才发布可用状态，避免只通过 Trace 就短暂显示恢复成功。
                return await service.TrySaveProbeAsync(target, result, ct) ? route : null;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt.IsCancellationRequested)
            {
                // 搜索总时限耗尽时，最后一条候选可能根本没拿到完整的验证时间。
                if (!token.IsCancellationRequested)
                    await service.TrySaveProbeAsync(target, TelegramFailure(), ct);
                return null;
            }
        }
    }

    private static async Task<bool> SharedTunnelFailedAsync(OutboundProxy proxy, IProxyEgressProbeService probe,
        CancellationToken ct)
    {
        using var check = CancellationTokenSource.CreateLinkedTokenSource(ct);
        check.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            var trace = await probe.VerifyWarpRouteAsync(proxy, check.Token);
            if (trace.Success) return false;
            if (trace.WarpStatus == "off") return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && check.IsCancellationRequested) { }
        return !(await probe.ProbeProxyHealthAsync(proxy, $"telegram_panel_probe_{proxy.Id}", ct)).Success;
    }

    private static bool SameAddress(string? left, string? right) =>
        IPAddress.TryParse(left, out var a) && IPAddress.TryParse(right, out var b) && a.MapToIPv6().Equals(b.MapToIPv6());

    private static EgressProbeResult TelegramFailure() =>
        new(false, null, null, null, null, null, null, DateTime.UtcNow, "轻量 WARP 无法连接 Telegram");

    internal async Task MaintainEgressAsync(CancellationToken ct, bool failedOnly = false)
    {
        if (_entries.IsEmpty) return;

        // 新建或显式启用的出口需要完成首次验证，即使管理员关闭了存量代理巡检。
        var verifying = _entries.Values.Where(entry => entry.Phase == "verifying")
            .Select(entry => entry.Profile).ToArray();
        var enabled = ProxyEgressMaintenanceOptions.From(_configuration).Enabled;
        if (!enabled && verifying.Length == 0) return;

        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var query = db.OutboundProxies.AsNoTracking()
            .Where(x => x.IsEnabled && x.ManagedWgcfProfile != null && x.Kind == OutboundProxyKinds.WireGuardWarp);
        if (!enabled || failedOnly)
            query = query.Where(x => (enabled && x.TestStatus == "fail") || verifying.Contains(x.ManagedWgcfProfile!));
        var proxies = await query
            .OrderBy(x => x.LastTestedAtUtc)
            .Select(x => new { Proxy = x, Bound = x.Accounts.Any() })
            .ToListAsync(ct);

        // 各出口使用独立作用域。故障代理的网络超时不能逐个阻塞整个池。
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
        await Parallel.ForEachAsync(proxies, options, async (item, token) =>
        {
            try
            {
                await MaintainProxyAsync(item.Proxy, item.Bound, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                _logger.LogWarning("轻量 WARP 代理 {ProxyId} 巡检或重连未完成，下轮重试", item.Proxy.Id);
            }
        });
    }

    private async Task MaintainProxyAsync(OutboundProxy proxy, bool bound, CancellationToken ct, string? firstUseToken = null)
    {
        var profile = proxy.ManagedWgcfProfile!;
        var firstUse = _claims.OwnsManagedProfile(profile, firstUseToken);
        if (!_entries.TryGetValue(profile, out var entry) || entry.Phase is not ("ready" or "verifying")
            || entry.StopRequested || entry.Deleting)
            return;
        if (!firstUse && (_claims.IsManagedProfileClaimed(profile) || _pendingTemporary.ContainsKey(profile))) return;

        var state = ToDto(entry, proxy);
        if (!state.Desired) return;
        if (entry.Temporary && !firstUse && !bound && !state.IsGlobal && proxy.FirstBoundAtUtc == null
            && entry.Phase != "verifying") return;

        await using var scope = _scopes.CreateAsyncScope();
        var probe = scope.ServiceProvider.GetRequiredService<IProxyEgressProbeService>();
        var service = scope.ServiceProvider.GetRequiredService<ProxyManagementService>();
        var probeKey = $"telegram_panel_probe_{proxy.Id}";
        var previousIp = proxy.EgressIp;
        var result = await CheckExitAsync(state.Runtime);
        // 已有失败记录的出口本轮已是复测。健康出口仍需两次失败才发布故障。
        if (!result.Success && proxy.TestStatus != "fail")
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            state = ToDto(entry, proxy);
            if (!state.Desired || (!firstUse && _claims.IsManagedProfileClaimed(profile))) return;
            result = await CheckExitAsync(state.Runtime);
        }

        // 尚未交付的新出口直接重连。已有线路先排除 Trace 单点异常，避免打断在线账号。
        var restart = !result.Success && state.Runtime is ("listening" or "starting");
        // 旧版首次检测失败也会写入 ready。对从未绑定的闲置出口，已有失败记录再复测失败时同样原地重连。
        var newExit = !bound && !state.IsGlobal && proxy.FirstBoundAtUtc == null
            && (entry.Phase == "verifying" || proxy.TestStatus == "fail");
        if (restart && !newExit && state.Runtime == "listening" && result.WarpStatus != "off")
            restart = !(await probe.ProbeProxyHealthAsync(proxy, probeKey, ct)).Success;

        // 先探测再占用，正常出口巡检期间仍可登录、绑定和启停。已有线路重连时独占至复测结束。
        using var claim = firstUse ? null : _claims.TryClaimManagedProfile(profile);
        if ((!firstUse && claim == null) || !_entries.TryGetValue(profile, out var current) || !ReferenceEquals(entry, current))
            return;
        if (!await service.TrySaveProbeAsync(proxy, result, ct)) return;
        CompleteVerification(entry, proxy);
        if (!restart || !_supervisorReady) return;

        var guard = scope.ServiceProvider.GetService<IWarpProxyUsageGuard>();
        using var maintenance = guard?.TryAcquireMaintenance(proxy.Id);
        if (guard != null && maintenance == null) return;

        try
        {
            await RestartTunnelAsync(profile, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (InvalidOperationException or IOException or OperationCanceledException))
        {
            _logger.LogWarning("轻量 WARP 代理 {ProxyId} 重连尚未就绪，将继续复检", proxy.Id);
            return;
        }
        if (newExit && !firstUse)
        {
            // 尚未交付的空闲出口在复测期间允许用户停止。复用手动检测的档案和版本校验，丢弃迟到结果。
            claim!.Dispose();
            await TestProxyAsync(profile, ct);
            return;
        }
        if (!firstUse) await service.ReleaseManagedWgcfClientsAsync(proxy.Id, ct);
        var verified = await probe.ProbeProxyAsync(proxy, probeKey, ct);
        if (!await service.TrySaveProbeAsync(proxy, verified, ct)) return;
        CompleteVerification(entry, proxy);
        if (!verified.Success)
            _logger.LogWarning("轻量 WARP 代理 {ProxyId} 重连后出口仍不可用", proxy.Id);
        else if (previousIp != null && previousIp != verified.Ip)
            _logger.LogInformation("轻量 WARP 代理 {ProxyId} 已更换出口 IP 并通过验证", proxy.Id);
        else
            _logger.LogInformation("轻量 WARP 代理 {ProxyId} 重连后通过出口验证", proxy.Id);

        Task<EgressProbeResult> CheckExitAsync(string runtime) =>
            runtime == "listening"
                ? probe.ProbeProxyAsync(proxy, probeKey, ct)
                : Task.FromResult(new EgressProbeResult(false, null, null, null, null, null, null,
                    DateTime.UtcNow, "轻量 WARP 本地监听尚未就绪"));
    }

    private async Task RestartTunnelAsync(string profile, CancellationToken ct)
    {
        await _toolLock.WaitAsync(ct);
        try
        {
            EnsureAvailable();
            await CommandAsync(["restart", profile], ct);
        }
        finally { _toolLock.Release(); }
        await WaitRuntimeAsync(profile, "listening", ct);
    }
}
