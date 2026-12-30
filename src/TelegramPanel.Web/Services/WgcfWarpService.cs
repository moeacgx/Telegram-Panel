using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.Services.Proxy;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Data;
using OutboundProxy = TelegramPanel.Data.Entities.OutboundProxy;

namespace TelegramPanel.Web.Services;

public sealed record WgcfProfileDto(string Profile, string Name, string Phase, bool Registered,
    bool Generated, bool Desired, string Runtime, int? ProxyId, int AccountCount,
    string TestStatus, string? EgressIp, string? Error)
{
    public bool PoolEligible { get; init; }
    public bool ShareEligible { get; init; }
    public bool IsGlobal { get; init; }
    public int UsageCount { get; init; }
    public DateTime? LastTestedAtUtc { get; init; }
    public int? LastLatencyMs { get; init; }
}
public sealed record WgcfEnvironmentDto(bool Available, string? Reason, IReadOnlyList<WgcfProfileDto> Profiles);

/// <summary>在主容器内托管轻量出口；注册材料仅保存在私有持久目录。</summary>
public sealed partial class WgcfWarpService : BackgroundService, IManagedWarpProvisioner, IManagedWarpRecovery
{
    private const int MaxProfiles = 100;

    private sealed record Entry(string Profile, string Name, string Phase, string? Error = null)
    {
        public string? RequestId { get; init; }
        public bool Temporary { get; init; }
        public bool StopRequested { get; init; }
        public bool Deleting { get; init; }
        public string? TelegramCheckTarget { get; init; }
        public int IdleFailureRounds { get; init; }
    }
    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _configuration;
    private readonly ILogger<WgcfWarpService> _logger;
    private readonly string _root;
    private readonly string _script = Path.Combine(AppContext.BaseDirectory, "wgcf-warp", "warpctl.py");
    private readonly Func<bool> _hasDependencies;
    private readonly Func<IEnumerable<string>, CancellationToken, Task>? _runCommand;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private readonly SemaphoreSlim _toolLock = new(1, 1);
    private readonly object _persistLock = new();
    private volatile bool _supervisorReady;
    private readonly WgcfWireproxyResources _resources;
    private string? _resourceError;
    private readonly TemporaryWarpClaimStore _claims;
    private readonly CancellationToken _applicationStopping;
    private readonly ConcurrentDictionary<string, string> _queueTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _pendingTemporary = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TemporaryWarpClaimStore.ManagedProfileClaim> _queuedClaims = new(StringComparer.Ordinal);

    public WgcfWarpService(IServiceScopeFactory scopes, IConfiguration configuration,
        IWebHostEnvironment environment, ILogger<WgcfWarpService> logger)
        : this(scopes, configuration, environment, logger, null, null) { }

    internal WgcfWarpService(IServiceScopeFactory scopes, IConfiguration configuration,
        IWebHostEnvironment environment, ILogger<WgcfWarpService> logger,
        Func<bool>? hasDependencies, Func<IEnumerable<string>, CancellationToken, Task>? runCommand)
    {
        _scopes = scopes;
        _configuration = configuration;
        _resources = new WgcfWireproxyResources(configuration);
        _resourceError = _resources.Error;
        _logger = logger;
        _root = Path.Combine(StoragePathResolver.ResolveWritableRoot(configuration, environment), "wgcf-warp");
        _hasDependencies = hasDependencies ?? (() => OperatingSystem.IsLinux() && File.Exists(_script)
            && File.Exists("/usr/bin/python3") && File.Exists("/usr/local/bin/wgcf") && File.Exists("/usr/local/bin/wireproxy"));
        _runCommand = runCommand;
        using var scope = scopes.CreateScope();
        _claims = scope.ServiceProvider.GetService<TemporaryWarpClaimStore>() ?? new TemporaryWarpClaimStore();
        _applicationStopping = scope.ServiceProvider.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? default;
    }

    public Task<ManagedWarpAvailability> GetAvailabilityAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new ManagedWarpAvailability(UnavailableReason == null, UnavailableReason));

    public async Task<ManagedWarpProxyLease> ProvisionAsync(string name, string requestId, bool acceptTerms,
        CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        if (!acceptTerms) throw new ArgumentException("请先阅读并接受 Cloudflare WARP 条款");
        if (!requestId.StartsWith("telegram-panel.internal.", StringComparison.Ordinal))
            throw new ArgumentException("首次连接创建必须使用内部操作标识");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(requestId));
        var profile = "web-" + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
        name = ValidateName(name);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _applicationStopping);
        var ct = lifetime.Token;
        var claim = _claims.ClaimManagedProfile(profile);
        var queued = false;
        try
        {
            await _stateLock.WaitAsync(ct);
            try
            {
                if (_entries.TryGetValue(profile, out var old) && (!old.Temporary || old.RequestId != requestId))
                    throw new InvalidOperationException("出口操作归属不一致");
                if (old?.Deleting == true)
                    throw new InvalidOperationException("档案正在删除，请完成删除后发起新的创建请求");
                if (_pendingTemporary.ContainsKey(profile))
                    throw new InvalidOperationException("原出口创建或取消仍在收尾，请稍后重试");
                if (old == null && _entries.Count >= MaxProfiles) throw new InvalidOperationException($"轻量出口档案已达到 {MaxProfiles} 份上限");
                await EnsureUnboundAsync(profile, ct);
                _queueTokens[profile] = claim.Token;
                _pendingTemporary[profile] = 0;
                Persist(new Entry(profile, old?.Name ?? name, "creating") { Temporary = true, RequestId = requestId });
                _queue.Writer.TryWrite(profile);
                queued = true;
            }
            finally { _stateLock.Release(); }
            var proxy = await WaitForFirstExitAsync(profile, claim.Token, ct);
            ct.ThrowIfCancellationRequested();
            return new ManagedWarpProxyLease(proxy, claim.Token, claim);
        }
        catch
        {
            // 队列任务可能仍在运行，先保存停止意图，最终完成也不能遗留活动出口。
            if (queued)
            {
                try { await RequestStopAsync(profile, claim.Token); }
                catch (Exception) { _logger.LogWarning("临时轻量出口停止待重试，材料和停止意图已保留"); }
            }
            claim.Dispose();
            throw;
        }
    }

    private async Task<OutboundProxy> WaitForFirstExitAsync(string profile, string claimToken, CancellationToken ct)
    {
        // 只有首连请求持有这份租约。等待和反复验证都在单读者创建队列之外进行。
        while (GetEntry(profile).Phase == "creating") await Task.Delay(200, ct);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var entry = GetEntry(profile);
            if (entry.Phase == "failed") throw new InvalidOperationException(entry.Error);
            if (entry.StopRequested || entry.Deleting || entry.Phase == "stopped")
                throw new InvalidOperationException("轻量出口已停止，首次连接已取消");

            OutboundProxy proxy;
            await using (var scope = _scopes.CreateAsyncScope())
            {
                proxy = await scope.ServiceProvider.GetRequiredService<AppDbContext>().OutboundProxies
                    .AsNoTracking().SingleAsync(x => x.ManagedWgcfProfile == profile, ct);
            }
            if (!proxy.IsEnabled) throw new InvalidOperationException("轻量出口已停用，首次连接已取消");
            if (ToDto(entry, proxy, claimToken).ShareEligible) return proxy;

            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            await MaintainProxyAsync(proxy, false, ct, claimToken);
        }
    }

    public async Task<ManagedWarpProxyLease> AcquireAsync(int proxyId, CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        await using var scope = _scopes.CreateAsyncScope();
        var proxy = await scope.ServiceProvider.GetRequiredService<AppDbContext>().OutboundProxies.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == proxyId, cancellationToken) ?? throw new KeyNotFoundException("代理不存在");
        var profile = proxy.ManagedWgcfProfile ?? throw new ArgumentException("该代理不是轻量 WARP");
        var claim = _claims.ClaimManagedProfile(profile);
        try
        {
            var current = await scope.ServiceProvider.GetRequiredService<AppDbContext>().OutboundProxies.AsNoTracking()
                .Where(x => x.Id == proxyId).Select(x => new { Proxy = x, AccountCount = x.Accounts.Count })
                .SingleAsync(cancellationToken);
            proxy = current.Proxy;
            var entry = GetEntry(profile);
            // 取得租约后按展示相同的资格复核，仅排除本次持有的 claim。
            if (!ToDto(entry, proxy, claim.Token, current.AccountCount).PoolEligible)
                throw new InvalidOperationException("轻量出口已被占用或尚未就绪");
            return new ManagedWarpProxyLease(proxy, claim.Token, claim);
        }
        catch { claim.Dispose(); throw; }
    }

    public async Task StopUnboundAsync(int proxyId, string? claimToken = null, CancellationToken cancellationToken = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var profile = await scope.ServiceProvider.GetRequiredService<AppDbContext>().OutboundProxies.AsNoTracking()
            .Where(x => x.Id == proxyId).Select(x => x.ManagedWgcfProfile).SingleOrDefaultAsync(cancellationToken);
        if (profile == null) return;
        RejectForeignClaim(profile, claimToken);
        using var claim = _claims.OwnsManagedProfile(profile, claimToken)
            ? null : _claims.ClaimManagedProfile(profile);
        await EnsureUnboundAsync(profile, cancellationToken);
        await RequestStopAsync(profile, claim?.Token ?? claimToken);
    }

    public async Task<ManagedWarpProxyLease> AcquireSharedAsync(int proxyId, CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var proxy = await db.OutboundProxies.AsNoTracking().SingleOrDefaultAsync(x => x.Id == proxyId, cancellationToken)
            ?? throw new KeyNotFoundException("代理不存在");
        var profile = proxy.ManagedWgcfProfile ?? throw new ArgumentException("该代理不是轻量 WARP");
        var claim = _claims.ClaimManagedProfile(profile);
        try
        {
            proxy = await db.OutboundProxies.AsNoTracking().SingleAsync(x => x.Id == proxyId, cancellationToken);
            if (!ToDto(GetEntry(profile), proxy, claim.Token).ShareEligible)
                throw new InvalidOperationException("出口尚未就绪或首次连接尚未完成，请稍后重试");
            return new ManagedWarpProxyLease(proxy, claim.Token, claim);
        }
        catch { claim.Dispose(); throw; }
    }

    private void RejectForeignClaim(string profile, string? token = null)
    {
        if (_claims.IsManagedProfileClaimed(profile) && !_claims.OwnsManagedProfile(profile, token))
            throw new ProxyInUseException("轻量 WARP 正被首次连接或绑定流程占用");
    }

    private async Task EnsureUnboundAsync(string profile, CancellationToken ct)
    {
        if (await HasBindingAsync(profile, includeHistory: false, ct))
            throw new ProxyInUseException("轻量出口已被账号或全局代理使用");
    }

    private async Task RequestStopAsync(string profile, string? token)
    {
        await _stateLock.WaitAsync();
        try
        {
            if (!_entries.TryGetValue(profile, out var entry)) return;
            Persist(entry with { StopRequested = true });
        }
        finally { _stateLock.Release(); }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        try
        {
            await _toolLock.WaitAsync(timeout.Token);
            try { await StopProfileAsync(profile, token, timeout.Token); }
            finally { _toolLock.Release(); }
        }
        catch (Exception)
        {
            _logger.LogWarning("临时轻量出口停止尚未确认，运行器将继续按停止意图收尾");
            throw new InvalidOperationException("轻量出口停止尚未确认，请保留租约并重试清理");
        }
    }

    private async Task StopProfileAsync(string profile, string? token, CancellationToken ct)
    {
        await EnsureUnboundAsync(profile, ct);
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await db.OutboundProxies.AnyAsync(x => x.ManagedWgcfProfile == profile, ct))
            await scope.ServiceProvider.GetRequiredService<ProxyManagementService>().SetManagedWgcfEnabledAsync(profile, false, ct, token);
        if (Directory.Exists(Path.Combine(_root, profile)))
        {
            await CommandAsync(new[] { "stop", profile }, ct);
            await WaitRuntimeAsync(profile, "stopped", ct);
        }
        var entry = GetEntry(profile);
        var reason = entry.IdleFailureRounds >= MaxIdleFailureRounds
            ? $"空闲出口连续 {MaxIdleFailureRounds} 轮巡检重连失败，已自动停止，可手动启动" : null;
        Persist(entry with { Phase = "stopped", StopRequested = true, Error = reason, IdleFailureRounds = 0 });
    }

    private bool HasDependencies => _hasDependencies();
    private string? UnavailableReason => _resourceError ?? (!HasDependencies
        ? "当前运行环境缺少轻量 WARP 依赖，请更新 Docker 镜像"
        : !_supervisorReady ? "运行器正在启动或恢复" : null);

    public async Task<WgcfEnvironmentDto> ListAsync(CancellationToken ct)
    {
        // 恢复流程先保存检测结果、再发布就绪状态。先取阶段快照，避免新阶段配上旧检测结果。
        var profiles = await ReadProfilesAsync(_entries.Values.OrderBy(x => x.Name).ToArray(), ct);
        var reason = UnavailableReason;
        return new(reason == null, reason, profiles);
    }

    private async Task<WgcfProfileDto> ReadProfileAsync(string profile, CancellationToken ct) =>
        (await ReadProfilesAsync([GetEntry(profile)], ct)).Single();

    private async Task<IReadOnlyList<WgcfProfileDto>> ReadProfilesAsync(Entry[] entries, CancellationToken ct)
    {
        if (entries.Length == 0) return [];
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var query = db.OutboundProxies.AsNoTracking().Where(x => x.ManagedWgcfProfile != null);
        if (entries.Length == 1)
        {
            var profile = entries[0].Profile;
            query = query.Where(x => x.ManagedWgcfProfile == profile);
        }
        var proxies = await query.Select(x => new
        {
            x.ManagedWgcfProfile,
            Proxy = new OutboundProxy
            {
                Id = x.Id, Name = x.Name, IsEnabled = x.IsEnabled, TestStatus = x.TestStatus,
                EgressIp = x.EgressIp, LastError = x.LastError, FirstBoundAtUtc = x.FirstBoundAtUtc,
                LastTestedAtUtc = x.LastTestedAtUtc, LastLatencyMs = x.LastLatencyMs
            },
            AccountCount = x.Accounts.Count
        }).ToDictionaryAsync(x => x.ManagedWgcfProfile!, ct);
        var globalId = GlobalTelegramProxyConfiguration.GetSelectedProxyId(_configuration);
        var globalCount = proxies.Values.Any(x => x.Proxy.Id == globalId)
            ? await db.Accounts.CountAsync(x => x.ProxyId == null && x.UseGlobalProxy, ct) : 0;
        var profiles = new List<WgcfProfileDto>(entries.Length);
        foreach (var entry in entries)
        {
            var item = proxies.GetValueOrDefault(entry.Profile);
            var dto = ToDto(entry, item?.Proxy, accountCount: item?.AccountCount);
            profiles.Add(dto with { UsageCount = dto.AccountCount + (dto.IsGlobal ? globalCount : 0) });
        }
        return profiles;
    }

    public async Task<WgcfProfileDto> CreateAsync(string requestId, string name, bool acceptTerms, CancellationToken ct)
        => (await CreateBatchAsync([requestId], name, acceptTerms, ct)).Single();

    public async Task<IReadOnlyList<WgcfProfileDto>> CreateBatchAsync(IReadOnlyList<string> requestIds,
        string name, bool acceptTerms, CancellationToken ct)
    {
        EnsureAvailable();
        if (!acceptTerms) throw new ArgumentException("请先阅读并接受 Cloudflare WARP 条款");
        if (requestIds is null || requestIds.Count is < 1 or > MaxProfiles)
            throw new ArgumentException($"创建数量必须为 1～{MaxProfiles} 个");

        var profiles = requestIds.Select(ProfileFor).ToArray();
        if (profiles.Distinct(StringComparer.Ordinal).Count() != profiles.Length)
            throw new ArgumentException("同一批次的请求标识不能重复");
        var prefix = string.IsNullOrWhiteSpace(name) ? null : ValidateName(name);
        var digits = profiles.Length < 100 ? "D2" : "D3";
        var entries = profiles.Select((profile, index) =>
        {
            var label = prefix ?? DefaultNameFor(profile);
            if (prefix != null && profiles.Length > 1)
                label = ValidateName($"{prefix}-{(index + 1).ToString(digits)}");
            return new Entry(profile, label, "creating");
        }).ToArray();

        // 整批检查通过后才写入。重试只补齐尚未持久化的档案，不重复排队注册。
        var pending = new List<Entry>(entries.Length);
        await _stateLock.WaitAsync(ct);
        try
        {
            foreach (var entry in entries)
            {
                if (!_entries.TryGetValue(entry.Profile, out var existing))
                {
                    pending.Add(entry);
                    continue;
                }
                if (existing.Temporary) throw new InvalidOperationException("该档案属于账号首次连接流程");
                if (existing.Name != entry.Name) throw new InvalidOperationException("该请求标识已对应其它名称，请刷新后核对");
            }
            var remaining = MaxProfiles - _entries.Count;
            if (pending.Count > remaining)
                throw new InvalidOperationException($"轻量出口档案上限为 {MaxProfiles} 份，当前还可创建 {remaining} 份，请调整数量");
            foreach (var entry in pending)
            {
                Persist(entry);
                _queue.Writer.TryWrite(entry.Profile);
            }
        }
        finally { _stateLock.Release(); }
        if (pending.Count == entries.Length) return entries.Select(entry => ToDto(entry, null)).ToArray();
        return await ReadProfilesAsync(profiles.Select(GetEntry).ToArray(), ct);
    }

    public async Task<WgcfProfileDto> ResumeAsync(string profile, CancellationToken ct)
    {
        EnsureAvailable();
        await _stateLock.WaitAsync(ct);
        try
        {
            var entry = GetEntry(profile);
            if (entry.Deleting) throw new InvalidOperationException("档案正在删除，请重试删除完成清理");
            if (entry.Temporary && !await HasBindingAsync(profile, includeHistory: true, ct))
                throw new InvalidOperationException("临时出口请通过原账号创建流程重试");
            RejectForeignClaim(profile);
            if (entry.Phase is not ("creating" or "verifying"))
            {
                var claim = _claims.ClaimManagedProfile(profile);
                try
                {
                    Persist(entry with { Phase = "creating", Error = null, StopRequested = false });
                    _queueTokens[profile] = claim.Token;
                    _queuedClaims[profile] = claim;
                    _queue.Writer.TryWrite(profile);
                }
                catch { claim.Dispose(); throw; }
            }
        }
        finally { _stateLock.Release(); }
        return await ReadProfileAsync(profile, ct);
    }

    public async Task<WgcfProfileDto> SetEnabledAsync(string profile, bool enabled, CancellationToken ct)
    {
        EnsureAvailable();
        // 状态读取与写回属于同一操作，固定先取状态锁再取工具锁，避免覆盖恢复请求。
        await _stateLock.WaitAsync(ct);
        try
        {
            var entry = GetEntry(profile);
            if (entry.Deleting) throw new InvalidOperationException("档案正在删除，请重试删除完成清理");
            RejectForeignClaim(profile);
            if (entry.Phase == "creating") throw new InvalidOperationException("档案正在创建，请等待完成");
            using var claim = _claims.ClaimManagedProfile(profile);
            await _toolLock.WaitAsync(ct);
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<ProxyManagementService>();
                var proxy = await service.SetManagedWgcfEnabledAsync(profile, enabled, ct, claim.Token);
                await CommandAsync(new[] { enabled ? "start" : "stop", profile }, ct);
                var phase = "stopped";
                if (enabled) phase = await VerifyStartedProxyAsync(scope.ServiceProvider, proxy, ct);
                else await WaitRuntimeAsync(profile, "stopped", ct);
                PersistState(entry with
                {
                    Phase = phase,
                    Error = null,
                    IdleFailureRounds = 0,
                    TelegramCheckTarget = phase == "ready" ? null : entry.TelegramCheckTarget,
                    // 公开启用是新的明确意图，清除之前持久化的停止请求。
                    StopRequested = !enabled
                }, preserveStopRequested: false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 拒绝占用出口的停用时不能更改原来的运行状态。
                if (ex is ProxyInUseException) throw;
                Persist(entry with { Phase = "failed", Error = "启停未确认完成，请核对状态后重试" });
                throw new InvalidOperationException("启停未确认完成，请核对状态后重试");
            }
            finally { _toolLock.Release(); }
        }
        finally { _stateLock.Release(); }
        return await ReadProfileAsync(profile, ct);
    }

    public async Task<WgcfProfileDto> TestAsync(string profile, CancellationToken ct)
    {
        await TestProxyAsync(profile, ct);
        return await ReadProfileAsync(profile, ct);
    }

    internal async Task<OutboundProxy> TestProxyAsync(string profile, CancellationToken ct)
    {
        EnsureAvailable();
        var entry = GetEntry(profile);
        RejectForeignClaim(profile);
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var proxy = await db.OutboundProxies.Include(x => x.Category)
            .SingleOrDefaultAsync(x => x.ManagedWgcfProfile == profile, ct)
            ?? throw new InvalidOperationException("档案尚未生成代理");
        var state = ToDto(entry, proxy);
        if (!proxy.IsEnabled || !state.Desired)
            throw new InvalidOperationException("出口已停止，启动并确认监听后才能检测");
        if (entry.Phase is not ("ready" or "verifying") || entry.StopRequested || entry.Deleting || state.Runtime != "listening")
            throw new InvalidOperationException("出口尚未就绪，不能执行检测");

        // 探测期间让运行中断线恢复优先，落库时再检查档案归属和记录版本。
        var probe = scope.ServiceProvider.GetRequiredService<IProxyEgressProbeService>();
        var checkTarget = CheckTarget(entry, proxy);
        var result = await ProbeExitAsync(probe, proxy, checkTarget, ct);
        using var claim = _claims.TryClaimManagedProfile(profile)
            ?? throw new ProxyInUseException("检测期间出口已被占用，请刷新后重试");
        var service = scope.ServiceProvider.GetRequiredService<ProxyManagementService>();
        if (!ReferenceEquals(entry, GetEntry(profile)) || !await service.TrySaveProbeAsync(proxy, result, ct))
            throw new ProxyBindingConflictException("检测期间出口状态已变化，请刷新后重试");
        if (!result.Success && checkTarget != null) RequireTelegramCheck(entry, checkTarget);
        else CompleteVerification(entry, proxy);
        return proxy;
    }

    public async Task DeleteAsync(string profile, CancellationToken ct)
    {
        EnsureAvailable();
        // 请求名只能来自已加载的 UUID 档案；不能把调用参数作为任意文件路径。
        if (!profile.StartsWith("web-", StringComparison.Ordinal) || ProfileFor(profile[4..]) != profile)
            throw new ArgumentException("轻量出口编号无效");
        await _stateLock.WaitAsync(ct);
        try
        {
            if (!_entries.TryGetValue(profile, out var entry)) return;
            if (entry.Phase == "creating" || _pendingTemporary.ContainsKey(profile))
                throw new InvalidOperationException("出口仍在创建或清理首次连接，请等待完成");
            using var claim = _claims.ClaimManagedProfile(profile);
            await _toolLock.WaitAsync(ct);
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ProxyManagementService>()
                    .DeleteManagedWgcfAsync(profile, claim.Token, async token =>
                    {
                        Persist(entry with { Deleting = true, StopRequested = true, Phase = "failed", Error = "删除尚未完成，请重试删除" });
                        var directory = Path.Combine(_root, profile);
                        if (Directory.Exists(directory))
                        {
                            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                                throw new IOException("档案路径不能为符号链接");
                            await CommandAsync(new[] { "stop", profile }, token);
                            await WaitRuntimeAsync(profile, "stopped", token);
                            await CommandAsync(new[] { "delete", profile }, token);
                        }
                    }, ct);
                // 只有材料与数据库都完成删除才移除请求记录。崩溃时保留 tombstone，可重复清理。
                File.Delete(Path.Combine(_root, "web-requests", profile + ".json"));
                _entries.TryRemove(profile, out _);
            }
            finally { _toolLock.Release(); }
        }
        finally { _stateLock.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsLinux() || !HasDependencies) return;
        try
        {
            Directory.CreateDirectory(_root);
            File.SetUnixFileMode(_root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var requests = Path.Combine(_root, "web-requests");
            Directory.CreateDirectory(requests);
            File.SetUnixFileMode(requests, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            foreach (var file in Directory.EnumerateFiles(requests, "*.json"))
            {
                try
                {
                    using var json = ReadPrivateJson(file);
                    var entry = json.RootElement.Deserialize<Entry>();
                    if (entry == null || Path.GetFileNameWithoutExtension(file) != entry.Profile
                        || ProfileFor(entry.Profile[4..]) != entry.Profile) continue;
                    ValidateName(entry.Name);
                    await RestoreEntryAsync(entry, stoppingToken);
                }
                catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or InvalidOperationException)
                { _logger.LogWarning("轻量 WARP 请求档案无法恢复，已跳过"); }
            }
            // 配置错误仍保留磁盘请求的列表和诊断，但绝不启动无约束出口。
            if (_resources.Error != null) return;
            await Task.WhenAll(SuperviseAsync(stoppingToken), ProcessQueueAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception) { _logger.LogError("轻量 WARP 运行器不可用，面板其它功能继续运行"); }
        finally
        {
            _supervisorReady = false;
            // 后台任务完全结束后再释放未消费的恢复占用，避免停机取消期间提前放开首连。
            ReleaseQueuedClaims();
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        // 正在执行的后台任务由其 finally 收尾，尚未启动的服务可以直接释放队列占用。
        if (ExecuteTask == null || ExecuteTask.IsCompleted) ReleaseQueuedClaims();
    }

    private void ReleaseQueuedClaims()
    {
        foreach (var profile in _queuedClaims.Keys)
            if (_queuedClaims.TryRemove(profile, out var claim)) claim.Dispose();
    }

    private async Task<bool> HasBindingAsync(string profile, bool includeHistory, CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var globalId = GlobalTelegramProxyConfiguration.GetSelectedProxyId(_configuration);
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().OutboundProxies
            .AnyAsync(x => x.ManagedWgcfProfile == profile && (x.Accounts.Any() || x.Id == globalId
                || (includeHistory && x.FirstBoundAtUtc != null)), ct);
    }

    private async Task RestoreEntryAsync(Entry entry, CancellationToken ct)
    {
        _entries[entry.Profile] = entry;
        if (entry.StopRequested && entry.Phase == "stopped") return;
        if (entry.Deleting || (entry.StopRequested && !entry.Temporary))
        {
            // 受管删除或自动停止可能中断在命令之前，重启只完成停止。
            _queue.Writer.TryWrite(entry.Profile);
            return;
        }
        if (entry.Temporary && !await HasBindingAsync(entry.Profile, includeHistory: !entry.StopRequested, ct))
        {
            // 未交付的首连或中断的停止需要收尾。已正式绑定再解绑的出口按原启停意图恢复。
            _pendingTemporary[entry.Profile] = 0;
            Persist(entry with { StopRequested = true });
            _queue.Writer.TryWrite(entry.Profile);
            return;
        }
        if (entry.Phase == "creating") _queue.Writer.TryWrite(entry.Profile);
    }

    private async Task ProcessQueueAsync(CancellationToken ct)
    {
        await foreach (var profile in _queue.Reader.ReadAllAsync(ct))
        {
            await _toolLock.WaitAsync(ct);
            try
            {
                // 删除可能在已排队的恢复开始前完成，忽略该过期队列项。
                if (!_entries.TryGetValue(profile, out var entry)) continue;
                for (var i = 0; i < 30 && !_supervisorReady; i++) await Task.Delay(500, ct);
                if (!_supervisorReady) throw new InvalidOperationException();
                _queueTokens.TryGetValue(profile, out var token);
                if (GetEntry(profile).StopRequested)
                {
                    await StopProfileAsync(profile, token, ct);
                    continue;
                }
                await CommandAsync(new[] { "provision", profile, "--accept-tos", $"--name={entry.Name}" }, ct);
                using var meta = ReadPrivateJson(Path.Combine(_root, profile, "meta.json"));
                // provision 重试保留已有启停意图；网页恢复是显式启动操作，需要单独提交启动请求。
                if (!Bool(meta.RootElement, "desired"))
                    await CommandAsync(new[] { "start", profile }, ct);
                using var auth = ReadPrivateJson(Path.Combine(_root, profile, "proxy-auth.json"));
                await using var scope = _scopes.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<ProxyManagementService>();
                var proxy = await service.CreateManagedWgcfProxyAsync(profile, entry.Name,
                    meta.RootElement.GetProperty("port").GetInt32(),
                    auth.RootElement.GetProperty("username").GetString()!, auth.RootElement.GetProperty("password").GetString()!, ct);
                // stop 会先关闭数据库路由，再确认运行器退出。恢复同一档案时必须重新启用
                // 路由，不能仅让 wireproxy 监听后就标记为 ready。
                proxy = await service.SetManagedWgcfEnabledAsync(profile, true, ct, token);
                var phase = await VerifyStartedProxyAsync(scope.ServiceProvider, proxy, ct);
                if (GetEntry(profile).StopRequested)
                    await StopProfileAsync(profile, token, ct);
                else
                    Persist(GetEntry(profile) with
                    {
                        Phase = phase, Error = null, IdleFailureRounds = 0,
                        TelegramCheckTarget = phase == "ready" ? null : entry.TelegramCheckTarget
                    });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                if (GetEntry(profile).StopRequested)
                {
                    try { await StopProfileAsync(profile, _queueTokens.GetValueOrDefault(profile), ct); }
                    catch (Exception) { Persist(GetEntry(profile) with { Phase = "failed", Error = "临时出口停止未确认，请核对运行状态" }); }
                }
                else Persist(GetEntry(profile) with { Phase = "failed", Error = "创建或恢复未完成；材料已保留，请重试恢复。注册结果不明确时不会重新注册" });
                _logger.LogWarning("轻量 WARP 创建或恢复未完成，原始输出已隐藏");
            }
            finally
            {
                _queueTokens.TryRemove(profile, out _);
                _pendingTemporary.TryRemove(profile, out _);
                if (_queuedClaims.TryRemove(profile, out var claim)) claim.Dispose();
                _toolLock.Release();
            }
        }
    }

    private async Task SuperviseAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Process? process = null;
            try
            {
                // 同一参数构造用于预检及全部 CLI，拒绝超出父 hard limit 后静默无约束启动。
                await CommandAsync(new[] { "check-resources" }, ct);
                _resourceError = null;
                process = NewProcess(new[] { "serve" });
                process.Start();
                var drain = Task.WhenAll(DiscardAsync(process.StandardOutput), DiscardAsync(process.StandardError));
                await Task.Delay(750, ct);
                _supervisorReady = !process.HasExited;
                await process.WaitForExitAsync(ct);
                await drain;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception)
            {
                _resourceError = "轻量 WARP 资源预检或运行器启动失败，请检查 WgcfWarp:Wireproxy 配置、父 NOFILE hard limit 和依赖";
                _logger.LogWarning("轻量 WARP 资源预检或监督进程失败，稍后重试；原始输出已隐藏");
            }
            finally
            {
                _supervisorReady = false;
                if (process != null)
                {
                    await StopProcessAsync(process);
                    process.Dispose();
                }
            }
            if (!ct.IsCancellationRequested) await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    private Process NewProcess(IEnumerable<string> args)
    {
        var start = new ProcessStartInfo("/usr/bin/python3") { RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(_script);
        start.ArgumentList.Add("--data");
        start.ArgumentList.Add(_root);
        _resources.Apply(start);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return new Process { StartInfo = start };
    }

    private async Task CommandAsync(IEnumerable<string> args, CancellationToken ct)
    {
        if (_runCommand != null)
        {
            await _runCommand(args, ct);
            return;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(110));
        using var process = NewProcess(args);
        process.Start();
        var drain = Task.WhenAll(DiscardAsync(process.StandardOutput), DiscardAsync(process.StandardError));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            await drain;
            if (process.ExitCode != 0) throw new InvalidOperationException("运行器操作未完成，材料已保留");
        }
        finally { await StopProcessAsync(process); }
    }

    // 注册和配置已完成。监听或联网暂时失败时只重连该档案，绝不重新注册。
    private async Task<string> VerifyStartedProxyAsync(IServiceProvider services, OutboundProxy proxy, CancellationToken ct)
    {
        if (!await TryWaitRuntimeAsync(proxy.ManagedWgcfProfile!, "listening", ct)) return "verifying";
        var probe = services.GetRequiredService<IProxyEgressProbeService>();
        var service = services.GetRequiredService<ProxyManagementService>();
        var entry = GetEntry(proxy.ManagedWgcfProfile!);
        var result = await ProbeExitAsync(probe, proxy, CheckTarget(entry, proxy), ct);
        return await service.TrySaveProbeAsync(proxy, result, ct) && HasVerifiedExit(proxy) ? "ready" : "verifying";
    }

    private static bool HasVerifiedExit(OutboundProxy proxy) =>
        proxy.TestStatus == "ok" && !string.IsNullOrWhiteSpace(proxy.EgressIp);

    private void CompleteVerification(Entry entry, OutboundProxy proxy)
    {
        if (HasVerifiedExit(proxy) && (entry.Phase == "verifying" || entry.TelegramCheckTarget != null || entry.IdleFailureRounds > 0))
            Persist(entry with { Phase = "ready", Error = null, TelegramCheckTarget = null, IdleFailureRounds = 0 });
    }

    private async Task WaitRuntimeAsync(string profile, string state, CancellationToken ct)
    {
        if (!await TryWaitRuntimeAsync(profile, state, ct))
            throw new InvalidOperationException("运行器未确认目标状态");
    }

    private async Task<bool> TryWaitRuntimeAsync(string profile, string state, CancellationToken ct)
    {
        for (var i = 0; i < 40; i++)
        {
            if (ToDto(GetEntry(profile), null).Runtime == state) return true;
            await Task.Delay(500, ct);
        }
        return false;
    }

    private static async Task DiscardAsync(StreamReader reader)
    {
        var buffer = new char[2048];
        while (await reader.ReadAsync(buffer) > 0) { }
    }

    private static async Task StopProcessAsync(Process process)
    {
        try
        {
            if (process.HasExited) return;
            using var signal = new Process { StartInfo = new ProcessStartInfo("/bin/kill") { UseShellExecute = false } };
            signal.StartInfo.ArgumentList.Add("-TERM");
            signal.StartInfo.ArgumentList.Add(process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            signal.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (Exception)
        {
            try { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            catch (InvalidOperationException) { }
        }
    }

    private void Persist(Entry entry) => PersistState(entry, preserveStopRequested: true);

    private void PersistState(Entry entry, bool preserveStopRequested)
    {
        lock (_persistLock)
        {
            if (preserveStopRequested && entry.Phase is ("ready" or "verifying" or "failed")
                && _entries.TryGetValue(entry.Profile, out var current)
                && current.StopRequested)
                entry = entry with { StopRequested = true };
            var target = Path.Combine(_root, "web-requests", entry.Profile + ".json");
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (OperatingSystem.IsLinux()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                JsonSerializer.Serialize(stream, entry);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, target, overwrite: true);
            _entries[entry.Profile] = entry;
        }
    }

    private WgcfProfileDto ToDto(Entry entry, OutboundProxy? proxy, string? claimToken = null, int? accountCount = null)
    {
        var boundAccounts = accountCount ?? proxy?.Accounts.Count ?? 0;
        var registered = false;
        var generated = false;
        var desired = false;
        var runtime = "unknown";
        try
        {
            using var meta = ReadPrivateJson(Path.Combine(_root, entry.Profile, "meta.json"));
            registered = Bool(meta.RootElement, "registered");
            generated = Bool(meta.RootElement, "generated");
            desired = Bool(meta.RootElement, "desired");
            using var state = ReadPrivateJson(Path.Combine(_root, entry.Profile, "runtime.json"));
            runtime = RuntimeState(meta.RootElement, state.RootElement);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException) { }
        var isGlobal = proxy != null && GlobalTelegramProxyConfiguration.GetSelectedProxyId(_configuration) == proxy.Id;
        var claimed = _claims.IsManagedProfileClaimed(entry.Profile) && !_claims.OwnsManagedProfile(entry.Profile, claimToken);
        // 备用试拨未通过时，数据库仍保留上一次成功快照；独立复检前暂停领取和共享。
        var pending = entry.Phase == "ready" && entry.TelegramCheckTarget != null && proxy?.TestStatus == "ok";
        var phase = pending ? "verifying" : entry.Phase;
        // 落库后以代理名称为准，档案名称仅用于首次创建，避免恢复覆盖用户重命名。
        return new(entry.Profile, proxy?.Name ?? entry.Name, phase, registered, generated, desired, runtime,
            proxy?.Id, boundAccounts, pending ? "unknown" : proxy?.TestStatus ?? "unknown",
            pending ? null : proxy?.EgressIp, entry.Error ?? proxy?.LastError)
        {
            IsGlobal = isGlobal,
            UsageCount = boundAccounts,
            LastTestedAtUtc = proxy?.LastTestedAtUtc,
            LastLatencyMs = pending ? null : proxy?.LastLatencyMs,
            ShareEligible = !entry.Deleting && !entry.StopRequested && !claimed && phase == "ready" && desired && runtime == "listening"
                && proxy is { IsEnabled: true, TestStatus: "ok" } && !string.IsNullOrWhiteSpace(proxy.EgressIp),
            PoolEligible = !entry.Deleting && IsPoolEligible(entry.Temporary, entry.StopRequested, claimed,
                phase, desired, runtime, proxy, isGlobal, boundAccounts)
        };
    }

    // 这是展示时的可领取快照；首次连接仍须通过 AcquireAsync 原子取得租约。
    internal static bool IsPoolEligible(bool temporary, bool stopRequested, bool claimed,
        string phase, bool desired, string runtime, OutboundProxy? proxy, bool globallySelected = false, int? accountCount = null) =>
        !globallySelected && (!temporary || proxy?.FirstBoundAtUtc != null)
        && !stopRequested && !claimed && phase == "ready" && desired && runtime == "listening"
        && proxy is { IsEnabled: true, TestStatus: "ok" }
        && !string.IsNullOrWhiteSpace(proxy.EgressIp) && (accountCount ?? proxy.Accounts.Count) == 0;

    private Entry GetEntry(string profile) => _entries.TryGetValue(profile, out var entry)
        ? entry : throw new KeyNotFoundException("轻量出口档案不存在");

    private void EnsureAvailable()
    {
        if (UnavailableReason is { } reason) throw new InvalidOperationException(reason);
    }

    private static JsonDocument ReadPrivateJson(string file)
    {
        if ((File.GetAttributes(Path.GetDirectoryName(file)!) & FileAttributes.ReparsePoint) != 0
            || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("私有档案路径不能使用符号链接");
        using var stream = File.OpenRead(file);
        if (stream.Length > 64 * 1024) throw new IOException("档案内容过大");
        return JsonDocument.Parse(stream);
    }

    private static bool Bool(JsonElement json, string key) => json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
    internal static string ProfileFor(string requestId) => Guid.TryParse(requestId, out var id) && id != Guid.Empty
        ? "web-" + id.ToString("N") : throw new ArgumentException("请求标识必须是有效 UUID");
    internal static string DefaultNameFor(string profile)
    {
        const string prefix = "web-";
        var suffix = profile.StartsWith(prefix, StringComparison.Ordinal) ? profile[prefix.Length..] : profile;
        return $"轻量 WARP-{suffix[..Math.Min(8, suffix.Length)].ToUpperInvariant()}";
    }
    internal static string ValidateName(string name)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length is < 1 or > 80 || name.Any(char.IsControl)) throw new ArgumentException("名称必须为 1～80 个字符且不含控制字符");
        return name;
    }
    internal static string RuntimeState(JsonElement meta, JsonElement runtime)
    {
        if (!runtime.TryGetProperty("at", out var at) || !at.TryGetDouble(out var timestamp)
            || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp) > 10) return "unknown";
        if (!meta.TryGetProperty("revision", out var revision) || !runtime.TryGetProperty("revision", out var observed)
            || revision.GetString() != observed.GetString()) return Bool(meta, "desired") ? "starting" : "stopping";
        return runtime.TryGetProperty("state", out var state) && state.GetString() is "listening" or "starting" or "stopped" or "backoff" or "failed"
            ? state.GetString()! : "unknown";
    }
}
