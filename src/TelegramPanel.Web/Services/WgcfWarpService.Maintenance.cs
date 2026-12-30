using System.Net;
using System.Net.Sockets;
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
        (string Host, int Port) telegramTarget, Func<ProxyConnectionOptions, CancellationToken, Task<bool>> tryConnect,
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
        if (current == null || !ToDto(entry, current.Proxy).Desired || !await StillBoundAsync()) return null;

        var original = current.Proxy;
        var previousIp = original.EgressIp ?? failed.EgressIp;
        var exclusive = !global && current.Count == 1;
        if (exclusive)
        {
            // SDK 重拨或单次 RPC 超时不代表隧道失效。先试原目标，成功时保留其它数据中心的连接。
            using var retry = CancellationTokenSource.CreateLinkedTokenSource(ct);
            retry.CancelAfter(TimeSpan.FromSeconds(5));
            var connected = false;
            try { connected = await tryConnect(failed, retry.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && retry.IsCancellationRequested) { }
            if (!await StillBoundAsync()) return null;
            if (connected) return failed;
        }
        else if (!await SharedTunnelFailedAsync(original, probe, ct)) return null;

        // 原档案优先，给备用搜索预留时间。重连命令失败也要能使用可用的备用出口。
        EgressProbeResult restored;
        using (var restart = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            restart.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                await RestartTunnelAsync(profile, restart.Token);
                restored = await VerifyAsync(original, restart.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is (InvalidOperationException or IOException or OperationCanceledException))
            {
                _logger.LogWarning("轻量 WARP 代理 {ProxyId} 原位重连未完成", original.Id);
                restored = TelegramFailure();
            }
        }
        if (!await StillBoundAsync() || !await service.TrySaveProbeAsync(original, restored, ct)) return null;
        if (restored.Success)
        {
            CompleteVerification(entry, original);
            closeOldConnections();
            _logger.LogInformation("轻量 WARP {ProxyId} 已原位重连并确认 Telegram 可达", original.Id);
            return Route(original, restored);
        }

        var checkTarget = TelegramCheckAddress(telegramTarget);
        RequireTelegramCheck(entry, checkTarget);
        if (!exclusive) return null;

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
                var result = await VerifyAsync(target, search.Token);
                if (!result.Success)
                {
                    // 候选只有一次试拨机会。交给独立复检确认，搜索总预算耗尽时丢弃未完成的尝试。
                    if (!search.IsCancellationRequested) RequireTelegramCheck(GetEntry(item.Profile), checkTarget);
                    continue;
                }
                if (!await service.TrySaveProbeAsync(target, result, ct) || SameAddress(previousIp, result.Ip)) continue;
                if (!await service.TrySwitchManagedWgcfAsync(accountId, original, target, closeOldConnections, ct))
                    return null;
                _logger.LogInformation("账号 {AccountId} 运行中连接中断，已从轻量 WARP {OldId} 切换到 {NewId}",
                    accountId, original.Id, target.Id);
                return Route(target, result);
            }
        }
        return null;

        Task<bool> StillBoundAsync() => db.Accounts.AnyAsync(x => x.Id == accountId && x.IsActive
            && (x.ProxyId == failed.ProxyId || (global && x.ProxyId == null && x.UseGlobalProxy)), ct);

        ProxyConnectionOptions Route(OutboundProxy proxy, EgressProbeResult result) =>
            AccountProxyResolver.BuildConnectionOptions(proxy, $"tg_account_{accountId}") with { EgressIp = result.Ip };

        async Task<EgressProbeResult> VerifyAsync(OutboundProxy proxy, CancellationToken token)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromSeconds(7));
            try
            {
                var result = await probe.VerifyWarpRouteAsync(proxy, attempt.Token);
                if (!result.Success || (proxy.Id != original.Id && SameAddress(previousIp, result.Ip))) return result;
                return await tryConnect(Route(proxy, result), attempt.Token) ? result : TelegramFailure();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt.IsCancellationRequested)
            {
                return TelegramFailure();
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

    private const string TelegramError = "轻量 WARP 无法连接 Telegram";
    // 旧版失败记录没有数据中心地址，沿用 WTelegram 的默认生产数据中心。
    private const string DefaultTelegramTarget = "149.154.167.50:443";

    private static EgressProbeResult TelegramFailure() =>
        new(false, null, null, null, null, null, null, DateTime.UtcNow, TelegramError);

    private static string TelegramCheckAddress((string Host, int Port) target) =>
        IPAddress.TryParse(target.Host, out var address) && target.Port is > 0 and <= 65535
            ? new IPEndPoint(address, target.Port).ToString() : DefaultTelegramTarget;

    private Entry RequireTelegramCheck(Entry entry, string target)
    {
        if (entry.TelegramCheckTarget == target) return entry;
        var pending = entry with { TelegramCheckTarget = target };
        Persist(pending);
        return pending;
    }

    private static string? CheckTarget(Entry entry, OutboundProxy proxy) =>
        entry.TelegramCheckTarget ?? (proxy.LastError == TelegramError ? DefaultTelegramTarget : null);

    private static async Task<EgressProbeResult> ProbeExitAsync(IProxyEgressProbeService probe, OutboundProxy proxy,
        string? checkTarget, CancellationToken ct)
    {
        var key = $"telegram_panel_probe_{proxy.Id}";
        var result = await probe.ProbeProxyAsync(proxy, key, ct);
        if (!result.Success || checkTarget == null) return result;

        // 只经本档案的 SOCKS5 复测公网数据中心，成功建立 TCP 隧道后立即释放。
        if (!IPEndPoint.TryParse(checkTarget, out var endpoint) || endpoint.Port == 0
            || !ProxyEgressProbeService.IsPublicAddress(endpoint.Address.IsIPv4MappedToIPv6
                ? endpoint.Address.MapToIPv4() : endpoint.Address))
            endpoint = IPEndPoint.Parse(DefaultTelegramTarget);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            using var socket = await ProxyTcpConnector.ConnectAsync(endpoint.Address.ToString(), endpoint.Port,
                AccountProxyResolver.BuildConnectionOptions(proxy, key), attempt.Token);
            return result;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (IOException or SocketException or OperationCanceledException))
        {
            return TelegramFailure();
        }
    }

    internal async Task MaintainEgressAsync(CancellationToken ct, bool failedOnly = false)
    {
        if (_entries.IsEmpty) return;

        // 新建或显式启用的出口需要完成首次验证，即使管理员关闭了存量代理巡检。
        var enabled = ProxyEgressMaintenanceOptions.From(_configuration).Enabled;
        var verifying = _entries.Values.Where(entry => entry.Phase == "verifying"
                || (enabled && entry.TelegramCheckTarget != null))
            .Select(entry => entry.Profile).ToArray();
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
                await MaintainProxyAsync(item.Proxy, item.Bound, token, fullSweep: !failedOnly && enabled);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                _logger.LogWarning("轻量 WARP 代理 {ProxyId} 巡检或重连未完成，下轮重试", item.Proxy.Id);
            }
        });
    }

    private async Task MaintainProxyAsync(OutboundProxy proxy, bool bound, CancellationToken ct,
        string? firstUseToken = null, bool fullSweep = false)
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
        var checkTarget = CheckTarget(entry, proxy);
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
        // 旧版首检失败也会写入 ready，允许快速复检时重连；全量巡检必须排除 Trace 单点故障再计数。
        var idle = !firstUse && !bound && !state.IsGlobal && entry.Phase == "ready";
        var newExit = !bound && !state.IsGlobal && proxy.FirstBoundAtUtc == null
            && (entry.Phase == "verifying" || (!fullSweep && proxy.TestStatus == "fail"));
        // Trace 正常但目标不可达时，快速复检仅试拨，避免每十秒重启同一条线路。
        if (result.Error == TelegramError && entry.Phase == "ready")
            restart = idle && fullSweep;
        else if (restart && !newExit && state.Runtime == "listening" && result.WarpStatus != "off")
            restart = !(await probe.ProbeProxyHealthAsync(proxy, $"telegram_panel_probe_{proxy.Id}", ct)).Success;

        // 先探测再占用，正常出口巡检期间仍可登录、绑定和启停。已有线路重连时独占至复测结束。
        using var claim = firstUse ? null : _claims.TryClaimManagedProfile(profile);
        if ((!firstUse && claim == null) || !_entries.TryGetValue(profile, out var current) || !ReferenceEquals(entry, current))
            return;
        if (!await service.TrySaveProbeAsync(proxy, result, ct)) return;
        if (result.Success)
        {
            CompleteVerification(entry, proxy);
            return;
        }
        if (checkTarget != null) entry = RequireTelegramCheck(entry, checkTarget);
        if (fullSweep && (!idle || !restart) && entry.IdleFailureRounds > 0)
        {
            entry = entry with { IdleFailureRounds = 0 };
            Persist(entry);
        }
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
            if (idle && fullSweep) await RecordIdleFailureAsync(entry, proxy.Id, claim!.Token, ct);
            return;
        }
        if (newExit && !firstUse)
        {
            // 尚未交付的空闲出口在复测期间允许用户停止。复用手动检测的档案和版本校验，丢弃迟到结果。
            claim!.Dispose();
            await TestProxyAsync(profile, ct);
            return;
        }
        if (!firstUse && !idle) await service.ReleaseManagedWgcfClientsAsync(proxy.Id, ct);
        var verified = await ProbeExitAsync(probe, proxy, checkTarget, ct);
        if (!await service.TrySaveProbeAsync(proxy, verified, ct)) return;
        CompleteVerification(entry, proxy);
        if (!verified.Success)
        {
            _logger.LogWarning("轻量 WARP 代理 {ProxyId} 重连后出口仍不可用", proxy.Id);
            if (idle && fullSweep) await RecordIdleFailureAsync(entry, proxy.Id, claim!.Token, ct);
        }
        else if (previousIp != null && previousIp != verified.Ip)
            _logger.LogInformation("轻量 WARP 代理 {ProxyId} 已更换出口 IP 并通过验证", proxy.Id);
        else
            _logger.LogInformation("轻量 WARP 代理 {ProxyId} 重连后通过出口验证", proxy.Id);

        Task<EgressProbeResult> CheckExitAsync(string runtime) =>
            runtime == "listening"
                ? ProbeExitAsync(probe, proxy, checkTarget, ct)
                : Task.FromResult(new EgressProbeResult(false, null, null, null, null, null, null,
                    DateTime.UtcNow, "轻量 WARP 本地监听尚未就绪"));
    }

    private const int MaxIdleFailureRounds = 3;

    private async Task RecordIdleFailureAsync(Entry entry, int proxyId, string claimToken, CancellationToken ct)
    {
        // 只计算完整巡检且重连未恢复的轮次，持有档案租约和维护占用时再次确认无人使用。
        if (await HasBindingAsync(entry.Profile, includeHistory: false, ct)) return;
        var failures = entry.IdleFailureRounds + 1;
        Persist(entry with { IdleFailureRounds = failures });
        if (failures < MaxIdleFailureRounds) return;
        await RequestStopAsync(entry.Profile, claimToken);
        _logger.LogWarning("轻量 WARP 代理 {ProxyId} 空闲且连续 {Rounds} 轮重连失败，已自动停止", proxyId, failures);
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
