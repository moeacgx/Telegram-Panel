using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services;
using TelegramPanel.Core.Services.Proxy;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TelegramPanel.Data.Repositories;
using TelegramPanel.Web.Services;
using TelegramPanel.Web.Api;
using WTelegram;
using Xunit;

namespace TelegramPanel.Web.Tests;

public sealed class ManualLoginProxyRoutingTests
{
    [Theory]
    [InlineData("existing")]
    [InlineData("global")]
    public async Task 已被账号使用的轻量出口首连保留租约取消不停止共享出口(string strategy)
    {
        await using var fixture = await Fixture.CreateAsync();
        var proxy = await fixture.ManagedWarp.AddManagedProxyAsync();
        var owner = await fixture.AddInactiveAccountAsync();
        owner.ProxyId = proxy.Id;
        owner.UseGlobalProxy = false;
        await fixture.Db.SaveChangesAsync();
        fixture.Configuration["Telegram:Proxy:Enabled"] = "true";
        fixture.Configuration["Telegram:Proxy:SourceMode"] = "existing";
        fixture.Configuration["Telegram:Proxy:ProxyId"] = proxy.Id.ToString();

        var state = await fixture.Coordinator.PrepareAsync(2905, strategy, proxy.Id);
        Assert.NotNull(state.ManagedWarpLease);
        Assert.Null(state.OwnedWarpProxyId);
        Assert.Equal(proxy.Id, state.Resolution.Proxy!.ProxyId);
        Assert.True(fixture.TemporaryWarpClaims.IsManagedProfileClaimed(proxy.ManagedWgcfProfile!));
        await fixture.Coordinator.AbandonAsync(2905);
        Assert.False(fixture.TemporaryWarpClaims.IsManagedProfileClaimed(proxy.ManagedWgcfProfile!));
        Assert.Empty(fixture.ManagedWarp.Stopped);
        Assert.Equal(proxy.Id, (await fixture.Db.Accounts.SingleAsync()).ProxyId);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("not-a-uuid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task 登录拒绝显式传入无效轻量请求标识(string requestId)
    {
        await using var fixture = await Fixture.CreateAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Coordinator.PrepareAsync(
            1920, "warp_per_account", null, acceptWarpTerms: true, warpRequestId: requestId));
        Assert.Empty(fixture.ManagedWarp.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("eb7b9ed1-054e-4a9e-9392-f984873772ab")]
    public async Task 登录允许省略或有效轻量请求标识(string? requestId)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Coordinator.PrepareAsync(1920, "warp_per_account", null,
            acceptWarpTerms: true, warpRequestId: requestId);
        await fixture.Coordinator.AbandonAsync(1920);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 一对一出口就绪后在登录响应前取消会回收临时出口(bool qr)
    {
        await using var fixture = await Fixture.CreateAsync();
        using var cancel = new CancellationTokenSource();
        var login = new CancelDuringLogin(fixture, cancel);
        var pool = new TelegramApiProfilePool(fixture.Configuration);
        var operation = qr
            ? InvokeApiAsync("StartAccountQrLoginAsync",
                new StartAccountQrLoginRequestDto(ProxyStrategy: "warp_per_account", AcceptWarpTerms: true),
                login, fixture.AccountManagement, pool, fixture.Coordinator, fixture.Configuration, cancel.Token)
            : InvokeApiAsync("StartAccountLoginAsync",
                new StartAccountLoginRequestDto("12025550123", ProxyStrategy: "warp_per_account", AcceptWarpTerms: true),
                login, fixture.AccountManagement, pool, fixture.Coordinator, fixture.Configuration, cancel.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.True(login.LoginId > 0);
        Assert.False(fixture.Coordinator.HasState(login.LoginId));
        Assert.Single(fixture.ManagedWarp.Requests);
        Assert.Single(fixture.ManagedWarp.Stopped);
        Assert.Equal(1, fixture.ManagedWarp.ReleaseCount);
    }

    [Theory]
    [InlineData("CancelAccountQrLoginAsync")]
    [InlineData("ResetAccountLoginAsync")]
    public async Task 登录取消和重置清理失败返回结构化错误并可重试(string endpoint)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Coordinator.PrepareAsync(1921, "warp_per_account", null, acceptWarpTerms: true);
        fixture.ManagedWarp.StopError = new IOException("模拟停止失败");
        var response = await InvokeApiAsync(endpoint, new AccountLoginSessionRequestDto(1921), fixture.Coordinator);
        Assert.Equal(400, ((IStatusCodeHttpResult)response).StatusCode);
        var result = Assert.IsType<OperationResultDto>(((IValueHttpResult)response).Value);
        Assert.False(result.Success);
        Assert.Equal("LOGIN_CLEANUP_PENDING", result.Code);
        Assert.Contains("重试", result.Message);
        Assert.True(fixture.Coordinator.HasState(1921));
        Assert.Equal(0, fixture.ManagedWarp.ReleaseCount);
        fixture.ManagedWarp.StopError = null;
        var retry = await InvokeApiAsync(endpoint, new AccountLoginSessionRequestDto(1921), fixture.Coordinator);
        Assert.True(Assert.IsType<OperationResultDto>(((IValueHttpResult)retry).Value).Success);
        Assert.False(fixture.Coordinator.HasState(1921));
        Assert.Equal(1, fixture.ManagedWarp.ReleaseCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("signup")]
    public async Task 手机登录失败清理异常保留原始错误及重试会话(string? nextStep)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Coordinator.PrepareAsync(1922, "warp_per_account", null, acceptWarpTerms: true);
        fixture.ManagedWarp.StopError = new IOException("模拟停止失败");
        var response = await InvokeApiAsync("BuildLoginResponseAsync", 1922,
            new LoginResult(false, nextStep, "原始登录错误"), fixture.AccountService,
            fixture.AccountManagement, fixture.Coordinator, fixture.Configuration, null, CancellationToken.None);
        var result = Assert.IsType<AccountLoginResponseDto>(((IValueHttpResult)response).Value);
        Assert.False(result.Success);
        Assert.Equal(1922, result.LoginId);
        Assert.Contains("原始登录错误", result.Message);
        Assert.Contains("清理未完成", result.Message);
        Assert.True(fixture.Coordinator.HasState(1922));
        fixture.ManagedWarp.StopError = null;
        await fixture.Coordinator.AbandonAsync(1922);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("expired")]
    public async Task 二维码失败清理异常保留原始错误(string status)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Coordinator.PrepareAsync(1923, "warp_per_account", null, acceptWarpTerms: true);
        fixture.ManagedWarp.StopError = new IOException("模拟停止失败");
        var response = await InvokeApiAsync("BuildQrLoginResponseAsync",
            new QrLoginResult(false, 1923, status, "原始二维码错误"), fixture.AccountService,
            fixture.AccountManagement, fixture.Coordinator, fixture.Configuration, null, CancellationToken.None);
        var result = Assert.IsType<AccountQrLoginResponseDto>(((IValueHttpResult)response).Value);
        Assert.Equal(status, result.Status);
        Assert.Contains("原始二维码错误", result.Message);
        Assert.Contains("清理未完成", result.Message);
        Assert.True(fixture.Coordinator.HasState(1923));
        fixture.ManagedWarp.StopError = null;
        await fixture.Coordinator.AbandonAsync(1923);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 绑定失败清理异常不会覆盖保存账号错误(bool qr)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Coordinator.PrepareAsync(1924, "warp_per_account", null, acceptWarpTerms: true);
        fixture.ManagedWarp.StopError = new IOException("模拟停止失败");
        var account = new AccountInfo { ApiId = 123, ApiHash = "0123456789abcdef0123456789abcdef" };
        var response = qr
            ? await InvokeApiAsync("BuildQrLoginResponseAsync", new QrLoginResult(true, 1924, "authorized", null, Account: account),
                fixture.AccountService, fixture.AccountManagement, fixture.Coordinator, fixture.Configuration, null, CancellationToken.None)
            : await InvokeApiAsync("BuildLoginResponseAsync", 1924, new LoginResult(true, null, null, account),
                fixture.AccountService, fixture.AccountManagement, fixture.Coordinator, fixture.Configuration, null, CancellationToken.None);
        var message = qr
            ? Assert.IsType<AccountQrLoginResponseDto>(((IValueHttpResult)response).Value).Message
            : Assert.IsType<AccountLoginResponseDto>(((IValueHttpResult)response).Value).Message;
        Assert.Contains("手机号无效", message);
        Assert.Contains("清理未完成", message);
        Assert.True(fixture.Coordinator.HasState(1924));
        fixture.ManagedWarp.StopError = null;
        await fixture.Coordinator.AbandonAsync(1924);
    }

    private static Task<IResult> InvokeApiAsync(string name, params object?[] arguments)
        => (Task<IResult>)typeof(PanelAdminApiEndpoints).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, arguments)!;

    [Fact]
    public void 准备完成登记失败时仍占有登录ID直到资源释放()
    {
        var store = new AccountLoginProxyStateStore();
        var connection = new ProxyConnectionOptions(1, "占用出口", OutboundProxyKinds.Warp,
            OutboundProxyProtocols.Socks5, "127.0.0.1", 1080, null, null, null);
        using var maintenance = store.TryAcquireMaintenance(1);
        Assert.True(store.TryBeginPreparation(1912));
        Assert.False(store.TryAddPrepared(new AccountLoginProxyState(1912,
            new AccountProxyBindingInput("existing", 1), "existing", new AccountProxyResolution(connection, false),
            null, null, null, DateTimeOffset.UtcNow), out _));
        Assert.False(store.TryBeginPreparation(1912));
        store.ReleaseLoginClaim(1912);
        Assert.True(store.TryBeginPreparation(1912));
        store.ReleaseLoginClaim(1912);
    }

    [Fact]
    public async Task 轻量WARP首次连接必须明确接受条款()
    {
        await using var fixture = await Fixture.CreateAsync();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Coordinator.PrepareAsync(1901, "warp_per_account", null));
        Assert.Empty(fixture.ManagedWarp.Requests);
        Assert.False(fixture.Coordinator.HasState(1901));
    }

    [Fact]
    public async Task 轻量WARP登录冻结出口且二维码重试不重复注册()
    {
        await using var fixture = await Fixture.CreateAsync();
        var state = await fixture.Coordinator.PrepareAsync(
            1902, "warp_per_account", null, acceptWarpTerms: true);
        Assert.Equal("warp_per_account", state.FrozenStrategy);
        Assert.NotNull(state.ManagedWarpLease);
        Assert.True(fixture.StateStore.OwnsWarpProxy(state.OwnedWarpProxyId!.Value));
        Assert.Equal($"{AccountLoginProxyCoordinator.ManagedWarpRequestPrefix}1902",
            Assert.Single(fixture.ManagedWarp.Requests));
        using (var lease = fixture.Coordinator.ClaimFrozenState(1902, "warp_per_account", null))
            Assert.Same(state.ManagedWarpLease, lease.State.ManagedWarpLease);
        Assert.Single(fixture.ManagedWarp.Requests);
        await fixture.Coordinator.AbandonAsync(1902);
        Assert.Single(fixture.ManagedWarp.Stopped);
        Assert.Single(await fixture.Db.OutboundProxies.ToListAsync());
        Assert.Equal(1, fixture.ManagedWarp.ReleaseCount);
    }

    [Fact]
    public async Task 同登录ID准备期间拒绝第二次轻量创建()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.ManagedWarp.WaitForProvision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var preparing = fixture.Coordinator.PrepareAsync(1903, "warp_per_account", null, acceptWarpTerms: true);
        await fixture.ManagedWarp.Started.Task;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.PrepareAsync(1903, "warp_per_account", null, acceptWarpTerms: true));
        fixture.ManagedWarp.WaitForProvision.SetResult();
        await preparing;
        Assert.Single(fixture.ManagedWarp.Requests);
        await fixture.Coordinator.AbandonAsync(1903);
    }

    [Fact]
    public async Task 首次轻量创建失败可重新准备同登录ID()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.ManagedWarp.ProvisionError = new InvalidOperationException("模拟运行器未就绪");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.PrepareAsync(1904, "warp_per_account", null, acceptWarpTerms: true));
        Assert.False(fixture.Coordinator.HasState(1904));
        fixture.ManagedWarp.ProvisionError = null;
        await fixture.Coordinator.PrepareAsync(1904, "warp_per_account", null, acceptWarpTerms: true);
        await fixture.Coordinator.AbandonAsync(1904);
    }

    [Fact]
    public async Task 取消已有轻量出口登录不会停止用户出口()
    {
        await using var fixture = await Fixture.CreateAsync();
        var proxy = await fixture.ManagedWarp.AddManagedProxyAsync();
        await fixture.Coordinator.PrepareAsync(1905, "existing", proxy.Id);
        await fixture.Coordinator.AbandonAsync(1905);
        Assert.Empty(fixture.ManagedWarp.Stopped);
        Assert.Equal(1, fixture.ManagedWarp.ReleaseCount);
        Assert.True((await fixture.Db.OutboundProxies.SingleAsync()).IsEnabled);
    }

    [Fact]
    public async Task 轻量取消严格断开失败保留冻结路由与租约()
    {
        await using var fixture = await Fixture.CreateAsync();
        var state = await fixture.Coordinator.PrepareAsync(1906, "warp_per_account", null, acceptWarpTerms: true);
        fixture.ClientPool.StrictRemoveError = new IOException("模拟断开失败");
        await Assert.ThrowsAsync<IOException>(() => fixture.Coordinator.AbandonAsync(1906));
        Assert.True(fixture.Coordinator.HasState(1906));
        Assert.True(fixture.StateStore.OwnsWarpProxy(state.OwnedWarpProxyId!.Value));
        Assert.Empty(fixture.ManagedWarp.Stopped);
        Assert.Equal(0, fixture.ManagedWarp.ReleaseCount);
        fixture.ClientPool.StrictRemoveError = null;
        await fixture.Coordinator.AbandonAsync(1906);
    }

    [Fact]
    public async Task 轻量停止失败保留登录状态供过期清理重试()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Coordinator.PrepareAsync(1907, "warp_per_account", null, acceptWarpTerms: true);
        fixture.ManagedWarp.StopError = new IOException("模拟停止失败");
        await Assert.ThrowsAsync<IOException>(() => fixture.Coordinator.AbandonAsync(1907));
        Assert.True(fixture.Coordinator.HasState(1907));
        Assert.Equal(0, fixture.ManagedWarp.ReleaseCount);
        fixture.ManagedWarp.StopError = null;
        await fixture.Coordinator.AbandonAsync(1907);
        Assert.False(fixture.Coordinator.HasState(1907));
        Assert.Equal(1, fixture.ManagedWarp.ReleaseCount);
    }

    [Fact]
    public async Task 轻量登录成功把同一出口独占绑定正式账号()
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddInactiveAccountAsync();
        var state = await fixture.Coordinator.PrepareAsync(1908, "warp_per_account", null, acceptWarpTerms: true);
        await fixture.Coordinator.CompleteAsync(1908, account.Id);
        var saved = await fixture.Db.Accounts.AsNoTracking().SingleAsync();
        Assert.Equal(state.Resolution.Proxy!.ProxyId, saved.ProxyId);
        Assert.True(saved.IsActive);
        Assert.Empty(fixture.ManagedWarp.Stopped);
        Assert.Equal(1, fixture.ManagedWarp.ReleaseCount);
        Assert.False(fixture.StateStore.OwnsWarpProxy(state.OwnedWarpProxyId!.Value));
    }

    [Fact]
    public async Task 轻量登录期间连接参数变化会停止临时出口并保持账号停用()
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddInactiveAccountAsync();
        var state = await fixture.Coordinator.PrepareAsync(1909, "warp_per_account", null, acceptWarpTerms: true);
        state.ManagedWarpLease!.Proxy.Port++;
        await fixture.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Coordinator.CompleteAsync(1909, account.Id));
        var saved = await fixture.Db.Accounts.AsNoTracking().SingleAsync();
        Assert.False(saved.IsActive);
        Assert.Null(saved.ProxyId);
        Assert.Equal(state.OwnedWarpProxyId, Assert.Single(fixture.ManagedWarp.Stopped));
        Assert.Single(await fixture.Db.OutboundProxies.ToListAsync());
        Assert.Equal(1, fixture.ManagedWarp.ReleaseCount);
    }

    [Fact]
    public async Task 已有轻量出口不能被两个登录会话同时使用()
    {
        await using var fixture = await Fixture.CreateAsync();
        var proxy = await fixture.ManagedWarp.AddManagedProxyAsync();
        await fixture.Coordinator.PrepareAsync(1910, "existing", proxy.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.PrepareAsync(1911, "existing", proxy.Id));
        Assert.False(fixture.Coordinator.HasState(1911));
        await fixture.Coordinator.AbandonAsync(1910);
        await fixture.Coordinator.PrepareAsync(1911, "existing", proxy.Id);
        await fixture.Coordinator.AbandonAsync(1911);
        Assert.Empty(fixture.ManagedWarp.Stopped);
    }

    [Fact]
    public void 二维码临时客户端在发起登录前已安装显式代理()
    {
        var sessionPath = Path.Combine(
            Path.GetTempPath(),
            $"telegram-panel-qr-login-{Guid.NewGuid():N}.session");
        var service = new AccountService(
            new StubClientPool(),
            NullLogger<AccountService>.Instance,
            new ConfigurationBuilder().Build());
        var method = typeof(AccountService).GetMethod(
            "CreateStandaloneClient",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("未找到二维码客户端创建方法");
        var proxy = new ProxyConnectionOptions(
            89,
            "qr-login",
            OutboundProxyKinds.Manual,
            OutboundProxyProtocols.Http,
            "127.0.0.1",
            8080,
            null,
            null,
            null);

        Client? client = null;
        try
        {
            client = (Client)method.Invoke(service, new object?[]
            {
                12345,
                "0123456789abcdef0123456789abcdef",
                sessionPath,
                "0123456789abcdef0123456789abcdef",
                null,
                new AccountProxyResolution(proxy, false),
                null
            })!;

            Assert.NotNull(client.TcpHandler);
        }
        finally
        {
            client?.Dispose();
            if (File.Exists(sessionPath))
                File.Delete(sessionPath);
        }
    }

    [Fact]
    public void 二维码临时客户端缺少明确路由对象时拒绝隐式直连()
    {
        var service = new AccountService(
            new StubClientPool(),
            NullLogger<AccountService>.Instance,
            new ConfigurationBuilder().Build());
        var method = typeof(AccountService).GetMethod(
            "CreateStandaloneClient",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("未找到二维码客户端创建方法");

        var error = Assert.Throws<TargetInvocationException>(() =>
            method.Invoke(service, new object?[]
            {
                12345,
                "0123456789abcdef0123456789abcdef",
                Path.Combine(Path.GetTempPath(), $"telegram-panel-null-route-{Guid.NewGuid():N}.session"),
                "0123456789abcdef0123456789abcdef",
                null,
                null,
                null
            }));

        Assert.IsType<ArgumentNullException>(error.InnerException);
    }

    [Fact]
    public async Task 旧会话转换优先读取已绑定设备且新账号必须匹配自建API()
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddInactiveAccountAsync();
        var configuration = fixture.Configuration;
        configuration["Telegram:ApiProfiles:0:ApiId"] = account.ApiId.ToString();
        configuration["Telegram:ApiProfiles:0:ApiHash"] = account.ApiHash;
        configuration["Telegram:ApiProfiles:0:Platform"] = "desktop";
        var device = TelegramDeviceBinding.Create(configuration, new(account.ApiId, account.ApiHash), "linux-default");
        device.Bind(account);
        await fixture.Db.SaveChangesAsync();
        await using var services = new ServiceCollection().AddSingleton(fixture.AccountManagement).BuildServiceProvider();
        var resolver = new AccountProxyResolver(services.GetRequiredService<IServiceScopeFactory>(), configuration);

        configuration["Telegram:ApiProfiles:0:Platform"] = "ios";
        var existing = await resolver.ResolveConversionDeviceAsync(account.Phone, null, account.ApiId, account.ApiHash);
        Assert.Equal(device.Profile, existing);
        var added = await resolver.ResolveConversionDeviceAsync("12025550126", null, account.ApiId, account.ApiHash);
        Assert.Equal("iOS 17.5", added.SystemVersion);
        await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.ResolveConversionDeviceAsync(
            account.Phone, null, 2040, account.ApiHash));
        await Assert.ThrowsAsync<ArgumentException>(() => resolver.ResolveConversionDeviceAsync(
            "12025550126", null, 9876, account.ApiHash));
    }

    [Fact]
    public async Task 临时登录客户端优先使用显式路由且不会查询不存在的账号()
    {
        var resolver = new CountingProxyResolver();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Telegram:ApiProfiles:0:ApiId"] = "12345",
            ["Telegram:ApiProfiles:0:ApiHash"] = "0123456789abcdef0123456789abcdef",
            ["Telegram:ApiProfiles:0:Platform"] = "desktop"
        }).Build();
        using var pool = new TelegramClientPool(
            configuration,
            NullLogger<TelegramClientPool>.Instance,
            new TelegramAccountUpdateHub(),
            resolver,
            new SessionPathResolver(configuration));
        var sessionPath = Path.Combine(
            Path.GetTempPath(),
            $"telegram-panel-manual-login-{Guid.NewGuid():N}.session");

        try
        {
            var proxy = new ProxyConnectionOptions(
                88,
                "manual-login",
                OutboundProxyKinds.Manual,
                OutboundProxyProtocols.Socks5,
                "127.0.0.1",
                1080,
                null,
                null,
                null);
            var client = await pool.GetOrCreateClientAsync(
                90001,
                12345,
                "0123456789abcdef0123456789abcdef",
                sessionPath,
                "0123456789abcdef0123456789abcdef",
                "8613800000000",
                null,
                new AccountProxyResolution(proxy, false));

            Assert.NotNull(client.TcpHandler);
            Assert.Equal(0, client.FloodRetryThreshold);
            Assert.Equal(0, resolver.CallCount);
        }
        finally
        {
            await pool.RemoveClientAsync(90001);
            if (File.Exists(sessionPath))
                File.Delete(sessionPath);
        }
    }

    [Fact]
    public async Task 登录会话严格释放会传递底层断开失败()
    {
        var pool = new StubClientPool
        {
            StrictRemoveError = new IOException("模拟旧客户端释放失败")
        };
        var service = new AccountService(
            pool,
            NullLogger<AccountService>.Instance,
            new ConfigurationBuilder().Build());

        var error = await Assert.ThrowsAsync<IOException>(() =>
            service.ReleaseClientStrictAsync(90003));

        Assert.Contains("模拟旧客户端释放失败", error.Message);
        Assert.Contains(90003, pool.StrictlyRemovedAccountIds);
    }

    [Fact]
    public async Task 未明确选择代理时在首次连接前拒绝登录()
    {
        await using var fixture = await Fixture.CreateAsync();

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Coordinator.PrepareAsync(1001, null, null));

        Assert.Contains("明确选择登录代理", error.Message);
        Assert.False(fixture.Coordinator.HasState(1001));
    }

    [Fact]
    public async Task 未配置全局代理时不能把全局策略静默降级为直连()
    {
        await using var fixture = await Fixture.CreateAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.PrepareAsync(1002, "global", null));

        Assert.Contains("全局代理尚未配置", error.Message);
        Assert.False(fixture.Coordinator.HasState(1002));
    }

    [Fact]
    public async Task 同手机号重新登录前会停用并释放既有正式客户端()
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddInactiveAccountAsync();
        account.IsActive = true;
        await fixture.Db.SaveChangesAsync();
        await fixture.Coordinator.PrepareAsync(1011, "direct", null);

        var existingId = await fixture.Coordinator.QuiesceExistingAccountAsync(
            1011,
            "+86 138-0000-0000");

        Assert.Equal(account.Id, existingId);
        Assert.False(await fixture.Db.Accounts.AsNoTracking()
            .Where(x => x.Id == account.Id)
            .Select(x => x.IsActive)
            .SingleAsync());
        Assert.Contains(account.Id, fixture.ClientPool.StrictlyRemovedAccountIds);
    }

    [Fact]
    public async Task 同手机号旧客户端无法严格释放时保持停用并拒绝重登()
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddInactiveAccountAsync();
        account.IsActive = true;
        await fixture.Db.SaveChangesAsync();
        await fixture.Coordinator.PrepareAsync(1012, "direct", null);
        fixture.ClientPool.StrictRemoveError = new IOException("模拟旧客户端释放失败");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.QuiesceExistingAccountAsync(
                1012,
                "+86 138-0000-0000"));

        Assert.Contains("无法安全停止", error.Message);
        Assert.Contains(account.Id, fixture.ClientPool.StrictlyRemovedAccountIds);
        Assert.False(await fixture.Db.Accounts.AsNoTracking()
            .Where(x => x.Id == account.Id)
            .Select(x => x.IsActive)
            .SingleAsync());
    }

    [Fact]
    public async Task 同一手机号的第二个登录会话会在首次连接前拒绝()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.Coordinator.PrepareAsync(1013, "direct", null);
        await fixture.Coordinator.PrepareAsync(1014, "direct", null);
        await fixture.Coordinator.QuiesceExistingAccountAsync(
            1013,
            "+86 138-0000-0000");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.QuiesceExistingAccountAsync(
                1014,
                "8613800000000"));

        Assert.Contains("已有登录会话", error.Message);

        await fixture.Coordinator.AbandonAsync(1013);
        await fixture.Coordinator.AbandonAsync(1014);
    }

    [Fact]
    public async Task 已有代理在登录前冻结并在账号启用前完成绑定()
    {
        await using var fixture = await Fixture.CreateAsync();
        var proxy = await fixture.AddProxyAsync(OutboundProxyKinds.Manual);
        var account = await fixture.AddInactiveAccountAsync();

        var state = await fixture.Coordinator.PrepareAsync(
            1003,
            "existing",
            proxy.Id);

        Assert.Equal(proxy.Id, state.Resolution.Proxy?.ProxyId);
        Assert.Equal("127.0.0.1", state.Resolution.Proxy?.Host);
        Assert.False(account.IsActive);

        await fixture.Coordinator.CompleteAsync(1003, account.Id);

        var saved = await fixture.Db.Accounts.AsNoTracking().SingleAsync();
        Assert.True(saved.IsActive);
        Assert.Equal(proxy.Id, saved.ProxyId);
        Assert.False(saved.UseGlobalProxy);
        Assert.False(fixture.Coordinator.HasState(1003));
    }

    [Fact]
    public async Task 登录后代理失效时账号保持停用且不会降级为直连()
    {
        await using var fixture = await Fixture.CreateAsync();
        var proxy = await fixture.AddProxyAsync(OutboundProxyKinds.Manual);
        var account = await fixture.AddInactiveAccountAsync();
        await fixture.Coordinator.PrepareAsync(1007, "existing", proxy.Id);

        proxy.IsEnabled = false;
        await fixture.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            fixture.Coordinator.CompleteAsync(1007, account.Id));

        var saved = await fixture.Db.Accounts.AsNoTracking().SingleAsync();
        Assert.False(saved.IsActive);
        Assert.Null(saved.ProxyId);
        Assert.False(fixture.Coordinator.HasState(1007));
    }

    [Fact]
    public async Task 登录期间代理地址变化时阻止账号切换出口后启用()
    {
        await using var fixture = await Fixture.CreateAsync();
        var proxy = await fixture.AddProxyAsync(OutboundProxyKinds.Manual);
        var account = await fixture.AddInactiveAccountAsync();
        await fixture.Coordinator.PrepareAsync(1009, "existing", proxy.Id);

        proxy.Host = "127.0.0.2";
        await fixture.Db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.CompleteAsync(1009, account.Id));

        Assert.Contains("连接参数已变化", error.Message);
        var saved = await fixture.Db.Accounts.AsNoTracking().SingleAsync();
        Assert.False(saved.IsActive);
        Assert.Null(saved.ProxyId);
    }

    [Fact]
    public async Task Resin出口无法继承时正式账号保持停用避免切换IP()
    {
        await using var fixture = await Fixture.CreateAsync();
        var proxy = await fixture.AddProxyAsync(OutboundProxyKinds.Resin);
        proxy.Port = 1;
        proxy.Password = "proxy-token";
        proxy.ResinPlatform = "Default";
        await fixture.Db.SaveChangesAsync();
        var account = await fixture.AddInactiveAccountAsync();
        await fixture.Coordinator.PrepareAsync(1010, "existing", proxy.Id);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.CompleteAsync(1010, account.Id));

        Assert.Contains("避免切换 IP", error.Message);
        var saved = await fixture.Db.Accounts.AsNoTracking().SingleAsync();
        Assert.False(saved.IsActive);
        Assert.Equal(proxy.Id, saved.ProxyId);
    }

    [Fact]
    public async Task 自动分配已有WARP会选择空闲候选并绑定正式账号()
    {
        await using var fixture = await Fixture.CreateAsync();
        var unavailableWarp = await fixture.ManagedWarp.AddManagedProxyAsync();
        fixture.ManagedWarp.UnavailableProxyIds.Add(unavailableWarp.Id);
        var busyWarp = await fixture.ManagedWarp.AddManagedProxyAsync();
        var freeWarp = await fixture.ManagedWarp.AddManagedProxyAsync();
        await fixture.AddActiveWarpProxyAsync("retired-warp");
        var busyState = await fixture.Coordinator.PrepareAsync(1004, "existing", busyWarp.Id);
        Assert.Equal(busyWarp.Id, busyState.Resolution.Proxy?.ProxyId);
        var account = await fixture.AddInactiveAccountAsync();

        var state = await fixture.Coordinator.PrepareAsync(
            1005,
            "warp_pool",
            null);

        Assert.Equal("warp_pool", state.FrozenStrategy);
        Assert.Equal(freeWarp.Id, state.Resolution.Proxy?.ProxyId);
        await fixture.Coordinator.CompleteAsync(1005, account.Id);

        var saved = await fixture.Db.Accounts.AsNoTracking().SingleAsync(x => x.Id == account.Id);
        Assert.True(saved.IsActive);
        Assert.Equal(freeWarp.Id, saved.ProxyId);
        Assert.Empty(fixture.ManagedWarp.Requests);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.PrepareAsync(1006, "warp_pool", null));
    }

    [Theory]
    [InlineData("existing")]
    [InlineData("warp_pool")]
    public async Task 旧容器记录不能用于登录首次连接或加入轻量池(string strategy)
    {
        await using var fixture = await Fixture.CreateAsync();
        var legacy = await fixture.AddActiveWarpProxyAsync("retired-warp");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.PrepareAsync(1007, strategy, legacy.Id));
        Assert.False(fixture.Coordinator.HasState(1007));
        Assert.Empty(fixture.ManagedWarp.Requests);
    }

    [Fact]
    public async Task 无可分配已有WARP时不会登记登录会话或开始Telegram连接()
    {
        await using var fixture = await Fixture.CreateAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.PrepareAsync(1008, "warp_pool", null));

        Assert.Contains("没有可自动分配的空闲轻量 WARP", error.Message);
        Assert.False(fixture.Coordinator.HasState(1008));
        Assert.Empty(await fixture.Db.OutboundProxies.AsNoTracking()
            .Where(x => x.Kind == OutboundProxyKinds.Warp)
            .ToListAsync());
    }

    [Fact]
    public void 正式绑定取得会话时WARP所有权无空窗切换为Claim()
    {
        var store = new AccountLoginProxyStateStore();
        var proxy = new ProxyConnectionOptions(
            601,
            "login-warp",
            OutboundProxyKinds.Warp,
            OutboundProxyProtocols.Socks5,
            "127.0.0.1",
            1080,
            null,
            null,
            null);
        Assert.True(store.TryAdd(new AccountLoginProxyState(
            1601,
            new AccountProxyBindingInput("existing", proxy.ProxyId),
            "existing",
            new AccountProxyResolution(proxy, false),
            null,
            null,
            null,
            DateTimeOffset.UtcNow)));

        Assert.True(store.OwnsWarpProxy(proxy.ProxyId));
        Assert.True(store.TryTakeForCompletion(1601, out var claimed));
        Assert.NotNull(claimed);
        Assert.False(store.TryTakeForCompletion(1601, out _));
        Assert.True(store.OwnsWarpProxy(proxy.ProxyId));

        store.ReleaseWarpProxyClaim(proxy.ProxyId);
        store.ReleaseLoginClaim(1601);
        Assert.False(store.OwnsWarpProxy(proxy.ProxyId));
    }

    [Fact]
    public void WARP维护租约与首次登录冻结状态双向互斥()
    {
        var store = new AccountLoginProxyStateStore();
        var proxy = new ProxyConnectionOptions(
            602,
            "maintenance-warp",
            OutboundProxyKinds.Warp,
            OutboundProxyProtocols.Http,
            "127.0.0.1",
            1080,
            null,
            null,
            null);
        var state = new AccountLoginProxyState(
            1602,
            new AccountProxyBindingInput("existing", proxy.ProxyId),
            "existing",
            new AccountProxyResolution(proxy, false),
            null,
            null,
            null,
            DateTimeOffset.UtcNow);

        var maintenanceLease = store.TryAcquireMaintenance(proxy.ProxyId);
        Assert.NotNull(maintenanceLease);
        Assert.False(store.TryAdd(state, out var error));
        Assert.Contains("正在维护", error);

        maintenanceLease!.Dispose();
        Assert.True(store.TryAdd(state, out error));
        Assert.Null(error);
        Assert.Null(store.TryAcquireMaintenance(proxy.ProxyId));
        Assert.Null(store.TryAcquireUsage(proxy.ProxyId));

        var concurrentState = state with { LoginId = 1603 };
        Assert.False(store.TryAdd(concurrentState, out error));
        Assert.Contains("另一个首次连接流程", error);

        var importFirstStore = new AccountLoginProxyStateStore();
        using var importUsage = importFirstStore.TryAcquireUsage(proxy.ProxyId);
        Assert.NotNull(importUsage);
        Assert.False(importFirstStore.TryAdd(state, out error));
        Assert.Contains("另一个首次连接流程", error);
    }

    [Fact]
    public async Task 已有WARP仍属另一临时创建流程时登录不会冻结该出口()
    {
        await using var fixture = await Fixture.CreateAsync();
        var proxy = await fixture.AddProxyAsync(OutboundProxyKinds.Warp);
        var profile = new WarpProfile
        {
            ProfileId = "active-login-owner",
            RequestId = "telegram-panel.internal.login.active-owner",
            ContainerName = "active-login-owner-container",
            ContainerId = "active-login-owner-container-id",
            VolumeName = "active-login-owner-volume",
            HostPort = 42096,
            Status = "active",
            DesiredEnabled = true,
            Proxy = proxy
        };
        fixture.Db.WarpProfiles.Add(profile);
        await fixture.Db.SaveChangesAsync();

        using var ownerClaim = fixture.TemporaryWarpClaims.ClaimRequest(profile.RequestId);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.PrepareAsync(1604, "existing", proxy.Id));

        Assert.Contains("另一个账号首次连接流程", error.Message);
        Assert.False(fixture.Coordinator.HasState(1604));
    }

    [Fact]
    public async Task 全局WARP仍属另一临时创建流程时登录不会冻结该出口()
    {
        await using var fixture = await Fixture.CreateAsync();
        var proxy = await fixture.AddProxyAsync(OutboundProxyKinds.Warp);
        var profile = new WarpProfile
        {
            ProfileId = "active-global-login-owner",
            RequestId = "telegram-panel.internal.login.active-global-owner",
            ContainerName = "active-global-login-owner-container",
            ContainerId = "active-global-login-owner-container-id",
            VolumeName = "active-global-login-owner-volume",
            HostPort = 42097,
            Status = "active",
            DesiredEnabled = true,
            Proxy = proxy
        };
        fixture.Db.WarpProfiles.Add(profile);
        await fixture.Db.SaveChangesAsync();
        fixture.Configuration["Telegram:Proxy:Enabled"] = "true";
        fixture.Configuration["Telegram:Proxy:SourceMode"] =
            GlobalTelegramProxyConfiguration.ExistingSourceMode;
        fixture.Configuration["Telegram:Proxy:ProxyId"] = proxy.Id.ToString();

        using var ownerClaim = fixture.TemporaryWarpClaims.ClaimRequest(profile.RequestId);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Coordinator.PrepareAsync(1605, "global", null));

        Assert.Contains("另一个账号首次连接流程", error.Message);
        Assert.False(fixture.Coordinator.HasState(1605));
    }

    [Fact]
    public async Task 显式直连只有在用户明确选择后才会启用账号()
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddInactiveAccountAsync();

        var state = await fixture.Coordinator.PrepareAsync(
            1005,
            "direct",
            null);

        Assert.Null(state.Resolution.Proxy);
        Assert.False(state.Resolution.UseGlobalProxy);
        await fixture.Coordinator.CompleteAsync(1005, account.Id);

        var saved = await fixture.Db.Accounts.AsNoTracking().SingleAsync();
        Assert.True(saved.IsActive);
        Assert.Null(saved.ProxyId);
        Assert.False(saved.UseGlobalProxy);
    }

    [Fact]
    public async Task 全局策略使用登录开始时的代理快照并保存继承模式()
    {
        await using var fixture = await Fixture.CreateAsync(new Dictionary<string, string?>
        {
            ["Telegram:Proxy:Server"] = "127.0.0.9",
            ["Telegram:Proxy:Port"] = "1099",
            ["Telegram:Proxy:Username"] = "global-user"
        });
        var account = await fixture.AddInactiveAccountAsync();

        var state = await fixture.Coordinator.PrepareAsync(
            1006,
            "global",
            null);

        Assert.Equal("127.0.0.9", state.Resolution.Proxy?.Host);
        Assert.Equal(1099, state.Resolution.Proxy?.Port);
        await fixture.Coordinator.CompleteAsync(1006, account.Id);

        var saved = await fixture.Db.Accounts.AsNoTracking().SingleAsync();
        Assert.True(saved.IsActive);
        Assert.Null(saved.ProxyId);
        Assert.True(saved.UseGlobalProxy);
    }

    [Fact]
    public async Task 二维码重新生成复用首次创建的WARP且禁止中途切换出口()
    {
        await using var fixture = await Fixture.CreateAsync();
        var proxy = new ProxyConnectionOptions(
            701,
            "login-owned-warp",
            OutboundProxyKinds.Warp,
            OutboundProxyProtocols.Socks5,
            "127.0.0.1",
            1080,
            null,
            null,
            null);
        var frozen = new AccountLoginProxyState(
            1701,
            new AccountProxyBindingInput("existing", proxy.ProxyId),
            "warp_per_account",
            new AccountProxyResolution(proxy, false),
            proxy.ProxyId,
            null,
            null,
            DateTimeOffset.UtcNow);
        Assert.True(fixture.StateStore.TryAdd(frozen));

        using (var lease = fixture.Coordinator.ClaimFrozenState(
                   1701,
                   "warp_per_account",
                   null))
        {
            Assert.True(lease.State.CreatedAtUtc >= frozen.CreatedAtUtc);
            Assert.Same(frozen.Resolution, lease.State.Resolution);
            Assert.True(fixture.Coordinator.HasState(1701));
            Assert.False(fixture.StateStore.TryTakeExpired(
                DateTimeOffset.UtcNow.AddHours(1),
                out _));
        }

        var switchError = Assert.Throws<InvalidOperationException>(() =>
            fixture.Coordinator.ClaimFrozenState(1701, "direct", null));
        Assert.Contains("已经冻结", switchError.Message);

        using (fixture.Coordinator.ClaimFrozenState(
                   1701,
                   "warp_per_account",
                   null))
        {
            Assert.True(fixture.Coordinator.HasState(1701));
        }

        await fixture.Coordinator.AbandonAsync(1701);
        Assert.False(fixture.Coordinator.HasState(1701));
    }

    [Fact]
    public void 生命周期独占期间不能登记同ID新状态且失败后原子恢复()
    {
        var store = new AccountLoginProxyStateStore();
        var original = new AccountLoginProxyState(
            1702,
            new AccountProxyBindingInput("direct"),
            "direct",
            new AccountProxyResolution(null, false),
            null,
            null,
            null,
            DateTimeOffset.UtcNow);
        var replacement = original with { CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(1) };

        Assert.True(store.TryAdd(original));
        Assert.True(store.TryTakeForCompletion(1702, out var claimed));
        Assert.Same(original, claimed);
        Assert.False(store.TryAdd(replacement));
        Assert.True(store.RestoreClaimedState(original));
        Assert.True(store.Contains(1702));

        Assert.True(store.TryClaimExisting(1702, out var restored));
        Assert.Equal(original.LoginId, restored?.LoginId);
        Assert.Same(original.Resolution, restored?.Resolution);
        Assert.False(store.TryClaimExisting(1702, out _));
        store.ReleaseLoginClaim(1702);
    }

    [Fact]
    public async Task 扫码重试和保存以及手机号重登都保留首次实际参数()
    {
        await using var fixture = await Fixture.CreateAsync();
        var pool = new TelegramApiProfilePool(fixture.Configuration);
        var first = pool.PrepareLogin(null, "random");
        await fixture.Coordinator.PrepareAsync(1810, "direct", null, login: first);
        fixture.Configuration["Telegram:DefaultDeviceProfileKey"] = "windows-default";
        fixture.Configuration["Telegram:OfficialApiEnabled"] = "false";
        using (var retry = fixture.Coordinator.ClaimFrozenState(1810, "direct", null))
            Assert.Same(first, retry.State.Login);

        var info = new AccountInfo
        {
            Phone = "+12025550106", TelegramUserId = 106, ApiId = first.Api.ApiId, ApiHash = first.Api.ApiHash
        };
        using var lease = fixture.Coordinator.ClaimAuthorizedLogin(1810);
        Assert.NotNull(lease);
        Assert.Null(fixture.Coordinator.ClaimAuthorizedLogin(1810));
        Assert.Null(await fixture.Coordinator.ClaimLoginTargetAsync(1810, info.Phone, telegramUserId: 106));
        var account = await fixture.AccountManagement.SaveLoggedInAccountAsync(info, lease.State.Login);
        Assert.False(account.IsActive);
        await fixture.Coordinator.CompleteAsync(lease, account.Id, CancellationToken.None);
        Assert.False(fixture.Coordinator.HasState(1810));
        var stored = await fixture.Db.Accounts.AsNoTracking().SingleAsync();
        Assert.True(stored.IsActive);
        Assert.Equal(first.Device.Profile, TelegramDeviceBinding.ReadSnapshot(stored.DeviceProfileSnapshot));
        var sms = pool.PrepareLogin(stored, "windows-default", stored.Phone);
        Assert.Equal(first.Device, sms.Device);
        Assert.Equal(first.Api.ApiId, sms.Api.ApiId);
        Assert.Equal(first.Api.ApiHash, sms.Api.ApiHash);
        var updated = await fixture.AccountManagement.SaveLoggedInAccountAsync(info, sms);
        Assert.Equal(stored.Id, updated.Id);
        Assert.Equal(stored.DeviceProfileSnapshot, updated.DeviceProfileSnapshot);
    }

    [Theory]
    [InlineData(false, "8613800000000", 123)]
    [InlineData(true, "8613800000000", 456)]
    [InlineData(true, "12025550107", 123)]
    [InlineData(true, "12025550107", 456)]
    public async Task 扫码未选原账号或身份不一致时保留原设备和在线状态(bool chooseExisting, string phone, long userId)
    {
        await using var fixture = await Fixture.CreateAsync();
        var existing = await fixture.AddInactiveAccountAsync();
        existing.IsActive = true;
        existing.UserId = 123;
        TelegramDeviceBinding.Create(fixture.Configuration, new(existing.ApiId, existing.ApiHash) { Platform = "desktop" },
            "windows-default").Bind(existing);
        await fixture.Db.SaveChangesAsync();
        var login = new TelegramApiProfilePool(fixture.Configuration).PrepareLogin(chooseExisting ? existing : null, "random");
        await fixture.Coordinator.PrepareAsync(1811, "direct", null, login: login);
        var info = new AccountInfo
        {
            Phone = phone, TelegramUserId = userId, ApiId = login.Api.ApiId, ApiHash = login.Api.ApiHash
        };
        var response = await InvokeApiAsync("BuildQrLoginResponseAsync", new QrLoginResult(true, 1811, "authorized", null, Account: info),
            fixture.AccountService, fixture.AccountManagement, fixture.Coordinator, fixture.Configuration, null, CancellationToken.None);
        var failed = Assert.IsType<AccountQrLoginResponseDto>(((IValueHttpResult)response).Value);
        Assert.False(failed.Success);
        Assert.False(fixture.Coordinator.HasState(1811));
        var reloaded = await fixture.Db.Accounts.AsNoTracking().SingleAsync();
        Assert.True(reloaded.IsActive);
        Assert.DoesNotContain(existing.Id, fixture.ClientPool.StrictlyRemovedAccountIds);
        Assert.Equal(existing.DeviceProfileSnapshot, reloaded.DeviceProfileSnapshot);
        Assert.Equal(existing.SessionPath, reloaded.SessionPath);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task 扫码回调只提交匹配账号的临时文件并回收登录状态(bool matches, bool hasFile)
    {
        var root = Directory.CreateTempSubdirectory("panel-device-qr-");
        await using var fixture = await Fixture.CreateAsync(new Dictionary<string, string?>
        {
            ["Telegram:SessionsPath"] = root.FullName
        });
        var account = await fixture.AddInactiveAccountAsync();
        account.UserId = 202;
        account.IsActive = true;
        account.UseGlobalProxy = false;
        var device = TelegramDeviceBinding.Create(fixture.Configuration, new(account.ApiId, account.ApiHash) { Platform = "android" }, "random");
        device.Bind(account);
        var target = Path.Combine(root.FullName, account.Phone + ".session");
        account.SessionPath = target;
        await fixture.Db.SaveChangesAsync();
        var login = new TelegramApiProfilePool(fixture.Configuration).PrepareLogin(account, "windows-default");
        var loginId = matches ? 1812 : 1813;
        var info = new AccountInfo
        {
            Phone = account.Phone, TelegramUserId = matches ? 202 : 203, ApiId = account.ApiId, ApiHash = account.ApiHash
        };
        var temporary = Path.Combine(root.FullName, ".qr-login-test.session");
        try
        {
            await File.WriteAllTextAsync(target, "previous");
            if (hasFile)
                await File.WriteAllTextAsync(temporary, "authorized");
            await fixture.Coordinator.PrepareAsync(loginId, "direct", null, login: login);
            // 模拟二维码已经授权、临时客户端已经断开，后续使用真实保存和清理流程。
            var sessionType = typeof(AccountService).GetNestedType("QrLoginSession", BindingFlags.NonPublic)!;
            var session = Activator.CreateInstance(sessionType, loginId, temporary, account.ApiId, account.ApiHash,
                new CancellationTokenSource(), true)!;
            sessionType.GetProperty("Account")!.SetValue(session, info);
            sessionType.GetProperty("Status")!.SetValue(session, "authorized");
            var sessions = (System.Collections.IDictionary)typeof(AccountService)
                .GetField("QrLoginSessions", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            sessions.Add(loginId, session);
            var result = await fixture.AccountService.PollQrLoginAsync(loginId);
            Assert.True(result.Success);
            Assert.Equal("previous", await File.ReadAllTextAsync(target));
            var response = await InvokeApiAsync("BuildQrLoginResponseAsync", result, fixture.AccountService,
                fixture.AccountManagement, fixture.Coordinator, fixture.Configuration, null, CancellationToken.None);
            var dto = Assert.IsType<AccountQrLoginResponseDto>(((IValueHttpResult)response).Value);
            Assert.Equal(matches && hasFile, dto.Success);
            Assert.Equal(matches && hasFile ? "authorized" : "previous", await File.ReadAllTextAsync(target));
            Assert.Single(root.EnumerateFiles());
            Assert.False(sessions.Contains(loginId));
            Assert.False(fixture.Coordinator.HasState(loginId));
            var saved = await fixture.Db.Accounts.AsNoTracking().SingleAsync();
            Assert.True(saved.IsActive);
            Assert.Equal(device.Profile, TelegramDeviceBinding.ReadSnapshot(saved.DeviceProfileSnapshot));
        }
        finally
        {
            await fixture.AccountService.CancelQrLoginAsync(loginId);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task 手机号重登核对身份后才替换会话并保留原设备()
    {
        var root = Directory.CreateTempSubdirectory("panel-device-phone-");
        await using var fixture = await Fixture.CreateAsync(new Dictionary<string, string?>
        {
            ["Telegram:SessionsPath"] = root.FullName
        });
        const int loginId = 1820;
        var service = Assert.IsType<AccountService>(fixture.AccountService);
        var account = await fixture.AddInactiveAccountAsync();
        account.UserId = 202;
        account.SessionPath = Path.Combine(root.FullName, account.Phone + ".session");
        var device = TelegramDeviceBinding.ForAccount(account, fixture.Configuration);
        device.Bind(account);
        await fixture.Db.SaveChangesAsync();
        var login = TelegramLoginParameters.ForExisting(account, fixture.Configuration, account.Phone);
        var info = new AccountInfo
        {
            Phone = account.Phone, TelegramUserId = account.UserId, ApiId = account.ApiId, ApiHash = account.ApiHash
        };
        try
        {
            await File.WriteAllTextAsync(account.SessionPath, "previous");
            await fixture.Coordinator.PrepareAsync(loginId, "direct", null, login: login);
            await fixture.Coordinator.QuiesceExistingAccountAsync(loginId, account.Phone);
            var candidate = service.PreparePhoneSession(loginId, login, account.SessionPath, deferSave: true);
            Assert.Equal("previous", await File.ReadAllTextAsync(candidate));
            await File.WriteAllTextAsync(candidate, "authorized");
            Assert.Equal("previous", await File.ReadAllTextAsync(account.SessionPath));

            var response = await InvokeApiAsync("BuildLoginResponseAsync", loginId, new LoginResult(true, null, null, info),
                service, fixture.AccountManagement, fixture.Coordinator, fixture.Configuration, null, CancellationToken.None);
            var dto = Assert.IsType<AccountLoginResponseDto>(((IValueHttpResult)response).Value);
            Assert.True(dto.Success, dto.Message);
            Assert.Equal("authorized", await File.ReadAllTextAsync(account.SessionPath));
            Assert.Single(root.EnumerateFiles());
            var saved = await fixture.Db.Accounts.AsNoTracking().SingleAsync();
            Assert.True(saved.IsActive);
            Assert.Equal(device.Profile, TelegramDeviceBinding.ReadSnapshot(saved.DeviceProfileSnapshot));
        }
        finally
        {
            await fixture.Coordinator.AbandonAsync(loginId);
            await service.ReleaseClientStrictAsync(loginId);
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 手机号重登取消或数据库写入失败时保留旧会话(bool cancel)
    {
        var root = Directory.CreateTempSubdirectory("panel-device-phone-rollback-");
        await using var fixture = await Fixture.CreateAsync();
        const int loginId = 1821;
        var service = Assert.IsType<AccountService>(fixture.AccountService);
        var account = await fixture.AddInactiveAccountAsync();
        var target = Path.Combine(root.FullName, account.Phone + ".session");
        account.SessionPath = target;
        var login = TelegramLoginParameters.ForExisting(account, fixture.Configuration, account.Phone);
        const string oldSession = "SQLite format 3\0original";
        try
        {
            await File.WriteAllTextAsync(target, oldSession);
            await fixture.Coordinator.PrepareAsync(loginId, "direct", null, login: login);
            var candidate = service.PreparePhoneSession(loginId, login, target, deferSave: true);
            Assert.False(File.Exists(candidate));
            await File.WriteAllTextAsync(candidate, "new");
            Assert.Equal(oldSession, await File.ReadAllTextAsync(target));
            if (cancel)
                await fixture.Coordinator.AbandonAsync(loginId);
            else
                await Assert.ThrowsAsync<DbUpdateException>(() => service.SavePhoneLoginAsync(loginId, () =>
                {
                    Assert.Equal("new", File.ReadAllText(target));
                    throw new DbUpdateException("模拟保存失败");
                }));

            Assert.Equal(oldSession, await File.ReadAllTextAsync(target));
            Assert.Single(root.EnumerateFiles());
        }
        finally
        {
            await fixture.Coordinator.AbandonAsync(loginId);
            await service.ReleaseClientStrictAsync(loginId);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task 编辑账号可改备注但不能清空或替换固定画像()
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddInactiveAccountAsync();
        var device = TelegramDeviceBinding.Create(fixture.Configuration, new(account.ApiId, account.ApiHash) { Platform = "android" }, "random");
        device.Bind(account);
        await fixture.Db.SaveChangesAsync();
        foreach (var key in new[] { "", "windows-default" })
        {
            var rejected = await InvokeApiAsync("UpdateAccountAsync", account.Id,
                new UpdateAccountRequestDto("被拒绝", null, null, key), fixture.AccountManagement);
            Assert.Equal(400, ((IStatusCodeHttpResult)rejected).StatusCode);
        }
        var response = await InvokeApiAsync("UpdateAccountAsync", account.Id,
            new UpdateAccountRequestDto("新备注", null, null, null), fixture.AccountManagement);
        var details = Assert.IsType<AccountDetailDto>(((IValueHttpResult)response).Value);
        Assert.Equal("新备注", details.Remark);
        Assert.Equal(device.Profile, details.DeviceProfile);
        Assert.Equal("random", details.DeviceProfileKey);
    }

    [Fact]
    public async Task 快照损坏时账号详情仍能展示错误并保存备注且禁止重登()
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddInactiveAccountAsync();
        account.DeviceProfileSnapshot = "{}";
        await fixture.Db.SaveChangesAsync();
        var response = await InvokeApiAsync("UpdateAccountAsync", account.Id,
            new UpdateAccountRequestDto("可正常保存", null, null, null), fixture.AccountManagement);
        var details = Assert.IsType<AccountDetailDto>(((IValueHttpResult)response).Value);
        Assert.Null(details.DeviceProfile);
        Assert.Contains("快照损坏", details.DeviceProfileError);
        var stored = await fixture.Db.Accounts.AsNoTracking().SingleAsync();
        Assert.Equal("可正常保存", stored.Remark);
        Assert.Equal("{}", stored.DeviceProfileSnapshot);
        Assert.Throws<InvalidOperationException>(() => TelegramLoginParameters.ForExisting(stored, fixture.Configuration));
    }

    [Fact]
    public async Task 手动登录首次连接会冻结设备指纹Key()
    {
        await using var fixture = await Fixture.CreateAsync(new Dictionary<string, string?>
        {
            ["Telegram:DefaultDeviceProfileKey"] = "custom-android",
            ["Telegram:DeviceProfiles:0:Key"] = "custom-android",
            ["Telegram:DeviceProfiles:0:Name"] = "Custom Android",
            ["Telegram:DeviceProfiles:0:Family"] = "android",
            ["Telegram:DeviceProfiles:0:AppVersion"] = "99.1",
            ["Telegram:DeviceProfiles:0:DeviceModel"] = "Custom Phone",
            ["Telegram:DeviceProfiles:0:SystemVersion"] = "Android 99",
            ["Telegram:DeviceProfiles:0:SystemLangCode"] = "zh-CN",
            ["Telegram:DeviceProfiles:0:LangCode"] = "zh",
            ["Telegram:DeviceProfiles:0:Enabled"] = "true"
        });

        var state = await fixture.Coordinator.PrepareAsync(
            1801,
            "direct",
            null,
            CancellationToken.None,
            "custom-android");

        Assert.Equal("custom-android", state.DeviceProfileKey);
        Assert.Equal("custom-android", fixture.Coordinator.GetDeviceProfileKey(1801));

        await fixture.Coordinator.AbandonAsync(1801);
        Assert.False(fixture.Coordinator.HasState(1801));
    }

    [Fact]
    public async Task 手动登录首次连接允许随机设备指纹Key()
    {
        await using var fixture = await Fixture.CreateAsync();

        var state = await fixture.Coordinator.PrepareAsync(
            1802,
            "direct",
            null,
            CancellationToken.None,
            TelegramDeviceProfileCatalog.RandomProfileKey);

        Assert.Equal(TelegramDeviceProfileCatalog.RandomProfileKey, state.DeviceProfileKey);
        Assert.Equal(TelegramDeviceProfileCatalog.RandomProfileKey, fixture.Coordinator.GetDeviceProfileKey(1802));

        await fixture.Coordinator.AbandonAsync(1802);
        Assert.False(fixture.Coordinator.HasState(1802));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        private Fixture(
            SqliteConnection connection,
            AppDbContext db,
            IConfigurationRoot configuration,
            AccountLoginProxyStateStore stateStore,
            AccountLoginProxyCoordinator coordinator,
            StubClientPool clientPool,
            TemporaryWarpClaimStore temporaryWarpClaims,
            StubManagedWarpProvisioner managedWarp,
            IAccountService accountService,
            AccountManagementService accountManagement)
        {
            _connection = connection;
            Db = db;
            Configuration = configuration;
            StateStore = stateStore;
            Coordinator = coordinator;
            ClientPool = clientPool;
            TemporaryWarpClaims = temporaryWarpClaims;
            ManagedWarp = managedWarp;
            AccountService = accountService;
            AccountManagement = accountManagement;
        }

        public AppDbContext Db { get; }
        public IConfigurationRoot Configuration { get; }
        public AccountLoginProxyStateStore StateStore { get; }
        public AccountLoginProxyCoordinator Coordinator { get; }
        public StubClientPool ClientPool { get; }
        public TemporaryWarpClaimStore TemporaryWarpClaims { get; }
        public StubManagedWarpProvisioner ManagedWarp { get; }
        public IAccountService AccountService { get; }
        public AccountManagementService AccountManagement { get; }

        public static async Task<Fixture> CreateAsync(
            IEnumerable<KeyValuePair<string, string?>>? values = null)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>()
                    .UseSqlite(connection)
                    .Options);
            await db.Database.EnsureCreatedAsync();

            var configurationBuilder = new ConfigurationBuilder();
            configurationBuilder.AddInMemoryCollection(
                values ?? Array.Empty<KeyValuePair<string, string?>>());
            var configuration = configurationBuilder.Build();
            var pool = new StubClientPool();
            var probe = new ProxyEgressProbeService();
            var stateStore = new AccountLoginProxyStateStore();
            var temporaryWarpClaims = new TemporaryWarpClaimStore();
            var proxyManagement = new ProxyManagementService(
                db,
                pool,
                probe,
                NullLogger<ProxyManagementService>.Instance,
                configuration,
                temporaryWarpClaims,
                stateStore);
            var accountManagement = new AccountManagementService(
                new AccountRepository(db),
                new ChannelRepository(db),
                new GroupRepository(db),
                pool,
                configuration,
                NullLogger<AccountManagementService>.Instance,
                proxyManagement,
                new SessionPathResolver(configuration));
            var accountService = new AccountService(
                pool,
                NullLogger<AccountService>.Instance,
                configuration);
            var managedWarp = new StubManagedWarpProvisioner(db, temporaryWarpClaims);
            var coordinator = new AccountLoginProxyCoordinator(
                stateStore,
                proxyManagement,
                accountManagement,
                accountService,
                temporaryWarpClaims,
                configuration,
                NullLogger<AccountLoginProxyCoordinator>.Instance,
                managedWarp);

            return new Fixture(
                connection,
                db,
                configuration,
                stateStore,
                coordinator,
                pool,
                temporaryWarpClaims,
                managedWarp,
                accountService,
                accountManagement);
        }

        public async Task<OutboundProxy> AddProxyAsync(string kind)
        {
            var proxy = new OutboundProxy
            {
                Name = $"login-{kind}",
                Kind = kind,
                Protocol = OutboundProxyProtocols.Socks5,
                Host = "127.0.0.1",
                Port = 1080,
                IsEnabled = true,
                TestStatus = "unknown",
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            };
            Db.OutboundProxies.Add(proxy);
            await Db.SaveChangesAsync();
            return proxy;
        }

        public async Task<OutboundProxy> AddActiveWarpProxyAsync(string name)
        {
            var proxy = await AddProxyAsync(OutboundProxyKinds.Warp);
            proxy.Name = name;
            proxy.WarpProfile = new WarpProfile
            {
                ProfileId = $"profile-{name}",
                RequestId = $"request-{name}",
                ContainerName = $"container-{name}",
                ContainerId = $"container-id-{name}",
                VolumeName = $"volume-{name}",
                HostPort = 42000 + proxy.Id,
                Status = "active",
                DesiredEnabled = true,
                Proxy = proxy
            };
            await Db.SaveChangesAsync();
            return proxy;
        }

        public async Task<Account> AddInactiveAccountAsync()
        {
            var account = new Account
            {
                Phone = "8613800000000",
                SessionPath = "sessions/8613800000000.session",
                ApiId = 12345,
                ApiHash = "0123456789abcdef0123456789abcdef",
                IsActive = false,
                CreatedAt = DateTime.UtcNow
            };
            Db.Accounts.Add(account);
            await Db.SaveChangesAsync();
            return account;
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class StubManagedWarpProvisioner(AppDbContext db, TemporaryWarpClaimStore claims) : IManagedWarpProvisioner
    {
        public HashSet<int> UnavailableProxyIds { get; } = new();
        public List<string> Requests { get; } = new();
        public List<int> Stopped { get; } = new();
        public int ReleaseCount { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? WaitForProvision { get; set; }
        public Exception? ProvisionError { get; set; }
        public Exception? StopError { get; set; }

        public Task<ManagedWarpAvailability> GetAvailabilityAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ManagedWarpAvailability(true, null));

        public async Task<ManagedWarpProxyLease> ProvisionAsync(string name, string requestId, bool acceptTerms,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(requestId);
            Started.TrySetResult();
            if (WaitForProvision != null) await WaitForProvision.Task.WaitAsync(cancellationToken);
            if (ProvisionError != null) throw ProvisionError;
            return await AcquireAsync((await AddManagedProxyAsync()).Id, cancellationToken);
        }

        public async Task<OutboundProxy> AddManagedProxyAsync()
        {
            var proxy = new OutboundProxy
            {
                Name = "轻量测试出口",
                Kind = "wireguard_warp",
                ManagedWgcfProfile = "web-" + Guid.NewGuid().ToString("N"),
                Protocol = "socks5",
                Host = "127.0.0.1",
                Port = 42000 + await db.OutboundProxies.CountAsync(),
                Username = "user",
                Password = "password",
                IsEnabled = true,
                TestStatus = "ok",
                EgressIp = "203.0.113.1",
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            };
            db.OutboundProxies.Add(proxy);
            await db.SaveChangesAsync();
            return proxy;
        }

        public async Task<ManagedWarpProxyLease> AcquireAsync(int proxyId, CancellationToken cancellationToken = default)
        {
            if (UnavailableProxyIds.Contains(proxyId))
                throw new InvalidOperationException("运行器档案尚未就绪");
            var proxy = await db.OutboundProxies.SingleAsync(x => x.Id == proxyId, cancellationToken);
            var claim = claims.ClaimManagedProfile(proxy.ManagedWgcfProfile!);
            return new ManagedWarpProxyLease(proxy, claim.Token, new ReleaseAction(() =>
            {
                claim.Dispose();
                ReleaseCount++;
            }));
        }

        public Task StopUnboundAsync(int proxyId, string? claimToken = null, CancellationToken cancellationToken = default)
        {
            if (StopError != null) return Task.FromException(StopError);
            Stopped.Add(proxyId);
            return Task.CompletedTask;
        }

        private sealed class ReleaseAction(Action action) : IDisposable
        {
            public void Dispose() => action();
        }
    }

    private sealed class CancelDuringLogin(Fixture fixture, CancellationTokenSource cancel)
        : AccountService(fixture.ClientPool, NullLogger<AccountService>.Instance, fixture.Configuration), IAccountService
    {
        public int LoginId { get; private set; }

        Task<LoginResult> IAccountService.StartLoginAsync(int accountId, string phone,
            AccountProxyResolution proxyResolution, TelegramLoginParameters login)
        {
            LoginId = accountId;
            cancel.Cancel();
            return Task.FromResult(new LoginResult(false, "code", null));
        }

        Task<QrLoginResult> IAccountService.StartQrLoginAsync(int loginId,
            AccountProxyResolution proxyResolution, TelegramLoginParameters login)
        {
            LoginId = loginId;
            cancel.Cancel();
            return Task.FromResult(new QrLoginResult(false, loginId, "pending", null));
        }
    }

    private sealed class StubClientPool : ITelegramClientPool
    {
        public int ActiveClientCount => 0;
        public List<int> RemovedAccountIds { get; } = new();
        public List<int> StrictlyRemovedAccountIds { get; } = new();
        public Exception? StrictRemoveError { get; set; }

        public Task<Client> GetOrCreateClientAsync(
            int accountId,
            int apiId,
            string apiHash,
            string sessionPath,
            string? sessionKey = null,
            string? phoneNumber = null,
            long? userId = null) =>
            throw new NotSupportedException();

        public Client? GetClient(int accountId) => null;
        public Task RemoveClientAsync(int accountId)
        {
            RemovedAccountIds.Add(accountId);
            return Task.CompletedTask;
        }

        public Task RemoveClientStrictAsync(int accountId)
        {
            StrictlyRemovedAccountIds.Add(accountId);
            return StrictRemoveError == null
                ? Task.CompletedTask
                : Task.FromException(StrictRemoveError);
        }

        public Task RemoveAllClientsAsync() => Task.CompletedTask;
        public bool IsClientConnected(int accountId) => false;
    }

    private sealed class CountingProxyResolver : IAccountProxyResolver
    {
        public int CallCount { get; private set; }

        public Task<AccountProxyResolution> ResolveAsync(
            int accountId,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            throw new InvalidOperationException("显式登录路由不应查询账号代理");
        }
    }
}
