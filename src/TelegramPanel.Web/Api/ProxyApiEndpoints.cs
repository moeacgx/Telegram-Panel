using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Proxy;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data.Entities;
using TelegramPanel.Data;
using TelegramPanel.Web.Services;

namespace TelegramPanel.Web.Api;

public static class ProxyApiEndpoints
{
    public static RouteGroupBuilder MapProxyManagementApi(this RouteGroupBuilder group)
    {
        group.MapWgcfWarpApi();
        group.MapGet("/network/egress", ProbePanelEgressAsync);

        group.MapGet("/proxies", ListAsync);
        group.MapGet("/proxy-categories", ListCategoriesAsync);
        group.MapPost("/proxy-categories", CreateCategoryAsync);
        group.MapPut("/proxy-categories/{id:int}", UpdateCategoryAsync);
        group.MapDelete("/proxy-categories/{id:int}", DeleteCategoryAsync);
        group.MapGet("/proxies/{id:int}", GetAsync);
        group.MapGet("/proxies/{id:int}/accounts", ListBoundAccountsAsync);
        group.MapPost("/proxies", CreateAsync);
        group.MapPut("/proxies/{id:int}", UpdateAsync);
        group.MapPut("/proxies/{id:int}/name", RenameAsync);
        group.MapDelete("/proxies/{id:int}", DeleteAsync);
        group.MapPost("/proxies/{id:int}/test", TestAsync);
        group.MapPost("/proxies/import", ImportAsync);
        group.MapPost("/proxies/batch/category", BatchSetCategoryAsync);
        group.MapPost("/proxies/batch/enabled", BatchSetEnabledAsync);
        group.MapPost("/proxies/batch/test", BatchTestAsync);
        group.MapPost("/proxies/batch/delete", BatchDeleteAsync);
        group.MapPost("/proxies/warp", CreateWarpAsync);

        group.MapPost("/accounts/{id:int}/proxy", BindAccountAsync);
        group.MapPost("/accounts/batch/proxy", BindAccountsAsync);
        group.MapGet("/accounts/{id:int}/proxy/egress", ProbeAccountEgressAsync);
        return group;
    }

    private static async Task<IResult> ProbePanelEgressAsync(
        ProxyManagementService service,
        CancellationToken cancellationToken)
    {
        var result = await service.ProbePanelAsync(cancellationToken);
        return Results.Ok(ToDto(result, "panel_direct"));
    }

    internal static async Task<IResult> ListAsync(
        string? usage,
        int? categoryId,
        ProxyManagementService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var proxies = await service.ListWithCountsAsync(usage, categoryId, cancellationToken);
            var globalId = service.GetEnabledGlobalProxyId();
            var globalAccountCount = await service.GetGlobalFallbackAccountCountAsync(cancellationToken);
            return Results.Ok(proxies.Select(item => ToDto(
                item.Proxy,
                item.Proxy.Id == globalId,
                globalAccountCount,
                item.AccountCount)).ToList());
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    private static async Task<IResult> GetAsync(
        int id,
        ProxyManagementService service,
        CancellationToken cancellationToken)
    {
        var proxy = await service.GetAsync(id, includeAccounts: true, cancellationToken);
        return proxy == null
            ? Results.NotFound(new OperationResultDto(false, "代理不存在"))
            : Results.Ok(ToDto(
                proxy,
                proxy.Id == service.GetEnabledGlobalProxyId(),
                await service.GetGlobalFallbackAccountCountAsync(cancellationToken)));
    }

    internal static async Task<IResult> ListBoundAccountsAsync(
        int id,
        int? page,
        int? pageSize,
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        if (!await db.OutboundProxies.AsNoTracking().AnyAsync(proxy => proxy.Id == id, cancellationToken))
            return Results.NotFound(new OperationResultDto(false, "代理不存在"));

        var currentPage = Math.Max(1, page ?? 1);
        var currentPageSize = Math.Clamp(pageSize ?? 50, 1, 200);
        // 仅列出显式专属绑定；继承全局代理的账号不属于此代理的绑定列表。
        var query = db.Accounts.AsNoTracking().Where(account => account.ProxyId == id);
        var total = await query.CountAsync(cancellationToken);
        var offset = Math.Min((long)(currentPage - 1) * currentPageSize, int.MaxValue);
        var items = await query.OrderBy(account => account.Id)
            .Skip((int)offset)
            .Take(currentPageSize)
            .Select(account => new ProxyBoundAccountDto(
                account.Id,
                account.DisplayNumber,
                account.Remark,
                account.Nickname,
                account.Phone.Length >= 4 ? account.Phone.Substring(account.Phone.Length - 4) : string.Empty,
                account.ProxyId,
                account.UseGlobalProxy))
            .ToListAsync(cancellationToken);
        return Results.Ok(new ProxyBoundAccountsDto(items, total, currentPage, currentPageSize));
    }

    private static async Task<IResult> CreateAsync(
        ProxySaveRequestDto request,
        ProxyManagementService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var proxy = await service.CreateAsync(ToInput(request), cancellationToken);
            return Results.Ok(ToDto(proxy));
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    private static async Task<IResult> UpdateAsync(
        int id,
        ProxySaveRequestDto request,
        ProxyManagementService service,
        IWarpProxyUsageGuard warpProxyUsageGuard,
        TemporaryWarpClaimStore temporaryWarpClaims,
        CancellationToken cancellationToken)
    {
        try
        {
            using var usageLease = await AcquireWarpMutationLeaseAsync(
                id,
                service,
                warpProxyUsageGuard,
                temporaryWarpClaims,
                cancellationToken);
            var proxy = await service.UpdateAsync(id, ToInput(request), cancellationToken);
            return Results.Ok(ToDto(proxy));
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    internal static async Task<IResult> RenameAsync(
        int id,
        ProxyRenameRequestDto request,
        ProxyManagementService service,
        CancellationToken cancellationToken)
    {
        try
        {
            await service.RenameAsync(id, request.Name, cancellationToken);
            return Results.Ok(new OperationResultDto(true, "代理名称已更新"));
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    private static async Task<IResult> DeleteAsync(
        int id,
        ProxyManagementService service,
        IWarpProxyUsageGuard warpProxyUsageGuard,
        TemporaryWarpClaimStore temporaryWarpClaims,
        CancellationToken cancellationToken)
    {
        try
        {
            using var usageLease = await AcquireWarpMutationLeaseAsync(
                id,
                service,
                warpProxyUsageGuard,
                temporaryWarpClaims,
                cancellationToken);
            await service.DeleteAsync(id, cancellationToken);
            return Results.Ok(new OperationResultDto(true, "代理已删除"));
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    internal static async Task<IResult> TestAsync(
        int id,
        IServiceScopeFactory scopes,
        CancellationToken cancellationToken)
    {
        try
        {
            var proxy = await TestProxyAsync(id, scopes, batch: false, cancellationToken);
            return Results.Ok(ToDto(proxy));
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    // 单项和批量按编号检测都须遵守轻量档案的占用、运行状态与写回检查。
    private static async Task<OutboundProxy> TestProxyAsync(
        int id, IServiceScopeFactory scopes, bool batch, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.OutboundProxies.Where(x => x.Id == id)
            .Select(x => new { x.ManagedWgcfProfile, x.IsEnabled })
            .SingleOrDefaultAsync(ct) ?? throw new KeyNotFoundException("代理不存在");
        if (batch && !row.IsEnabled) throw new InvalidOperationException("代理已停用");
        if (row.ManagedWgcfProfile is { } profile)
            return await scope.ServiceProvider.GetRequiredService<WgcfWarpService>().TestProxyAsync(profile, ct);
        return await scope.ServiceProvider.GetRequiredService<ProxyManagementService>().TestAsync(id, ct);
    }

    private static async Task<IResult> ImportAsync(
        ProxyImportRequestDto request,
        ProxyManagementService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var proxies = await service.ImportAsync(
                request.Text,
                request.TestAfterImport,
                cancellationToken);
            return Results.Ok(proxies.Select(proxy => ToDto(proxy)).ToList());
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    private static async Task<IResult> ListCategoriesAsync(
        AppDbContext db,
        CancellationToken cancellationToken) =>
        Results.Ok(await db.ProxyCategories.AsNoTracking()
            .OrderBy(category => category.Name)
            .Select(c => new ProxyCategoryDto(c.Id, c.Name, c.Color, c.Description, c.Proxies.Count))
            .ToListAsync(cancellationToken));

    private static async Task<IResult> CreateCategoryAsync(
        ProxyCategorySaveRequestDto request,
        ProxyManagementService service,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(ToDto(await service.CreateCategoryAsync(
                new ProxyCategoryInput(request.Name, request.Color, request.Description),
                cancellationToken)));
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    private static async Task<IResult> UpdateCategoryAsync(
        int id,
        ProxyCategorySaveRequestDto request,
        ProxyManagementService service,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(ToDto(await service.UpdateCategoryAsync(
                id,
                new ProxyCategoryInput(request.Name, request.Color, request.Description),
                cancellationToken)));
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    private static async Task<IResult> DeleteCategoryAsync(
        int id,
        ProxyManagementService service,
        CancellationToken cancellationToken)
    {
        try
        {
            await service.DeleteCategoryAsync(id, cancellationToken);
            return Results.Ok(new OperationResultDto(true, "代理分类已删除"));
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    private static async Task<IResult> BatchSetCategoryAsync(
        ProxyBatchCategoryRequestDto request,
        ProxyManagementService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var count = await service.SetCategoriesAsync(
                request.ProxyIds ?? Array.Empty<int>(),
                request.CategoryId is > 0 ? request.CategoryId : null,
                cancellationToken);
            return Results.Ok(new OperationResultDto(true, $"已更新 {count} 个代理的分类"));
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    internal static async Task<IResult> BatchSetEnabledAsync(
        ProxyBatchEnabledRequestDto request,
        ProxyManagementService service,
        IWarpProxyUsageGuard warpProxyUsageGuard,
        TemporaryWarpClaimStore temporaryWarpClaims,
        CancellationToken cancellationToken)
    {
        try
        {
            var ids = ProxyManagementService.NormalizeProxyIds(
                request.ProxyIds ?? Array.Empty<int>());
            var items = new List<ProxyBatchItemDto>(ids.Length);
            foreach (var id in ids)
            {
                try
                {
                    using var usageLease = await AcquireWarpMutationLeaseAsync(
                        id,
                        service,
                        warpProxyUsageGuard,
                        temporaryWarpClaims,
                        cancellationToken);
                    var proxy = await service.GetAsync(id, cancellationToken: cancellationToken)
                        ?? throw new KeyNotFoundException("代理不存在");
                    _ = await service.UpdateAsync(
                        id,
                        new OutboundProxyInput(
                            proxy.Name,
                            proxy.Kind,
                            proxy.Protocol,
                            proxy.Host,
                            proxy.Port,
                            proxy.Username,
                            null,
                            proxy.Secret,
                            proxy.ResinPlatform,
                            proxy.ResinAdminUrl,
                            null,
                            request.IsEnabled,
                            false,
                            false,
                            false,
                            proxy.CategoryId),
                        cancellationToken);
                    items.Add(new ProxyBatchItemDto(
                        id,
                        true,
                        request.IsEnabled ? "已启用" : "已停用",
                        null));
                }
                catch (Exception ex) when (IsClientError(ex))
                {
                    items.Add(new ProxyBatchItemDto(id, false, "操作失败", ex.Message));
                }
            }
            return Results.Ok(ToBatchResult(items));
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    internal static async Task<IResult> BatchTestAsync(
        ProxyBatchIdsRequestDto request,
        IServiceScopeFactory scopes,
        CancellationToken cancellationToken)
    {
        try
        {
            var ids = ProxyManagementService.NormalizeProxyIds(
                request.ProxyIds ?? Array.Empty<int>());
            var items = new ProxyBatchItemDto[ids.Length];
            var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(Enumerable.Range(0, ids.Length), options, async (index, ct) =>
            {
                var id = ids[index];
                try
                {
                    var proxy = await TestProxyAsync(id, scopes, batch: true, ct);
                    items[index] = new(id, proxy.TestStatus == "ok", "检测完成", proxy.LastError);
                }
                catch (Exception ex) when (IsClientError(ex))
                {
                    items[index] = new(id, false, "检测失败", ex.Message);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    items[index] = new(id, false, "检测失败", "未能完成检测，请稍后重试");
                }
            });
            return Results.Ok(ToBatchResult(items));
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    internal static async Task<IResult> BatchDeleteAsync(
        ProxyBatchIdsRequestDto request,
        ProxyManagementService service,
        IWarpProxyUsageGuard warpProxyUsageGuard,
        TemporaryWarpClaimStore temporaryWarpClaims,
        CancellationToken cancellationToken)
    {
        try
        {
            var ids = ProxyManagementService.NormalizeProxyIds(
                request.ProxyIds ?? Array.Empty<int>());
            var items = new List<ProxyBatchItemDto>(ids.Length);
            foreach (var id in ids)
            {
                try
                {
                    using var usageLease = await AcquireWarpMutationLeaseAsync(
                        id,
                        service,
                        warpProxyUsageGuard,
                        temporaryWarpClaims,
                        cancellationToken);
                    await service.DeleteAsync(id, cancellationToken);
                    items.Add(new ProxyBatchItemDto(id, true, "已删除", null));
                }
                catch (Exception ex) when (IsClientError(ex))
                {
                    items.Add(new ProxyBatchItemDto(id, false, "删除失败", ex.Message));
                }
            }
            return Results.Ok(ToBatchResult(items));
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    private static async Task<IResult> CreateWarpAsync(
        WarpCreateRequestDto request,
        WgcfWarpService service,
        CancellationToken cancellationToken)
    {
        try
        {
            if (AccountLoginProxyCoordinator.IsManagedWarpRequestId(request.RequestId)
                || AccountImportService.IsManagedWarpRequestId(request.RequestId))
                throw new ArgumentException("该 WARP 请求 ID 前缀为系统内部保留值");

            if (!string.IsNullOrWhiteSpace(request.Protocol) && request.Protocol != "socks5")
                throw new ArgumentException("轻量 WARP 仅支持 SOCKS5");
            var profile = await service.CreateAsync(request.RequestId ?? string.Empty,
                request.Name ?? string.Empty, request.AcceptWarpTerms, cancellationToken);
            return Results.Accepted(value: profile);
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    private static async Task<IResult> BindAccountAsync(
        int id,
        AccountProxyBindingRequestDto request,
        ProxyManagementService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await service.BindAccountsAsync(
                new[] { id },
                new AccountProxyBindingInput(
                    request.Strategy ?? string.Empty,
                    request.ProxyId,
                    request.ExpectedProxyId,
                    ExpectedUseGlobalProxy: request.ExpectedUseGlobalProxy,
                    AcceptWarpTerms: request.AcceptWarpTerms,
                    WarpRequestId: request.WarpRequestId),
                cancellationToken);
            return Results.Ok(result);
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    private static async Task<IResult> BindAccountsAsync(
        BatchAccountProxyBindingRequestDto request,
        ProxyManagementService service,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.Equals(request.Strategy, "proxy_per_account", StringComparison.OrdinalIgnoreCase))
            {
                var ids = (request.AccountIds ?? Array.Empty<int>())
                    .Where(x => x > 0)
                    .Distinct()
                    .ToArray();
                var assignments = await service.PrepareAccountProxyAssignmentsAsync(
                    request.ProxyText,
                    ids.Length,
                    cancellationToken);
                var items = new List<AccountProxyOperationResult>(ids.Length);
                for (var index = 0; index < ids.Length; index++)
                {
                    var accountId = ids[index];
                    var assignment = assignments[index];
                    try
                    {
                        var item = (await service.BindAccountsAsync(
                                new[] { accountId },
                                new AccountProxyBindingInput(
                                    "existing",
                                    assignment.ProxyId,
                                    ExpectedConnection: assignment.ExpectedConnection),
                                cancellationToken))
                            .Items
                            .Single();
                        items.Add(item with
                        {
                            Summary = item.Success
                                ? $"已绑定第 {assignment.SourceLine} 行代理 {assignment.ProxyName}"
                                : item.Summary
                        });
                    }
                    catch (Exception ex) when (IsClientError(ex))
                    {
                        items.Add(new AccountProxyOperationResult(
                            accountId,
                            null,
                            false,
                            "逐账号代理绑定失败",
                            ex.Message,
                            assignment.ProxyId));
                    }
                }

                return Results.Ok(new AccountProxyBatchResult(
                    items.Count(x => x.Success),
                    items.Count(x => !x.Success),
                    items));
            }

            var result = await service.BindAccountsAsync(
                request.AccountIds ?? Array.Empty<int>(),
                new AccountProxyBindingInput(
                    request.Strategy ?? string.Empty,
                    request.ProxyId,
                    AcceptWarpTerms: request.AcceptWarpTerms,
                    WarpRequestId: request.WarpRequestId),
                cancellationToken);
            return Results.Ok(result);
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    private static async Task<IResult> ProbeAccountEgressAsync(
        int id,
        ProxyManagementService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await service.ProbeAccountAsync(id, cancellationToken);
            return Results.Ok(ToDto(result, "account_effective_route"));
        }
        catch (Exception ex) when (IsClientError(ex))
        {
            return ToError(ex);
        }
    }

    private static OutboundProxyInput ToInput(ProxySaveRequestDto request) =>
        new(
            request.Name,
            request.Kind,
            request.Protocol,
            request.Host,
            request.Port,
            request.Username,
            request.Password,
            request.Secret,
            request.ResinPlatform,
            request.ResinAdminUrl,
            request.ResinAdminToken,
            request.IsEnabled,
            request.TestAfterSave,
            request.ClearPassword,
            request.ClearResinAdminToken,
            request.CategoryId);

    private static async Task<IDisposable?> AcquireWarpMutationLeaseAsync(
        int proxyId,
        ProxyManagementService service,
        IWarpProxyUsageGuard warpProxyUsageGuard,
        TemporaryWarpClaimStore temporaryWarpClaims,
        CancellationToken cancellationToken)
    {
        var proxy = await service.GetAsync(
            proxyId,
            cancellationToken: cancellationToken);
        if (proxy?.Kind != OutboundProxyKinds.Warp || proxy.WarpProfile == null)
            return null;

        if (temporaryWarpClaims.OwnsRequest(proxy.WarpProfile.RequestId))
        {
            throw new ProxyInUseException(
                "WARP 正在维护或被账号首次连接流程使用，已阻止修改或删除");
        }

        return warpProxyUsageGuard.TryAcquireMaintenance(proxyId)
            ?? throw new ProxyInUseException(
                "WARP 正在维护或被账号首次连接流程使用，已阻止修改或删除");
    }

    public static ProxyDto ToDto(
        OutboundProxy proxy,
        bool isGlobal = false,
        int globalAccountCount = 0) =>
        ToDto(proxy, isGlobal, globalAccountCount, proxy.Accounts?.Count ?? 0);

    private static ProxyDto ToDto(OutboundProxy proxy, bool isGlobal, int globalAccountCount, int accountCount) =>
        new(
            proxy.Id,
            proxy.Name,
            proxy.Kind,
            proxy.Protocol,
            proxy.Host,
            proxy.Port,
            proxy.Username,
            !string.IsNullOrWhiteSpace(proxy.Password),
            !string.IsNullOrWhiteSpace(proxy.Secret),
            proxy.ResinPlatform,
            proxy.ResinAdminUrl,
            !string.IsNullOrWhiteSpace(proxy.ResinAdminToken),
            proxy.IsEnabled,
            proxy.TestStatus,
            proxy.LastError,
            proxy.LastLatencyMs,
            proxy.EgressIp,
            proxy.EgressCountry,
            proxy.EgressCity,
            proxy.EgressIsp,
            proxy.WarpProfile?.WarpStatus,
            proxy.WarpProfile?.Status,
            proxy.WarpProfile?.ConsecutiveFailures ?? 0,
            proxy.WarpProfile?.LastRecoveryAttemptAtUtc,
            proxy.WarpProfile?.LastRecoveredAtUtc,
            proxy.WarpProfile?.RecoveryCount ?? 0,
            proxy.LastTestedAtUtc,
            proxy.FirstBoundAtUtc,
            accountCount,
            proxy.Category == null ? null : ToDto(proxy.Category),
            isGlobal,
            isGlobal || accountCount > 0,
            accountCount + (isGlobal ? globalAccountCount : 0),
            proxy.CreatedAtUtc,
            proxy.UpdatedAtUtc,
            proxy.ManagedWgcfProfile);

    private static ProxyCategoryDto ToDto(ProxyCategory category) =>
        new(
            category.Id,
            category.Name,
            category.Color,
            category.Description,
            category.Proxies?.Count ?? 0);

    private static ProxyBatchResultDto ToBatchResult(IReadOnlyList<ProxyBatchItemDto> items) =>
        new(items.Count(x => x.Success), items.Count(x => !x.Success), items);

    private static EgressProbeDto ToDto(EgressProbeResult result, string source) =>
        new(
            result.Success,
            result.Ip,
            result.Country,
            result.City,
            result.Isp,
            result.WarpStatus,
            result.LatencyMs,
            result.CheckedAtUtc,
            result.Error,
            source);

    private static bool IsClientError(Exception exception) =>
        exception is ArgumentException
            or InvalidOperationException
            or KeyNotFoundException;

    private static IResult ToError(Exception exception) => exception switch
    {
        ProxyInUseException or ProxyBindingConflictException =>
            Results.Conflict(new OperationResultDto(false, exception.Message)),
        KeyNotFoundException =>
            Results.NotFound(new OperationResultDto(false, exception.Message)),
        _ => Results.BadRequest(new OperationResultDto(false, exception.Message))
    };
}

public sealed record ProxyRenameRequestDto(string? Name);

public sealed record ProxySaveRequestDto(
    string? Name,
    string? Kind,
    string? Protocol,
    string? Host,
    int Port,
    string? Username,
    string? Password,
    string? Secret,
    string? ResinPlatform,
    string? ResinAdminUrl,
    string? ResinAdminToken,
    bool IsEnabled = true,
    bool TestAfterSave = false,
    bool ClearPassword = false,
    bool ClearResinAdminToken = false,
    int? CategoryId = null);

public sealed record ProxyImportRequestDto(string? Text, bool TestAfterImport = false);
public sealed record ProxyBoundAccountDto(
    int Id,
    int DisplayNumber,
    string? Remark,
    string? Nickname,
    string PhoneLastFour,
    int? ProxyId,
    bool UseGlobalProxy);
public sealed record ProxyBoundAccountsDto(
    IReadOnlyList<ProxyBoundAccountDto> Items,
    int Total,
    int Page,
    int PageSize);
public sealed record WarpCreateRequestDto(
    string? Name,
    string? RequestId,
    string? Protocol = null,
    bool AcceptWarpTerms = false);
public sealed record AccountProxyBindingRequestDto(
    string? Strategy,
    int? ProxyId,
    int? ExpectedProxyId,
    bool? ExpectedUseGlobalProxy = null,
    bool AcceptWarpTerms = false,
    string? WarpRequestId = null);
public sealed record BatchAccountProxyBindingRequestDto(
    IReadOnlyList<int>? AccountIds,
    string? Strategy,
    int? ProxyId,
    string? ProxyText,
    bool AcceptWarpTerms = false,
    string? WarpRequestId = null);

public sealed record ProxyCategorySaveRequestDto(
    string? Name,
    string? Color,
    string? Description);
public sealed record ProxyBatchIdsRequestDto(IReadOnlyList<int>? ProxyIds);
public sealed record ProxyBatchCategoryRequestDto(IReadOnlyList<int>? ProxyIds, int? CategoryId);
public sealed record ProxyBatchEnabledRequestDto(IReadOnlyList<int>? ProxyIds, bool IsEnabled);
public sealed record ProxyBatchItemDto(int ProxyId, bool Success, string Summary, string? Error);
public sealed record ProxyBatchResultDto(int Success, int Failed, IReadOnlyList<ProxyBatchItemDto> Items);

public sealed record ProxyDto(
    int Id,
    string Name,
    string Kind,
    string Protocol,
    string Host,
    int Port,
    string? Username,
    bool HasPassword,
    bool HasSecret,
    string? ResinPlatform,
    string? ResinAdminUrl,
    bool HasResinAdminToken,
    bool IsEnabled,
    string TestStatus,
    string? LastError,
    int? LastLatencyMs,
    string? EgressIp,
    string? EgressCountry,
    string? EgressCity,
    string? EgressIsp,
    string? WarpStatus,
    string? WarpRuntimeStatus,
    int WarpConsecutiveFailures,
    DateTime? WarpLastRecoveryAttemptAtUtc,
    DateTime? WarpLastRecoveredAtUtc,
    int WarpRecoveryCount,
    DateTime? LastTestedAtUtc,
    DateTime? FirstBoundAtUtc,
    int AccountCount,
    ProxyCategoryDto? Category,
    bool IsGlobal,
    bool IsInUse,
    int UsageCount,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    string? ManagedWgcfProfile = null);

public sealed record ProxyCategoryDto(
    int Id,
    string Name,
    string? Color,
    string? Description,
    int ProxyCount = 0);

public sealed record EgressProbeDto(
    bool Success,
    string? Ip,
    string? Country,
    string? City,
    string? Isp,
    string? WarpStatus,
    int? LatencyMs,
    DateTime CheckedAtUtc,
    string? Error,
    string Source);
