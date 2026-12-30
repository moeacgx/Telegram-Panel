using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Proxy;
using TelegramPanel.Core.Services;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data.Repositories;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TelegramPanel.Web.Api;
using TelegramPanel.Web.Services;
using WTelegram;
using Xunit;

namespace TelegramPanel.Web.Tests;

public sealed class WgcfLifecycleConcurrencyTests
{
    private static readonly (string Host, int Port) TelegramTarget = ("149.154.175.50", 443);

    [Theory]
    [InlineData("connect")]
    [InlineData("reconnect")]
    [InlineData("request")]
    [InlineData("timeout")]
    public async Task 账号原路重拨和原位重连都失败才切换已打通同一目标的新出口(string failure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var oldProxy = new TcpListener(IPAddress.Loopback, 0);
        using var spare = new TcpListener(IPAddress.Loopback, 0);
        oldProxy.Start();
        spare.Start();
        var originalPort = ((IPEndPoint)oldProxy.LocalEndpoint).Port;
        var newPort = ((IPEndPoint)spare.LocalEndpoint).Port;
        await using var f = await Fixture.CreateAsync("telegram-panel.internal.runtime", port: originalPort);
        var (account, original) = await f.BindAsync();
        var backup = await f.AddReadyCandidateAsync(timeout.Token, newPort);
        f.Probe.OnProbe = proxy => proxy.Id == backup.Id ? Probe.Success("203.0.113.96") : Probe.Failure();
        var scopes = f.Provider.GetRequiredService<IServiceScopeFactory>();
        var resolver = new AccountProxyResolver(scopes, f.Configuration);
        using var pool = new TelegramClientPool(f.Configuration, NullLogger<TelegramClientPool>.Instance,
            new TelegramAccountUpdateHub(), resolver, new SessionPathResolver(f.Configuration), f.Service);
        var client = await pool.GetOrCreateClientAsync(account.Id, account.ApiId, account.ApiHash,
            account.SessionPath, account.ApiHash, account.Phone);
        Assert.IsType<ManagedWarpConnection>(client.TcpHandler.Target);

        var initialHandshake = AcceptSocksAsync(oldProxy, failure != "connect", timeout.Token);
        var retryHandshake = RejectRetryAsync();
        async Task RejectRetryAsync()
        {
            await initialHandshake;
            await AcceptSocksAsync(oldProxy, false, timeout.Token);
        }
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int>? oldRequest = null;
        if (failure != "connect")
        {
            using var active = await client.TcpHandler("203.0.113.42", 443).WaitAsync(timeout.Token);
            await initialHandshake;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ManagedWarpConnection.WaitAsync(
                pool, account.Id, () => Task.FromCanceled(new CancellationToken(true)), TimeSpan.FromSeconds(1), timeout.Token));
            Assert.Empty(f.Commands);
            if (failure == "reconnect")
            {
                oldRequest = ManagedWarpConnection.WaitAsync(pool, account.Id, () => pending.Task,
                    TimeSpan.FromSeconds(10), timeout.Token);
            }
            else
            {
                var verification = AcceptSocksAsync(spare, true, timeout.Token);
                if (failure == "timeout")
                {
                    await Assert.ThrowsAsync<TimeoutException>(() => ManagedWarpConnection.WaitAsync(pool, account.Id,
                        () => pending.Task, TimeSpan.Zero, timeout.Token));
                    pending.SetResult(1);
                }
                else
                {
                    await Assert.ThrowsAsync<IOException>(() => ManagedWarpConnection.WaitAsync(pool, account.Id,
                        () => throw new IOException("连接中断"), TimeSpan.FromSeconds(1), timeout.Token));
                }
                await verification;
                Assert.False(active.Client?.Connected == true);
            }
        }
        var spareHandshake = AcceptSocksAsync(spare, true, timeout.Token);
        using var connected = await client.TcpHandler("203.0.113.42", 443).WaitAsync(timeout.Token);
        await Task.WhenAll(retryHandshake, spareHandshake);
        if (oldRequest != null)
        {
            pending.SetException(new IOException("旧连接迟到的异常"));
            await Assert.ThrowsAsync<IOException>(() => oldRequest);
        }
        Assert.Equal(newPort, ((IPEndPoint)connected.Client.RemoteEndPoint!).Port);
        Assert.Equal(backup.Id, (await resolver.ResolveAsync(account.Id)).Proxy!.ProxyId);
        var profiles = (await f.Service.ListAsync(default)).Profiles;
        Assert.Contains(profiles, x => x.ProxyId == original.Id && x.TestStatus == "fail" && x.AccountCount == 0);
        Assert.Contains(profiles, x => x.ProxyId == backup.Id && x.EgressIp == "203.0.113.96" && x.AccountCount == 1);
        Assert.Equal(new[] { "restart" }, f.Commands);
        Assert.Empty(f.Pool.Removed);
        Assert.False(f.Provider.GetRequiredService<TemporaryWarpClaimStore>().IsManagedProfileClaimed(f.Profile));
    }

    private static async Task AcceptSocksAsync(TcpListener listener, bool success, CancellationToken ct,
        string expectedHost = "203.0.113.42")
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        var stream = client.GetStream();
        var methods = new byte[4];
        await stream.ReadExactlyAsync(methods, ct);
        Assert.Equal(new byte[] { 5, 2, 0, 2 }, methods);
        await stream.WriteAsync(new byte[] { 5, 0 }, ct);
        var request = new byte[10];
        await stream.ReadExactlyAsync(request, ct);
        Assert.Equal(new byte[] { 5, 1, 0, 1 }, request[..4]);
        Assert.Equal(IPAddress.Parse(expectedHost).GetAddressBytes(), request[4..8]);
        Assert.Equal(new byte[] { 1, 187 }, request[8..]);
        await stream.WriteAsync(new byte[] { 5, success ? (byte)0 : (byte)5, 0, 1, 127, 0, 0, 1, 0, 0 }, ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 原线路重拨或重连成功保留绑定且不检查备用(bool retryWorks)
    {
        await using var f = await Fixture.CreateAsync();
        var (account, original) = await f.BindAsync();
        var backup = await f.AddReadyCandidateAsync(default);
        f.Probe.OnProbe = proxy =>
        {
            Assert.Equal(original.Id, proxy.Id);
            return Probe.Success("203.0.113.12");
        };
        var dials = 0;
        var closed = false;
        var route = await f.Service.RecoverAsync(account.Id, AccountProxyResolver.BuildConnectionOptions(original, "test"),
            TelegramTarget, (options, _) =>
            {
                Assert.Equal(original.Id, options.ProxyId);
                dials++;
                return Task.FromResult(retryWorks || dials == 2);
            }, () => closed = true, default);

        Assert.Equal(original.Id, route?.ProxyId);
        Assert.Equal(retryWorks ? 1 : 2, dials);
        Assert.Equal(!retryWorks, closed);
        Assert.Equal(retryWorks ? Array.Empty<string>() : new[] { "restart" }, f.Commands);
        var saved = await f.ProxyAsync();
        Assert.Equal("ok", saved.TestStatus);
        Assert.Equal(retryWorks ? original.EgressIp : "203.0.113.12", saved.EgressIp);
        var profiles = (await f.Service.ListAsync(default)).Profiles;
        Assert.Contains(profiles, x => x.ProxyId == backup.Id && x.PoolEligible);
        Assert.Contains(profiles, x => x.ProxyId == original.Id && x.AccountCount == 1);
    }

    [Fact]
    public async Task 重连命令失败仍可换绑且原出口必须复测同一数据中心才能再次分配()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var f = await Fixture.CreateAsync(port: ((IPEndPoint)listener.LocalEndpoint).Port);
        var (account, original) = await f.BindAsync();
        var backup = await f.AddReadyCandidateAsync(timeout.Token);
        f.FailRestart = true;
        f.Probe.OnProbe = _ => Probe.Success("203.0.113.96");
        var route = await f.Service.RecoverAsync(account.Id, AccountProxyResolver.BuildConnectionOptions(original, "test"),
            TelegramTarget, (options, _) => Task.FromResult(options.ProxyId == backup.Id), () => { }, timeout.Token);
        Assert.Equal(backup.Id, route?.ProxyId);
        await f.RestoreEntryAsync(timeout.Token);

        var blocked = AcceptSocksAsync(listener, false, timeout.Token, TelegramTarget.Host);
        await f.Service.MaintainEgressAsync(timeout.Token, failedOnly: true);
        await blocked;
        var failed = await f.ProxyAsync();
        Assert.Equal("fail", failed.TestStatus);
        Assert.Equal("轻量 WARP 无法连接 Telegram", failed.LastError);
        Assert.Null(failed.EgressIp);
        Assert.Equal(new[] { "restart" }, f.Commands);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.AcquireAsync(original.Id));

        var reachable = AcceptSocksAsync(listener, true, timeout.Token, TelegramTarget.Host);
        var verified = await f.Service.TestAsync(f.Profile, timeout.Token);
        await reachable;
        Assert.True(verified.PoolEligible);
        using var lease = await f.Service.AcquireAsync(original.Id, timeout.Token);
        Assert.Equal(original.Id, lease.Proxy.Id);
    }

    [Fact]
    public async Task 备用单次试拨失败后经独立快速复检恢复分配()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var f = await Fixture.CreateAsync();
        var (account, original) = await f.BindAsync();
        var spare = await f.AddReadyCandidateAsync(timeout.Token, ((IPEndPoint)listener.LocalEndpoint).Port);
        f.Probe.OnProbe = proxy => proxy.Id == original.Id ? Probe.Failure() : Probe.Success("203.0.113.96");
        var route = await f.Service.RecoverAsync(account.Id, AccountProxyResolver.BuildConnectionOptions(original, "test"),
            TelegramTarget, (_, _) => Task.FromResult(false), () => Assert.Fail("没有可替换线路"), timeout.Token);
        Assert.Null(route);
        var pending = (await f.Service.ListAsync(timeout.Token)).Profiles.Single(x => x.ProxyId == spare.Id);
        Assert.Equal("verifying", pending.Phase);
        Assert.Equal("unknown", pending.TestStatus);
        Assert.False(pending.PoolEligible);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.AcquireSharedAsync(spare.Id));

        using var held = f.Provider.GetRequiredService<TemporaryWarpClaimStore>().ClaimManagedProfile(f.Profile);
        var verified = AcceptSocksAsync(listener, true, timeout.Token, TelegramTarget.Host);
        await f.Service.MaintainEgressAsync(timeout.Token, failedOnly: true);
        await verified;
        var ready = (await f.Service.ListAsync(timeout.Token)).Profiles.Single(x => x.ProxyId == spare.Id);
        Assert.True(ready.PoolEligible);
        Assert.Equal("203.0.113.96", ready.EgressIp);
        Assert.Equal("ok", ready.TestStatus);
    }

    [Fact]
    public async Task 旧版无目标的故障经出口检测失败后仍需验证默认数据中心()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var f = await Fixture.CreateAsync(port: ((IPEndPoint)listener.LocalEndpoint).Port);
        f.Probe.OnProbe = async _ => (await Probe.Failure()) with { Error = "轻量 WARP 无法连接 Telegram" };
        await f.Service.TestAsync(f.Profile, timeout.Token);
        f.Probe.OnProbe = _ => Probe.Failure();
        await f.Service.TestAsync(f.Profile, timeout.Token);
        f.Probe.OnProbe = _ => Probe.Success();
        var rejected = AcceptSocksAsync(listener, false, timeout.Token, "149.154.167.50");
        var failed = await f.Service.TestAsync(f.Profile, timeout.Token);
        await rejected;
        Assert.False(failed.ShareEligible);
        Assert.False(failed.PoolEligible);
        Assert.Equal("fail", failed.TestStatus);
        var accepted = AcceptSocksAsync(listener, true, timeout.Token, "149.154.167.50");
        await f.Service.MaintainEgressAsync(timeout.Token, failedOnly: true);
        await accepted;
        Assert.True((await f.Service.ListAsync(default)).Profiles.Single().PoolEligible);
    }

    [Theory]
    [InlineData("same-ip")]
    [InlineData("unreachable")]
    [InlineData("global")]
    [InlineData("reserved")]
    public async Task 原位重连失败后不会换到同地址不可达或已占用的备用出口(string scenario)
    {
        await using var f = await Fixture.CreateAsync();
        var (account, original) = await f.BindAsync();
        var backup = await f.AddReadyCandidateAsync(default);
        if (scenario == "global") f.SelectGlobal(backup.Id, "true");
        using var held = scenario == "reserved" ? await f.Service.AcquireAsync(backup.Id) : null;
        var dialed = new List<int>();
        f.Probe.OnProbe = proxy => proxy.Id == original.Id ? Probe.Failure() :
            scenario == "same-ip" ? Probe.Success("::ffff:203.0.113.2") : Probe.Success("203.0.113.12");
        var restored = await f.Service.RecoverAsync(account.Id, AccountProxyResolver.BuildConnectionOptions(original, "test"),
            TelegramTarget,
            (options, _) =>
            {
                dialed.Add(options.ProxyId);
                return Task.FromResult(false);
            }, () => Assert.Fail("不应提交新路由"), default);
        Assert.Null(restored);
        Assert.Equal(new[] { "restart" }, f.Commands);
        Assert.Equal(scenario == "unreachable" ? new[] { original.Id, backup.Id } : new[] { original.Id }, dialed);
        var profiles = (await f.Service.ListAsync(default)).Profiles;
        Assert.Equal(1, profiles.Single(x => x.ProxyId == original.Id).AccountCount);
        var spare = profiles.Single(x => x.ProxyId == backup.Id);
        Assert.Equal(scenario == "unreachable" ? "unknown" : "ok", spare.TestStatus);
        if (scenario == "unreachable")
        {
            Assert.False(spare.PoolEligible);
            Assert.False(spare.ShareEligible);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.AcquireAsync(backup.Id));
        }
    }

    [Fact]
    public async Task 备用验证期间账号已手动改绑时丢弃旧故障()
    {
        await using var f = await Fixture.CreateAsync();
        var (account, original) = await f.BindAsync();
        await f.AddReadyCandidateAsync(default);
        f.Probe.OnProbe = _ => Probe.Success("203.0.113.51");
        await using var scope = f.Provider.CreateAsyncScope();
        var management = scope.ServiceProvider.GetRequiredService<ProxyManagementService>();
        var result = await f.Service.RecoverAsync(account.Id, AccountProxyResolver.BuildConnectionOptions(original, "test"),
            TelegramTarget, async (options, token) =>
            {
                if (options.ProxyId == original.Id) return false;
                await management.BindAccountsAsync([account.Id], new AccountProxyBindingInput("direct"), token);
                return true;
            }, () => Assert.Fail("过期故障不应清理新路由"), default);
        Assert.Null(result);
        var saved = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Accounts.AsNoTracking().SingleAsync();
        Assert.Null(saved.ProxyId);
        Assert.True(saved.IsActive);
        Assert.Equal(new[] { "restart" }, f.Commands);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 批量检测在途时运行中换绑优先且旧结果不能写回(bool testResin)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var f = await Fixture.CreateAsync();
        var (account, original) = await f.BindAsync();
        var backup = await f.AddReadyCandidateAsync(timeout.Token);
        var scopes = f.Provider.GetRequiredService<IServiceScopeFactory>();
        var testId = original.Id;
        if (testResin)
        {
            await using var scope = f.Provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var resin = new OutboundProxy
            {
                Name = "慢速 Resin", Kind = OutboundProxyKinds.Resin, Host = "127.0.0.1", Port = 18083
            };
            db.OutboundProxies.Add(resin);
            await db.SaveChangesAsync(timeout.Token);
            testId = resin.Id;
        }
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Probe.OnProbe = async proxy =>
        {
            if (proxy.Id == backup.Id) return await Probe.Success("203.0.113.85");
            if (!started.TrySetResult()) return await Probe.Failure();
            await finish.Task.WaitAsync(timeout.Token);
            return await Probe.Success();
        };
        var batch = ProxyApiEndpoints.BatchTestAsync(new ProxyBatchIdsRequestDto([testId]), scopes, timeout.Token);
        await started.Task.WaitAsync(timeout.Token);
        try
        {
            var route = await f.Service.RecoverAsync(account.Id, AccountProxyResolver.BuildConnectionOptions(original, "test"),
                TelegramTarget, (options, _) => Task.FromResult(options.ProxyId == backup.Id), () => { }, timeout.Token);
            Assert.Equal(backup.Id, route?.ProxyId);
        }
        finally { finish.TrySetResult(); }

        var result = Assert.IsType<ProxyBatchResultDto>(((IValueHttpResult)await batch).Value);
        Assert.Equal(testResin ? 0 : 1, result.Failed);
        Assert.Equal("fail", (await f.ProxyAsync()).TestStatus);
        Assert.Equal(backup.Id, (await new AccountProxyResolver(scopes, f.Configuration).ResolveAsync(account.Id)).Proxy!.ProxyId);
    }

    [Fact]
    public async Task 共享出口遇到单账号连接故障时不抢占备用也不重启可用隧道()
    {
        await using var f = await Fixture.CreateAsync();
        var (account, original) = await f.BindAsync();
        await f.AddReadyCandidateAsync(default);
        await using var scope = f.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Accounts.Add(new Account
        {
            Phone = "8613800000004", SessionPath = "sessions/shared.session", ApiId = 123,
            ApiHash = account.ApiHash, ProxyId = original.Id, UseGlobalProxy = false
        });
        await db.SaveChangesAsync();
        var route = await f.Service.RecoverAsync(account.Id, AccountProxyResolver.BuildConnectionOptions(original, "test"),
            TelegramTarget, (_, _) => throw new InvalidOperationException("不应拨号"), () => Assert.Fail("不应断开其它账号"), default);
        Assert.Null(route);
        Assert.Equal(2, await db.Accounts.CountAsync(x => x.ProxyId == original.Id));
        Assert.Equal("ok", (await f.ProxyAsync()).TestStatus);
        Assert.Empty(f.Commands);
    }

    [Fact]
    public async Task 批量检测逐项返回且不触发运行中换绑()
    {
        await using var f = await Fixture.CreateAsync();
        var (_, original) = await f.BindAsync();
        var backup = await f.AddReadyCandidateAsync(default);
        f.Probe.OnProbe = proxy => proxy.Id == backup.Id ? Probe.Success("203.0.113.51") : Probe.Failure();
        var response = await ProxyApiEndpoints.BatchTestAsync(new ProxyBatchIdsRequestDto([backup.Id, original.Id, 999, original.Id]),
            f.Provider.GetRequiredService<IServiceScopeFactory>(), default);
        var result = Assert.IsType<ProxyBatchResultDto>(((IValueHttpResult)response).Value);
        Assert.Equal(new[] { backup.Id, original.Id, 999 }, result.Items.Select(x => x.ProxyId));
        Assert.Equal(1, result.Success);
        Assert.Equal(2, result.Failed);
        Assert.Equal("模拟出口失败", result.Items[1].Error);
        Assert.Contains((await f.Service.ListAsync(default)).Profiles,
            x => x.ProxyId == original.Id && x.TestStatus == "fail" && x.AccountCount == 1);
        Assert.Empty(f.Commands);
    }

    [Fact]
    public async Task 批量检测单项异常保留其它结果且隐藏内部信息()
    {
        await using var f = await Fixture.CreateAsync();
        var original = await f.ProxyAsync();
        var backup = await f.AddReadyCandidateAsync(default);
        f.Probe.OnProbe = proxy => proxy.Id == original.Id ? throw new IOException("内部探测信息") : Probe.Success();
        var response = await ProxyApiEndpoints.BatchTestAsync(new ProxyBatchIdsRequestDto([original.Id, backup.Id]),
            f.Provider.GetRequiredService<IServiceScopeFactory>(), default);
        var result = Assert.IsType<ProxyBatchResultDto>(((IValueHttpResult)response).Value);
        Assert.Equal(1, result.Failed);
        Assert.Equal("未能完成检测，请稍后重试", result.Items[0].Error);
        Assert.True(result.Items[1].Success);
    }

    [Fact]
    public async Task 专属出口连续失败后只重连该档案并复测实际出口()
    {
        await using var f = await Fixture.CreateAsync("telegram-panel.internal.egress-recovery");
        var proxy = await f.ProxyAsync();
        await using var scope = f.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var account = new Account
        {
            Phone = "8613800000002", SessionPath = "sessions/recovery.session", ApiId = 123,
            ApiHash = "0123456789abcdef0123456789abcdef", ProxyId = proxy.Id
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        await f.Service.MaintainEgressAsync(default);
        var initial = await f.ProxyAsync();
        Assert.Equal("203.0.113.2", initial.EgressIp);
        Assert.NotNull(initial.LastTestedAtUtc);
        Assert.Empty(f.Commands);

        var attempts = 0;
        f.Probe.OnProbe = _ => ++attempts <= 2 ? Probe.Failure() : Probe.Success("203.0.113.9");
        await f.Service.MaintainEgressAsync(default);

        Assert.Equal(3, attempts);
        Assert.Equal(new[] { "restart" }, f.Commands);
        var recovered = await f.ProxyAsync();
        Assert.Equal("ok", recovered.TestStatus);
        Assert.Equal("203.0.113.9", recovered.EgressIp);
        Assert.True(recovered.LastTestedAtUtc > initial.LastTestedAtUtc);
        Assert.Null(recovered.LastError);
        Assert.Equal(proxy.Id, (await db.Accounts.AsNoTracking().SingleAsync()).ProxyId);
        Assert.Equal(new[] { account.Id }, f.Pool.Removed);
        Assert.False(f.Provider.GetRequiredService<TemporaryWarpClaimStore>().IsManagedProfileClaimed(f.Profile));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("off", true)]
    public async Task 普通网页可达不能覆盖专用检测失败且仅明确关闭WARP时重连(string? warp, bool restart)
    {
        await using var f = await Fixture.CreateAsync();
        await f.Service.MaintainEgressAsync(default);
        f.Probe.OnProbe = _ => Probe.Failure(warp);
        f.Probe.HttpHealthy = true;
        await f.Service.MaintainEgressAsync(default);

        Assert.Equal(restart ? new[] { "restart" } : Array.Empty<string>(), f.Commands);
        var profile = Assert.Single((await f.Service.ListAsync(default)).Profiles);
        Assert.Equal("fail", profile.TestStatus);
        Assert.Null(profile.EgressIp);
        Assert.False(profile.PoolEligible);
        Assert.False(profile.ShareEligible);
        Assert.Equal("模拟出口失败", profile.Error);
    }

    [Fact]
    public async Task 仅检测站点失败不累计空闲出口自动停止次数()
    {
        await using var f = await Fixture.CreateAsync();
        f.Probe.OnProbe = _ => Probe.Failure();
        f.Probe.HttpHealthy = true;
        await f.Service.TestAsync(f.Profile, default);
        for (var i = 0; i < 3; i++) await f.Service.MaintainEgressAsync(default);
        Assert.Empty(f.Commands);
        Assert.True((await f.ProxyAsync()).IsEnabled);
    }

    [Fact]
    public async Task 空闲出口连续三轮全量重连失败才自动停止且可再次启动()
    {
        await using var f = await Fixture.CreateAsync();
        f.Probe.OnProbe = _ => Probe.Failure("off");
        await f.Service.TestAsync(f.Profile, default);
        await f.Service.MaintainEgressAsync(default);
        for (var i = 0; i < 3; i++) await f.Service.MaintainEgressAsync(default, failedOnly: true);
        await f.Service.MaintainEgressAsync(default);
        Assert.True((await f.ProxyAsync()).IsEnabled);
        Assert.DoesNotContain("stop", f.Commands);
        await f.RestoreEntryAsync(default);
        await f.Service.MaintainEgressAsync(default);
        var stopped = Assert.Single((await f.Service.ListAsync(default)).Profiles);
        Assert.Equal("stopped", stopped.Phase);
        Assert.Contains("已自动停止", stopped.Error);
        Assert.False(stopped.Desired);
        Assert.False((await f.ProxyAsync()).IsEnabled);
        Assert.Equal("stop", f.Commands.Last());
        Assert.DoesNotContain("delete", f.Commands);

        f.Probe.OnProbe = _ => Probe.Success();
        var enabled = await f.Service.SetEnabledAsync(f.Profile, true, default);
        Assert.True(enabled.PoolEligible);
        Assert.Equal(stopped.ProxyId, enabled.ProxyId);
        Assert.Null(enabled.Error);
    }

    [Theory]
    [InlineData("bound")]
    [InlineData("global")]
    [InlineData("recovered")]
    [InlineData("verifying")]
    public async Task 已占用首次验证或中途恢复的出口不自动停止(string scenario)
    {
        await using var f = await Fixture.CreateAsync();
        if (scenario == "bound") await f.BindAsync();
        if (scenario == "global") f.SelectGlobal((await f.ProxyAsync()).Id, "true");
        if (scenario == "verifying") f.PersistPhase("verifying");
        f.Probe.OnProbe = _ => Probe.Failure("off");
        await f.Service.TestAsync(f.Profile, default);
        await f.Service.MaintainEgressAsync(default);
        if (scenario == "recovered")
        {
            f.Probe.OnProbe = _ => Probe.Success();
            await f.Service.MaintainEgressAsync(default, failedOnly: true);
            f.Probe.OnProbe = _ => Probe.Failure("off");
            await f.Service.TestAsync(f.Profile, default);
        }
        await f.Service.MaintainEgressAsync(default);
        await f.Service.MaintainEgressAsync(default);
        Assert.DoesNotContain("stop", f.Commands);
        Assert.True((await f.ProxyAsync()).IsEnabled);
    }

    [Fact]
    public async Task 巡检跳过首连租约并丢弃探测期间已停用的旧结果()
    {
        await using var f = await Fixture.CreateAsync();
        using (f.Provider.GetRequiredService<TemporaryWarpClaimStore>().ClaimManagedProfile(f.Profile))
            await f.Service.MaintainEgressAsync(default);
        Assert.Null((await f.ProxyAsync()).LastTestedAtUtc);

        f.Probe.OnProbe = async _ =>
        {
            await f.Service.SetEnabledAsync(f.Profile, false, default);
            return await Probe.Success();
        };
        await f.Service.MaintainEgressAsync(default);
        await f.Service.MaintainEgressAsync(default);
        Assert.Equal(new[] { "stop" }, f.Commands);
        var stopped = await f.ProxyAsync();
        Assert.False(stopped.IsEnabled);
        Assert.Null(stopped.LastTestedAtUtc);
        Assert.Null(stopped.EgressIp);
    }

    [Fact]
    public async Task 所有工具命令使用同一模板且参数先于子命令()
    {
        await using var f = await Fixture.CreateAsync(resources: new Dictionary<string, string?>
        {
            ["WgcfWarp:Wireproxy:GoMaxProcs"] = "2",
            ["WgcfWarp:Wireproxy:GoMemLimitMiB"] = "64",
            ["WgcfWarp:Wireproxy:NoFile"] = "256"
        });
        foreach (var verb in new[] { "serve", "check-resources", "register", "provision", "generate", "start", "stop", "list", "delete" })
        {
            using var process = (System.Diagnostics.Process)typeof(WgcfWarpService)
                .GetMethod("NewProcess", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(f.Service, new object[] { new[] { verb } })!;
            var args = process.StartInfo.ArgumentList.ToArray();
            Assert.Equal(new[] { "--wireproxy-gomaxprocs=2", "--wireproxy-gomemlimit-mib=64", "--wireproxy-nofile=256", verb },
                args.Skip(3));
            Assert.False(process.StartInfo.UseShellExecute);
        }
        Assert.Empty(f.Commands);
    }

    [Fact]
    public async Task 资源错误时可用性与列表返回原因且首次连接创建被拒绝()
    {
        await using var f = await Fixture.CreateAsync();
        typeof(WgcfWarpService).GetField("_resourceError", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(f.Service, "WgcfWarp:Wireproxy:NoFile 超过父 hard limit");
        var availability = await f.Service.GetAvailabilityAsync();
        Assert.False(availability.Available);
        Assert.Contains("hard limit", availability.Reason);
        var list = await f.Service.ListAsync(default);
        Assert.False(list.Available);
        Assert.Single(list.Profiles);
        Assert.Equal(availability.Reason, list.Reason);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.CreateAsync(Guid.NewGuid().ToString(), "新出口", true, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ProvisionAsync("新出口", "telegram-panel.internal.resource-error", true));
        Assert.Empty(f.Commands);
    }

    [Fact]
    public async Task 批量创建按顺序命名且并发重试只入队一次()
    {
        await using var f = await Fixture.CreateAsync();
        var requests = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid().ToString()).ToArray();
        var batches = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            f.Service.CreateBatchAsync(requests, " 出口 ", true, default))));
        var queue = f.Field<Channel<string>>("_queue").Reader;
        var profiles = requests.Select(WgcfWarpService.ProfileFor).ToArray();
        foreach (var batch in batches)
        {
            Assert.Equal(new[] { "出口-01", "出口-02", "出口-03" }, batch.Select(x => x.Name));
            Assert.Equal(profiles, batch.Select(x => x.Profile));
            Assert.All(batch, x => Assert.Equal("creating", x.Phase));
        }
        foreach (var expected in profiles)
        {
            Assert.True(queue.TryRead(out var queued));
            Assert.Equal(expected, queued);
        }
        Assert.False(queue.TryRead(out _));
        Assert.Equal(4, (await f.Service.ListAsync(default)).Profiles.Count);
    }

    [Fact]
    public async Task 批量校验失败时整批拒绝且不会先写入前面的有效请求()
    {
        await using var f = await Fixture.CreateAsync();
        var id = Guid.NewGuid();
        var first = id.ToString();
        var second = Guid.NewGuid().ToString();
        Task Create(string[] ids, string name = "", bool accept = true) =>
            f.Service.CreateBatchAsync(ids, name, accept, default);
        await Assert.ThrowsAsync<ArgumentException>(() => Create([]));
        await Assert.ThrowsAsync<ArgumentException>(() => Create(new string[101]));
        await Assert.ThrowsAsync<ArgumentException>(() => Create([first, "错误编号"]));
        await Assert.ThrowsAsync<ArgumentException>(() => Create([first, id.ToString("N")]));
        await Assert.ThrowsAsync<ArgumentException>(() => Create([first, second], new string('名', 78)));
        await Assert.ThrowsAsync<ArgumentException>(() => Create([first, second], accept: false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Create([first, f.Profile[4..]], "重名"));
        var capacity = Enumerable.Range(0, 100).Select(_ => Guid.NewGuid().ToString()).ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Create(capacity));
        Assert.Single((await f.Service.ListAsync(default)).Profiles);
        Assert.False(f.Field<Channel<string>>("_queue").Reader.TryRead(out _));
    }

    [Fact]
    public async Task 批量重试只补齐缺项且达到上限后仍能回读原档案()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Service.DeleteAsync(f.Profile, default);
        var ids = Enumerable.Range(0, 100).Select(_ => Guid.NewGuid().ToString()).ToArray();
        await f.Service.CreateAsync(ids[0], "节点-001", true, default);
        var result = await f.Service.CreateBatchAsync(ids, "节点", true, default);
        Assert.Equal(100, result.Count);
        Assert.Equal("节点-001", result[0].Name);
        Assert.Equal("节点-100", result[^1].Name);
        var again = await f.Service.CreateBatchAsync(ids, "节点", true, default);
        Assert.Equal(result.Select(x => x.Profile), again.Select(x => x.Profile));
        var queue = f.Field<Channel<string>>("_queue").Reader;
        foreach (var item in result)
        {
            Assert.True(queue.TryRead(out var id));
            Assert.Equal(item.Profile, id);
        }
        Assert.False(queue.TryRead(out _));
    }

    [Fact]
    public async Task 专属出口正式绑定再解绑后能自动分配且重启保留运行意图()
    {
        await using var f = await Fixture.CreateAsync("telegram-panel.internal.reuse");
        await using var scope = f.Provider.CreateAsyncScope();
        var management = scope.ServiceProvider.GetRequiredService<ProxyManagementService>();
        var proxy = await management.TestAsync((await f.ProxyAsync()).Id);
        var binding = new AccountProxyBindingInput("existing", proxy.Id);
        await management.BindAccountsAsync([999], binding);
        Assert.Null((await f.ProxyAsync()).FirstBoundAtUtc);
        Assert.False((await f.Service.ListAsync(default)).Profiles.Single().PoolEligible);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.AcquireAsync(proxy.Id));

        var (account, _) = await f.BindAsync();
        await management.BindAccountsAsync([account.Id], binding);
        Assert.NotNull((await f.ProxyAsync()).FirstBoundAtUtc);
        Assert.False((await f.Service.ListAsync(default)).Profiles.Single().PoolEligible);
        await management.BindAccountsAsync([account.Id], new AccountProxyBindingInput("direct"));
        await f.RestoreEntryAsync(default);
        Assert.False(f.PersistedStopRequested());
        Assert.True((await f.Service.ListAsync(default)).Profiles.Single().PoolEligible);
        using var lease = await f.Service.AcquireAsync(proxy.Id);
        Assert.Equal(proxy.Id, lease.Proxy.Id);
        Assert.False((await f.Service.ListAsync(default)).Profiles.Single().PoolEligible);
    }

    [Fact]
    public async Task 百份边界并发新建只允许一个且原请求可重试()
    {
        await using var f = await Fixture.CreateAsync();
        for (var i = 1; i < 99; i++)
            await f.Service.CreateAsync(Guid.NewGuid().ToString(), "存量出口", true, default);
        var requestIds = new[] { Guid.NewGuid().ToString(), Guid.NewGuid().ToString() };
        async Task<WgcfProfileDto?> TryCreate(string request)
        {
            try { return await f.Service.CreateAsync(request, "并发出口", true, default); }
            catch (InvalidOperationException error) when (error.Message.Contains("100")) { return null; }
        }
        var results = await Task.WhenAll(requestIds.Select(id => Task.Run(() => TryCreate(id))));
        var accepted = Assert.Single(results.Where(x => x != null))!;
        var acceptedId = requestIds[Array.FindIndex(results, x => x != null)];
        Assert.Equal(100, (await f.Service.ListAsync(default)).Profiles.Count);
        Assert.Equal(accepted.Profile, (await f.Service.CreateAsync(acceptedId, "并发出口", true, default)).Profile);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ProvisionAsync("首次出口", "telegram-panel.internal.at-capacity", true));
        // 上限不阻止已有档案停止/删除，释放后可新增。
        await f.Service.DeleteAsync(f.Profile, default);
        await f.Service.CreateAsync(Guid.NewGuid().ToString(), "释放后新增", true, default);
        Assert.Equal(100, (await f.Service.ListAsync(default)).Profiles.Count);
    }

    [Fact]
    public async Task 受管出口重命名后列表与档案恢复始终使用数据库名称()
    {
        await using var f = await Fixture.CreateAsync();
        var proxy = await f.ProxyAsync();
        await using (var scope = f.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ProxyManagementService>().RenameAsync(proxy.Id, "已重命名出口");
        var renamed = Assert.Single((await f.Service.ListAsync(default)).Profiles);
        Assert.Equal("已重命名出口", renamed.Name);
        Assert.Equal("listening", renamed.Runtime);
        Assert.Empty(f.Commands);
        await f.RestoreEntryAsync(default);
        Assert.Equal("已重命名出口", Assert.Single((await f.Service.ListAsync(default)).Profiles).Name);
        Assert.Equal("已重命名出口", (await f.ProxyAsync()).Name);
        Assert.Empty(f.Commands);
    }

    [Fact]
    public async Task 删除中断的内部请求不能覆盖删除标记重新注册()
    {
        const string request = "telegram-panel.internal.deletion-retry";
        await using var f = await Fixture.CreateAsync(request);
        f.FailDelete = true;
        await Assert.ThrowsAsync<IOException>(() => f.Service.DeleteAsync(f.Profile, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ProvisionAsync("重试", request, true));
        Assert.False(f.Field<Channel<string>>("_queue").Reader.TryRead(out _));
        Assert.True(f.PersistedStopRequested());
        Assert.DoesNotContain("provision", f.Commands);
    }

    [Fact]
    public async Task 临时出口改作全局且无专属账号时允许恢复()
    {
        await using var f = await Fixture.CreateAsync("telegram-panel.internal.global-resume");
        var proxy = await f.ProxyAsync();
        f.SelectGlobal(proxy.Id, "true");
        var state = await f.Service.ResumeAsync(f.Profile, default);
        Assert.Equal("creating", state.Phase);
        Assert.True(state.IsGlobal);
    }

    [Fact]
    public async Task 共享出口可被显式领取但全局占用禁止自动池和停止删除()
    {
        await using var f = await Fixture.CreateAsync();
        await using var scope = f.Provider.CreateAsyncScope();
        var proxy = await f.ProxyAsync();
        await scope.ServiceProvider.GetRequiredService<ProxyManagementService>().TestAsync(proxy.Id);
        f.SelectGlobal(proxy.Id, "true");
        var dto = Assert.Single((await f.Service.ListAsync(default)).Profiles);
        Assert.True(dto.ShareEligible);
        Assert.True(dto.IsGlobal);
        Assert.False(dto.PoolEligible);
        using (var lease = await f.Service.AcquireSharedAsync(proxy.Id))
        {
            Assert.Equal(proxy.Id, lease.Proxy.Id);
            Assert.False(Assert.Single((await f.Service.ListAsync(default)).Profiles).ShareEligible);
        }
        await Assert.ThrowsAsync<ProxyInUseException>(() => f.Service.DeleteAsync(f.Profile, default));
        await Assert.ThrowsAsync<ProxyInUseException>(() => f.Service.StopUnboundAsync(proxy.Id));
        Assert.Empty(f.Commands);
    }

    [Fact]
    public async Task 删除空闲出口必须停止并清理材料记录且重试幂等()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Service.DeleteAsync(f.Profile, default);
        Assert.Equal(new[] { "stop", "delete" }, f.Commands);
        Assert.Empty((await f.Service.ListAsync(default)).Profiles);
        await using var scope = f.Provider.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<AppDbContext>().OutboundProxies.ToListAsync());
        await f.Service.DeleteAsync(f.Profile, default);
        Assert.Equal(2, f.Commands.Count);
    }

    [Fact]
    public async Task 材料清理失败保留删除标记不允许恢复且可重试()
    {
        await using var f = await Fixture.CreateAsync();
        f.FailDelete = true;
        await Assert.ThrowsAsync<IOException>(() => f.Service.DeleteAsync(f.Profile, default));
        var state = Assert.Single((await f.Service.ListAsync(default)).Profiles);
        Assert.False(state.ShareEligible);
        Assert.False(state.PoolEligible);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ResumeAsync(f.Profile, default));
        Assert.NotNull(await f.ProxyAsync());
        f.FailDelete = false;
        await f.Service.DeleteAsync(f.Profile, default);
        Assert.Empty((await f.Service.ListAsync(default)).Profiles);
    }

    [Fact]
    public async Task 删除拒绝活跃首次连接占用且不执行停止()
    {
        await using var f = await Fixture.CreateAsync();
        using var claim = f.Provider.GetRequiredService<TemporaryWarpClaimStore>().ClaimManagedProfile(f.Profile);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.DeleteAsync(f.Profile, default));
        Assert.Empty(f.Commands);
    }

    [Fact]
    public async Task 一键创建允许空名称且同一请求重试保持自动名称()
    {
        await using var f = await Fixture.CreateAsync();
        var requestId = Guid.NewGuid().ToString();
        var first = await f.Service.CreateAsync(requestId, "", true, default);
        var retry = await f.Service.CreateAsync(requestId, "", true, default);

        Assert.Equal(WgcfWarpService.DefaultNameFor(first.Profile), first.Name);
        Assert.Equal(first.Name, retry.Name);
    }

    [Theory]
    [InlineData("stopRequested")]
    [InlineData("undesired")]
    [InlineData("global")]
    public async Task 领取复核拒绝失效首选并释放占用且池继续下一出口(string scenario)
    {
        await using var f = await Fixture.CreateAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = await f.ProxyAsync();
        await using var scope = f.Provider.CreateAsyncScope();
        var management = scope.ServiceProvider.GetRequiredService<ProxyManagementService>();
        await management.TestAsync(first.Id, timeout.Token);
        var next = await f.AddReadyCandidateAsync(timeout.Token);
        if (scenario == "stopRequested") f.PersistPhase("ready", stopRequested: true);
        if (scenario == "undesired") f.WriteRuntime(false, runtime: "listening");
        if (scenario == "global") f.SelectGlobal(first.Id, "true");

        var state = (await f.Service.ListAsync(timeout.Token)).Profiles.Single(x => x.ProxyId == first.Id);
        Assert.Equal("ready", state.Phase);
        Assert.Equal("listening", state.Runtime);
        Assert.False(state.PoolEligible);
        Assert.True((await f.Service.ListAsync(timeout.Token)).Profiles.Single(x => x.ProxyId == next.Id).PoolEligible);
        var claims = f.Provider.GetRequiredService<TemporaryWarpClaimStore>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.AcquireAsync(first.Id, timeout.Token));
        Assert.False(claims.IsManagedProfileClaimed(f.Profile));
        // 再次取得同一 claim 证明失败路径没有遗留占用。
        using (claims.ClaimManagedProfile(f.Profile)) { }

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pool = new EmptyPool();
        var accountManagement = new AccountManagementService(new AccountRepository(db),
            new ChannelRepository(db), new GroupRepository(db), pool, f.Configuration,
            NullLogger<AccountManagementService>.Instance, management, new SessionPathResolver(f.Configuration));
        var accountService = new AccountService(pool, NullLogger<AccountService>.Instance, f.Configuration);
        var coordinator = new AccountLoginProxyCoordinator(new AccountLoginProxyStateStore(), management,
            accountManagement, accountService, claims, f.Configuration,
            NullLogger<AccountLoginProxyCoordinator>.Instance, f.Service);
        var prepared = await coordinator.PrepareAsync(123, "warp_pool", null, timeout.Token);
        using (prepared.ManagedWarpLease)
        {
            Assert.Equal(next.Id, prepared.Binding.ProxyId);
            Assert.False(claims.IsManagedProfileClaimed(f.Profile));
            Assert.True(claims.IsManagedProfileClaimed(next.ManagedWgcfProfile!));
        }
        Assert.False(claims.IsManagedProfileClaimed(next.ManagedWgcfProfile!));
    }

    [Theory]
    [InlineData("true", false)]
    [InlineData(null, false)]
    [InlineData("false", true)]
    public async Task 全局选择资格遵循显式禁用和缺省启用语义(string? enabled, bool eligible)
    {
        await using var f = await Fixture.CreateAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var proxy = await f.ProxyAsync();
        await using var scope = f.Provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ProxyManagementService>().TestAsync(proxy.Id, timeout.Token);
        f.SelectGlobal(proxy.Id, enabled);
        Assert.Equal(eligible, (await f.Service.ListAsync(timeout.Token)).Profiles.Single().PoolEligible);
        if (eligible)
        {
            using var lease = await f.Service.AcquireAsync(proxy.Id, timeout.Token);
            Assert.Equal(proxy.Id, lease.Proxy.Id);
            Assert.False((await f.Service.ListAsync(timeout.Token)).Profiles.Single().PoolEligible);
        }
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.AcquireAsync(proxy.Id, timeout.Token));
        Assert.False(f.Provider.GetRequiredService<TemporaryWarpClaimStore>().IsManagedProfileClaimed(f.Profile));
    }

    [Fact]
    public async Task 未启动的运行器释放时清理排队恢复占用()
    {
        TemporaryWarpClaimStore claims;
        string profile;
        await using (var f = await Fixture.CreateAsync())
        {
            claims = f.Provider.GetRequiredService<TemporaryWarpClaimStore>();
            profile = f.Profile;
            await f.Service.ResumeAsync(profile, default);
            Assert.True(claims.IsManagedProfileClaimed(profile));
        }
        Assert.False(claims.IsManagedProfileClaimed(profile));
    }

    [Fact]
    public async Task 公开停止等待工具时独占出口并拒绝首次连接租约()
    {
        await using var f = await Fixture.CreateAsync();
        await using (var scope = f.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ProxyManagementService>().TestAsync((await f.ProxyAsync()).Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var toolLock = f.Field<SemaphoreSlim>("_toolLock");
        await toolLock.WaitAsync(timeout.Token);
        var stop = f.Service.SetEnabledAsync(f.Profile, false, timeout.Token);
        try
        {
            var proxyId = (await f.ProxyAsync()).Id;
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.AcquireAsync(proxyId));
        }
        finally { toolLock.Release(); }
        await stop;
        Assert.False((await f.ProxyAsync()).IsEnabled);
    }

    [Fact]
    public async Task 公开恢复排队直到检测完成持续独占出口()
    {
        await using var f = await Fixture.CreateAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await f.Service.ResumeAsync(f.Profile, timeout.Token);
        var claims = f.Provider.GetRequiredService<TemporaryWarpClaimStore>();
        Assert.True(claims.IsManagedProfileClaimed(f.Profile));
        var proxyId = (await f.ProxyAsync()).Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.AcquireAsync(proxyId));
        var worker = f.ProcessQueueAsync(timeout.Token);
        try
        {
            while (f.PersistedPhase() == "creating") await Task.Delay(10, timeout.Token);
            await f.WaitQueueCleanupAsync(timeout.Token);
            Assert.Equal("ready", f.PersistedPhase());
            Assert.False(claims.IsManagedProfileClaimed(f.Profile));
        }
        finally
        {
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        }
    }

    [Fact]
    public async Task 已完成账号绑定的内部档案允许恢复并保留原请求归属()
    {
        const string request = "telegram-panel.internal.binding.fixture.account.1";
        await using var f = await Fixture.CreateAsync(request);
        await using (var scope = f.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Accounts.Add(new Account
            {
                Phone = "8613800000000", SessionPath = "sessions/fixture.session", ApiId = 123,
                ApiHash = "0123456789abcdef0123456789abcdef", ProxyId = (await f.ProxyAsync()).Id
            });
            await db.SaveChangesAsync();
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await f.Service.ResumeAsync(f.Profile, timeout.Token);
        var worker = f.ProcessQueueAsync(timeout.Token);
        try
        {
            while (f.PersistedPhase() == "creating") await Task.Delay(10, timeout.Token);
            await f.WaitQueueCleanupAsync(timeout.Token);
            Assert.Equal("ready", f.PersistedPhase());
            Assert.True(f.PersistedTemporary());
            Assert.Equal(request, f.PersistedRequestId());
        }
        finally
        {
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        }
    }

    [Fact]
    public async Task 首连租约拒绝外部启停恢复检测且释放后恢复操作()
    {
        await using var f = await Fixture.CreateAsync();
        await using (var scope = f.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ProxyManagementService>().TestAsync((await f.ProxyAsync()).Id);
        using (var lease = await f.Service.AcquireAsync((await f.ProxyAsync()).Id))
        {
            await Assert.ThrowsAsync<ProxyInUseException>(() => f.Service.SetEnabledAsync(f.Profile, false, default));
            await Assert.ThrowsAsync<ProxyInUseException>(() => f.Service.ResumeAsync(f.Profile, default));
            await Assert.ThrowsAsync<ProxyInUseException>(() => f.Service.TestAsync(f.Profile, default));
            var response = await ProxyApiEndpoints.TestAsync(lease.Proxy.Id,
                f.Provider.GetRequiredService<IServiceScopeFactory>(), default);
            Assert.Equal(StatusCodes.Status409Conflict, ((IStatusCodeHttpResult)response).StatusCode);
            await Assert.ThrowsAsync<ProxyInUseException>(() => f.Service.StopUnboundAsync(lease.Proxy.Id));
            Assert.Empty(f.Commands);
        }
        await f.Service.SetEnabledAsync(f.Profile, false, default);
        Assert.Equal("stopped", f.PersistedPhase());
    }

    [Fact]
    public async Task 重启未绑定临时档案在清理收尾前拒绝重复创建()
    {
        const string request = "telegram-panel.internal.restart.unbound";
        await using var f = await Fixture.CreateAsync(request);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await f.RestoreEntryAsync(timeout.Token);
        Assert.True(f.PersistedStopRequested());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Service.ProvisionAsync("并发验收出口", request, true, timeout.Token));
        var worker = f.ProcessQueueAsync(timeout.Token);
        try
        {
            while (f.PersistedPhase() != "stopped") await Task.Delay(10, timeout.Token);
            await f.WaitQueueCleanupAsync(timeout.Token);
            Assert.Equal(new[] { "stop" }, f.Commands);
            Assert.False((await f.ProxyAsync()).IsEnabled);
            using var lease = await f.Service.ProvisionAsync("并发验收出口", request, true, timeout.Token);
            Assert.Equal("ok", lease.Proxy.TestStatus);
            Assert.False(f.PersistedStopRequested());
        }
        finally
        {
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        }
    }

    [Fact]
    public async Task 重启已绑定临时档案会继续未完成的恢复任务()
    {
        const string request = "telegram-panel.internal.restart.bound";
        await using var f = await Fixture.CreateAsync(request);
        await using (var scope = f.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Accounts.Add(new Account
            {
                Phone = "8613800000001", SessionPath = "sessions/restart.session", ApiId = 123,
                ApiHash = "0123456789abcdef0123456789abcdef", ProxyId = (await f.ProxyAsync()).Id
            });
            await db.SaveChangesAsync();
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await f.RestoreEntryAsync(timeout.Token, "creating");
        var worker = f.ProcessQueueAsync(timeout.Token);
        try
        {
            while (f.PersistedPhase() != "ready") await Task.Delay(10, timeout.Token);
            await f.WaitQueueCleanupAsync(timeout.Token);
            Assert.Equal(new[] { "provision" }, f.Commands);
            Assert.True(f.PersistedTemporary());
            Assert.Equal(request, f.PersistedRequestId());
            Assert.True((await f.ProxyAsync()).IsEnabled);
        }
        finally
        {
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        }
    }

    [Fact]
    public async Task 未接受条款不创建不注册且成功首连返回检测通过的同一出口()
    {
        var request = "telegram-panel.internal.login.123";
        await using var f = await Fixture.CreateAsync(request);
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.ProvisionAsync("并发验收出口", request, false));
        Assert.Empty(f.Commands);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var worker = f.ProcessQueueAsync(timeout.Token);
        try
        {
            using var lease = await f.Service.ProvisionAsync("并发验收出口", request, true, timeout.Token);
            Assert.Equal((await f.ProxyAsync()).Id, lease.Proxy.Id);
            Assert.Equal("ok", lease.Proxy.TestStatus);
            Assert.NotNull(lease.Proxy.EgressIp);
            await f.Service.StopUnboundAsync(lease.Proxy.Id, lease.ClaimToken, timeout.Token);
            Assert.Equal("stopped", f.PersistedPhase());
            Assert.False((await f.ProxyAsync()).IsEnabled);
        }
        finally
        {
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        }
    }

    [Fact]
    public async Task 首连连续失败时独占同一出口重连到成功且不堵塞其它档案()
    {
        const string request = "telegram-panel.internal.login.retry";
        await using var f = await Fixture.CreateAsync(request);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var original = await f.ProxyAsync();
        var other = await f.AddReadyCandidateAsync(timeout.Token);
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        f.Probe.OnProbe = async proxy =>
        {
            if (proxy.Id == other.Id) return await Probe.Success();
            Assert.Equal(original.Id, proxy.Id);
            if (++attempts == 2)
            {
                retryStarted.SetResult();
                await allowRetry.Task.WaitAsync(timeout.Token);
            }
            return attempts <= 4 ? await Probe.Failure() : await Probe.Success("203.0.113.96");
        };

        var worker = f.ProcessQueueAsync(timeout.Token);
        var provision = f.Service.ProvisionAsync("首连出口", request, true, timeout.Token);
        try
        {
            await retryStarted.Task.WaitAsync(timeout.Token);
            var pending = (await f.Service.ListAsync(timeout.Token)).Profiles.Single(x => x.ProxyId == original.Id);
            Assert.Equal("verifying", pending.Phase);
            Assert.False(pending.ShareEligible);
            Assert.False(pending.PoolEligible);
            Assert.False(provision.IsCompleted);
            await f.Service.MaintainEgressAsync(timeout.Token, failedOnly: true);
            Assert.Equal(2, attempts);

            // 首连探针等待期间，另一份档案可以走完同一条创建队列。
            await f.Service.ResumeAsync(other.ManagedWgcfProfile!, timeout.Token);
            while ((await f.Service.ListAsync(timeout.Token)).Profiles.Single(x => x.ProxyId == other.Id).Phase == "creating")
                await Task.Delay(10, timeout.Token);
            var ready = (await f.Service.ListAsync(timeout.Token)).Profiles.Single(x => x.ProxyId == other.Id);
            Assert.Equal("ready", ready.Phase);

            allowRetry.SetResult();
            using var lease = await provision;
            Assert.Equal(original.Id, lease.Proxy.Id);
            Assert.Equal("203.0.113.96", lease.Proxy.EgressIp);
            Assert.Equal("ok", lease.Proxy.TestStatus);
            Assert.Equal("ready", f.PersistedPhase());
            Assert.Equal(request, f.PersistedRequestId());
            Assert.Equal(new[] { "provision", "provision", "restart", "restart" }, f.Commands);
            Assert.True(f.Provider.GetRequiredService<TemporaryWarpClaimStore>().OwnsManagedProfile(f.Profile, lease.ClaimToken));
        }
        finally
        {
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        }
    }

    [Fact]
    public async Task 取消重试中的首连会停止临时出口并释放租约()
    {
        const string request = "telegram-panel.internal.import.cancel-retry";
        await using var f = await Fixture.CreateAsync(request);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        f.Probe.OnProbe = _ => Probe.Failure();
        var worker = f.ProcessQueueAsync(timeout.Token);
        try
        {
            var provision = f.Service.ProvisionAsync("取消首连", request, true, cancellation.Token);
            while (f.PersistedPhase() != "verifying") await Task.Delay(10, timeout.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provision);
            await f.Service.MaintainEgressAsync(timeout.Token, failedOnly: true);
            Assert.Equal("stopped", f.PersistedPhase());
            Assert.False((await f.ProxyAsync()).IsEnabled);
            Assert.False(f.Provider.GetRequiredService<TemporaryWarpClaimStore>().IsManagedProfileClaimed(f.Profile));
            Assert.Equal(new[] { "provision", "stop" }, f.Commands);
        }
        finally
        {
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 网页出口重启后仍续验且快速巡检跳过健康出口和已停止出口(bool maintenance)
    {
        await using var f = await Fixture.CreateAsync(resources: new()
        {
            ["Proxy:Egress:Maintenance:Enabled"] = maintenance.ToString()
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var other = await f.AddReadyCandidateAsync(timeout.Token);
        var attempts = 0;
        var healthyProbes = 0;
        f.Probe.OnProbe = proxy =>
        {
            if (proxy.Id == other.Id)
            {
                Interlocked.Increment(ref healthyProbes);
                return Probe.Success();
            }
            return ++attempts <= 4 ? Probe.Failure() : Probe.Success("203.0.113.72");
        };
        var worker = f.ProcessQueueAsync(timeout.Token);
        try
        {
            await f.Service.ResumeAsync(f.Profile, timeout.Token);
            while (f.PersistedPhase() == "creating") await Task.Delay(10, timeout.Token);
            await f.WaitQueueCleanupAsync(timeout.Token);
            Assert.Equal("verifying", f.PersistedPhase());
            await f.RestoreEntryAsync(timeout.Token);
            await f.Service.MaintainEgressAsync(timeout.Token, failedOnly: true);
            Assert.Equal("verifying", f.PersistedPhase());
            await f.Service.MaintainEgressAsync(timeout.Token, failedOnly: true);
            var result = (await f.Service.ListAsync(timeout.Token)).Profiles.Single(p => p.Profile == f.Profile);
            Assert.Equal("ready", result.Phase);
            Assert.Equal("203.0.113.72", result.EgressIp);
            Assert.True(result.PoolEligible);
            await f.Service.MaintainEgressAsync(timeout.Token, failedOnly: true);
            Assert.Equal(5, attempts);
            Assert.Equal(0, healthyProbes);
            Assert.Equal(new[] { "provision", "restart", "restart" }, f.Commands);

            f.Probe.OnProbe = _ => Probe.Failure();
            await f.Service.SetEnabledAsync(f.Profile, true, timeout.Token);
            Assert.Equal("verifying", f.PersistedPhase());
            await f.Service.SetEnabledAsync(f.Profile, false, timeout.Token);
            await f.Service.MaintainEgressAsync(timeout.Token, failedOnly: true);
            Assert.Equal("stopped", f.PersistedPhase());
            Assert.Equal("stop", f.Commands.Last());
        }
        finally
        {
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        }
    }

    [Fact]
    public async Task 空闲出口重连后复测期间手动停止优先于迟到的成功结果()
    {
        await using var f = await Fixture.CreateAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var probes = 0;
        f.Probe.OnProbe = async _ =>
        {
            if (++probes < 3) return await Probe.Failure();
            await f.Service.SetEnabledAsync(f.Profile, false, timeout.Token);
            return await Probe.Success();
        };
        await f.Service.SetEnabledAsync(f.Profile, true, timeout.Token);
        await f.Service.MaintainEgressAsync(timeout.Token, failedOnly: true);
        await f.Service.MaintainEgressAsync(timeout.Token, failedOnly: true);

        Assert.Equal(3, probes);
        Assert.Equal(new[] { "start", "restart", "stop" }, f.Commands);
        Assert.Equal("stopped", f.PersistedPhase());
        var proxy = await f.ProxyAsync();
        Assert.False(proxy.IsEnabled);
        Assert.Null(proxy.EgressIp);
    }

    [Fact]
    public async Task 重连命令暂时失败保留原档案且手动检测通过后结束重试()
    {
        await using var f = await Fixture.CreateAsync();
        f.Probe.OnProbe = _ => Probe.Failure();
        await f.Service.SetEnabledAsync(f.Profile, true, default);
        f.FailRestart = true;
        await f.Service.MaintainEgressAsync(default, failedOnly: true);
        Assert.Equal("verifying", f.PersistedPhase());
        f.FailRestart = false;
        await f.Service.MaintainEgressAsync(default, failedOnly: true);
        Assert.Equal("verifying", f.PersistedPhase());
        f.Probe.OnProbe = _ => Probe.Success();
        var verified = await f.Service.TestAsync(f.Profile, default);
        Assert.True(verified.PoolEligible);
        Assert.Equal("ready", verified.Phase);
        Assert.NotNull(verified.LastTestedAtUtc);
        Assert.Equal((await f.ProxyAsync()).LastTestedAtUtc, verified.LastTestedAtUtc);
        Assert.Equal(1, verified.LastLatencyMs);
        f.Probe.OnProbe = _ => Probe.Failure();
        await f.Service.MaintainEgressAsync(default, failedOnly: true);
        Assert.Equal("ok", (await f.ProxyAsync()).TestStatus);
        Assert.Equal(new[] { "start", "restart", "restart" }, f.Commands);
    }

    [Fact]
    public async Task 旧版已就绪但首检失败的空闲出口会复测重连并进入空闲池()
    {
        await using var f = await Fixture.CreateAsync();
        var attempts = 0;
        f.Probe.HttpHealthy = true;
        f.Probe.OnProbe = _ => ++attempts <= 2 ? Probe.Failure() : Probe.Success();
        var initial = await f.Service.TestAsync(f.Profile, default);
        Assert.Equal("ready", initial.Phase);
        Assert.False(initial.PoolEligible);
        await f.Service.MaintainEgressAsync(default, failedOnly: true);
        var restored = Assert.Single((await f.Service.ListAsync(default)).Profiles);
        Assert.Equal(initial.ProxyId, restored.ProxyId);
        Assert.True(restored.PoolEligible);
        Assert.Equal(new[] { "restart" }, f.Commands);
    }

    [Fact]
    public async Task 存量失败出口快速复检遵守开关并在成功后退出快检()
    {
        await using var f = await Fixture.CreateAsync();
        var (account, proxy) = await f.BindAsync();
        f.Probe.OnProbe = _ => Probe.Failure();
        await f.Service.TestAsync(f.Profile, default);
        var probes = 0;
        f.Probe.OnProbe = _ => ++probes == 1 ? Probe.Failure() : Probe.Success();
        f.Configuration["Proxy:Egress:Maintenance:Enabled"] = "false";
        await f.Service.MaintainEgressAsync(default, failedOnly: true);
        Assert.Equal(0, probes);
        f.Configuration["Proxy:Egress:Maintenance:Enabled"] = "true";
        await f.Service.MaintainEgressAsync(default, failedOnly: true);
        await f.Service.MaintainEgressAsync(default, failedOnly: true);
        Assert.Equal(2, probes);
        Assert.Equal(new[] { "restart" }, f.Commands);
        Assert.Equal("ok", (await f.ProxyAsync()).TestStatus);
        Assert.Equal(new[] { account.Id }, f.Pool.Removed);
        Assert.Equal(proxy.Id, account.ProxyId);
    }

    [Fact]
    public async Task 取消排队的首连会停止并保留材料且后到任务不重新启动()
    {
        var request = "telegram-panel.internal.import.fixture";
        await using var f = await Fixture.CreateAsync(request);
        using var cancellation = new CancellationTokenSource();
        var provision = f.Service.ProvisionAsync("并发验收出口", request, true, cancellation.Token);
        while (f.PersistedPhase() != "creating") await Task.Delay(10);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provision);
        Assert.Equal("stopped", f.PersistedPhase());
        // 停止任务仍在队列中时，不能因首连租约已释放而重复创建同一临时档案。
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Service.ProvisionAsync("并发验收出口", request, true));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var worker = f.ProcessQueueAsync(timeout.Token);
        try
        {
            while (f.Commands.Count < 2) await Task.Delay(10, timeout.Token);
            Assert.DoesNotContain("provision", f.Commands);
            Assert.False((await f.ProxyAsync()).IsEnabled);
        }
        finally
        {
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        }
    }

    [Fact]
    public async Task 重新启用已停止档案会清除旧停止意图()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Service.SetEnabledAsync(f.Profile, false, default);
        Assert.True(f.PersistedStopRequested());
        await f.Service.SetEnabledAsync(f.Profile, true, default);
        Assert.False(f.PersistedStopRequested());
    }

    [Fact]
    public async Task 停止等待工具时恢复请求必须等待并保留最终创建状态()
    {
        await using var f = await Fixture.CreateAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var toolLock = f.Field<SemaphoreSlim>("_toolLock");
        await toolLock.WaitAsync(timeout.Token);
        Task<WgcfProfileDto> stop;
        Task<WgcfProfileDto> resume;
        try
        {
            stop = f.Service.SetEnabledAsync(f.Profile, false, timeout.Token);
            Assert.Equal(0, f.Field<SemaphoreSlim>("_stateLock").CurrentCount);
            resume = f.Service.ResumeAsync(f.Profile, timeout.Token);
            Assert.False(resume.IsCompleted);
        }
        finally { toolLock.Release(); }

        await Task.WhenAll(stop, resume);
        Assert.Equal("creating", (await f.Service.ListAsync(timeout.Token)).Profiles.Single().Phase);
        Assert.Equal("creating", f.PersistedPhase());
        Assert.Equal(new[] { "stop" }, f.Commands);
    }

    [Fact]
    public async Task 停止获取状态锁后必须重新读取已提交的恢复状态()
    {
        await using var f = await Fixture.CreateAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stateLock = f.Field<SemaphoreSlim>("_stateLock");
        await stateLock.WaitAsync(timeout.Token);
        Task<WgcfProfileDto> stop;
        try
        {
            stop = f.Service.SetEnabledAsync(f.Profile, false, timeout.Token);
            Assert.False(stop.IsCompleted);
            // 模拟先取得状态锁的恢复请求提交 creating，再允许停止请求读取。
            f.PersistPhase("creating");
        }
        finally { stateLock.Release(); }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => stop);
        Assert.Contains("正在创建", error.Message);
        Assert.Equal("creating", f.PersistedPhase());
        Assert.Empty(f.Commands);
        Assert.True((await f.ProxyAsync()).IsEnabled);
    }

    [Fact]
    public async Task 取消等待工具的停止请求会释放状态锁且不改写档案()
    {
        await using var f = await Fixture.CreateAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stopCancellation = new CancellationTokenSource();
        var toolLock = f.Field<SemaphoreSlim>("_toolLock");
        await toolLock.WaitAsync(timeout.Token);
        try
        {
            var stop = f.Service.SetEnabledAsync(f.Profile, false, stopCancellation.Token);
            Assert.Equal(0, f.Field<SemaphoreSlim>("_stateLock").CurrentCount);
            stopCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop);
            Assert.Equal(1, f.Field<SemaphoreSlim>("_stateLock").CurrentCount);
            Assert.Equal("ready", f.PersistedPhase());
            await f.Service.ResumeAsync(f.Profile, timeout.Token);
            Assert.Equal("creating", f.PersistedPhase());
            Assert.Empty(f.Commands);
        }
        finally { toolLock.Release(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 恢复尊重注册重试保留的启停状态并在需要时显式启动(bool desired)
    {
        await using var f = await Fixture.CreateAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        f.WriteRuntime(desired);
        f.PersistPhase("stopped");
        await using (var scope = f.Provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ProxyManagementService>()
                .SetManagedWgcfEnabledAsync(f.Profile, false, timeout.Token);
        }
        await f.Service.ResumeAsync(f.Profile, timeout.Token);
        using var workerCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var worker = f.ProcessQueueAsync(workerCancellation.Token);
        try
        {
            WgcfProfileDto state;
            do
            {
                state = (await f.Service.ListAsync(timeout.Token)).Profiles.Single();
                if (state.Phase != "creating") break;
                await Task.Delay(10, timeout.Token);
            } while (true);

            Assert.Equal("ready", state.Phase);
            Assert.True(state.Desired);
            Assert.Equal("listening", state.Runtime);
            Assert.Equal("ok", state.TestStatus);
            Assert.True((await f.ProxyAsync()).IsEnabled);
            Assert.Equal(desired ? new[] { "provision" } : new[] { "provision", "start" }, f.Commands);
        }
        finally
        {
            workerCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "wgcf-lifecycle-" + Guid.NewGuid().ToString("N"));
        public string Profile { get; private set; } = string.Empty;
        public ServiceProvider Provider { get; private set; } = null!;
        public WgcfWarpService Service { get; private set; } = null!;
        public IConfiguration Configuration { get; private set; } = null!;
        public Probe Probe { get; } = new();
        public EmptyPool Pool { get; } = new();
        public List<string> Commands { get; } = new();
        public bool FailDelete { get; set; }
        public bool FailRestart { get; set; }
        private string Root => Path.Combine(_directory, "wgcf-warp");

        public static async Task<Fixture> CreateAsync(string? internalRequest = null, Dictionary<string, string?>? resources = null,
            int port = 18081)
        {
            var f = new Fixture();
            Directory.CreateDirectory(Path.Combine(f.Root, "web-requests"));
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:RootPath"] = f._directory
            }).AddInMemoryCollection(resources ?? new Dictionary<string, string?>()).Build();
            f.Configuration = config;
            var services = new ServiceCollection();
            services.AddSingleton<TemporaryWarpClaimStore>();
            services.AddSingleton(_ => f.Service);
            services.AddSingleton<IWarpProxyUsageGuard, AccountLoginProxyStateStore>();
            services.AddSingleton<IProxyEgressProbeService>(f.Probe);
            services.AddDbContext<AppDbContext>(options => options.UseSqlite(
                $"Data Source={Path.Combine(f._directory, "test.db")};Pooling=False"));
            services.AddScoped(provider =>
            {
                var db = provider.GetRequiredService<AppDbContext>();
                return new ProxyManagementService(db, f.Pool, f.Probe,
                    NullLogger<ProxyManagementService>.Instance, config,
                    provider.GetRequiredService<TemporaryWarpClaimStore>());
            });
            f.Provider = services.BuildServiceProvider();
            await using (var scope = f.Provider.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreatedAsync();
            f.Service = new WgcfWarpService(f.Provider.GetRequiredService<IServiceScopeFactory>(), config,
                new TestEnvironment { ContentRootPath = f._directory }, NullLogger<WgcfWarpService>.Instance,
                () => true, (args, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    var command = args.First();
                    f.Commands.Add(command);
                    if (command == "restart" && f.FailRestart) throw new IOException("模拟重连失败");
                    // provision 复用既有材料，不修改启停意图；start/stop 模拟运行器确认。
                    if (command is "start" or "stop" or "restart") f.WriteRuntime(command != "stop");
                    if (command == "delete")
                    {
                        if (f.FailDelete) throw new IOException("模拟清理失败");
                        Directory.Delete(Path.Combine(f.Root, f.Profile), recursive: true);
                    }
                    return Task.CompletedTask;
                });
            typeof(WgcfWarpService).GetField("_supervisorReady", PrivateInstance)!.SetValue(f.Service, true);
            var id = internalRequest == null ? Guid.NewGuid().ToString() :
                new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(internalRequest)).AsSpan(0, 16), bigEndian: true).ToString();
            f.Profile = (await f.Service.CreateAsync(id, "并发验收出口", true, default)).Profile;
            Assert.True(f.Field<Channel<string>>("_queue").Reader.TryRead(out _));
            Directory.CreateDirectory(Path.Combine(f.Root, f.Profile));
            File.WriteAllText(Path.Combine(f.Root, f.Profile, "proxy-auth.json"), "{\"username\":\"fixture\",\"password\":\"fixture-secret\"}");
            f.WriteRuntime(true, port: port);
            f.PersistPhase("ready");
            if (internalRequest != null)
            {
                var entryType = typeof(WgcfWarpService).GetNestedType("Entry", BindingFlags.NonPublic)!;
                var entry = JsonSerializer.Deserialize(JsonSerializer.Serialize(new
                {
                    Profile = f.Profile, Name = "并发验收出口", Phase = "ready", Temporary = true, RequestId = internalRequest
                }), entryType);
                typeof(WgcfWarpService).GetMethod("Persist", PrivateInstance)!.Invoke(f.Service, new[] { entry });
            }
            await using (var scope = f.Provider.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<ProxyManagementService>()
                    .CreateManagedWgcfProxyAsync(f.Profile, "并发验收出口", port, "fixture", "fixture-secret");
            return f;
        }

        public T Field<T>(string name) => (T)typeof(WgcfWarpService).GetField(name, PrivateInstance)!.GetValue(Service)!;

        public void PersistPhase(string phase, bool stopRequested = false, string? profile = null)
        {
            var entryType = typeof(WgcfWarpService).GetNestedType("Entry", BindingFlags.NonPublic)!;
            var entry = Activator.CreateInstance(entryType, profile ?? Profile, "并发验收出口", phase, null)!;
            entryType.GetProperty("StopRequested")!.SetValue(entry, stopRequested);
            typeof(WgcfWarpService).GetMethod("Persist", PrivateInstance)!.Invoke(Service, new[] { entry });
        }

        public string PersistedPhase()
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "web-requests", Profile + ".json")));
            return json.RootElement.GetProperty("Phase").GetString()!;
        }

        public bool PersistedTemporary()
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "web-requests", Profile + ".json")));
            return json.RootElement.GetProperty("Temporary").GetBoolean();
        }

        public string? PersistedRequestId()
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "web-requests", Profile + ".json")));
            return json.RootElement.GetProperty("RequestId").GetString();
        }

        public bool PersistedStopRequested()
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "web-requests", Profile + ".json")));
            return json.RootElement.GetProperty("StopRequested").GetBoolean();
        }

        public void WriteRuntime(bool desired, string? runtime = null, string? profile = null, int port = 18081)
        {
            File.WriteAllText(Path.Combine(Root, profile ?? Profile, "meta.json"), JsonSerializer.Serialize(new
            {
                registered = true, generated = true, desired, port, revision = "fixture-revision"
            }));
            File.WriteAllText(Path.Combine(Root, profile ?? Profile, "runtime.json"), JsonSerializer.Serialize(new
            {
                at = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), revision = "fixture-revision",
                state = runtime ?? (desired ? "listening" : "stopped")
            }));
        }

        public void SelectGlobal(int proxyId, string? enabled)
        {
            Configuration["Telegram:Proxy:SourceMode"] = "existing";
            Configuration["Telegram:Proxy:ProxyId"] = proxyId.ToString();
            Configuration["Telegram:Proxy:Enabled"] = enabled;
        }

        public async Task<(Account Account, OutboundProxy Original)> BindAsync()
        {
            await using var scope = Provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var original = await scope.ServiceProvider.GetRequiredService<ProxyManagementService>().TestAsync((await ProxyAsync()).Id);
            var account = new Account
            {
                Phone = "8613800000003", SessionPath = Path.Combine(_directory, "runtime.session"), ApiId = 123,
                ApiHash = "0123456789abcdef0123456789abcdef", ProxyId = original.Id, UseGlobalProxy = false
            };
            db.Accounts.Add(account);
            await db.SaveChangesAsync();
            return (account, original);
        }

        public async Task<OutboundProxy> AddReadyCandidateAsync(CancellationToken ct, int port = 18082)
        {
            var profile = (await Service.CreateAsync(Guid.NewGuid().ToString(), "后续可领取出口", true, ct)).Profile;
            Assert.True(Field<Channel<string>>("_queue").Reader.TryRead(out _));
            Directory.CreateDirectory(Path.Combine(Root, profile));
            File.Copy(Path.Combine(Root, Profile, "proxy-auth.json"), Path.Combine(Root, profile, "proxy-auth.json"));
            WriteRuntime(true, profile: profile, port: port);
            PersistPhase("ready", profile: profile);
            await using var scope = Provider.CreateAsyncScope();
            var management = scope.ServiceProvider.GetRequiredService<ProxyManagementService>();
            var proxy = await management.CreateManagedWgcfProxyAsync(profile, "后续可领取出口", port,
                "fixture", "fixture-secret", ct);
            await management.TestAsync(proxy.Id, ct);
            return proxy;
        }

        public Task ProcessQueueAsync(CancellationToken ct) =>
            (Task)typeof(WgcfWarpService).GetMethod("ProcessQueueAsync", PrivateInstance)!.Invoke(Service, new object[] { ct })!;

        public async Task WaitQueueCleanupAsync(CancellationToken ct)
        {
            // 终态持久化发生在 finally 之前；工具锁释放才代表排队标记和租约已清理。
            var toolLock = Field<SemaphoreSlim>("_toolLock");
            await toolLock.WaitAsync(ct);
            toolLock.Release();
        }

        public Task RestoreEntryAsync(CancellationToken ct, string? phase = null)
        {
            var json = File.ReadAllText(Path.Combine(Root, "web-requests", Profile + ".json"));
            if (phase != null) json = json.Replace("\"Phase\":\"ready\"", "\"Phase\":\"" + phase + "\"");
            var entryType = typeof(WgcfWarpService).GetNestedType("Entry", BindingFlags.NonPublic)!;
            var entry = JsonSerializer.Deserialize(json, entryType)!;
            typeof(WgcfWarpService).GetMethod("Persist", PrivateInstance)!.Invoke(Service, new[] { entry });
            return (Task)typeof(WgcfWarpService).GetMethod("RestoreEntryAsync", PrivateInstance)!
                .Invoke(Service, new[] { entry, (object)ct })!;
        }

        public async Task<OutboundProxy> ProxyAsync()
        {
            await using var scope = Provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AppDbContext>().OutboundProxies.AsNoTracking().SingleAsync(x => x.ManagedWgcfProfile == Profile);
        }

        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            await Provider.DisposeAsync();
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class Probe : IProxyEgressProbeService
    {
        public Func<OutboundProxy, Task<EgressProbeResult>>? OnProbe { get; set; }
        public bool HttpHealthy { get; set; }
        public static Task<EgressProbeResult> Success(string ip = "203.0.113.2") => Task.FromResult(new EgressProbeResult(
            true, ip, "SG", "Singapore", "Cloudflare", "on", 1, DateTime.UtcNow, null));
        public static Task<EgressProbeResult> Failure(string? warp = null) => Task.FromResult(new EgressProbeResult(
            false, null, null, null, null, warp, null, DateTime.UtcNow, "模拟出口失败"));
        public Task<EgressProbeResult> ProbePanelAsync(CancellationToken cancellationToken = default) => Success();
        public Task<EgressProbeResult> ProbeProxyAsync(OutboundProxy proxy, string stableAccountKey, CancellationToken cancellationToken = default) =>
            OnProbe?.Invoke(proxy) ?? Success();
        public Task<EgressProbeResult> ProbeProxyHealthAsync(OutboundProxy proxy, string stableAccountKey, CancellationToken cancellationToken = default) =>
            HttpHealthy ? Success() : Failure();
        public Task<EgressProbeResult> ProbeProxyAsync(ProxyConnectionOptions options, bool requireWarp = false, CancellationToken cancellationToken = default) => Success();
    }

    private sealed class EmptyPool : ITelegramClientPool
    {
        public List<int> Removed { get; } = new();
        public int ActiveClientCount => 0;
        public Task<Client> GetOrCreateClientAsync(int accountId, int apiId, string apiHash, string sessionPath,
            string? sessionKey = null, string? phoneNumber = null, long? userId = null) => throw new NotSupportedException();
        public Client? GetClient(int accountId) => null;
        public Task RemoveClientAsync(int accountId)
        {
            Removed.Add(accountId);
            return Task.CompletedTask;
        }
        public Task RemoveAllClientsAsync() => Task.CompletedTask;
        public bool IsClientConnected(int accountId) => false;
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "TelegramPanel.Web.Tests";
        public string EnvironmentName { get; set; } = "Test";
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
