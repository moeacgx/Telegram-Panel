using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Proxy;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using WTelegram;
using Xunit;

namespace TelegramPanel.Web.Tests;

public sealed class TelegramDeviceBindingTests
{
    private const string ApiHash = "0123456789abcdef0123456789abcdef";

    [Fact]
    public void 旧账号未保存画像键时升级仍按旧默认设备还原()
    {
        var configuration = new ConfigurationBuilder().Build();
        var account = NewAccount("12025550111");
        account.ApiId = 2040;
        var original = TelegramDeviceBinding.ForAccount(account, configuration);
        Assert.Equal("android-default", original.Key);
        Assert.Equal("Android 14", original.Profile.SystemVersion);
        Assert.Equal("Windows 11", TelegramDeviceBinding.Create(configuration, new(2040, ApiHash), null).Profile.SystemVersion);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    public void 新识别的平台仍按旧随机规则固化历史设备(int apiId)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var account = NewAccount("12025550113");
        account.ApiId = apiId;
        account.DeviceProfileKey = "random";
        var binding = TelegramDeviceBinding.ForAccount(account, config);
        Assert.StartsWith("Android ", binding.Profile.SystemVersion);
        binding.Bind(account);
        config["Telegram:OfficialApiEnabled"] = "false";
        var login = new TelegramApiProfilePool(config).PrepareLogin(account, "auto");
        Assert.Equal(binding, login.Device);
        Assert.Equal(apiId, login.Api.ApiId);
        Assert.Equal(account.ApiHash, login.Api.ApiHash);
    }

    [Fact]
    public void 旧账号自定义的自动模板名仍可原样固化()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        configuration["Telegram:DeviceProfiles:0:Key"] = "auto";
        configuration["Telegram:DeviceProfiles:0:DeviceModel"] = "历史设备";
        configuration["Telegram:DeviceProfiles:0:SystemVersion"] = "Windows 10";
        var account = NewAccount("12025550112");
        account.DeviceProfileKey = "auto";
        Assert.Equal("历史设备", TelegramDeviceBinding.ForAccount(account, configuration).Profile.DeviceModel);
        Assert.Equal("Android 14", new TelegramApiProfilePool(configuration).PrepareLogin(null, "auto").Device.Profile.SystemVersion);
    }

    [Fact]
    public async Task 升级按旧路径固定随机设备并保留默认画像和全局凭据()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Telegram:ApiId"] = "2040";
        config["Telegram:ApiHash"] = ApiHash;
        config["Telegram:DefaultDeviceProfileKey"] = "macos-default";
        config["Telegram:SessionsPath"] = "old-sessions";
        var paths = new SessionPathResolver(config);
        var legacyRandom = NewAccount("12025550101");
        legacyRandom.DeviceProfileKey = "random";
        var inherited = NewAccount("12025550102");
        inherited.ApiId = 0;
        inherited.ApiHash = "";
        var unavailable = NewAccount("12025550103");
        unavailable.DeviceProfileKey = "removed-template";
        db.Accounts.AddRange(legacyRandom, inherited, unavailable);
        await db.SaveChangesAsync();

        var expected = TelegramClientDeviceProfile.ForStableKey(6,
            $"6:{legacyRandom.Phone}:{paths.Resolve(legacyRandom.SessionPath)}");
        var fallback = TelegramClientDeviceProfile.ForStableKey(6,
            $"6:{unavailable.Phone}:{paths.Resolve(unavailable.SessionPath)}");
        await TelegramDeviceBinding.PinExistingAccountsAsync(db, config, paths, NullLogger.Instance);
        var originalSnapshot = legacyRandom.DeviceProfileSnapshot;
        Assert.NotNull(originalSnapshot);
        Assert.Equal(expected, TelegramDeviceBinding.ReadSnapshot(originalSnapshot));
        Assert.Equal(fallback, TelegramDeviceBinding.ReadSnapshot(unavailable.DeviceProfileSnapshot));
        Assert.Equal("macos-default", inherited.DeviceProfileKey);
        Assert.Equal(2040, inherited.ApiId);
        Assert.Equal(ApiHash, inherited.ApiHash);
        Assert.Equal("MacBook Pro", TelegramDeviceBinding.ForAccount(inherited, config).Profile.DeviceModel);

        config["Telegram:DefaultDeviceProfileKey"] = "windows-default";
        config["Telegram:SessionsPath"] = "moved-sessions";
        config["Telegram:ApiId"] = "6";
        legacyRandom.SessionPath = "moved.session";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await TelegramDeviceBinding.PinExistingAccountsAsync(db, config, paths, NullLogger.Instance);
        var reloaded = await db.Accounts.OrderBy(a => a.Phone).ToListAsync();
        Assert.Equal(originalSnapshot, reloaded[0].DeviceProfileSnapshot);
        Assert.Equal(expected, TelegramDeviceBinding.ForAccount(reloaded[0], config).Profile);
        Assert.Equal(2040, reloaded[1].ApiId);
        Assert.Equal("macOS 14.6", TelegramDeviceBinding.ForAccount(reloaded[1], config).Profile.SystemVersion);
    }

    [Fact]
    public async Task 升级不混用不同API凭据且补回原配置后可以重试()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var account = NewAccount("12025550113");
        account.ApiId = 8001;
        account.ApiHash = "";
        db.Accounts.Add(account);
        await db.SaveChangesAsync();

        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var paths = new SessionPathResolver(config);
        config["Telegram:ApiId"] = "8002";
        config["Telegram:ApiHash"] = ApiHash;
        await TelegramDeviceBinding.PinExistingAccountsAsync(db, config, paths, NullLogger.Instance);
        Assert.Empty(account.ApiHash);
        Assert.Null(account.DeviceProfileSnapshot);
        var error = Assert.Throws<InvalidOperationException>(() => TelegramLoginParameters.ForExisting(account, config));
        Assert.Equal("Telegram API 配置无效", AccountTelegramToolsService.MapTelegramException(error).summary);

        config["Telegram:ApiId"] = "8001";
        await TelegramDeviceBinding.PinExistingAccountsAsync(db, config, paths, NullLogger.Instance);
        Assert.Equal(ApiHash, account.ApiHash);
        Assert.NotNull(account.DeviceProfileSnapshot);
    }

    [Fact]
    public async Task 删除目录模板和禁用池后重登与旧模块转换都沿用原账号参数()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(connection));
        await using var provider = services.BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Telegram:DeviceProfiles:0:Key"] = "custom-phone";
        config["Telegram:DeviceProfiles:0:Family"] = "android";
        config["Telegram:DeviceProfiles:0:DeviceModel"] = "Test phone";
        config["Telegram:DeviceProfiles:0:SystemVersion"] = "Android 13";
        config["Telegram:DeviceProfiles:0:AppVersion"] = "1.2.3";
        config["Telegram:DeviceProfiles:0:SystemLangCode"] = "zh-CN";
        config["Telegram:DeviceProfiles:0:LangCode"] = "zh";
        var account = NewAccount("12025550104");
        var expected = TelegramDeviceBinding.Create(config, new(account.ApiId, account.ApiHash), "custom-phone");
        expected.Bind(account);
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Accounts.Add(account);
            await db.SaveChangesAsync();
        }

        config["Telegram:DeviceProfiles:0:DeviceModel"] = "Other phone";
        config["Telegram:DeviceProfiles:0:Enabled"] = "false";
        config["Telegram:OfficialApiEnabled"] = "false";
        var pool = new TelegramApiProfilePool(config);
        Assert.False(pool.HasUsableApi());
        var qr = pool.PrepareLogin(account, "random");
        var sms = pool.PrepareLogin(account, "ios-default", account.Phone);
        var resolver = new AccountProxyResolver(provider.GetRequiredService<IServiceScopeFactory>(), config);
        var client = await resolver.ResolveClientAsync(account.Id);
        var legacy = await resolver.ResolveLegacySessionAsync(account.Phone,
            new SessionPathResolver(config).Resolve(account.SessionPath), CancellationToken.None);
        foreach (var login in new[] { qr, sms, client.Login, legacy.Login })
        {
            Assert.NotNull(login);
            Assert.Equal(account.Id, login.AccountId);
            Assert.Equal(account.ApiId, login.Api.ApiId);
            Assert.Equal(account.ApiHash, login.Api.ApiHash);
            Assert.Equal(expected, login.Device);
            Assert.Equal(new TelegramClientDeviceProfile("1.2.3", "Test phone", "Android 13", "zh-CN", "zh"), login.Device.Profile);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.ResolveLegacySessionAsync(
            account.Phone, "wrong.session", CancellationToken.None));
    }

    [Fact]
    public void 绑定后禁止换设备且损坏快照不能回退到其他模板()
    {
        var config = new ConfigurationBuilder().Build();
        var account = NewAccount("12025550105");
        var original = TelegramDeviceBinding.Create(config, new(6, ApiHash), "android-default");
        original.Bind(account);
        var other = TelegramDeviceBinding.Create(config, new(2040, ApiHash), "windows-default");
        Assert.Throws<InvalidOperationException>(() => other.Bind(account));
        Assert.Equal(original, TelegramDeviceBinding.ForAccount(account, config));
        account.DeviceProfileSnapshot = "{}";
        var error = Assert.Throws<InvalidOperationException>(() => TelegramDeviceBinding.ForAccount(account, config));
        Assert.Equal("设备参数快照损坏", AccountTelegramToolsService.MapTelegramException(error).summary);
        account.DeviceProfileSnapshot = "invalid";
        Assert.Throws<InvalidOperationException>(() => new TelegramApiProfilePool(config).PrepareLogin(account, "random"));
    }

    [Fact]
    public void 新账号只在兼容平台间分配并拒绝失效模板()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Telegram:ApiProfiles:0:ApiId"] = "2040";
        config["Telegram:ApiProfiles:0:ApiHash"] = ApiHash;
        config["Telegram:DefaultDeviceProfileKey"] = "windows-default";
        var pool = new TelegramApiProfilePool(config);
        Assert.Equal(2040, pool.PrepareLogin(null, null).Api.ApiId);
        Assert.Equal(6, pool.PrepareLogin(null, "android-default").Api.ApiId);
        Assert.Equal(9, pool.PrepareLogin(null, "macos-default").Api.ApiId);
        Assert.Equal(8, pool.PrepareLogin(null, "ios-default").Api.ApiId);
        config["Telegram:OfficialApiProfiles:ios:Enabled"] = "false";
        Assert.Throws<InvalidOperationException>(() => pool.PrepareLogin(null, "ios-default"));
        Assert.Throws<ArgumentException>(() => pool.PrepareLogin(null, "missing"));
        Assert.Throws<ArgumentException>(() => TelegramDeviceBinding.Create(config, new(2040, ApiHash), "android-default"));
        var login = pool.PrepareLogin(null, "random");
        Assert.Equal(login.Api.ApiId == 6, login.Device.Profile.SystemVersion.StartsWith("Android"));
    }

    [Fact]
    public void 导出参数可以跨模板恢复且拒绝损坏或不相容的导入数据()
    {
        var config = new ConfigurationBuilder().Build();
        var device = TelegramDeviceBinding.Create(config, new(6, ApiHash), "random");
        var json = JsonSerializer.SerializeToElement(new { device_profile = device });
        Assert.Equal(device, TelegramDeviceBinding.ReadPackage(json, TelegramApiPlatform.Android));
        Assert.Throws<ArgumentException>(() => TelegramDeviceBinding.ReadPackage(json, TelegramApiPlatform.Desktop));
        var broken = JsonSerializer.SerializeToElement(new { device_profile = new { Key = "random" } });
        Assert.Throws<ArgumentException>(() => TelegramDeviceBinding.ReadPackage(broken, TelegramApiPlatform.Android));
        Assert.Null(TelegramDeviceBinding.ReadPackage(JsonSerializer.SerializeToElement(new { }), TelegramApiPlatform.Android));
    }

    [Fact]
    public async Task 临时客户端和七参数旧模块连接都实际收到同一设备配置()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(connection));
        await using var provider = services.BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var account = NewAccount("12025550109");
        var binding = new TelegramDeviceBinding("random", new TelegramClientDeviceProfile(
            "3.4.5", "测试设备", "Android 14", "zh-CN", "zh"));
        binding.Bind(account);
        var paths = new SessionPathResolver(config);
        var resolver = new AccountProxyResolver(provider.GetRequiredService<IServiceScopeFactory>(), config);
        using var pool = new TelegramClientPool(config, NullLogger<TelegramClientPool>.Instance,
            new TelegramAccountUpdateHub(), resolver, paths);
        var root = Directory.CreateTempSubdirectory("panel-device-test-");
        try
        {
            account.SessionPath = Path.Combine(root.FullName, "account.session");
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.EnsureCreatedAsync();
                db.Accounts.Add(account);
                await db.SaveChangesAsync();
            }
            var login = TelegramLoginParameters.ForExisting(account, config, account.Phone);
            var temporary = await pool.GetOrCreateLoginClientAsync(1001, login,
                Path.Combine(root.FullName, "login.session"), account.Phone, new AccountProxyResolution(null, false));
            AssertConfig(temporary, binding.Profile);
            await pool.RemoveClientStrictAsync(1001);
            config["Telegram:DefaultDeviceProfileKey"] = "windows-default";
            const string otherHash = "11111111111111111111111111111111";
            var restored = await pool.GetOrCreateClientAsync(account.Id, 2040, otherHash,
                account.SessionPath, otherHash, account.Phone, account.UserId);
            AssertConfig(restored, binding.Profile);
        }
        finally
        {
            await pool.RemoveClientAsync(1001);
            await pool.RemoveClientAsync(account.Id);
            root.Delete(recursive: true);
        }

        // 只检查 WTelegram 构造时持有的配置回调，全程不连接 Telegram。
        static void AssertConfig(Client client, TelegramClientDeviceProfile expected)
        {
            var provider = typeof(Client).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .Single(field => field.FieldType == typeof(Func<string, string>));
            var read = Assert.IsType<Func<string, string>>(provider.GetValue(client));
            Assert.Equal("6", read("api_id"));
            Assert.Equal(ApiHash, read("api_hash"));
            Assert.Equal(ApiHash, read("session_key"));
            foreach (var key in new[] { "app_version", "device_model", "system_version", "system_lang_code", "lang_code" })
                Assert.Equal(expected.GetConfigValue(key), read(key));
        }
    }

    [Fact]
    public async Task 原生会话可在不联网时读取已保存的用户编号()
    {
        var root = Directory.CreateTempSubdirectory("panel-device-local-");
        try
        {
            var path = Path.Combine(root.FullName, "account.session");
            // 使用 SDK 自己的存档格式写入模拟用户编号，不包含真实账号和授权。
            await using (var client = new Client(what => what switch
            {
                "api_id" => "6",
                "api_hash" or "session_key" => ApiHash,
                "session_pathname" => path,
                _ => null!
            }))
            {
                var session = typeof(Client).GetField("_session", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(client)!;
                session.GetType().GetField("UserId")!.SetValue(session, 120L);
                session.GetType().GetMethod("Save", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(session, null);
            }
            IDeferredSessionImporter importer = new SessionImporter(new ConfigurationBuilder().Build(), NullLogger<SessionImporter>.Instance);
            Assert.Equal(120, await importer.ReadLocalUserIdAsync(path, 6, ApiHash));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void 批量同名文件按实际手机号暂存且未确认时保留正式会话()
    {
        var root = Directory.CreateTempSubdirectory("panel-import-stage-");
        try
        {
            const string phone = "12025550110";
            var target = Path.Combine(root.FullName, phone + ".session");
            File.WriteAllText(target, "original");
            var candidate = Path.Combine(root.FullName, "upload.session");
            File.WriteAllText(candidate, "candidate");
            var config = new ConfigurationBuilder().Build();
            var login = new TelegramApiProfilePool(config).PrepareLogin(null, "random");
            var result = SessionImporter.StageValidatedSession(candidate, root.FullName, login, phone,
                110, "local", NullLogger.Instance, deferCommit: true, originalFileName: "upload.session");
            Assert.Same(login, result.Login);
            Assert.Equal(target, result.SessionPath);
            Assert.Equal("original", File.ReadAllText(target));
            using (var pending = result.PendingSessionReplacement)
            {
                Assert.NotNull(pending);
                pending.Apply();
                Assert.Equal("candidate", File.ReadAllText(target));
            }
            Assert.Equal("original", File.ReadAllText(target));
            Assert.Single(root.EnumerateFiles());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static Account NewAccount(string phone) => new()
    {
        Phone = phone,
        SessionPath = $"sessions/{phone}.session",
        ApiId = 6,
        ApiHash = ApiHash,
        UseGlobalProxy = false
    };
}
