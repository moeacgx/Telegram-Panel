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
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TelegramPanel.Web.OpenApi;
using TelegramPanel.Web.Services;
using Xunit;

namespace TelegramPanel.Web.Tests;

public sealed class OpenMessageAccessTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("tgpanel-message-access-").FullName;
    private readonly WebApplication _app;
    private readonly AsyncServiceScope _scope;
    private AppDbContext Db => _scope.ServiceProvider.GetRequiredService<AppDbContext>();
    private OpenTokenStore Store => _app.Services.GetRequiredService<OpenTokenStore>();
    private OpenTokenStore Reload() => new(_app.Configuration, _app.Environment);

    public OpenMessageAccessTests()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _root });
        builder.Configuration["Storage:RootPath"] = _root;
        builder.Services.AddTelegramPanelData("Data Source=:memory:");
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAntiforgery(options => options.HeaderName = AdminAuthSecurity.CsrfHeader);
        builder.Services.AddSingleton<OpenTokenStore>();
        builder.Services.AddSingleton(new OpenPanelCatalog(new DefaultEndpointDataSource(Array.Empty<Endpoint>())));
        _app = builder.Build();
        _app.MapGroup("/api/panel").MapAccessTokens();
        _scope = _app.Services.CreateAsyncScope();
    }

    public async Task InitializeAsync()
    {
        await Db.Database.OpenConnectionAsync();
        await Db.Database.EnsureCreatedAsync();
        foreach (var id in new[] { 7, 8 })
            Db.Accounts.Add(new Account
            {
                Id = id, DisplayNumber = id, UserId = id + 1000, Phone = $"测试{id}", SessionPath = "测试", ApiHash = "测试"
            });
        Db.Groups.AddRange(new Group { Id = 36, TelegramId = 6001, Title = "成员群", AccessHash = 998877 },
            new Group { Id = 37, TelegramId = 6002, Title = "自建群", CreatorAccountId = 8 });
        Db.AccountGroups.Add(new AccountGroup { AccountId = 7, GroupId = 36 });
        await Db.SaveChangesAsync();
    }

    [Fact]
    public async Task GrantUsesServerSnapshotsAndResolvesOnlyTheSelectedAccountTargets()
    {
        var created = await CreateAsync(["accounts:read", MessageScopes.Groups, MessageScopes.Direct, MessageScopes.Reply],
            [new { accountId = 7, groupId = 36, groupTelegramId = 111, supergroup = false },
             new { accountId = 8, groupId = 37 }, new { accountId = 7, userId = "9007199254740993" }]);
        Assert.Equal(200, created.Status);
        var token = Reload().Authenticate(created.Body.GetProperty("token").GetString()!)!;
        Assert.Equal(new OpenReplyPolicy(), token.ReplyPolicy);
        Assert.Equal(new OpenMessageTarget(7, 36, GroupTelegramId: 6001, Supergroup: true), token.MessageTargets![0]);
        var overview = await RequestAsync();
        var targets = overview.Body.GetProperty("tokens")[0].GetProperty("messageTargets");
        Assert.Equal(36, targets[0].GetProperty("groupId").GetInt32());
        Assert.Equal("9007199254740993", targets[2].GetProperty("userId").GetString());
        Assert.All(targets.EnumerateArray(), item => Assert.Equal(2, item.EnumerateObject().Count()));
        Assert.DoesNotContain("accessHash", targets.ToString(), StringComparison.OrdinalIgnoreCase);

        var first = Call(token, 7);
        var second = Call(token, 8);
        Assert.Equal(new[] { 36 }, OpenMessageAccess.GroupIds(first));
        Assert.Equal(new[] { 37 }, OpenMessageAccess.GroupIds(second));
        Assert.Equal(new AgentPeer(7, 1007, AgentPeerKind.Supergroup, 6001, 36, "成员群"),
            await OpenMessageAccess.ResolveAsync(first, 36, null));
        Assert.Equal(AgentPeerKind.Group, (await OpenMessageAccess.ResolveAsync(second, 37, null)).Kind);
        Assert.Equal(9007199254740993L, (await OpenMessageAccess.ResolveAsync(first, null, "9007199254740993")).PeerId);
        await DeniedAsync(second, 36, null, 403);
        await DeniedAsync(second, null, "9007199254740993", 403);
        await DeniedAsync(first, 36, "9007199254740993", 400);
        await DeniedAsync(first, null, null, 400);

        // 这些实体仍被当前上下文跟踪，直接更新数据库应立即使旧授权失效。
        var group = Db.Groups.Where(g => g.Id == 36);
        await group.ExecuteUpdateAsync(s => s.SetProperty(g => g.AccessHash, (long?)null));
        await DeniedAsync(first, 36, null, 403);
        await group.ExecuteUpdateAsync(s => s.SetProperty(g => g.AccessHash, 112233L).SetProperty(g => g.TelegramId, 6003L));
        await DeniedAsync(first, 36, null, 403);
        await group.ExecuteUpdateAsync(s => s.SetProperty(g => g.TelegramId, 6001L));
        await Db.AccountGroups.ExecuteUpdateAsync(s => s.SetProperty(m => m.AccountId, 8));
        await DeniedAsync(first, 36, null, 403);
        Store.Revoke(token.Id);
        await DeniedAsync(first, null, "9007199254740993", 401);
    }

    [Fact]
    public async Task RejectsInvalidScopeCombinationsTargetsAndReplyLimits()
    {
        var direct = new { accountId = 7, userId = "12345" };
        string[] read = ["accounts:read", MessageScopes.Direct];
        foreach (var conflict in new[] { "panel:admin", "groups:send", "messages:send", "channels:post", "messages:read", "chats:read" })
            Assert.Equal(400, (await CreateAsync([.. read, conflict], [direct])).Status);
        Assert.Equal(400, (await CreateAsync([.. read, MessageScopes.Reply, MessageScopes.Send], [direct])).Status);
        Assert.Equal(400, (await CreateAsync([MessageScopes.Direct], [direct])).Status);
        Assert.Equal(400, (await CreateAsync(["accounts:read", MessageScopes.Send], [direct])).Status);
        Assert.Equal(400, (await CreateAsync([.. read, MessageScopes.Groups], [direct])).Status);
        Assert.Equal(400, (await CreateAsync(read, [])).Status);
        Assert.Equal(400, (await CreateAsync(["accounts:read", MessageScopes.Groups], [new { accountId = 7, groupId = 37 }])).Status);
        foreach (var invalid in new object?[] { null, new { accountId = 7 }, new { accountId = 7, groupId = 36, userId = "12345" },
                     new { accountId = 9, userId = "12345" } })
            Assert.Equal(400, (await CreateAsync(read, [invalid])).Status);
        foreach (var userId in new[] { "", "0", "01", "-1", "1007", "777000", "+7", "@user", "9223372036854775808" })
            Assert.Equal(400, (await CreateAsync(read, [new { accountId = 7, userId }])).Status);
        foreach (var policy in new[] { new OpenReplyPolicy(MaxLength: 0), new OpenReplyPolicy(MinIntervalSeconds: 86401),
                     new OpenReplyPolicy(MaxPerHour: 1001), new OpenReplyPolicy(HumanPauseMinutes: 1441) })
            Assert.Equal(400, (await CreateAsync([.. read, MessageScopes.Reply], [direct], policy)).Status);
        Assert.Empty(Store.ActiveTokens());
        var limits = new OpenReplyPolicy(4096, 1, 1000, 1440, MentionsOnly: false);
        var created = await CreateAsync([.. read, MessageScopes.Reply], [direct], limits);
        Assert.Equal(200, created.Status);
        Assert.Equal(limits, Assert.Single(Store.ActiveTokens()).ReplyPolicy);

        var send = await CreateAsync(["accounts:read", MessageScopes.Groups, MessageScopes.Send, "messages:read", "chats:read"],
            [new { accountId = 7, groupId = 36 }], limits);
        Assert.Equal(200, send.Status);
        Assert.Null(Store.Authenticate(send.Body.GetProperty("token").GetString()!)!.ReplyPolicy);
    }

    [Fact]
    public async Task MissingTargetsSnapshotOrReadScopeCannotAuthorizeMessages()
    {
        string[] scopes = ["accounts:read", MessageScopes.Groups, MessageScopes.Direct];
        var empty = Store.Create("未绑定目标", new() { [7] = 1007 }, scopes);
        var call = Call(Store.Authenticate(empty)!, 7);
        Assert.Empty(OpenMessageAccess.GroupIds(call));
        await DeniedAsync(call, 36, null, 403);
        await DeniedAsync(call, null, "12345", 403);

        var incomplete = Store.Create("缺少快照", new() { [7] = 1007 }, ["accounts:read", MessageScopes.Groups],
            [new(7, 36), new(7, UserId: "12345")]);
        call = Call(Store.Authenticate(incomplete)!, 7);
        Assert.Empty(OpenMessageAccess.GroupIds(call));
        await DeniedAsync(call, 36, null, 403);
        await DeniedAsync(call, null, "12345", 403);
    }

    [Fact]
    public async Task RechecksDisabledExcludedAndReboundAccountsAfterWaiting()
    {
        string[] scopes = ["accounts:read", MessageScopes.Direct];
        var secret = Store.Create("私聊", new() { [7] = 1007, [8] = 1008 }, scopes, [new(7, UserId: "12345")]);
        var call = Call(Store.Authenticate(secret)!, 7);
        var account = Db.Accounts.Where(a => a.Id == 7);
        await account.ExecuteUpdateAsync(s => s.SetProperty(a => a.IsActive, false));
        await DeniedAsync(call, null, "12345", 409);
        Assert.Equal(400, (await CreateAsync(scopes, [new { accountId = 7, userId = "12345" }])).Status);
        Db.AccountCategories.Add(new AccountCategory { Id = 1, Name = "暂停操作", ExcludeFromOperations = true });
        await Db.SaveChangesAsync();
        await account.ExecuteUpdateAsync(s => s.SetProperty(a => a.IsActive, true).SetProperty(a => a.CategoryId, 1));
        await DeniedAsync(call, null, "12345", 409);
        await Db.Accounts.Where(a => a.Id == 8).ExecuteUpdateAsync(s => s.SetProperty(a => a.UserId, 2008L));
        await DeniedAsync(call, null, "12345", 401);
        Assert.Null(Reload().Authenticate(secret));
    }

    [Fact]
    public async Task PauseRequiresAdminAndCsrfAndPreservesOtherTokensAcrossReload()
    {
        const string global = "/reply-pause";
        const string single = "/{id}/reply-pause";
        var pause = new { paused = true };
        Assert.Equal(403, (await RequestAsync(global, pause, admin: false)).Status);
        Assert.Equal(400, (await RequestAsync(global, pause, csrf: false)).Status);
        Assert.Equal(400, (await RequestAsync(global, new { })).Status);
        Assert.False(Store.ReplyPaused);
        Assert.Equal(200, (await RequestAsync(global, pause)).Status);
        Assert.True(JsonSerializer.Deserialize<bool>(File.ReadAllBytes(Path.Combine(_root, "open-api", "reply-pause.json"))));

        string[] scopes = ["accounts:read", MessageScopes.Direct, MessageScopes.Reply];
        var first = Store.Create("回复一", new() { [7] = 1007 }, scopes, [new(7, UserId: "12345")]);
        var second = Store.Create("回复二", new() { [8] = 1008 }, scopes, [new(8, UserId: "23456")]);
        var normal = Store.Create("常规", new() { [7] = 1007 }, ["accounts:read"]);
        var firstId = Store.Authenticate(first)!.Id;
        var secondId = Store.Authenticate(second)!.Id;
        Assert.Equal(400, (await RequestAsync(single, pause, firstId, csrf: false)).Status);
        Assert.Equal(404, (await RequestAsync(single, pause, Store.Authenticate(normal)!.Id)).Status);
        Assert.Equal(200, (await RequestAsync(single, pause, firstId)).Status);
        Assert.False(Store.Active(secondId)!.ReplyPolicy!.Paused);
        Assert.True(Store.Revoke(secondId));
        Assert.Equal(404, (await RequestAsync(single, pause, secondId)).Status);
        Assert.True((await RequestAsync()).Body.GetProperty("replyPaused").GetBoolean());
        var reloaded = Reload();
        Assert.True(reloaded.ReplyPaused);
        Assert.True(reloaded.Authenticate(first)!.ReplyPolicy!.Paused);
        Assert.Null(reloaded.Authenticate(second));
        Assert.Null(reloaded.Authenticate(normal)!.ReplyPolicy);

        var tokenFile = Path.Combine(_root, "open-api", "tokens.json");
        var bytes = File.ReadAllBytes(tokenFile);
        var original = JsonSerializer.Deserialize<LegacyToken[]>(bytes)!;
        Assert.Equal(3, original.Length);
        Assert.NotNull(original.Single(t => t.Id == secondId).RevokedAtUtc);
        Assert.Equal(200, (await RequestAsync(global, new { paused = false })).Status);
        Assert.Equal(bytes, File.ReadAllBytes(tokenFile));
        reloaded = Reload();
        Assert.False(reloaded.ReplyPaused);
        Assert.True(reloaded.Active(firstId)!.ReplyPolicy!.Paused);
        Assert.Equal(200, (await RequestAsync(single, new { paused = false }, firstId)).Status);
        reloaded = Reload();
        Assert.False(reloaded.Active(firstId)!.ReplyPolicy!.Paused);
        Assert.Null(reloaded.Active(secondId));
    }

    private sealed record LegacyToken(string Id, string Name, string Prefix, byte[] Digest, Dictionary<int, long>? Bindings,
        string[] Scopes, DateTime CreatedAtUtc, DateTime? RevokedAtUtc = null);

    private OpenCall Call(OpenToken token, int account) => new(_scope.ServiceProvider, token,
        token.Bindings!.ToDictionary(b => b.Key, b => new OpenAccountIdentity(b.Key, b.Value, null, null)),
        new Dictionary<string, object> { ["account"] = account }, default);

    private static async Task DeniedAsync(OpenCall call, int? group, string? userId, int status)
    {
        var error = await Assert.ThrowsAsync<OpenApiException>(() => OpenMessageAccess.ResolveAsync(call, group, userId));
        Assert.Equal(status, error.Status);
    }

    private Task<(int Status, JsonElement Body)> CreateAsync(string[] scopes, object?[] messageTargets, OpenReplyPolicy? replyPolicy = null) =>
        RequestAsync("", new { name = "消息授权", accountIds = new[] { 7, 8 }, scopes, messageTargets, replyPolicy,
            panelAdmin = scopes.Contains("panel:admin") });

    private sealed class BodyPresent : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private async Task<(int Status, JsonElement Body)> RequestAsync(string suffix = "", object? body = null,
        string? id = null, bool admin = true, bool csrf = true)
    {
        var method = body == null ? "GET" : "POST";
        var endpoint = ((IEndpointRouteBuilder)_app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText?.TrimEnd('/') == "/api/panel/access-tokens" + suffix
                && e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains(method));
        var http = new DefaultHttpContext { RequestServices = _scope.ServiceProvider };
        if (admin) http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "管理员")], "测试"));
        http.Request.Method = method;
        if (id != null) http.Request.RouteValues["id"] = id;
        if (body != null)
        {
            http.Request.ContentType = "application/json";
            http.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(body));
            http.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyPresent());
            if (csrf && admin)
            {
                var source = new DefaultHttpContext { RequestServices = _scope.ServiceProvider, User = http.User };
                var tokens = source.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(source);
                http.Request.Headers.Cookie = source.Response.Headers.SetCookie.Single()!.Split(';')[0];
                http.Request.Headers[AdminAuthSecurity.CsrfHeader] = tokens.RequestToken;
            }
        }
        http.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(http);
        http.Response.Body.Position = 0;
        return (http.Response.StatusCode, await JsonSerializer.DeserializeAsync<JsonElement>(http.Response.Body));
    }

    public async Task DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _app.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }
}
