using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Services;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data.Repositories;
using TelegramPanel.Modules;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TelegramPanel.Web.OpenApi;
using TelegramPanel.Web.Api;
using TelegramPanel.Web.Services;
using Xunit;

namespace TelegramPanel.Web.Tests;

public sealed partial class OpenApiTests
{
    [Fact]
    public async Task ManagingAccessTokensRequiresPanelLoginAndCsrf()
    {
        await using var panel = new TestPanel();
        var secret = panel.Store.Create("外部调用", new() { [7] = 1007 }, OpenCatalog.Scopes.Keys.ToArray());
        const string route = "/api/panel/access-tokens";
        var denied = await panel.Call("GET", route, secret);
        Assert.Equal(403, denied.Status);
        var request = new { name = "新增令牌", accountIds = new[] { 7 }, scopes = new[] { "accounts:read" } };
        var noCsrf = await panel.Call("POST", route, secret, request, admin: true);
        Assert.Equal(400, noCsrf.Status);
        Assert.Contains("安全校验", noCsrf.Body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task EditingKeepsTheSecretAndEnforcesNewPermissionsAndExpiration()
    {
        await using var panel = new TestPanel();
        const string route = "/api/panel/access-tokens";
        const string edit = route + "/{id}/edit";
        var expires = DateTime.UtcNow.AddDays(1);
        var create = new { name = "测试", accountIds = new[] { 7 }, scopes = new[] { "accounts:read", "channels:create" }, expiresAtUtc = expires };
        var created = await panel.Call("POST", route, "", create, admin: true, csrf: true);
        var secret = created.Body.GetProperty("token").GetString()!;
        var original = panel.Store.Authenticate(secret)!;
        Assert.Equal(expires, original.ExpiresAtUtc);
        var change = new { name = "只读", accountIds = new[] { 7 }, scopes = new[] { "accounts:read" }, revision = 0, expiresAtUtc = expires.AddDays(1) };
        Assert.Equal(403, (await panel.Call("POST", edit, secret, change, id: original.Id)).Status);
        Assert.Equal(400, (await panel.Call("POST", edit, "", change, id: original.Id, admin: true)).Status);
        var saved = await panel.Call("POST", edit, "", change, id: original.Id, admin: true, csrf: true);
        Assert.Equal(200, saved.Status);
        Assert.False(saved.Body.TryGetProperty("token", out _));
        var updated = panel.ReloadStore().Authenticate(secret)!;
        Assert.Equal(original.Id, updated.Id);
        Assert.Equal(original.CreatedAtUtc, updated.CreatedAtUtc);
        Assert.Equal(change.expiresAtUtc, updated.ExpiresAtUtc);
        Assert.Equal(change.scopes, updated.Scopes);
        Assert.Null(await panel.Store.AuthorizeAsync(original, panel.Db, default));
        Assert.Equal(409, (await panel.Call("POST", edit, "", change, id: original.Id, admin: true, csrf: true)).Status);
        var mcp = await panel.Call("POST", "/mcp", secret, new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        Assert.Contains("telegram_accounts", mcp.Body.ToString());
        Assert.DoesNotContain("telegram_new_channel", mcp.Body.ToString());
        Assert.Equal(403, (await panel.Call("POST", "/api/v1/accounts/{account}/channels", secret,
            new { title = "已移除权限", request_id = "test" }, "7")).Status);
    }

    [Fact]
    public async Task ExpiredTokensCanBeRenewedButRevokedTokensCannotBeRestored()
    {
        await using var panel = new TestPanel();
        var secret = panel.Store.Create("过期", new() { [7] = 1007 }, ["accounts:read"], expiresAtUtc: DateTime.UtcNow.AddDays(-1));
        var list = await panel.Call("GET", "/api/panel/access-tokens", "", admin: true);
        var row = list.Body.GetProperty("tokens")[0];
        var id = row.GetProperty("id").GetString();
        Assert.Equal(JsonValueKind.Null, row.GetProperty("revokedAtUtc").ValueKind);
        Assert.Null(panel.Store.Active(id!));
        Assert.Empty(panel.Store.ActiveTokens());
        Assert.Equal(401, (await panel.Call("GET", "/api/v1/context", secret)).Status);
        Assert.Equal(401, (await panel.Call("POST", "/mcp", secret, new { })).Status);
        Task<(int Status, JsonElement Body)> Edit(string? expiresAtUtc, long revision = 0) =>
            panel.Call("POST", "/api/panel/access-tokens/{id}/edit", "",
                new { name = "续期", accountIds = new[] { 7 }, scopes = new[] { "accounts:read" }, expiresAtUtc, revision },
                id: id, admin: true, csrf: true);
        Assert.Equal(400, (await Edit("2020-01-01T00:00:00Z")).Status);
        Assert.Equal(400, (await Edit("无效时间")).Status);
        Assert.Equal(200, (await Edit(null)).Status);
        Assert.Null(panel.ReloadStore().Authenticate(secret)!.ExpiresAtUtc);
        Assert.True(panel.Store.Revoke(id!));
        Assert.Equal(404, (await Edit(null, 1)).Status);
        Assert.Null(panel.Store.Authenticate(secret));
    }

    [Fact]
    public async Task OverviewKeepsTheSecretAndRecordsOnlyRemovedAccountsAcrossReloads()
    {
        await using var panel = new TestPanel();
        var noIdentity = TestPanel.NewAccount(8);
        noIdentity.UserId = 0;
        panel.Db.Accounts.Add(noIdentity);
        await panel.Db.SaveChangesAsync();
        var expiry = DateTime.UtcNow.AddDays(2);
        var secret = panel.Store.Create("多个账号", new() { [7] = 1007, [720] = 1720, [8] = 1008 },
            ["accounts:read"], expiresAtUtc: expiry);
        var original = panel.Store.Authenticate(secret)!;
        var list = await panel.Call("GET", "/api/panel/access-tokens", "", admin: true);
        var row = list.Body.GetProperty("tokens")[0];
        Assert.Equal(JsonValueKind.Null, row.GetProperty("revokedAtUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("revocationReason").ValueKind);
        Assert.Contains("ID 720 已删除", row.GetProperty("lastBindingChange").GetString());
        Assert.Contains("ID 8 缺少", row.GetProperty("lastBindingChange").GetString());
        Assert.DoesNotContain("1720", row.GetProperty("lastBindingChange").GetString());
        Assert.Single(list.Body.GetProperty("accounts").EnumerateArray());
        var saved = panel.ReloadStore().Authenticate(secret)!;
        Assert.Equal(new[] { 7 }, saved.AccountIds);
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal(original.CreatedAtUtc, saved.CreatedAtUtc);
        Assert.Equal(expiry, saved.ExpiresAtUtc);
        Assert.Equal(1, saved.Revision);
        Assert.Equal(row.GetProperty("lastBindingChange").GetString(), saved.LastBindingChange!.Reason);
        // 另一请求已经取得相同的旧快照，仍可按收窄后的范围继续调用。
        var concurrent = await panel.Store.AuthorizeAsync(original, panel.Db, default);
        Assert.Equal(saved.Revision, concurrent!.Token.Revision);
        Assert.Equal(7, Assert.Single(concurrent.Accounts).Key);
        Assert.Equal(200, (await panel.Call("GET", "/api/v1/context", secret)).Status);
        Assert.Equal(saved.Revision, panel.Store.Authenticate(secret)!.Revision);
    }

    [Fact]
    public async Task StaleEditCannotAuthorizeReplacementIdentityAndHttpUsesOnlyRemainingAccounts()
    {
        await using var panel = new TestPanel();
        panel.Db.Accounts.Add(TestPanel.NewAccount(8));
        await panel.Db.SaveChangesAsync();
        var secret = panel.Store.Create("双账号", new() { [7] = 1007, [8] = 1008 }, ["accounts:read"]);
        var original = panel.Store.Authenticate(secret)!;
        await panel.Db.Accounts.Where(a => a.Id == 8).ExecuteUpdateAsync(s => s.SetProperty(a => a.UserId, 2008L));
        var changed = new { name = "编辑", accountIds = new[] { 7, 8 }, scopes = original.Scopes, revision = 0 };
        var edit = await panel.Call("POST", "/api/panel/access-tokens/{id}/edit", "", changed,
            id: original.Id, admin: true, csrf: true);
        Assert.Equal(409, edit.Status);
        Assert.Equal(new[] { 7 }, panel.Store.Authenticate(secret)!.AccountIds);
        var stale = await panel.Store.ReconcileAsync(original, new Dictionary<int, OpenAccountIdentity>(), panel.Db);
        Assert.Null(stale);
        Assert.Equal(403, (await panel.Call("GET", "/api/v1/accounts/{account}", secret, account: "8")).Status);
        Assert.Equal(200, (await panel.Call("GET", "/api/v1/accounts/{account}", secret, account: "7")).Status);
    }

    [Fact]
    public async Task AuthorizedCatalogMatchesOpenApiAndMcp()
    {
        await using var panel = new TestPanel();
        var secret = panel.Store.Create("所有权限", new() { [7] = 1007 }, OpenCatalog.Scopes.Keys.ToArray());
        var spec = await panel.Call("GET", "/api/v1/openapi.json", secret);
        var paths = spec.Body.GetProperty("paths");
        var context = await panel.Call("GET", "/api/v1/context", secret);
        var overview = await panel.Call("GET", "/api/panel/access-tokens", "", admin: true);
        Assert.Equal(200, overview.Status);
        Assert.Equal(context.Body.GetProperty("operations").ToString(), overview.Body.GetProperty("operations").ToString());
        Assert.DoesNotContain(secret, overview.Body.ToString());
        var operations = context.Body.GetProperty("operations").EnumerateArray()
            .ToDictionary(op => op.GetProperty("name").GetString()!);
        var list = await panel.Call("POST", "/mcp", secret, new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        var tools = list.Body.GetProperty("result").GetProperty("tools").EnumerateArray()
            .ToDictionary(tool => tool.GetProperty("name").GetString()!);
        Assert.Equal(operations.Keys.Order(), tools.Keys.Order());
        foreach (var (name, op) in operations)
        {
            var path = op.GetProperty("path").GetString()!;
            var method = op.GetProperty("method").GetString()!.ToLowerInvariant();
            Assert.Equal(name, paths.GetProperty(path).GetProperty(method).GetProperty("operationId").GetString());
            var schema = op.GetProperty("inputSchema");
            Assert.Equal(schema.ToString(), tools[name].GetProperty("inputSchema").ToString());
            if (method == "post") Assert.Contains(schema.GetProperty("required").EnumerateArray(), f => f.GetString() == "request_id");
            if (op.GetProperty("scope").GetString() is MessageScopes.Groups or MessageScopes.Direct)
            {
                var response = paths.GetProperty(path).GetProperty(method).GetProperty("responses").GetProperty("200");
                var output = response.GetProperty("content").GetProperty("application/json").GetProperty("schema");
                Assert.Equal(output.ToString(), tools[name].GetProperty("outputSchema").ToString());
                Assert.Equal("array", output.GetProperty("properties").GetProperty("messages").GetProperty("type").GetString());
            }
            if (op.GetProperty("scope").GetString() is MessageScopes.Send or MessageScopes.Reply)
            {
                var options = schema.GetProperty("oneOf");
                Assert.Equal(new[] { "group", "user_id" }, options.EnumerateArray().Select(o => o.GetProperty("required")[0].GetString()));
                var request = paths.GetProperty(path).GetProperty(method).GetProperty("requestBody").GetProperty("content");
                Assert.Equal(options.ToString(), request.GetProperty("application/json").GetProperty("schema").GetProperty("oneOf").ToString());
            }
            var preview = name is "telegram_message_preview" or "telegram_reply_preview";
            Assert.Equal(method == "get" || preview, tools[name].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        }
    }

    [Fact]
    public async Task ContextPairsAuthorizedIdsWithCurrentNicknamesInTokenOrder()
    {
        await using var panel = new TestPanel();
        var usernameOnly = TestPanel.NewAccount(8);
        usernameOnly.Nickname = " ";
        usernameOnly.Username = "demo_user";
        var unnamed = TestPanel.NewAccount(9);
        unnamed.Nickname = null;
        unnamed.Remark = "private-remark";
        panel.Db.Accounts.AddRange(usernameOnly, unnamed, TestPanel.NewAccount(10));
        await panel.Db.SaveChangesAsync();
        var secret = panel.Store.Create("账号摘要", new() { [8] = 1008, [7] = 1007, [9] = 1009 }, ["accounts:read"]);
        var http = await panel.Call("GET", "/api/v1/context", secret);
        Assert.Equal("账号7", http.Body.GetProperty("accounts")[1].GetProperty("nickname").GetString());

        await panel.Db.Accounts.Where(a => a.Id == 7).ExecuteUpdateAsync(s => s.SetProperty(a => a.Nickname, "运营助手"));
        var mcp = await panel.Call("POST", "/mcp", secret, new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "telegram_context" }
        });
        var result = mcp.Body.GetProperty("result");
        var context = result.GetProperty("structuredContent");
        var accounts = context.GetProperty("accounts").EnumerateArray().ToArray();
        Assert.Equal(new[] { 8, 7, 9 }, context.GetProperty("account_ids").EnumerateArray().Select(id => id.GetInt32()));
        Assert.Equal(new[] { 8, 7, 9 }, accounts.Select(a => a.GetProperty("id").GetInt32()));
        Assert.Equal(new[] { "@demo_user", "运营助手", "未命名账号" }, accounts.Select(a => a.GetProperty("nickname").GetString()));
        Assert.All(accounts, a => Assert.Equal(2, a.EnumerateObject().Count()));
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.Contains("运营助手", text);
        Assert.DoesNotContain("账号10", text);
        Assert.DoesNotContain("private-", text);
    }

    [Fact]
    public async Task BearerScopeAndAccountChecksApplyToHttpAndMcp()
    {
        await using var panel = new TestPanel();
        var secret = panel.Store.Create("只读", new() { [7] = 1007 }, ["accounts:read"]);
        var context = await panel.Call("GET", "/api/v1/context", secret);
        Assert.Equal(200, context.Status);
        Assert.DoesNotContain("telegram_send", context.Body.ToString());
        Assert.DoesNotContain(secret, context.Body.ToString());
        var mcp = await panel.Call("POST", "/mcp", secret, new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        Assert.Contains("telegram_accounts", mcp.Body.ToString());
        Assert.DoesNotContain("telegram_new_channel", mcp.Body.ToString());
        var spec = await panel.Call("GET", "/api/v1/openapi.json", secret);
        Assert.Contains("telegram_accounts", spec.Body.ToString());
        Assert.DoesNotContain("telegram_new_channel", spec.Body.ToString());
        var denied = await panel.Call("POST", "/api/v1/accounts/{account}/messages", secret,
            new { text = "内容", chat = "@demo_user", request_id = "once" }, "7");
        Assert.Equal(403, denied.Status);
        var foreign = await panel.Call("POST", "/mcp", secret, new
        {
            jsonrpc = "2.0", id = 2, method = "tools/call",
            @params = new { name = "telegram_me", arguments = new { account = 8 } }
        });
        Assert.Contains("account_denied", foreign.Body.ToString());
        Assert.True(panel.Store.Revoke(panel.Store.Authenticate(secret)!.Id));
        Assert.Equal(401, (await panel.Call("GET", "/api/v1/context", secret)).Status);
        Assert.Equal(401, (await panel.Call("POST", "/mcp", secret, new { })).Status);
    }

    [Fact]
    public async Task AccountListAndDashboardOnlyShowAuthorizedResources()
    {
        await using var panel = new TestPanel();
        var db = panel.Db;
        db.Accounts.Add(TestPanel.NewAccount(8));
        foreach (int id in new[] { 7, 8 })
        {
            db.Channels.Add(new Channel { Id = id, TelegramId = 2000 + id, Title = $"频道{id}",
                IsBroadcast = true, CreatorAccountId = id });
            db.AccountChannels.Add(new AccountChannel { AccountId = id, ChannelId = id, IsCreator = true });
        }
        await db.SaveChangesAsync();
        var secret = panel.Store.Create("查询", new() { [7] = 1007 }, ["accounts:read", "dashboard:read", "channels:post"]);
        var accounts = await panel.Call("GET", "/api/v1/accounts", secret);
        Assert.True(accounts.Status == 200, accounts.Body.ToString());
        var single = Assert.Single(accounts.Body.GetProperty("accounts").EnumerateArray());
        Assert.Equal(7, single.GetProperty("id").GetInt32());
        Assert.Equal(1, single.GetProperty("channel_count").GetInt32());
        Assert.DoesNotContain("private-", accounts.Body.ToString());
        var dashboard = await panel.Call("GET", "/api/v1/dashboard", secret);
        Assert.Equal(1, dashboard.Body.GetProperty("account_count").GetInt32());
        Assert.Equal(1, dashboard.Body.GetProperty("channel_count").GetInt32());
        var missing = await panel.Call("POST", "/mcp", secret, new
        {
            jsonrpc = "2.0", id = 3, method = "tools/call",
            @params = new { name = "telegram_channel_post", arguments = new { channel = 7, text = "内容", request_id = "id" } }
        });
        Assert.Contains("invalid_arguments", missing.Body.ToString());
    }

    [Fact]
    public async Task ScheduledCreationIsDeduplicatedAndIsolatedByToken()
    {
        await using var panel = new TestPanel();
        var db = panel.Db;
        string[] permissions = ["accounts:read", "channels:create"];
        var first = panel.Store.Create("运营", new() { [7] = 1007 }, permissions);
        var second = panel.Store.Create("其他", new() { [7] = 1007 }, permissions);
        var at = DateTimeOffset.UtcNow.AddDays(1).ToString("o");
        var body = new { title = "测试频道", at, request_id = "once" };
        const string route = "/api/v1/accounts/{account}/channels";
        var duplicate = await panel.Call("POST", route, first, new { account = 7, body.title, at, body.request_id }, "8");
        Assert.Equal(400, duplicate.Status);
        var created = await panel.Call("POST", route, first, body, "7");
        Assert.True(created.Status == 202, created.Body.ToString());
        var taskId = created.Body.GetProperty("task_id").GetString()!;
        var retry = await panel.Call("POST", "/mcp", first, new
        {
            jsonrpc = "2.0", id = 10, method = "tools/call",
            @params = new { name = "telegram_new_channel", arguments = new { account = 7, body.request_id, at, body.title } }
        });
        Assert.Equal(taskId, retry.Body.GetProperty("result").GetProperty("structuredContent").GetProperty("task_id").GetString());
        Assert.Single(db.BatchTasks.AsNoTracking());
        var conflict = await panel.Call("POST", route, first, new { title = "新标题", at, body.request_id }, "7");
        Assert.Equal(409, conflict.Status);
        var tasks = panel.Services.GetRequiredService<BatchTaskManagementService>();
        var id = int.Parse(taskId);
        Assert.True(await tasks.TryPauseTaskAsync(id));
        Assert.True(await tasks.TryResumeTaskAsync(id));
        Assert.False(await tasks.TryStartTaskAsync(id));
        Assert.Equal(0, await OpenTaskOperations.CancelPendingAsync(db, panel.Store.Authenticate(second)!.Id));
        Assert.Equal(1, await OpenTaskOperations.CancelPendingAsync(db, panel.Store.Authenticate(first)!.Id));
        Assert.Equal("canceled", (await tasks.GetTaskAsync(id))!.Status);
    }

    [Fact]
    public async Task FirstMcpCallAfterDeletionKeepsOtherAccountsAndTheirScheduledTasks()
    {
        await using var panel = new TestPanel();
        panel.Db.Accounts.Add(TestPanel.NewAccount(720));
        await panel.Db.SaveChangesAsync();
        var secret = panel.Store.Create("双账号", new() { [720] = 1720, [7] = 1007 }, ["accounts:read", "channels:create"]);
        var tasks = panel.Services.GetRequiredService<BatchTaskManagementService>();
        async Task<int> Schedule(string account)
        {
            var scheduled = await panel.Call("POST", "/api/v1/accounts/{account}/channels", secret,
                new { title = "定时创建", at = DateTimeOffset.UtcNow.AddDays(1), request_id = "schedule-" + account }, account);
            Assert.Equal(202, scheduled.Status);
            return int.Parse(scheduled.Body.GetProperty("task_id").GetString()!);
        }
        var retained = await Schedule("7");
        var removed = await Schedule("720");
        Assert.True(await tasks.TryPauseTaskAsync(removed));
        await panel.Db.Accounts.Where(a => a.Id == 720).ExecuteDeleteAsync();
        var mcp = await panel.Call("POST", "/mcp", secret, new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "telegram_context" }
        });
        Assert.Equal(200, mcp.Status);
        var context = mcp.Body.GetProperty("result").GetProperty("structuredContent");
        Assert.Equal(new[] { 7 }, context.GetProperty("account_ids").Deserialize<int[]>());
        Assert.Equal("pending", (await tasks.GetTaskAsync(retained))!.Status);
        Assert.Equal("canceled", (await tasks.GetTaskAsync(removed))!.Status);
        Assert.Equal(new[] { 7 }, panel.ReloadStore().Authenticate(secret)!.AccountIds);
        await panel.Db.Accounts.Where(a => a.Id == 7).ExecuteUpdateAsync(s => s.SetProperty(a => a.UserId, 2007L));
        Assert.Equal(401, (await panel.Call("GET", "/api/v1/context", secret)).Status);
        Assert.Equal("canceled", (await tasks.GetTaskAsync(retained))!.Status);
        Assert.Null(panel.ReloadStore().Authenticate(secret));
        var overview = await panel.Call("GET", "/api/panel/access-tokens", "", admin: true);
        Assert.Contains("ID 7", overview.Body.GetProperty("tokens")[0].GetProperty("revocationReason").GetString());
    }

    [Fact]
    public async Task TokenRevokedWhileReceivingWriteIsRejectedBeforeExecution()
    {
        await using var panel = new TestPanel();
        var secret = panel.Store.Create("写操作", new() { [7] = 1007 }, ["accounts:remark"]);
        var token = panel.Store.Authenticate(secret)!;
        var http = new DefaultHttpContext { RequestServices = panel.Services };
        http.Request.Method = "POST";
        http.Request.ContentType = "application/json";
        http.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { remark = "备注" }));
        await panel.Store.RevokeAsync(token.Id, panel.Db);
        var error = await Assert.ThrowsAsync<OpenApiException>(() => OpenApiEndpoints.ReadBodyAsync(http, token));
        Assert.Equal(401, error.Status);
    }

    [Fact]
    public async Task LegacyTokenWithoutTelegramIdentitiesRequiresReauthorization()
    {
        await using var panel = new TestPanel();
        var secret = panel.Store.Create("旧开发版", new() { [7] = 1007 }, ["accounts:read"]);
        var token = panel.Store.Authenticate(secret)!;
        await panel.Db.Accounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.LastLoginAt, DateTime.UtcNow));
        Assert.NotNull(await panel.ReloadStore().AuthorizeAsync(token, panel.Db, default));
        await panel.WriteLegacyTokenAsync(token);
        var store = panel.ReloadStore();
        Assert.Null(await store.AuthorizeAsync(store.Authenticate(secret)!, panel.Db, default));
        Assert.Null(panel.ReloadStore().Authenticate(secret));
    }

    [Fact]
    public async Task IndependentAccountUpdatesPreserveConcurrentChanges()
    {
        await using var panel = new TestPanel();
        var account = await panel.Db.Accounts.SingleAsync();
        var secret = panel.Store.Create("备注", new() { [7] = 1007 }, ["accounts:remark"]);
        await panel.Db.Accounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.IsActive, false));
        var result = await panel.Call("POST", "/api/v1/accounts/{account}/remark", secret,
            new { remark = "新备注", request_id = "edit" }, "7");
        Assert.True(result.Status == 200, result.Body.ToString());
        account.TelegramStatusSummary = "检测完成";
        await new AccountRepository(panel.Db).UpdateAsync(account);
        var saved = await panel.Db.Accounts.AsNoTracking().SingleAsync();
        Assert.False(saved.IsActive);
        Assert.Equal("新备注", saved.Remark);
        Assert.Equal("检测完成", saved.TelegramStatusSummary);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ScheduledHandlerRechecksIdentityAndOnlyCreatesOnce(bool replaced, bool multiple)
    {
        await using var panel = new TestPanel();
        panel.Db.Accounts.Add(TestPanel.NewAccount(8));
        await panel.Db.SaveChangesAsync();
        var bindings = new Dictionary<int, long> { [7] = 1007 };
        if (multiple) bindings.Add(8, 1008);
        var secret = panel.Store.Create("创建群", bindings, ["groups:create"]);
        var created = await panel.Call("POST", "/api/v1/accounts/{account}/groups", secret,
            new { title = "测试群", at = DateTimeOffset.UtcNow.AddHours(1), request_id = "create" }, "7");
        Assert.Equal(202, created.Status);
        var tasks = panel.Services.GetRequiredService<BatchTaskManagementService>();
        var id = int.Parse(created.Body.GetProperty("task_id").GetString()!);
        Assert.False(await tasks.TryStartTaskAsync(id));
        await panel.Db.BatchTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.NextEligibleAtUtc, DateTime.UtcNow.AddMinutes(-1)));
        Assert.True(await tasks.TryStartTaskAsync(id));
        var replacedId = replaced ? 7 : 8;
        await panel.Db.Accounts.Where(a => a.Id == replacedId).ExecuteUpdateAsync(s => s.SetProperty(a => a.UserId, 9007L));
        var handler = new OpenCreationHandler();
        await handler.ExecuteAsync(new TaskHost((await tasks.GetTaskAsync(id))!, panel.Services), default);
        var task = (await tasks.GetTaskAsync(id))!;
        if (replaced)
        {
            Assert.Equal("canceled", task.Status);
            Assert.Equal(0, panel.Groups.CreatedGroups);
            if (multiple) Assert.Equal(new[] { 8 }, panel.Store.Authenticate(secret)!.AccountIds);
            else Assert.Null(panel.Store.Authenticate(secret));
            return;
        }
        Assert.Equal(new[] { 7 }, panel.Store.Authenticate(secret)!.AccountIds);
        Assert.Equal(3007, JsonSerializer.Deserialize<OpenCreation>(task.Config!)!.TelegramId);
        await handler.ExecuteAsync(new TaskHost(task, panel.Services), default);
        Assert.Equal(1, panel.Groups.CreatedGroups);
        Assert.Equal(7, (await panel.Db.AccountGroups.SingleAsync()).AccountId);
    }

    [Fact]
    public void UnsupportedGroupRightsAndBasicGroupBansAreRejected()
    {
        var group = new TL.Channel();
        Assert.Equal((AdminRights)121, GroupService.ResolveAdminRights(group, null, null, true));
        foreach (var rights in new[] { AdminRights.PostMessages, AdminRights.EditMessages, AdminRights.BasicAdmin, AdminRights.ManageTopics })
            Assert.Throws<UnsupportedChatOptionException>(() => GroupService.ResolveAdminRights(group, rights, null, true));
        Assert.Equal(AdminRights.InviteUsers, GroupService.ResolveAdminRights(group, AdminRights.InviteUsers, null, true));
        var basic = new TL.Chat();
        Assert.Null(GroupService.ResolveAdminRights(basic, null, null, true));
        Assert.Throws<UnsupportedChatOptionException>(() => GroupService.ResolveAdminRights(basic, AdminRights.InviteUsers, null, true));
        Assert.Throws<UnsupportedChatOptionException>(() => GroupService.ResolveAdminRights(basic, null, "头衔", true));
        Assert.Throws<UnsupportedChatOptionException>(() => GroupService.ValidateKick(basic, true));
        GroupService.ValidateKick(basic, false);
        GroupService.ValidateKick(group, true);
    }

    [Fact]
    public async Task GroupUpdateOmitsOtherFieldsAndAdminResponseUsesVerifiedRights()
    {
        await using var panel = new TestPanel();
        panel.Db.Groups.Add(new Group { Id = 5, TelegramId = 3007, Title = "旧标题", About = "旧简介",
            Username = "demo_group", CreatorAccountId = 7, AccessHash = 99 });
        await panel.Db.SaveChangesAsync();
        await panel.Db.Groups.ExecuteUpdateAsync(s => s.SetProperty(g => g.Title, "并发修改"));
        var secret = panel.Store.Create("运营", new() { [7] = 1007 }, ["groups:update", "groups:set_admin"]);
        var update = await panel.Call("POST", "/api/v1/groups/{group}", secret,
            new { account = 7, about = "新简介", request_id = "profile" }, group: "5");
        Assert.True(update.Status == 200, update.Body.ToString());
        Assert.Equal("并发修改", update.Body.GetProperty("title").GetString());
        var change = Assert.Single(panel.Groups.ProfileUpdates);
        Assert.Null(change.Title);
        Assert.Equal("新简介", change.About);
        var saved = await panel.Db.Groups.AsNoTracking().SingleAsync();
        Assert.Equal("并发修改", saved.Title);
        Assert.Equal("新简介", saved.About);
        Assert.Equal("demo_group", saved.Username);
        var grant = await panel.Call("POST", "/api/v1/groups/{group}/admins", secret,
            new { account = 7, username = "demo_user", rights = 33, admin_title = "申请头衔", request_id = "grant" }, group: "5");
        Assert.Equal(32, grant.Body.GetProperty("rights").GetInt32());
        Assert.Equal("实际头衔", grant.Body.GetProperty("admin_title").GetString());
    }

    [Fact]
    public async Task RetiredOperationsAreAbsentForLegacyTokensAndAllScopes()
    {
        await using var panel = new TestPanel();
        string[] retired = ["proxies:read", "device_profiles:read", "settings:read", "modules:read", "tasks:read", "tasks:pause", "tasks:resume", "tasks:cancel"];
        var secret = panel.Store.Create("旧令牌", new() { [7] = 1007 }, ["accounts:read", .. retired]);
        Assert.Equal(new[] { "accounts:read" }, panel.ReloadStore().Authenticate(secret)!.Scopes);
        Assert.Empty(OpenCatalog.Scopes.Keys.Intersect(retired));
        var all = panel.Store.Create("常规", new() { [7] = 1007 }, OpenCatalog.Scopes.Keys.ToArray());
        var spec = await panel.Call("GET", "/api/v1/openapi.json", all);
        var paths = spec.Body.GetProperty("paths").EnumerateObject().Select(p => p.Name);
        string[] roots = ["/tasks", "/proxies", "/proxy-categories", "/device-profiles", "/settings", "/modules"];
        Assert.DoesNotContain(paths, path => roots.Any(root => path == root || path.StartsWith(root + "/")));
        var mcp = await panel.Call("POST", "/mcp", secret, new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "telegram_tasks" }
        });
        Assert.Equal(-32602, mcp.Body.GetProperty("error").GetProperty("code").GetInt32());
    }

    private sealed class TaskHost(BatchTask task, IServiceProvider services) : IModuleTaskExecutionHost
    {
        public int TaskId => task.Id;
        public string TaskType => task.TaskType;
        public int Total => task.Total;
        public string? Config => task.Config;
        public IServiceProvider Services => services;
        public Task<bool> IsStillRunningAsync(CancellationToken cancellationToken) => Task.FromResult(task.Status == "running");
        public Task UpdateProgressAsync(int completed, int failed, CancellationToken cancellationToken) =>
            services.GetRequiredService<BatchTaskManagementService>().UpdateTaskProgressAsync(task.Id, completed, failed);
    }

    // 直接调用已注册路由的委托，避免打开端口和连接 Telegram。
    [Theory]
    [InlineData("channel-groups", "channel_group", "频道分组")]
    [InlineData("group-categories", "group_category", "群组分类")]
    [InlineData("account-categories", "account_category", "账号分类")]
    public async Task CategoriesCanBeCreatedFoundEditedAssignedAndDeleted(string path, string tool, string name)
    {
        await using var panel = new TestPanel();
        panel.Db.Channels.Add(new Channel { Id = 21, TelegramId = 21, Title = "频道", IsBroadcast = true, CreatorAccountId = 7 });
        panel.Db.Groups.Add(new Group { Id = 22, TelegramId = 22, Title = "群组", CreatorAccountId = 7 });
        await panel.Db.SaveChangesAsync();
        var secret = panel.Store.Create("管理", new() { [7] = 1007 }, OpenCatalog.Scopes.Keys.ToArray());
        var url = "/api/v1/" + path;
        var create = new { name, description = "原说明", request_id = "create" };
        var created = await panel.Call("POST", url, secret, create);
        Assert.True(created.Status == 200, created.Body.ToString());
        var id = created.Body.GetProperty("id").GetInt32();
        Assert.Equal(id, (await panel.Call("POST", url, secret, create)).Body.GetProperty("id").GetInt32());
        var list = await panel.Call("GET", url, secret);
        Assert.Equal(200, list.Status);
        var items = list.Body.GetProperty(path.Replace('-', '_'));
        Assert.Equal(name, Assert.Single(items.EnumerateArray()).GetProperty("name").GetString());
        var duplicate = await panel.Call("POST", url, secret, new { name, request_id = "duplicate" });
        Assert.Equal(409, duplicate.Status);
        var updated = await panel.Call("POST", "/mcp", secret, new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new { name = "telegram_" + tool + "_update", arguments = new { id, name = "新名称", request_id = "rename" } }
        });
        var result = updated.Body.GetProperty("result").GetProperty("structuredContent");
        Assert.True(result.TryGetProperty("description", out var desc), result.ToString());
        Assert.Equal("原说明", desc.GetString());
        var assignment = path switch
        {
            "channel-groups" => await panel.Call("POST", "/api/v1/channels/{channel}/group", secret,
                new { channel_group_id = id, request_id = "set" }, channel: "21"),
            "group-categories" => await panel.Call("POST", "/api/v1/groups/{group}/category", secret,
                new { category_id = id, request_id = "set" }, group: "22"),
            _ => await panel.Call("POST", "/api/v1/accounts/{account}/category", secret,
                new { category_id = id, request_id = "set" }, account: "7")
        };
        Assert.True(assignment.Status == 200, assignment.Body.ToString());
        var delete = await panel.Call("POST", url + "/{id}/delete", secret, new { request_id = "delete" }, id: id.ToString());
        Assert.True(delete.Status == 200, delete.Body.ToString());
        Assert.Null(await panel.Db.Accounts.Select(a => a.CategoryId).SingleAsync());
        Assert.Null(await panel.Db.Channels.Select(c => c.GroupId).SingleAsync());
        Assert.Null(await panel.Db.Groups.Select(g => g.CategoryId).SingleAsync());
    }

    [Fact]
    public async Task CategoryChangesCheckMembershipAndScope()
    {
        await using var panel = new TestPanel();
        var other = TestPanel.NewAccount(8);
        other.Category = new AccountCategory { Id = 1, Name = "未授权" };
        panel.Db.Accounts.Add(other);
        panel.Db.Channels.Add(new Channel { Id = 8, TelegramId = 8, Title = "其他频道", CreatorAccountId = 8,
            IsBroadcast = true, Group = new ChannelGroup { Id = 1, Name = "其他分组" } });
        await panel.Db.SaveChangesAsync();
        var token = panel.Store.Create("部分", new() { [7] = 1007 }, ["accounts:read", "channel_groups:delete", "channels:group", "account_categories:write"]);
        var denied = await panel.Call("POST", "/api/v1/channel-groups", token, new { name = "越权", request_id = "create" });
        Assert.Equal(403, denied.Status);
        var edit = await panel.Call("POST", "/api/v1/account-categories/{id}", token, new { name = "越权", request_id = "edit" }, id: "1");
        Assert.Equal(403, edit.Status);
        var delete = await panel.Call("POST", "/api/v1/channel-groups/{id}/delete", token, new { request_id = "remove" }, id: "1");
        Assert.Equal(403, delete.Status);
        var clear = await panel.Call("POST", "/api/v1/channels/{channel}/group", token, new { channel_group_id = 0, request_id = "clear" }, channel: "8");
        Assert.Equal(404, clear.Status);
        Assert.Equal(1, await panel.Db.Channels.Select(c => c.GroupId).SingleAsync());
    }

    [Fact]
    public async Task PanelCatalogMatchesHostRoutesAndUsesRealHandlers()
    {
        await using var panel = new TestPanel(includePanel: true);
        var token = panel.Store.Create("面板", new() { [7] = 1007 }, ["accounts:read", "panel:admin"]);
        var catalog = await panel.Call("GET", "/api/v1/panel/actions", token);
        Assert.True(catalog.Status == 200, catalog.Body.ToString());
        var keys = catalog.Body.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("action").GetString()).ToArray();
        Assert.Equal(OpenPanelActions.Titles.Keys.Where(k => !k.StartsWith("GET /downloads/")).Order(), keys.Order());
        // 新增宿主路由时必须同时登记为开放操作或明确列入后台保留范围。
        string[] reservedRoots = ["settings", "version-info", "system", "network", "proxies", "proxy-categories",
            "tasks", "scheduled-tasks", "modules", "module-repositories", "module-nav", "external-apis", "summary"];
        string[] reservedParts = ["proxy", "devices", "kick-devices", "tasks", "system-messages"];
        // 下拉选项、批量预览的单项提交和字典按需读取仅供后台界面使用。
        string[] panelOnly = ["GET /accounts/login/options", "PATCH /channels/{id}/profile", "GET /chat-assignment-options",
            "GET /data-dictionaries/summaries", "GET /data-dictionaries/{id}"];
        var routes = ((IEndpointRouteBuilder)panel.App).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>();
        foreach (var route in routes)
        {
            var path = route.RoutePattern.RawText!;
            if (!path.StartsWith("/api/panel/") || path.StartsWith("/api/panel/auth/") || path.StartsWith("/api/panel/access-tokens")) continue;
            path = path["/api/panel".Length..].TrimEnd('/').Replace(":int}", "}").Replace(":long}", "}");
            var key = route.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Single() + " " + path;
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var reserved = reservedRoots.Contains(segments[0]) || segments.Any(reservedParts.Contains) || panelOnly.Contains(key);
            Assert.True(keys.Contains(key) != reserved, key);
        }
        var overview = await panel.Call("GET", "/api/panel/access-tokens", "", admin: true);
        var actions = overview.Body.GetProperty("panelActions").EnumerateArray().ToDictionary(a => a.GetProperty("action").GetString()!);
        Assert.True(actions["POST /account-categories"].GetProperty("body").TryGetProperty("name", out _));
        Assert.DoesNotContain("proxyStrategy", overview.Body.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("deviceProfileKey", overview.Body.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(actions["GET /channels"].GetProperty("query").TryGetProperty("pageSize", out _));
        var args = new { action = "POST /account-categories", body = new { name = "面板分类" }, request_id = "batch" };
        var created = await panel.Call("POST", "/mcp", token, new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "telegram_panel_execute", arguments = args }
        });
        var result = created.Body.GetProperty("result").GetProperty("structuredContent");
        Assert.True(result.TryGetProperty("data", out var data), result.ToString());
        var id = data.GetProperty("id").GetInt32();
        var replay = await panel.Call("POST", "/api/v1/panel/execute", token, args);
        Assert.Equal(id, replay.Body.GetProperty("data").GetProperty("id").GetInt32());
        Assert.Equal(1, await panel.Db.AccountCategories.CountAsync());
        var rename = await panel.Call("POST", "/api/v1/panel/execute", token, new
        {
            action = "PUT /account-categories/{id}", route = new { id }, body = new { name = "改名" }, request_id = "edit"
        });
        Assert.True(rename.Status == 200, rename.Body.ToString());
        var query = await panel.Call("GET", "/api/v1/panel/query", token, query: "?action=GET%20%2Faccount-categories");
        Assert.Equal("改名", query.Body.GetProperty("data")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task PanelOperationsRequireSeparateGrantAndRefuseUndeclaredActions()
    {
        await using var panel = new TestPanel(includePanel: true);
        var normal = panel.Store.Create("常规", new() { [7] = 1007 }, ["accounts:read", "channels:read"]);
        var admin = panel.Store.Create("面板", new() { [7] = 1007 }, ["accounts:read", "panel:admin"]);
        Assert.Equal(403, (await panel.Call("GET", "/api/v1/panel/actions", normal)).Status);
        var profile = await panel.Call("POST", "/api/v1/panel/execute", normal, new
        {
            action = "PATCH /channels/{id}/profile", route = new { id = 7 },
            body = new { operation = "title", original = "原标题", value = "新标题" }, request_id = "profile"
        });
        Assert.Equal(403, profile.Status);
        var device = await panel.Call("POST", "/api/v1/panel/execute", admin, new
        {
            action = "PUT /accounts/{id}", route = new { id = 7 }, body = new { deviceProfileKey = "test" }, request_id = "device"
        });
        Assert.Equal(400, device.Status);
        var proxy = await panel.Call("POST", "/api/v1/panel/execute", admin, new
        {
            action = "POST /accounts/import/zip", body = new { proxyStrategy = "direct" }, request_id = "proxy"
        });
        Assert.Equal(400, proxy.Status);
        Assert.DoesNotContain("telegram_panel_execute", (await panel.Call("GET", "/api/v1/context", normal)).Body.ToString());
        foreach (var action in new[] { "PATCH /channels/{id}/profile", "POST /bot-channels/tasks/admin-permissions",
            "POST /access-tokens", "POST /auth/login", "POST /../anything", "POST https://example.org",
            "POST /system/restart", "POST /modules/install", "POST /settings/bucket-backup/run", "POST /accounts/{id}/proxy",
            "POST /scheduled-tasks", "POST /tasks/{id}/pause", "POST /proxies", "POST /settings/ai" })
        {
            var response = await panel.Call("POST", "/api/v1/panel/execute", admin, new { action, request_id = Guid.NewGuid().ToString() });
            Assert.Equal(404, response.Status);
        }
        var wrongVerb = await panel.Call("GET", "/api/v1/panel/query", admin, query: "?action=POST%20%2Faccount-categories");
        Assert.Equal(400, wrongVerb.Status);
        panel.Db.Accounts.Add(TestPanel.NewAccount(8));
        await panel.Db.SaveChangesAsync();
        var expanded = await panel.Call("GET", "/api/v1/panel/query", admin, query: "?action=GET%20%2Faccounts");
        Assert.Equal(403, expanded.Status);
    }

    [Fact]
    public async Task BatchClassificationIsAtomicAndChecksAllIds()
    {
        await using var panel = new TestPanel();
        var db = panel.Db;
        db.Accounts.Add(TestPanel.NewAccount(8));
        db.AccountCategories.Add(new AccountCategory { Id = 4, Name = "任务" });
        db.ChannelGroups.Add(new ChannelGroup { Id = 3, Name = "运营" });
        foreach (int id in new[] { 7, 8 })
            db.Channels.Add(new Channel { Id = id, Title = "频道", IsBroadcast = true, CreatorAccountId = id, TelegramId = 100 + id });
        await db.SaveChangesAsync();
        var token = panel.Store.Create("管理", new() { [7] = 1007 }, ["accounts:read", "channels:group", "accounts:batch_category"]);
        const string channels = "/api/v1/channels/batch/group";
        var invalid = await panel.Call("POST", channels, token, new { ids = new[] { 7, 8 }, channel_group_id = 3, request_id = "mixed" });
        Assert.Equal(404, invalid.Status);
        Assert.False(await db.Channels.AnyAsync(c => c.GroupId != null));
        var set = await panel.Call("POST", channels, token, new { ids = new[] { 7, 7 }, channel_group_id = 3, request_id = "set" });
        Assert.Equal(200, set.Status);
        Assert.Equal(3, await db.Channels.Where(c => c.Id == 7).Select(c => c.GroupId).SingleAsync());
        var clear = await panel.Call("POST", channels, token, new { ids = new[] { 7 }, channel_group_id = 0, request_id = "clear" });
        Assert.Equal(200, clear.Status);
        Assert.False(await db.Channels.AnyAsync(c => c.GroupId != null));
        const string accounts = "/api/v1/accounts/batch/category";
        var denied = await panel.Call("POST", accounts, token, new { ids = new[] { 7, 8 }, category_id = 4, request_id = "denied" });
        Assert.Equal(403, denied.Status);
        var success = await panel.Call("POST", accounts, token, new { ids = new[] { 7 }, category_id = 4, request_id = "account" });
        Assert.True(success.Status == 200, success.Body.ToString());
        Assert.Equal(4, await db.Accounts.Where(a => a.Id == 7).Select(a => a.CategoryId).SingleAsync());
    }

    [Fact]
    public async Task PanelFileInputsAndPrivateResponseFieldsUseTheSameRulesOnHttpAndMcp()
    {
        await using var panel = new TestPanel();
        panel.App.MapPost("/api/panel/accounts/import/zip", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            var file = form.Files.GetFile("file")!;
            return Results.Ok(new { length = file.Length, file.FileName, scope = form["categoryId"].ToString(), network = form["proxyStrategy"].ToString(),
                proxy = new { name = "private-route" }, deviceProfileKey = "private-device",
                apiKey = "private-key", data = new[] { new { twoFactorPassword = "private-value" } },
                configJson = "{\"bot_token\":\"private-token\",\"id\":3}" });
        });
        panel.App.MapGet("/api/panel/avatars/{kind}/{id:int}", (string kind, int id) =>
            Results.File(new byte[] { 1, 2, 3 }, "image/jpeg"));
        var token = panel.Store.Create("管理", new() { [7] = 1007 }, ["accounts:read", "panel:admin"]);
        var input = new { action = "POST /accounts/import/zip", request_id = "upload", body = new { categoryId = "test" },
            files = new { file = new[] { new { name = "photo.jpg", base64 = "AQID" } } } };
        var upload = await panel.Call("POST", "/api/v1/panel/execute", token, input);
        Assert.True(upload.Status == 200, upload.Body.ToString());
        var data = upload.Body.GetProperty("data");
        Assert.Equal(3, data.GetProperty("length").GetInt32());
        Assert.Equal("test", data.GetProperty("scope").GetString());
        Assert.Equal("global", data.GetProperty("network").GetString());
        Assert.DoesNotContain("private-", upload.Body.ToString());
        var replay = await panel.Call("POST", "/mcp", token, new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "telegram_panel_execute", arguments = input }
        });
        Assert.DoesNotContain("private-", replay.Body.ToString());
        Assert.Equal("photo.jpg", replay.Body.GetProperty("result").GetProperty("structuredContent").GetProperty("data").GetProperty("fileName").GetString());
        var profile = await panel.Call("GET", "/api/v1/panel/query", token,
            query: "?action=GET%20%2Favatars%2F%7Bkind%7D%2F%7Bid%7D&route=" + Uri.EscapeDataString("{\"kind\":\"account\",\"id\":7}"));
        Assert.True(profile.Status == 200, profile.Body.ToString());
        Assert.Equal("AQID", profile.Body.GetProperty("data").GetProperty("base64").GetString());
    }

    internal sealed class TestPanel : IAsyncDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("tgpanel-open-api-").FullName;
        private readonly AsyncServiceScope _scope;
        public WebApplication App { get; }
        public IServiceProvider Services => _scope.ServiceProvider;
        public AppDbContext Db => Services.GetRequiredService<AppDbContext>();
        public GroupAdminKickPersistenceTests.StubGroupService Groups => (GroupAdminKickPersistenceTests.StubGroupService)Services.GetRequiredService<IGroupService>();
        public OpenTokenStore Store => App.Services.GetRequiredService<OpenTokenStore>();
        public OpenTokenStore ReloadStore() => new(App.Configuration, App.Environment);
        public Task WriteLegacyTokenAsync(OpenToken token) => File.WriteAllTextAsync(Path.Combine(_root, "open-api", "tokens.json"),
            JsonSerializer.Serialize(new[] { new { token.Id, token.Name, token.Prefix, token.Digest, token.AccountIds, token.Scopes, token.CreatedAtUtc } }));

        public static Account NewAccount(int id) => new()
        {
            Id = id, DisplayNumber = id + 10, UserId = 1000 + id, Nickname = $"账号{id}",
            Phone = $"private-{id}", SessionPath = $"private-session-{id}", ApiHash = "private-hash",
            LastLoginAt = DateTime.UtcNow.AddDays(-2), CreatedAt = DateTime.UtcNow.AddDays(-2)
        };

        public TestPanel(bool includePanel = false, IAgentMessageSource? messages = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _root });
            builder.Configuration["Storage:RootPath"] = _root;
            builder.Services.AddTelegramPanelData("Data Source=:memory:");
            builder.Services.AddScoped<AccountRiskService>();
            builder.Services.AddScoped<GroupManagementService>();
            builder.Services.AddScoped<AccountCategoryManagementService>();
            builder.Services.AddScoped<ChannelGroupManagementService>();
            builder.Services.AddScoped<GroupCategoryManagementService>();
            builder.Services.AddScoped<ChannelManagementService>();
            builder.Services.AddScoped<IGroupService, GroupAdminKickPersistenceTests.StubGroupService>();
            builder.Services.AddScoped<BatchTaskManagementService>();
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            builder.Services.AddAntiforgery(options => options.HeaderName = AdminAuthSecurity.CsrfHeader);
            builder.Services.AddSingleton<OpenTokenStore>();
            builder.Services.AddSingleton<OpenReplyLedger>();
            builder.Services.AddSingleton<TelegramAccountUpdateHub>();
            if (messages != null) builder.Services.AddSingleton(messages);
            builder.Services.Configure<AdminAuthOptions>(options => options.Enabled = true);
            builder.Services.AddSingleton<AdminCredentialStore>();
            if (includePanel) RegisterPanelDependencies(builder.Services);
            WebApplication? application = null;
            builder.Services.AddSingleton(_ => new OpenPanelCatalog(new DefaultEndpointDataSource(
                ((IEndpointRouteBuilder)application!).DataSources.SelectMany(source => source.Endpoints))));
            App = builder.Build();
            application = App;
            if (includePanel) App.MapPanelAdminApi(requireAdminAuth: true);
            else App.MapGroup("/api/panel").MapAccessTokens();
            App.MapTelegramOpenApi();
            _scope = App.Services.CreateAsyncScope();
            Db.Database.OpenConnection();
            Db.Database.EnsureCreated();
            Db.Accounts.Add(NewAccount(7));
            Db.SaveChanges();
        }

        // 让 Minimal API 正确区分服务与请求体。未参与测试的后台服务只注册类型，禁止真实网络调用。
        private static void RegisterPanelDependencies(IServiceCollection services)
        {
            Type[] handlers = [typeof(PanelAdminApiEndpoints), typeof(ProxyApiEndpoints),
                typeof(WgcfWarpApiEndpoints), typeof(ModuleRepositoryApiEndpoints), typeof(TelegramPanel.Web.Services.PanelAvatarService)];
            var types = handlers.Concat(handlers.SelectMany(h => h.GetNestedTypes(System.Reflection.BindingFlags.NonPublic)));
            foreach (var type in types.SelectMany(h => h.GetMethods(System.Reflection.BindingFlags.NonPublic |
                         System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance))
                     .SelectMany(m => m.GetParameters()).Select(p => p.ParameterType).Distinct())
            {
                if (type.Namespace?.StartsWith("TelegramPanel.") != true || type.Namespace == "TelegramPanel.Web.Api"
                    || type.IsValueType || type.Name.EndsWith("Request") || type.Name.EndsWith("Input")
                    || services.Any(s => s.ServiceType == type)) continue;
                services.AddScoped(type, _ => throw new InvalidOperationException($"测试禁止访问 {type.Name}"));
            }
        }

        private sealed class BodyPresent : IHttpRequestBodyDetectionFeature
        {
            public bool CanHaveBody => true;
        }

        public async Task<(int Status, JsonElement Body)> Call(string method, string path, string token,
            object? body = null, string? account = null, bool admin = false, string? query = null, string? group = null,
            string? channel = null, string? id = null, string? messageId = null, string? userId = null, bool csrf = false)
        {
            var endpoint = ((IEndpointRouteBuilder)App).DataSources.SelectMany(s => s.Endpoints)
                .OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText?.TrimEnd('/') == path
                    && e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains(method));
            var http = new DefaultHttpContext { RequestServices = Services };
            if (admin) http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "admin")], "测试管理员"));
            http.Request.Method = method;
            if (csrf && admin && body != null)
            {
                var form = new DefaultHttpContext { RequestServices = Services, User = http.User };
                var pair = Services.GetRequiredService<IAntiforgery>().GetAndStoreTokens(form);
                http.Request.Headers.Cookie = form.Response.Headers.SetCookie.Single()!.Split(';')[0];
                http.Request.Headers[AdminAuthSecurity.CsrfHeader] = pair.RequestToken;
            }
            if (query != null) http.Request.QueryString = new QueryString(query);
            http.Request.Headers.Authorization = "Bearer " + token;
            if (account != null) http.Request.RouteValues["account"] = account;
            if (group != null) http.Request.RouteValues["group"] = group;
            if (channel != null) http.Request.RouteValues["channel"] = channel;
            if (id != null) http.Request.RouteValues["id"] = id;
            if (messageId != null) http.Request.RouteValues["message_id"] = messageId;
            if (userId != null) http.Request.RouteValues["user_id"] = userId;
            if (body != null)
            {
                http.Request.ContentType = "application/json";
                http.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(body));
                http.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyPresent());
            }
            http.Response.Body = new MemoryStream();
            await endpoint.RequestDelegate!(http);
            http.Response.Body.Position = 0;
            return (http.Response.StatusCode, await JsonSerializer.DeserializeAsync<JsonElement>(http.Response.Body));
        }

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await App.DisposeAsync();
            Directory.Delete(_root, recursive: true);
        }
    }
}
