using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using TelegramPanel.Data;
using TelegramPanel.Web.Services;

namespace TelegramPanel.Web.OpenApi;

internal static class OpenApiEndpoints
{
    private sealed record TokenRequest(string? Name, int[]? AccountIds, string[]? Scopes, bool PanelAdmin = false,
        OpenMessageTargetDto[]? MessageTargets = null, OpenReplyPolicy? ReplyPolicy = null,
        JsonElement ExpiresAtUtc = default, long? Revision = null);
    private sealed record ReplyPauseRequest(bool? Paused);

    public static void MapAccessTokens(this RouteGroupBuilder secured)
    {
        var group = secured.MapGroup("/access-tokens");
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            if (http.User.Identity?.IsAuthenticated != true)
                return Results.Json(new { message = "请启用后台认证并登录后管理令牌" }, statusCode: 403);
            if (HttpMethods.IsPost(http.Request.Method) &&
                !await http.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(http))
                return Results.BadRequest(new { message = "安全校验失败，请刷新页面后重试" });
            return await next(context);
        });
        group.MapGet("", async (OpenTokenStore store, OpenPanelCatalog catalog, AppDbContext db, CancellationToken ct) =>
        {
            var active = store.ActiveTokens();
            var accounts = await db.Accounts.AsNoTracking().Where(a => a.UserId > 0).OrderBy(a => a.DisplayNumber)
                .Select(a => new { a.DisplayNumber, Identity = new OpenAccountIdentity(a.Id, a.UserId, a.Nickname, a.Username) })
                .ToListAsync(ct);
            var current = accounts.ToDictionary(a => a.Identity.Id, a => a.Identity);
            foreach (var token in active)
            {
                if (token.IdentityError(current) is { } reason)
                    await store.RevokeAsync(token.Id, db, reason, token.Revision);
            }
            return Results.Ok(store.Overview(accounts.Select(a => new { a.Identity.Id, a.DisplayNumber, name = a.Identity.DisplayName }), catalog));
        });
        group.MapPost("", (TokenRequest input, OpenTokenStore store, AppDbContext db, CancellationToken ct) =>
            SaveTokenAsync(null, input, store, db, ct));
        group.MapPost("/{id}/edit", (string id, TokenRequest input, OpenTokenStore store, AppDbContext db, CancellationToken ct) =>
            SaveTokenAsync(id, input, store, db, ct));
        group.MapPost("/{id}/reply-pause", (string id, ReplyPauseRequest input, OpenTokenStore store) =>
        {
            if (input.Paused is not bool paused) return Results.BadRequest(new { message = "请指定 paused 为 true 或 false" });
            if (!store.SetReplyPaused(id, paused)) return Results.NotFound(new { message = "找不到已启用受限自动回复的有效令牌" });
            return Results.Ok(new { success = true });
        });
        group.MapPost("/reply-pause", (ReplyPauseRequest input, OpenTokenStore store) =>
        {
            if (input.Paused is not bool paused) return Results.BadRequest(new { message = "请指定 paused 为 true 或 false" });
            store.SetReplyPaused(paused);
            return Results.Ok(new { success = true });
        });
        group.MapPost("/{id}/revoke", async (string id, OpenTokenStore store, AppDbContext db) =>
        {
            if (!await store.RevokeAsync(id, db)) return Results.NotFound(new { message = "令牌不存在" });
            return Results.Ok(new { success = true });
        });
    }

    private static async Task<IResult> SaveTokenAsync(string? id, TokenRequest input, OpenTokenStore store,
        AppDbContext db, CancellationToken ct)
    {
        var original = id == null ? null : store.Editable(id);
        if (id != null && original == null)
            return Results.NotFound(new { message = "令牌不存在或已撤销，请重新授权" });
        if (original != null && original.Revision != input.Revision)
            return Results.Conflict(new { message = "令牌已更新，请刷新后重新编辑" });

        // 省略时保留原期限，显式提交 null 才切换为长期有效。
        var expires = original?.ExpiresAtUtc;
        if (input.ExpiresAtUtc.ValueKind == JsonValueKind.Null) expires = null;
        else if (input.ExpiresAtUtc.ValueKind != JsonValueKind.Undefined)
        {
            if (input.ExpiresAtUtc.ValueKind != JsonValueKind.String || !input.ExpiresAtUtc.TryGetDateTime(out var date)
                || date.Kind != DateTimeKind.Utc || date <= DateTime.UtcNow)
                return Results.BadRequest(new { message = "请选择未来的到期时间，使用带 Z 的 UTC 时间" });
            expires = date;
        }

        var name = input.Name?.Trim();
        var ids = input.AccountIds?.Distinct().ToArray() ?? [];
        var scopes = input.Scopes?.Distinct().ToArray() ?? [];
        if (string.IsNullOrEmpty(name) || name.Length > 64 || ids.Length == 0 || ids.Any(i => i <= 0)
            || !scopes.Contains("accounts:read") || scopes.Any(s => s == null || !OpenCatalog.Scopes.ContainsKey(s)))
            return Results.BadRequest(new { message = "请输入 1 至 64 字的名称，选择账号和有效权限（含查看账号）" });

        // 同时核对旧绑定，禁止借编辑把已失效的授权交给复用同一面板编号的新身份。
        var current = await OpenTokenStore.ReadAccountsAsync(db, original == null ? ids : ids.Union(original.AccountIds).ToArray(), ct);
        if (original?.IdentityError(current) is { } reason)
        {
            await store.RevokeAsync(original.Id, db, reason, original.Revision);
            return Results.Conflict(new { message = $"{reason}，请刷新后重新授权" });
        }
        if (ids.Any(i => !current.ContainsKey(i)))
            return Results.BadRequest(new { message = "所选账号已变化或缺少 Telegram 用户 ID，请刷新账号状态" });
        if (scopes.Contains(OpenPanelOperations.Scope) &&
            (!input.PanelAdmin || await db.Accounts.AnyAsync(a => !ids.Contains(a.Id), ct)))
            return Results.BadRequest(new { message = "面板业务管理需要单独启用，并授权全部账号。请确认所有账号都有有效的 Telegram 用户 ID" });
        try
        {
            var accounts = ids.ToDictionary(i => i, i => current[i]);
            var targets = await OpenMessageAccess.BindAsync(db, accounts, scopes, input.MessageTargets, input.ReplyPolicy, ct);
            var bindings = accounts.ToDictionary(pair => pair.Key, pair => pair.Value.UserId);
            if (original == null)
                return Results.Ok(new { token = store.Create(name, bindings, scopes, targets, input.ReplyPolicy, expires) });
            if (targets != null && original.MessageTargets != null)
            {
                var groups = original.MessageTargets.Where(t => t.GroupId.HasValue)
                    .ToDictionary(t => (t.AccountId, t.GroupId));
                if (targets.Any(t => groups.TryGetValue((t.AccountId, t.GroupId), out var old) && old != t))
                    return Results.Conflict(new { message = "消息群组身份已变化，请先移除旧目标并保存，再重新授权" });
            }
            if (!store.Update(original, name, bindings, scopes, targets, input.ReplyPolicy, expires))
                return Results.Conflict(new { message = "令牌已更新或已撤销，请刷新后重新编辑" });
            return Results.Ok(new { success = true });
        }
        catch (OpenApiException error) when (error.Status == 400)
        {
            return Results.BadRequest(new { message = error.Message });
        }
    }

    public static void MapTelegramOpenApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1").AllowAnonymous();
        api.MapGet("/openapi.json", (HttpContext http, OpenTokenStore store) => WithToken(http, store, async token =>
        {
            await ValidateIdentityAsync(http, token);
            return Results.Json(OpenSpecification.Build(token));
        }));
        foreach (var op in OpenCatalog.All)
        {
            api.MapMethods(op.Path, [op.Method], (HttpContext http, OpenTokenStore store) => WithToken(http, store, async token =>
            {
                var route = http.Request.RouteValues.Select(p => KeyValuePair.Create(p.Key, p.Value?.ToString()));
                if (op.Write && http.Request.Query.Count > 0)
                    throw OpenCall.Invalid("写操作请将参数放在 JSON 请求体中");
                if (!op.Write)
                    route = route.Concat(http.Request.Query.SelectMany(p => p.Value.Select(v => KeyValuePair.Create(p.Key, v))));
                var (body, accounts) = op.Write
                    ? await ReadBodyAsync(http, token)
                    : (default(JsonElement), await ValidateIdentityAsync(http, token));
                var response = await InvokeAsync(http, token, accounts, op, body, route);
                if (response.Body is OpenError { RetryAfter: int seconds })
                    http.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Json(response.Body, statusCode: response.Status);
            }));
        }
        app.MapPost("/mcp", (HttpContext http, OpenTokenStore store) => WithToken(http, store, token => OpenMcp.HandleAsync(http, token)))
            .AllowAnonymous();
    }

    private static async Task<IResult> WithToken(HttpContext http, OpenTokenStore store, Func<OpenToken, Task<IResult>> handle)
    {
        http.Response.Headers.CacheControl = "no-store";
        var header = http.Request.Headers.Authorization.ToString();
        if (!AuthenticationHeaderValue.TryParse(header, out var auth) ||
            !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            store.Authenticate(auth.Parameter ?? "") is not { } token)
        {
            http.Response.Headers.WWWAuthenticate = "Bearer";
            return Results.Json(new OpenError("unauthorized", "请提供有效的访问令牌", false, null), statusCode: 401);
        }
        try
        {
            return await handle(token);
        }
        catch (OpenApiException e)
        {
            return Results.Json(e.Body, statusCode: e.Status);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new OpenError("invalid_json", "请求体必须是有效的 JSON", false, null));
        }
    }

    // 授权摘要复用本次身份快照，避免换绑时读到另一个账号的昵称。
    private static async Task<IReadOnlyDictionary<int, OpenAccountIdentity>> ValidateIdentityAsync(HttpContext http, OpenToken token)
    {
        var store = http.RequestServices.GetRequiredService<OpenTokenStore>();
        var db = http.RequestServices.GetRequiredService<AppDbContext>();
        var accounts = await store.GetAuthorizedAccountsAsync(token, db, http.RequestAborted);
        if (accounts != null) return accounts;
        http.Response.Headers.WWWAuthenticate = "Bearer";
        throw new OpenApiException(401, "unauthorized", "授权已变化、到期或撤销，请重新核对令牌");
    }

    internal static async Task<(JsonElement Body, IReadOnlyDictionary<int, OpenAccountIdentity> Accounts)> ReadBodyAsync(
        HttpContext http, OpenToken token)
    {
        if (!http.Request.HasJsonContentType())
            throw new OpenApiException(415, "unsupported_media_type", "请使用 application/json");
        var limit = token.Scopes.Contains(OpenPanelOperations.Scope) ? 16 * 1024 * 1024 : 256 * 1024;
        if (http.Request.ContentLength > limit)
            throw new OpenApiException(413, "payload_too_large", $"请求体超过 {limit / 1024} KiB");
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            feature.MaxRequestBodySize = Math.Min(feature.MaxRequestBodySize ?? limit, limit);
        var body = await http.Request.ReadFromJsonAsync<JsonElement>(http.RequestAborted);
        // POST 在读完请求体后再核对授权，避免等待客户端上传期间已撤销的令牌继续执行。
        return (body, await ValidateIdentityAsync(http, token));
    }

    internal static async Task<OpenResponse> InvokeAsync(HttpContext http, OpenToken token,
        IReadOnlyDictionary<int, OpenAccountIdentity> accounts, OpenOperation op,
        JsonElement body, IEnumerable<KeyValuePair<string, string?>>? parameters = null)
    {
        var store = http.RequestServices.GetRequiredService<OpenTokenStore>();
        OpenResponse response;
        var logName = op.Name;
        try
        {
            if (!op.Allowed(token))
                throw new OpenApiException(403, "insufficient_scope", $"缺少权限 {op.Scope}");
            var args = OpenCall.Parse(op, body, parameters);
            var call = new OpenCall(http.RequestServices, token, accounts, args, http.RequestAborted);
            if (op.Scope == OpenPanelOperations.Scope)
            {
                if (OpenPanelActions.Titles.TryGetValue(call.Text("action"), out var title)) logName += " · " + title;
                await OpenPanelOperations.RequireAdminAsync(call);
            }
            if (args.ContainsKey("account") && !token.AccountIds.Contains(call.AccountId))
                throw new OpenApiException(403, "account_denied", "账号未授权");
            response = op.Mutates
                ? await store.ExecuteOnceAsync(call, op, args, () => ExecuteAsync(op, call))
                : await ExecuteAsync(op, call);
        }
        catch (OpenApiException e)
        {
            response = new(e.Status, e.Body);
        }
        store.Log(token.Id, logName, response.Status);
        return response;
    }

    private static async Task<OpenResponse> ExecuteAsync(OpenOperation op, OpenCall call)
    {
        try
        {
            var result = await op.Execute(call);
            return result as OpenResponse ?? new(200, result);
        }
        catch (OpenApiException e)
        {
            return new(e.Status, e.Body);
        }
        catch (Exception e) when (OpenApiException.FromTelegram(e, op.Mutates) is { } error)
        {
            return new(error.Status, error.Body);
        }
        catch (TelegramPanel.Core.Interfaces.UnsupportedChatOptionException e)
        {
            return new(400, OpenCall.Invalid(e.Message).Body);
        }
        catch (OperationCanceledException) when (call.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            call.Get<ILoggerFactory>().CreateLogger("OpenApi").LogError(
                "开放接口 {Operation} 调用失败，异常类型 {Type}", op.Name, e.GetType().Name);
            return new(502, new OpenError("operation_failed", "调用失败，请核对面板中的实际执行结果", !op.Mutates, null));
        }
    }
}
