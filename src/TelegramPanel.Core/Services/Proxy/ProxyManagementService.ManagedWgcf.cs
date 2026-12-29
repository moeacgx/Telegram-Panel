using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Core.Services.Proxy;

public sealed partial class ProxyManagementService
{
    internal async Task ReleaseManagedWgcfClientsAsync(int proxyId, CancellationToken cancellationToken)
    {
        var global = IsEnabledGlobalProxy(proxyId);
        var accountIds = await _db.Accounts
            .Where(x => x.ProxyId == proxyId || (global && x.ProxyId == null && x.UseGlobalProxy))
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);
        await ReleaseClientsAsync(accountIds);
    }

    // 两份档案均已独占，且候选已实际打通原 Telegram 目标。网络等待不占用路由变更锁。
    internal async Task<bool> TrySwitchManagedWgcfAsync(int accountId, OutboundProxy failed,
        OutboundProxy replacement, Action closeOldConnections, CancellationToken ct)
    {
        await using var lease = await AcquireMutationLeaseAsync(ct);
        if (IsEnabledGlobalProxy(failed.Id) || IsEnabledGlobalProxy(replacement.Id)) return false;

        var account = await _db.Accounts.SingleOrDefaultAsync(x => x.Id == accountId, ct);
        if (account?.ProxyId != failed.Id || !account.IsActive) return false;
        if (!await _db.OutboundProxies.AnyAsync(x => x.Id == failed.Id && x.IsEnabled
                && x.ManagedWgcfProfile == failed.ManagedWgcfProfile && x.UpdatedAtUtc == failed.UpdatedAtUtc
                && x.Accounts.Count == 1, ct)) return false;
        if (!await _db.OutboundProxies.AnyAsync(x => x.Id == replacement.Id && x.IsEnabled
                && x.ManagedWgcfProfile == replacement.ManagedWgcfProfile && x.UpdatedAtUtc == replacement.UpdatedAtUtc
                && x.TestStatus == "ok" && x.EgressIp == replacement.EgressIp && !x.Accounts.Any(), ct)) return false;

        // 回收这个客户端在所有数据中心的旧连接，然后一次提交新绑定，保留账号登录状态。
        ct.ThrowIfCancellationRequested();
        closeOldConnections();
        account.ProxyId = replacement.Id;
        account.UseGlobalProxy = false;
        replacement.FirstBoundAtUtc ??= DateTime.UtcNow;
        replacement.UpdatedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return true;
    }

    public Task ValidateUnmanagedEndpointAsync(
        string host, int port, CancellationToken cancellationToken = default) =>
        ManagedWgcfProxyPolicy.EnsureUnmanagedEndpointAsync(_db, host, port, cancellationToken);

    public async Task<OutboundProxy> CreateManagedWgcfProxyAsync(
        string profile, string name, int port, string username, string password,
        CancellationToken cancellationToken = default)
    {
        if (!Regex.IsMatch(profile ?? string.Empty, "^[a-z0-9][a-z0-9_-]{0,47}$", RegexOptions.CultureInvariant))
            throw new ArgumentException("受管 WireGuard 配置编号无效", nameof(profile));
        if (port is < 1024 or > 65535)
            throw new ArgumentException("受管 WireGuard 监听端口必须介于 1024 和 65535", nameof(port));
        foreach (var credential in new[] { username, password })
        {
            if (string.IsNullOrEmpty(credential) || Encoding.UTF8.GetByteCount(credential) > 255
                || credential.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                throw new ArgumentException("受管 WireGuard SOCKS 凭据无效");
        }
        name = NormalizeName(name, "受管 WireGuard");
        await using var lease = await AcquireMutationLeaseAsync(cancellationToken);
        var existing = await _db.OutboundProxies.SingleOrDefaultAsync(
            proxy => proxy.ManagedWgcfProfile == profile, cancellationToken);
        if (existing != null)
        {
            if (existing.Kind != "wireguard_warp" || existing.Protocol != "socks5" || existing.Host != "127.0.0.1"
                || existing.Port != port || existing.Username != username || existing.Password != password)
                throw new InvalidOperationException("受管 WireGuard 档案与已保存代理不一致，未覆盖连接材料");
            return existing;
        }
        var portPeers = await _db.OutboundProxies.Where(proxy => proxy.Port == port).ToListAsync(cancellationToken);
        if (portPeers.Any(proxy => ManagedWgcfProxyPolicy.IsLoopbackHost(proxy.Host)))
            throw new InvalidOperationException("本地监听端口已被代理记录占用");
        if (_configuration != null
            && GlobalTelegramProxyConfiguration.IsEnabled(_configuration)
            && GlobalTelegramProxyConfiguration.GetSourceMode(_configuration) == "manual")
        {
            var global = GlobalTelegramProxyConfiguration.BuildRequired(_configuration);
            if (global.Port == port && ManagedWgcfProxyPolicy.IsLoopbackHost(global.Host))
                throw new InvalidOperationException("本地监听端口已被全局代理配置占用");
        }
        var proxy = new OutboundProxy
        {
            ManagedWgcfProfile = profile, Name = name, Kind = "wireguard_warp", Protocol = "socks5",
            Host = "127.0.0.1", Port = port, Username = username, Password = password,
            IsEnabled = true, TestStatus = "unknown", CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow
        };
        _db.OutboundProxies.Add(proxy);
        await _db.SaveChangesAsync(cancellationToken);
        return proxy;
    }

    public async Task<OutboundProxy> SetManagedWgcfEnabledAsync(
        string profile, bool enabled, CancellationToken cancellationToken = default,
        string? claimToken = null)
    {
        await using var lease = await AcquireMutationLeaseAsync(cancellationToken);
        // 启停落库期间也独占档案，避免首次连接租约跨过占用检查窗口。
        using var profileClaim = _temporaryWarpClaims != null
            && !_temporaryWarpClaims.OwnsManagedProfile(profile, claimToken)
                ? _temporaryWarpClaims.ClaimManagedProfile(profile)
                : null;
        var proxy = await _db.OutboundProxies.SingleOrDefaultAsync(
            proxy => proxy.ManagedWgcfProfile == profile, cancellationToken)
            ?? throw new KeyNotFoundException("受管 WireGuard 代理不存在");
        EnsureManagedProfileClaimOwner(proxy, profileClaim?.Token ?? claimToken);
        if (!enabled && (IsEnabledGlobalProxy(proxy.Id)
                         || await _db.Accounts.AnyAsync(account => account.ProxyId == proxy.Id, cancellationToken)))
            throw new ProxyInUseException("受管 WireGuard 仍被账号或全局配置使用，请先明确切换账号出口后再停止");
        proxy.IsEnabled = enabled;
        ResetProbeState(proxy);
        proxy.UpdatedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return proxy;
    }

    private static void RejectOrdinaryManagedWgcfMutation(OutboundProxy proxy)
    {
        if (proxy.ManagedWgcfProfile != null)
            throw new InvalidOperationException("受管 WireGuard 请使用专用创建和启停入口，普通编辑或删除不会变更运行器");
    }

    // 运行器停止与删除材料期间持有同一业务锁，防止账号或全局引用插入。
    public async Task DeleteManagedWgcfAsync(string profile, string claimToken,
        Func<CancellationToken, Task> deleteRuntimeAsync, CancellationToken cancellationToken = default)
    {
        await using var lease = await AcquireMutationLeaseAsync(cancellationToken);
        var proxy = await _db.OutboundProxies.SingleOrDefaultAsync(
            x => x.ManagedWgcfProfile == profile, cancellationToken);
        if (proxy != null)
        {
            EnsureManagedProfileClaimOwner(proxy, claimToken);
            if (IsEnabledGlobalProxy(proxy.Id)
                || await _db.Accounts.AnyAsync(x => x.ProxyId == proxy.Id, cancellationToken))
                throw new ProxyInUseException("出口仍被账号或全局代理使用，请先解绑或切换全局代理");
        }
        await deleteRuntimeAsync(cancellationToken);
        if (proxy != null)
        {
            _db.OutboundProxies.Remove(proxy);
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private void EnsureManagedProfileClaimOwner(OutboundProxy proxy, string? claimToken)
    {
        if (proxy.ManagedWgcfProfile is { } profile
            && _temporaryWarpClaims?.IsManagedProfileClaimed(profile) == true
            && !_temporaryWarpClaims.OwnsManagedProfile(profile, claimToken))
            throw new InvalidOperationException("轻量 WARP 正被首次连接或绑定流程占用，未修改出口");
    }
}
