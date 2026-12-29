using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TelegramPanel.Data.Repositories;
using TelegramPanel.Web.Api;
using TelegramPanel.Web.Services;
using Xunit;

namespace TelegramPanel.Web.Tests;

public sealed class PanelListQueryTests
{
    private readonly List<string> _commands = [];

    private async Task<AppDbContext> OpenDatabaseAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("Data Source=:memory:", options => options.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery))
            .LogTo(_commands.Add, [RelationalEventId.CommandExecuted])
            .Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public async Task 机器人频道按页查询全部绑定且保留机器人范围(int size)
    {
        await using var db = await OpenDatabaseAsync();
        var first = new Bot { Name = "Zulu", Token = "test-1" };
        var second = new Bot { Name = "alpha", Token = "test-2" };
        for (var id = 1; id <= size; id++)
        {
            db.BotChannels.Add(new BotChannel
            {
                TelegramId = id, Title = $"频道{id}", IsBroadcast = true,
                Members = [new() { Bot = first }, new() { Bot = second }]
            });
        }
        var other = new BotChannel { TelegramId = 999, Title = "其他", IsBroadcast = true, Members = [new() { Bot = second }] };
        db.BotChannels.Add(other);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new BotManagementService(new BotRepository(db), new BotChannelRepository(db),
            new BotChannelCategoryRepository(db), new BotChannelMemberRepository(db), NullLogger<BotManagementService>.Instance);
        _commands.Clear();
        var result = await PanelAdminApiEndpoints.GetBotChannelsPageAsync(1, size, first.Id, null, null, null, service, db, default);
        var page = Assert.IsType<PagedResultDto<BotChannelListItemDto>>(((IValueHttpResult)result).Value);
        Assert.Equal(size, page.Total);
        Assert.Equal(size, page.Items.Count);
        Assert.All(page.Items, row => Assert.Equal([second.Id, first.Id], row.BoundBots.Select(bot => bot.Id).ToArray()));
        Assert.Equal(3, _commands.Count);
        Assert.DoesNotContain(_commands, sql => sql.Contains("\"Token\""));
        var selected = await service.GetSelectedChatsAsync(first.Id, [other.Id, page.Items[0].Id], default);
        Assert.Equal(page.Items[0].Id, Assert.Single(selected).Id);
    }

    [Fact]
    public async Task 机器人导出支持负数编号且只为本机器人绑定的私密频道请求链接()
    {
        await using var db = await OpenDatabaseAsync();
        var bot = new Bot { Name = "本机器人", Token = "test" };
        var other = new Bot { Name = "其他机器人", Token = "other" };
        foreach (var id in new long[] { -1000000000001, -2, -3, 4 })
        {
            db.BotChannels.Add(new BotChannel
            {
                TelegramId = id, Title = $"频道{id}", IsBroadcast = true,
                Username = id == 4 ? "@public_link" : null,
                Members = [new() { Bot = id == -3 ? other : bot }]
            });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var management = new BotManagementService(new BotRepository(db), new BotChannelRepository(db),
            new BotChannelCategoryRepository(db), new BotChannelMemberRepository(db), NullLogger<BotManagementService>.Instance);
        var handler = new LimitedBotHandler();
        using var http = new HttpClient(handler);
        var api = new TelegramBotApiClient(http, NullLogger<TelegramBotApiClient>.Instance);
        var service = new BotTelegramService(management, api, null!, null!, NullLogger<BotTelegramService>.Instance, null!);
        var ids = ChatInviteExport.ParseIds("-3,-1000000000001,0,invalid,-2,4,4", botApi: true);
        _commands.Clear();
        var links = await service.ExportInviteLinksAsync(bot.Id, ids, default);
        Assert.Equal(new long[] { -3, -1000000000001, -2, 4 }, links.Keys);
        Assert.Contains("未绑定", links[-3]);
        Assert.Contains("限流", links[-1000000000001]);
        Assert.Contains("未执行", links[-2]);
        Assert.Equal("https://t.me/public_link", links[4]);
        Assert.Contains("-1000000000001", Assert.Single(handler.Queries));
        Assert.Equal(2, _commands.Count);
        Assert.DoesNotContain(_commands, sql => sql.Contains("\"About\""));
        Assert.Empty(ChatInviteExport.ParseIds("0,invalid", botApi: true)!);
        Assert.Null(ChatInviteExport.ParseIds("", botApi: true));
    }

    private sealed class LimitedBotHandler : HttpMessageHandler
    {
        public List<string> Queries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Queries.Add(request.RequestUri!.Query);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"ok":false,"error_code":429,"description":"Too Many Requests: retry after 23"}""")
            });
        }
    }

    [Fact]
    public async Task 风险检查按所选顺序一次读取账号并保留旧账号的同步时间兜底()
    {
        await using var db = await OpenDatabaseAsync();
        var old = Account(1);
        old.CreatedAt = default;
        old.LastSyncAt = DateTime.UtcNow.AddDays(-5);
        var recent = Account(2);
        recent.LastLoginAt = DateTime.UtcNow;
        var safe = Account(3);
        safe.LastLoginAt = DateTime.UtcNow.AddDays(-3);
        db.Accounts.AddRange(old, recent, safe, Account(4));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _commands.Clear();
        var result = await PanelAdminApiEndpoints.CheckChatMembershipRiskAsync(
            new ChatMembershipRiskRequestDto([3, 2, 3, 1, 99]), db, new AccountRiskService(), default);
        var check = Assert.IsType<ChatMembershipRiskResultDto>(((IValueHttpResult)result).Value);
        Assert.Equal(3, check.TotalCount);
        Assert.Equal(new[] { 3, 1 }, check.SafeAccountIds);
        Assert.Equal(2, Assert.Single(check.RiskyAccounts).Id);
        Assert.DoesNotContain("ApiHash", Assert.Single(_commands));
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task 账号列表区分直接绑定和全局代理检测结果且不把失败代理算成废号()
    {
        await using var db = await OpenDatabaseAsync();
        var checkedAt = new DateTime(2026, 12, 29, 17, 23, 30, DateTimeKind.Utc);
        var bound = Account(1);
        bound.Proxy = new OutboundProxy
        {
            Id = 12, Name = "专属出口", Host = "127.0.0.1", Port = 21008,
            TestStatus = "fail", LastTestedAtUtc = checkedAt
        };
        bound.TelegramStatusSummary = "连接失败";
        bound.TelegramStatusOk = false;
        var inherited = Account(2);
        var shared = Account(3);
        inherited.UseGlobalProxy = shared.UseGlobalProxy = true;
        var direct = Account(4);
        direct.UseGlobalProxy = false;
        db.OutboundProxies.Add(new OutboundProxy
        {
            Id = 16, Name = "全局出口", Host = "127.0.0.1", Port = 21012,
            TestStatus = "fail", LastTestedAtUtc = checkedAt
        });
        db.Accounts.AddRange(bound, inherited, shared, direct);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Telegram:Proxy:SourceMode"] = "existing", ["Telegram:Proxy:ProxyId"] = "16"
        }).Build();
        var service = new AccountManagementService(new AccountRepository(db), null!, null!, null!, config,
            NullLogger<AccountManagementService>.Instance, null!, null!);
        _commands.Clear();
        var result = await PanelAdminApiEndpoints.GetAccountsAsync(null, null, false, 1, 20, service, db, config, default);
        var page = Assert.IsType<PagedResultDto<AccountListItemDto>>(((IValueHttpResult)result).Value);
        var rows = page.Items.ToDictionary(item => item.Id);
        Assert.Equal(5, _commands.Count);
        Assert.Equal("fail", rows[1].Proxy?.TestStatus);
        Assert.Equal(checkedAt, rows[1].Proxy?.LastTestedAtUtc);
        Assert.Null(rows[1].GlobalProxyStatus);
        Assert.Null(rows[2].Proxy);
        Assert.Equal(new AccountProxyStatusDto(16, "socks5", true, "fail", checkedAt), rows[2].GlobalProxyStatus);
        Assert.Equal(rows[2].GlobalProxyStatus, rows[3].GlobalProxyStatus);
        Assert.Null(rows[4].GlobalProxyStatus);
        Assert.Empty(await AccountRepository.FilterWaste(db.Accounts).ToListAsync());
    }

    [Fact]
    public async Task 账号统计去重且成员筛选只返回当前账号角色()
    {
        await using var db = await OpenDatabaseAsync();
        var owner = Account(1);
        var member = Account(2);
        var channel = new Channel { Title = "频道", TelegramId = 1, IsBroadcast = true, CreatorAccount = owner };
        var group = new Group { Title = "群组", TelegramId = 2, CreatorAccount = owner };
        db.AccountChannels.AddRange(
            new AccountChannel { Account = owner, Channel = channel, IsCreator = true, IsAdmin = true },
            new AccountChannel { Account = member, Channel = channel, IsAdmin = true });
        db.AccountGroups.Add(new AccountGroup { Account = owner, Group = group, IsCreator = true, IsAdmin = true });
        db.Channels.Add(new Channel { Title = "仅创建", TelegramId = 3, IsBroadcast = true, CreatorAccount = owner });
        db.Channels.Add(new Channel { Title = "非广播", TelegramId = 4, IsBroadcast = false, CreatorAccount = owner });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _commands.Clear();
        var (accounts, _) = await new AccountRepository(db).QueryPagedAsync(null, null, 0, 20, false);
        Assert.Equal(4, _commands.Count);
        var saved = accounts.Single(account => account.Id == owner.Id);
        Assert.Equal(2, saved.ChannelCount);
        Assert.Equal(1, saved.GroupCount);
        _commands.Clear();
        var (channels, _) = await new ChannelRepository(db).QueryForViewPagedAsync(member.Id, null, null, "admin", null, 0, 20);
        Assert.Equal(member.Id, Assert.Single(Assert.Single(channels).AccountChannels).AccountId);
        Assert.Equal(2, _commands.Count);
        var (groups, _) = await new GroupRepository(db).QueryForViewPagedAsync(owner.Id, null, null, "creator", null, 0, 20);
        Assert.True(Assert.Single(Assert.Single(groups).AccountGroups).IsCreator);
    }

    [Fact]
    public async Task 分类批量保存限制在当前范围且保留其他分类()
    {
        await using var db = await OpenDatabaseAsync();
        db.ChannelGroups.AddRange(new ChannelGroup { Id = 1, Name = "一" }, new ChannelGroup { Id = 2, Name = "二" });
        db.GroupCategories.AddRange(new GroupCategory { Id = 1, Name = "一" }, new GroupCategory { Id = 2, Name = "二" });
        db.AccountCategories.AddRange(new AccountCategory { Id = 1, Name = "一" }, new AccountCategory { Id = 2, Name = "二" });
        int?[] before = [null, 1, 2, 1];
        for (var id = 1; id <= before.Length; id++)
        {
            db.Channels.Add(new Channel { Id = id, TelegramId = id, Title = $"频道{id}", GroupId = before[id - 1] });
            db.Groups.Add(new Group { Id = id, TelegramId = id, Title = $"群组{id}", CategoryId = before[id - 1] });
            var account = Account(id);
            account.CategoryId = before[id - 1];
            db.Accounts.Add(account);
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _commands.Clear();
        var scope = Enumerable.Range(1, 3).Concat(Enumerable.Range(5, 1100)).ToArray();
        var selected = new HashSet<int> { 1, 4 };
        var channels = new ChannelRepository(db);
        var groups = new GroupRepository(db);
        Assert.Equal(2, await channels.UpdateGroupAssignmentsAsync(scope, selected, 1));
        Assert.Equal(2, await groups.UpdateCategoryAssignmentsAsync(scope, selected, 1));
        Assert.Equal(2, _commands.Count);
        int?[] expected = [1, null, 2, 1];
        Assert.Equal(expected, await db.Channels.OrderBy(x => x.Id).Select(x => x.GroupId).ToArrayAsync());
        Assert.Equal(expected, await db.Groups.OrderBy(x => x.Id).Select(x => x.CategoryId).ToArrayAsync());
        Assert.Equal(1, await channels.UpdateGroupAssignmentsAsync([1], selected, null));
        Assert.Equal(1, await groups.UpdateCategoryAssignmentsAsync([1], selected, null));
        var accounts = new AccountRepository(db);
        Assert.Equal(1, await accounts.SetCategoriesAsync([1], 1, false, default));
        Assert.Equal(2, await accounts.SetCategoriesAsync([4], 1, true, default));
        Assert.Equal(1, await accounts.SetCategoriesAsync([], 1, true, default));
        Assert.Equal(2, await db.Accounts.Where(a => a.Id == 3).Select(a => a.CategoryId).SingleAsync());
    }

    [Fact]
    public async Task 任务预览保留总数且列表不读取配置或字典正文()
    {
        await using var db = await OpenDatabaseAsync();
        db.BatchTasks.AddRange(Enumerable.Range(1, 21).Select(id => new BatchTask { TaskType = "test", Config = $"配置{id}" }));
        db.DataDictionaries.AddRange(
            new DataDictionary { Name = "city", DisplayName = "城市", Items = [new() { TextValue = "上海" }] },
            new DataDictionary { Name = "off", DisplayName = "停用", IsEnabled = false, Items = [new() { TextValue = "广州" }] },
            new DataDictionary { Name = "blank", DisplayName = "空", Items = [new() { TextValue = "北京", IsEnabled = false }] });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _commands.Clear();
        var repository = new BatchTaskRepository(db);
        var service = new BatchTaskManagementService(repository, new ConfigurationBuilder().Build(), NullLogger<BatchTaskManagementService>.Instance);
        var (preview, count) = await service.GetActiveTaskPreviewAsync(20, default);
        Assert.Equal(21, count);
        Assert.Equal(20, preview.Count);
        Assert.Equal(21, (await repository.GetTaskCenterItemsAsync()).Count);
        var dictionaries = new DataDictionaryRepository(db);
        Assert.Equal(3, (await dictionaries.GetSummariesAsync(false)).Count);
        var option = Assert.Single(await dictionaries.GetSummariesAsync(true));
        Assert.Equal("city", option.Name);
        Assert.Equal(1, option.EnabledItemCount);
        Assert.DoesNotContain(_commands, sql => sql.Contains("\"Config\"") || sql.Contains("\"TextValue\""));
        Assert.NotNull((await repository.GetFreshByIdAsync(preview[0].Id))?.Config);
        Assert.Equal("上海", Assert.Single((await dictionaries.GetWithItemsAsync(option.Id))!.Items).TextValue);
    }

    [Fact]
    public async Task 文本字典一次保存全部词条且中途写入失败不会留下半份字典()
    {
        await using var db = await OpenDatabaseAsync();
        var service = new DataDictionaryService(new DataDictionaryRepository(db), new DataDictionaryItemRepository(db), null!);
        var saves = 0;
        db.SavedChanges += (_, _) => saves++;
        var words = Enumerable.Range(1, 1000).Select(i => new DataDictionaryTextItemInput($"城市{i}")).ToArray();
        var created = await service.SaveTextDictionaryAsync(null, "cities", "城市", null, "queue", true, words);
        Assert.Equal(1, saves);
        Assert.Equal(1000, created.Items.Count);
        Assert.All(created.Items, item => Assert.True(item.Id > 0 && item.DataDictionaryId == created.Id));
        db.ChangeTracker.Clear();
        _commands.Clear();
        var updated = await service.SaveTextDictionaryAsync(created.Id, "cities", "城市", null, "queue", true, words[..999]);
        Assert.Equal(2, saves);
        Assert.Equal(999, updated.Items.Count);
        Assert.Equal(1, _commands.Count(sql => sql.Contains("DELETE FROM")));
        Assert.DoesNotContain(_commands, sql => sql.Contains("INSERT INTO"));

        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_word BEFORE INSERT ON DataDictionaryItems BEGIN SELECT RAISE(ABORT, '模拟写入失败'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => service.SaveTextDictionaryAsync(created.Id, "cities", "新名称", null, "queue", true, words));
        db.ChangeTracker.Clear();
        var original = await service.GetAsync(created.Id);
        Assert.Equal("城市", original!.DisplayName);
        Assert.Equal(999, original.Items.Count);
    }

    [Fact]
    public async Task 字典模板只读取命中项并按启用顺序循环取值()
    {
        await using var db = await OpenDatabaseAsync();
        var service = new DataDictionaryService(new DataDictionaryRepository(db), new DataDictionaryItemRepository(db), null!);
        var templates = new TemplateRenderingService(service);
        var text = new DataDictionary { Name = "city", DisplayName = "城市", ReadMode = "queue", Items = [
            new() { TextValue = "  A  ", SortOrder = 3 }, new() { TextValue = "不可选", IsEnabled = false },
            new() { TextValue = "   " }, new() { TextValue = "B", SortOrder = 2 }] };
        db.DataDictionaries.Add(text);
        await db.SaveChangesAsync();
        var photos = await service.SaveImageDictionaryAsync(null, "photos", "照片", null, "queue", true,
            [], [new("uploads/a.jpg", "a.jpg"), new("uploads/b.jpg", "b.jpg")]);
        db.ChangeTracker.Clear();
        _commands.Clear();
        await templates.ValidateTextTemplateAsync("{city}{city}");
        Assert.Single(_commands);
        Assert.Equal("B-A-B", await templates.RenderTextTemplateAsync("{city}-{CITY}-{city}"));
        Assert.Equal("a.jpg", (await service.ResolveImageValueAsync("photos")).FileName);
        Assert.Equal("b.jpg", (await service.ResolveImageValueAsync("photos")).FileName);
        Assert.Empty(db.ChangeTracker.Entries());
        Assert.Equal(5, _commands.Count(sql => sql.Contains("OFFSET")));
        _commands.Clear();
        await service.ResetQueueAsync(text.Id);
        await service.SetEnabledAsync(photos.Id, false);
        Assert.Equal(2, _commands.Count);
        Assert.DoesNotContain(_commands, sql => sql.Contains("DataDictionaryItems"));
        Assert.Equal("B", await service.ResolveTextValueAsync("city"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => templates.ValidateImageTemplateAsync("{photos}"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveImageValueAsync("photos"));
    }

    [Fact]
    public async Task 后台轮询只读到期任务标识且同步查重按状态优先()
    {
        await using var db = await OpenDatabaseAsync();
        var now = DateTime.UtcNow;
        var ready = new BatchTask { TaskType = "sync", OwnerModuleId = "host.test", ExecutionKind = "Batch", Config = "配置", NextEligibleAtUtc = now };
        var running = new BatchTask { TaskType = "SYNC", Status = "running", Config = "配置" };
        db.BatchTasks.AddRange(ready, running,
            new BatchTask { TaskType = "sync", Status = "paused" },
            new BatchTask { TaskType = "sync", Status = "pausing" },
            new BatchTask { TaskType = "later", NextEligibleAtUtc = now.AddMinutes(1) },
            new BatchTask { TaskType = "module", ExecutionKind = "persistent" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _commands.Clear();
        var repository = new BatchTaskRepository(db);
        var candidate = Assert.Single(await repository.GetEligibleBatchTasksAsync(now, default));
        Assert.Equal(ready.Id, candidate.Id);
        Assert.Equal("host.test", candidate.OwnerModuleId);
        Assert.Equal("module", Assert.Single(await repository.GetEligiblePersistentTasksAsync(now)).TaskType);
        Assert.True(await repository.IsRunningAsync(running.Id, default));
        Assert.False(await repository.IsRunningAsync(ready.Id, default));
        Assert.Equal(running.Id, (await repository.FindActiveTaskAsync("sync", default))?.Id);
        Assert.Equal(5, _commands.Count);
        Assert.DoesNotContain(_commands, sql => sql.Contains("\"Config\""));
        Assert.True(await repository.TryCompleteAsync(running.Id, true, now));
        Assert.Equal(ready.Id, (await repository.FindActiveTaskAsync("sync", default))?.Id);
    }

    [Fact]
    public async Task 同一同步任务由手动或后台原子领取且暂停中不会新建任务()
    {
        await using var db = await OpenDatabaseAsync();
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton(db);
        builder.Services.AddScoped<IBatchTaskRepository, BatchTaskRepository>();
        builder.Services.AddScoped<BatchTaskManagementService>();
        builder.Services.AddSingleton<BatchTaskExecutionControlService>();
        builder.Services.AddSingleton<BatchTaskStartupRecoveryService>();
        using var host = builder.Build();
        using var scope = host.Services.CreateScope();
        var services = scope.ServiceProvider;
        var config = services.GetRequiredService<IConfiguration>();
        var control = services.GetRequiredService<BatchTaskExecutionControlService>();
        var accounts = new AccountManagementService(new AccountRepository(db), null!, null!, null!, config,
            NullLogger<AccountManagementService>.Instance, null!, null!);
        var sync = new DataSyncService(accounts, null!, null!, null!, services.GetRequiredService<BatchTaskManagementService>(),
            services.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<DataSyncService>.Instance,
            control, services.GetRequiredService<BatchTaskStartupRecoveryService>(), services.GetRequiredService<IHostApplicationLifetime>());

        using var request = new CancellationTokenSource();
        var (id, lease) = await sync.TryClaimSyncAsync("manual", true, request.Token);
        Assert.NotNull(lease);
        try
        {
            request.Cancel();
            Assert.False(lease.CancellationToken.IsCancellationRequested);
            Assert.Null(await control.TryStartExecutionAsync(id, default));
            Assert.Equal(id, await sync.StartAllActiveAccountsTrackedInBackgroundAsync("another"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => sync.RunAllActiveAccountsTrackedAsync("auto", default));
            Assert.True(await new BatchTaskRepository(db).TryBeginPauseAsync(id));
            Assert.Equal(id, await sync.StartAllActiveAccountsTrackedInBackgroundAsync("group"));
            Assert.Equal("pausing", await db.BatchTasks.Select(t => t.Status).SingleAsync());
        }
        finally
        {
            await control.CompleteExecutionAsync(lease);
        }
        Assert.Equal("paused", await db.BatchTasks.Select(t => t.Status).SingleAsync());
    }

    [Fact]
    public async Task 群组编辑按需更新分类简介和公开状态()
    {
        await using var db = await OpenDatabaseAsync();
        db.GroupCategories.Add(new GroupCategory { Id = 1, Name = "新分类" });
        var group = new Group { Id = 1, Title = "测试群组", TelegramId = 99, About = "已有简介", CreatorAccount = Account(1) };
        db.Groups.Add(group);
        await db.SaveChangesAsync();
        var telegram = new GroupAdminKickPersistenceTests.StubGroupService();
        var management = new GroupManagementService(new GroupRepository(db), new AccountGroupRepository(db));
        var categories = new GroupCategoryManagementService(new GroupCategoryRepository(db));
        var fields = new Dictionary<string, StringValues> { ["title"] = group.Title, ["categoryId"] = "1" };
        async Task SaveAsync()
        {
            var request = new DefaultHttpContext().Request;
            request.ContentType = "application/x-www-form-urlencoded";
            request.Form = new FormCollection(fields);
            var result = await PanelAdminApiEndpoints.UpdateGroupAsync(group.Id, request, telegram, management, categories);
            Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        }

        await SaveAsync();
        Assert.Equal(1, group.CategoryId);
        Assert.Equal("已有简介", group.About);
        Assert.Empty(telegram.ProfileUpdates);
        Assert.Empty(telegram.VisibilityUpdates);
        fields["isPublic"] = "true";
        fields["username"] = "@test_group";
        await SaveAsync();
        Assert.Equal((true, "test_group"), Assert.Single(telegram.VisibilityUpdates));
        Assert.Empty(telegram.ProfileUpdates);
        fields["about"] = "";
        await SaveAsync();
        var update = Assert.Single(telegram.ProfileUpdates);
        Assert.Null(update.Title);
        Assert.Equal("", update.About);
        Assert.Single(telegram.VisibilityUpdates);
        Assert.Null((await db.Groups.AsNoTracking().SingleAsync()).About);
    }

    [Fact]
    public async Task 同步按账号合并关系并保留分类旧记录和其他账号()
    {
        await using var db = await OpenDatabaseAsync();
        db.Accounts.AddRange(Account(1), Account(2));
        var legacy = new Channel { CreatorAccountId = 1, TelegramId = 0, Title = "占位", Group = new ChannelGroup { Name = "保留" } };
        var shared = new Channel { TelegramId = 99, CreatorAccountId = 1, Title = "共用",
            AccountChannels = [new() { AccountId = 1 }, new() { AccountId = 2 }] };
        var group = new Group { TelegramId = 100, Title = "旧名", About = "保留简介", MemberCount = 42,
            AccountGroups = [new() { AccountId = 1 }], Category = new GroupCategory { Name = "保留" } };
        db.Channels.AddRange(legacy, shared);
        db.Groups.AddRange(group, new Group { CreatorAccountId = 1, TelegramId = 101, Title = "已退出" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var channels = Enumerable.Range(1, 20).Select(id => new ChannelInfo
        {
            TelegramId = id, Title = id == 1 ? "占位" : $"频道{id}", IsCreator = id == 1, IsAdmin = true, IsBroadcast = true
        }).ToArray();
        GroupInfo[] groups = [new() { TelegramId = 100, Title = "新名", DetailsAvailable = false, IsAdmin = true },
            new() { TelegramId = 102, Title = "新群" }];
        for (var round = 0; round < 2; round++)
        {
            _commands.Clear();
            await ChatSyncPersistence.SaveAsync(db, 1, channels, groups, default);
            Assert.Equal(4, _commands.Count(sql => sql.Contains("SELECT ", StringComparison.Ordinal) && !sql.Contains("DELETE FROM")));
            db.ChangeTracker.Clear();
        }

        var upgraded = await db.Channels.SingleAsync(c => c.TelegramId == 1);
        Assert.Equal(legacy.Id, upgraded.Id);
        Assert.Equal(legacy.GroupId, upgraded.GroupId);
        Assert.Equal(20, await db.AccountChannels.CountAsync(m => m.AccountId == 1));
        Assert.Null((await db.Channels.FindAsync(shared.Id))!.CreatorAccountId);
        Assert.Equal(2, (await db.AccountChannels.SingleAsync(m => m.ChannelId == shared.Id)).AccountId);
        var updated = await db.Groups.SingleAsync(g => g.TelegramId == 100);
        Assert.Equal("新名", updated.Title);
        Assert.Equal("保留简介", updated.About);
        Assert.Equal(42, updated.MemberCount);
        Assert.Equal(group.CategoryId, updated.CategoryId);
        Assert.True(await db.AccountGroups.AnyAsync(m => m.GroupId == group.Id && m.IsAdmin));
        Assert.False(await db.Groups.AnyAsync(g => g.TelegramId == 101));

        db.ChangeTracker.Clear();
        await ChatSyncPersistence.SaveAsync(db, 1, [], [], default);
        Assert.Equal(99, (await db.Channels.AsNoTracking().SingleAsync()).TelegramId);
        Assert.Empty(await db.Groups.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task 群组保存失败会同时回滚该账号的频道更改()
    {
        await using var db = await OpenDatabaseAsync();
        db.Accounts.Add(Account(1));
        db.Channels.Add(new Channel { TelegramId = 1, Title = "旧标题", CreatorAccountId = 1 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_group BEFORE INSERT ON Groups BEGIN SELECT RAISE(ABORT, '模拟写入失败'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => ChatSyncPersistence.SaveAsync(db, 1,
            [new ChannelInfo { TelegramId = 1, Title = "新标题" }], [new GroupInfo { TelegramId = 2, Title = "新群" }], default));
        db.ChangeTracker.Clear();
        Assert.Equal("旧标题", (await db.Channels.SingleAsync()).Title);
        Assert.Empty(await db.AccountChannels.ToListAsync());
    }

    [Fact]
    public async Task 调度只加载到期未初始化和需停用的计划()
    {
        await using var db = await OpenDatabaseAsync();
        var now = DateTime.UtcNow;
        var future = now.AddDays(1);
        db.ScheduledTasks.AddRange(
            new ScheduledTask { Name = "到期", TaskType = "valid", CronExpression = "* * * * *", NextRunAtUtc = now, ConfigJson = "{}" },
            new ScheduledTask { Name = "稍后", TaskType = "valid", CronExpression = "* * * * *", NextRunAtUtc = future },
            new ScheduledTask { Name = "未初始化", TaskType = "valid", CronExpression = "* * * * *" },
            new ScheduledTask { Name = "已暂停", TaskType = "valid", CronExpression = "* * * * *", Status = ScheduledTaskStatuses.Paused },
            new ScheduledTask { Name = "执行器失效", TaskType = "legacy", CronExpression = "* * * * *", NextRunAtUtc = future });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var candidates = await ScheduledTaskBackgroundService.GetDispatchCandidatesAsync(db, ["valid"], now, default);
        Assert.Equal(["到期", "执行器失效", "未初始化"], candidates.Select(t => t.Name).ToArray());
        Assert.Equal("{}", candidates[0].ConfigJson);
        Assert.Equal(3, db.ChangeTracker.Entries<ScheduledTask>().Count());
    }

    [Fact]
    public async Task 自动任务按账号范围计算创建和公开数量()
    {
        await using var db = await OpenDatabaseAsync();
        var owner = Account(1);
        owner.Category = new AccountCategory { Id = 1, Name = "入选" };
        owner.UserId = 101;
        owner.DisplayNumber = 9;
        var other = Account(2);
        other.UserId = 102;
        other.DisplayNumber = 3;
        var excluded = Account(3);
        excluded.UserId = 103;
        excluded.DisplayNumber = 4;
        excluded.Category = new AccountCategory { Id = 2, Name = "跳过", ExcludeFromOperations = true };
        db.Accounts.AddRange(owner, other, excluded);
        db.Channels.AddRange(
            new Channel { Title = "私密", IsBroadcast = true, CreatorAccountId = 1, TelegramId = 1, SystemCreatedAtUtc = DateTime.UtcNow },
            new Channel { Title = "公开", IsBroadcast = true, CreatorAccountId = 2, TelegramId = 2, Username = "name_2" },
            new Channel { Title = "非广播", IsBroadcast = false, CreatorAccountId = 1, TelegramId = 3, Username = "name_3" });
        db.Groups.Add(new Group { Title = "群", CreatorAccountId = 1, TelegramId = 4, Username = "name_4" });
        await db.SaveChangesAsync();
        var accounts = await ChannelGroupTaskQueries.SelectedAccountsAsync(db, [1], [3, 4, 9], default);
        Assert.Equal([2, 1], accounts);
        Assert.Equal(1, Assert.Single(await ChannelGroupTaskQueries.CountByCreatorAsync(db, accounts, true, false, default)).Key);
        Assert.Equal(2, Assert.Single(await ChannelGroupTaskQueries.CountByCreatorAsync(db, accounts, true, true, default)).Key);
        Assert.Equal(1, Assert.Single(await ChannelGroupTaskQueries.CountByCreatorAsync(db, accounts, false, true, default)).Key);
    }

    [Fact]
    public async Task 链接导出一次读取执行账号并按选择顺序处理且限流后停止()
    {
        await using var db = await OpenDatabaseAsync();
        db.Accounts.AddRange(Account(1), Account(2));
        db.Channels.AddRange(
            new Channel { Title = "A", IsBroadcast = true, CreatorAccountId = 1, TelegramId = 1 },
            new Channel { Title = "B", IsBroadcast = true, TelegramId = 2, AccountChannels = [new() { AccountId = 2, IsAdmin = true }] },
            new Channel { Title = "C", IsBroadcast = true, CreatorAccountId = 1, TelegramId = 3 });
        db.Groups.Add(new Group { Title = "群", TelegramId = 9, AccountGroups = [new() { AccountId = 1, IsAdmin = true }] });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _commands.Clear();
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString("?ids=2,1,3,2");
        var calls = new List<(int, long)>();
        Task<string> Export(int accountId, long telegramId)
        {
            calls.Add((accountId, telegramId));
            if (telegramId == 1) throw new TL.RpcException(420, "FLOOD_WAIT_30");
            return Task.FromResult("https://t.me/example");
        }
        var result = await ChatInviteExport.DownloadAsync(http, db, false, Export, default);
        Assert.Single(_commands);
        Assert.Equal([(2, 2L), (1, 1L)], calls);
        var content = System.Text.Encoding.UTF8.GetString(Assert.IsType<FileContentHttpResult>(result).FileContents.Span);
        Assert.Contains("FLOOD_WAIT", content);
        Assert.Contains("已限流，未执行", content);
        Assert.Equal("1", http.Response.Headers["X-Invite-Succeeded"].ToString());
        Assert.Equal("1", http.Response.Headers["X-Invite-Skipped"].ToString());
        Assert.Equal(1, Assert.Single(await ChatInviteExport.LoadTargetsAsync(db, true, null, null, default)).AccountId);
        Assert.Equal(2, Assert.Single(await ChatInviteExport.LoadTargetsAsync(db, true, [9], 2, default)).AccountId);
    }

    [Fact]
    public async Task 导入补号避开数据库和同批已给出的编号()
    {
        await using var db = await OpenDatabaseAsync();
        var existing = Account(10);
        existing.DisplayNumber = 2;
        db.Accounts.Add(existing);
        db.SaveChanges();
        var batch = Enumerable.Range(1, 5).Select(Account).ToList();
        batch[2].DisplayNumber = 1;
        batch[4].DisplayNumber = 4;
        db.Accounts.AddRange(batch);
        await db.SaveChangesAsync();
        Assert.Equal([3, 5, 1, 6, 4], batch.Select(x => x.DisplayNumber).ToArray());
    }

    [Fact]
    public async Task 登录候选覆盖超过两百个账号且不查询凭据()
    {
        await using var db = await OpenDatabaseAsync();
        var inactive = Account(1);
        inactive.IsActive = false;
        inactive.Category = new AccountCategory { Name = "停用", ExcludeFromOperations = true };
        db.Accounts.Add(inactive);
        db.Accounts.AddRange(Enumerable.Range(2, 200).Select(Account));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _commands.Clear();
        var response = await PanelAdminApiEndpoints.GetLoginAccountOptionsAsync(db, default);
        var items = Assert.IsType<List<LoginAccountOptionDto>>(((IValueHttpResult)response).Value);
        Assert.Equal(201, items.Count);
        Assert.Equal(1, items.Last().Id);
        var sql = Assert.Single(_commands);
        Assert.DoesNotContain("TwoFactorPassword", sql);
        Assert.DoesNotContain("ApiHash", sql);
        Assert.DoesNotContain("SessionPath", sql);
    }

    [Fact]
    public async Task 分类绑定只加载指定账号的候选且支持跨页()
    {
        await using var db = await OpenDatabaseAsync();
        db.Accounts.AddRange(Account(1), Account(2));
        db.Channels.AddRange(Enumerable.Range(1, 503).Select(id => new Channel
        {
            TelegramId = id, Title = $"频道{id}", IsBroadcast = id != 502, CreatorAccountId = 1,
            AccountChannels = [new() { AccountId = id == 503 ? 2 : 1 }]
        }));
        db.Groups.Add(new Group { Title = "群组", TelegramId = 1, CreatorAccountId = 1, Category = new GroupCategory { Name = "工作" } });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _commands.Clear();
        var channels = await PanelAdminApiEndpoints.GetChatAssignmentOptionsAsync("channel", 1, db, default);
        Assert.Equal(501, Assert.IsType<List<ChatAssignmentOptionDto>>(((IValueHttpResult)channels).Value).Count);
        var groups = await PanelAdminApiEndpoints.GetChatAssignmentOptionsAsync("group", 0, db, default);
        var group = Assert.Single(Assert.IsType<List<ChatAssignmentOptionDto>>(((IValueHttpResult)groups).Value));
        Assert.Equal("工作", group.CategoryName);
        Assert.Equal(2, _commands.Count);
        Assert.DoesNotContain(_commands, sql => sql.Contains("\"About\"") || sql.Contains("\"ApiHash\""));
    }

    [Fact]
    public async Task 批量管理按选择顺序执行且限流后标明未执行项()
    {
        await using var db = await OpenDatabaseAsync();
        db.Accounts.Add(Account(1));
        db.Groups.AddRange(Enumerable.Range(1, 3).Select(id => new Group
        {
            Id = id, TelegramId = 100 + id, Title = $"群组{id}", CreatorAccountId = 1
        }));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _commands.Clear();
        var calls = new List<long>();
        var request = new ChannelAdminBatchRequestDto([2, 1, 3], ["test_name"], null, 0, null, 0);
        var result = await PanelAdminApiEndpoints.BatchSetChatAdminsAsync(request, db, true, (account, id, _, _, _) =>
        {
            calls.Add(id);
            if (id == 101) throw new TL.RpcException(420, "FLOOD_WAIT_33");
            return Task.FromResult(account == 1);
        }, default);
        var batch = Assert.IsType<AccountBatchOperationResultDto>(((IValueHttpResult)result).Value);
        Assert.Single(_commands);
        Assert.Equal([102L, 101L], calls);
        Assert.Equal(1, batch.Success);
        Assert.Contains("33 秒", batch.Items[1].Error);
        Assert.Equal("未执行", batch.Items[2].Summary);
    }

    private static Account Account(int id) => new()
    {
        Id = id, Phone = $"861380000000{id}", SessionPath = $"test-{id}.session", ApiHash = "test"
    };
}
