using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Web.Api;
using TelegramPanel.Data.Entities;
using Xunit;

namespace TelegramPanel.Web.Tests;

public sealed class TelegramApiProfilePoolTests
{
    private const string HashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HashB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string HashC = "cccccccccccccccccccccccccccccccc";

    [Fact]
    public void SelectForNewAccount_RoundRobinsAcrossEnabledPool()
    {
        var pool = CreatePool(true, ("primary", 1001, HashA, true, 1), ("secondary", 1002, HashB, true, 1));

        var first = pool.SelectForNewAccount(Array.Empty<Account>());
        var second = pool.SelectForNewAccount(Array.Empty<Account>());
        var third = pool.SelectForNewAccount(Array.Empty<Account>());

        Assert.Equal(TelegramApiProfilePool.OfficialAndroidApiId, first.ApiId);
        Assert.Equal(1001, second.ApiId);
        Assert.Equal(1002, third.ApiId);
    }

    [Fact]
    public void SelectForNewAccount_SkipsDisabledProfiles()
    {
        var pool = CreatePool(("disabled", 1001, HashA, false, 1), ("enabled", 1002, HashB, true, 1));

        var selected = pool.SelectForNewAccount(Array.Empty<Account>());

        Assert.Equal(1002, selected.ApiId);
        Assert.Equal(HashB, selected.ApiHash);
    }

    [Fact]
    public void SelectForAccount_PreservesExistingAccountApi()
    {
        var existing = new Account { ApiId = 2001, ApiHash = HashC };

        var preserved = TelegramApiProfilePool.TryGetAccountCredentials(existing, out var credentials);

        Assert.True(preserved);
        Assert.Equal(2001, credentials.ApiId);
        Assert.Equal(HashC, credentials.ApiHash);
    }

    [Fact]
    public void SelectForNewAccount_IncludesLegacySingleApiInPool()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Telegram:OfficialApiEnabled"] = "false",
                ["Telegram:ApiId"] = "3001",
                ["Telegram:ApiPlatform"] = "desktop",
                ["Telegram:ApiHash"] = HashA
            })
            .Build();
        var pool = new TelegramApiProfilePool(configuration);

        var selected = pool.SelectForNewAccount(Array.Empty<Account>());

        Assert.Equal(3001, selected.ApiId);
        Assert.Equal(HashA, selected.ApiHash);
        Assert.Equal("旧版单 API", selected.ProfileName);
        Assert.Equal("desktop", selected.Platform);
        Assert.Equal("Windows 11", pool.PrepareLogin(null, null).Device.Profile.SystemVersion);
    }

    [Fact]
    public void SelectForNewAccount_UsesBuiltInOfficialAndroidApiWhenUnset()
    {
        var configuration = new ConfigurationBuilder().Build();
        var pool = new TelegramApiProfilePool(configuration);

        var selected = pool.SelectForNewAccount(Array.Empty<Account>());

        Assert.Equal(TelegramApiProfilePool.OfficialAndroidApiId, selected.ApiId);
        Assert.Equal(TelegramApiProfilePool.OfficialAndroidApiHash, selected.ApiHash);
        Assert.Equal(TelegramApiProfilePool.OfficialAndroidApiName, selected.ProfileName);
    }

    [Fact]
    public void SelectForNewAccount_ThrowsWhenOfficialAndProfilesDisabled()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Telegram:OfficialApiEnabled"] = "false"
            })
            .Build();
        var pool = new TelegramApiProfilePool(configuration);

        var error = Assert.Throws<InvalidOperationException>(() => pool.SelectForNewAccount(Array.Empty<Account>()));

        Assert.Contains("启用内置官方 API", error.Message);
    }

    [Fact]
    public void ReadTelegramApiRuntimeStatus_ExposesBuiltInOfficialFallback()
    {
        var configuration = new ConfigurationBuilder().Build();

        var status = PanelAdminApiEndpoints.ReadTelegramApiRuntimeStatus(configuration);

        Assert.True(status.HasUsableApi);
        Assert.Equal(TelegramApiProfilePool.OfficialAndroidApiId.ToString(), status.EffectiveApiId);
        Assert.Equal("built_in_official", status.EffectiveApiSource);
        Assert.Equal(TelegramApiProfilePool.OfficialAndroidApiName, status.EffectiveApiName);
    }

    [Fact]
    public void ReadTelegramApiRuntimeStatus_UsesEnabledPoolTopItem()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Telegram:OfficialApiEnabled"] = "false",
                ["Telegram:ApiProfiles:0:Name"] = "pool-a",
                ["Telegram:ApiProfiles:0:ApiId"] = "4001",
                ["Telegram:ApiProfiles:0:Platform"] = "android",
                ["Telegram:ApiProfiles:0:ApiHash"] = HashA,
                ["Telegram:ApiProfiles:0:Enabled"] = "true"
            })
            .Build();

        var status = PanelAdminApiEndpoints.ReadTelegramApiRuntimeStatus(configuration);

        Assert.True(status.HasUsableApi);
        Assert.Equal("4001", status.EffectiveApiId);
        Assert.Equal("api_profile", status.EffectiveApiSource);
        Assert.Equal("pool-a", status.EffectiveApiName);
    }

    [Fact]
    public void NormalizeTelegramApiDefaultInput_TreatsZeroWithoutHashAsProfileOnly()
    {
        var result = PanelAdminApiEndpoints.NormalizeTelegramApiDefaultInput("0", " ");

        Assert.False(result.HasDefaultApi);
        Assert.Equal(string.Empty, result.ApiId);
        Assert.Equal(string.Empty, result.ApiHash);
    }


    [Theory]
    [InlineData(" Desktop ", "Windows 11", "desktop")]
    [InlineData("ANDROID", "Android 14", "android")]
    [InlineData("iOS", "iOS 17.5", "ios")]
    [InlineData("macOS", "macOS 14.6", "macos")]
    public void 新账号默认与随机设备均遵循自建API申请平台(string platform, string expectedSystem, string expectedPlatform)
    {
        var configuration = CustomApi(platform);
        var pool = new TelegramApiProfilePool(configuration);
        var sms = pool.PrepareLogin(null, null, "12025550109");
        Assert.Equal(expectedPlatform, sms.Api.Platform);
        Assert.Equal("auto", sms.Device.Key);
        Assert.Equal(expectedSystem, sms.Device.Profile.SystemVersion);
        var qr = pool.PrepareLogin(null, "auto");
        Assert.Equal(sms.Device, qr.Device);
        var random = pool.PrepareLogin(null, "random");
        var system = TelegramApiPlatform.SystemFamily(random.Device.Profile.SystemVersion);
        Assert.NotNull(system);
        Assert.True(TelegramApiPlatform.Supports(expectedPlatform, system));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unknown")]
    [InlineData("web")]
    [InlineData("other")]
    [InlineData("mistyped")]
    public void 未标注或缺少设备模板的平台不能参与新账号轮询(string? platform)
    {
        var configuration = CustomApi(platform);
        configuration["Telegram:ApiId"] = "9001";
        configuration["Telegram:ApiHash"] = HashB;
        var pool = new TelegramApiProfilePool(configuration);
        Assert.False(pool.HasUsableApi());
        var status = PanelAdminApiEndpoints.ReadTelegramApiRuntimeStatus(configuration);
        Assert.False(status.HasUsableApi);
        Assert.Empty(status.EffectiveApiId);
        Assert.False(TelegramApiProfilePool.TrySelectDefault(configuration, out _, out _));
        Assert.Contains("申请平台", Assert.Throws<InvalidOperationException>(() => pool.PrepareLogin(null, null)).Message);
        Assert.Throws<ArgumentException>(() => TelegramDeviceBinding.Create(configuration, new(8001, HashA), "android-default"));
        configuration["Telegram:OfficialApiEnabled"] = "true";
        Assert.Equal(6, pool.PrepareLogin(null, "auto").Api.ApiId);
        Assert.Equal(6, pool.PrepareLogin(null, "random").Api.ApiId);
    }

    [Fact]
    public void 多平台按权重轮询且手选设备只使用匹配项()
    {
        var configuration = CustomApi("desktop");
        configuration["Telegram:ApiProfiles:0:Weight"] = "2";
        configuration["Telegram:ApiProfiles:1:ApiId"] = "8002";
        configuration["Telegram:ApiProfiles:1:ApiHash"] = HashB;
        configuration["Telegram:ApiProfiles:1:Platform"] = "ios";
        configuration["Telegram:ApiProfiles:2:ApiId"] = "8003";
        configuration["Telegram:ApiProfiles:2:ApiHash"] = HashC;
        var pool = new TelegramApiProfilePool(configuration);
        var sequence = Enumerable.Range(0, 6).Select(_ => pool.PrepareLogin(null, null).Api.ApiId).ToArray();
        Assert.Equal(new[] { 8001, 8001, 8002, 8001, 8001, 8002 }, sequence);
        foreach (var key in new[] { "windows-default", "linux-default", "macos-default" })
            Assert.Equal(8001, pool.PrepareLogin(null, key).Api.ApiId);
        Assert.Equal(8002, pool.PrepareLogin(null, "ios-default").Api.ApiId);
        Assert.Throws<InvalidOperationException>(() => pool.PrepareLogin(null, "android-default"));
        configuration["Telegram:DeviceProfiles:0:Key"] = "wrong-platform";
        configuration["Telegram:DeviceProfiles:0:Family"] = "desktop";
        configuration["Telegram:DeviceProfiles:0:SystemVersion"] = "Android 14";
        Assert.Throws<ArgumentException>(() => pool.PrepareLogin(null, "wrong-platform"));
    }

    [Fact]
    public void 自动与手选交替时各自按权重轮询且桌面模板共享进度()
    {
        var config = CustomApi("desktop");
        config["Telegram:ApiProfiles:1:ApiId"] = "8002";
        config["Telegram:ApiProfiles:1:ApiHash"] = HashB;
        config["Telegram:ApiProfiles:1:Platform"] = "ios";
        var pool = new TelegramApiProfilePool(config);

        Assert.Equal(8001, pool.PrepareLogin(null, "auto").Api.ApiId);
        Assert.Equal(8001, pool.PrepareLogin(null, "windows-default").Api.ApiId);
        Assert.Equal(8002, pool.PrepareNewAccount("random", null).Api.ApiId);

        config["Telegram:ApiProfiles:2:ApiId"] = "8003";
        config["Telegram:ApiProfiles:2:ApiHash"] = HashC;
        config["Telegram:ApiProfiles:2:Platform"] = "desktop";
        pool = new TelegramApiProfilePool(config);
        Assert.Equal(8001, pool.PrepareLogin(null, "windows-default").Api.ApiId);
        Assert.Equal(8002, pool.PrepareLogin(null, "ios-default").Api.ApiId);
        Assert.Equal(8003, pool.PrepareLogin(null, "linux-default").Api.ApiId);
    }

    [Fact]
    public void 已分配API在平台变更后仍沿用首次设备且新账号按新平台匹配()
    {
        var config = CustomApi("desktop");
        var pool = new TelegramApiProfilePool(config);
        var selected = pool.SelectForDevice("auto");
        config["Telegram:ApiProfiles:0:Platform"] = "ios";
        var fixedDevice = TelegramDeviceBinding.Create(config, selected, "auto");
        Assert.Equal("Windows 11", fixedDevice.Profile.SystemVersion);
        var account = new Account { Id = 90, ApiId = selected.ApiId, ApiHash = selected.ApiHash, Phone = "12025550190" };
        fixedDevice.Bind(account);
        Assert.Equal("iOS 17.5", pool.PrepareLogin(null, null).Device.Profile.SystemVersion);
        Assert.Equal(fixedDevice, pool.PrepareLogin(account, "ios-default", account.Phone).Device);
        config["Telegram:ApiProfiles:0:Platform"] = null;
        Assert.Equal(fixedDevice, pool.PrepareLogin(account, null).Device);
        Assert.False(pool.HasUsableApi());
    }

    [Fact]
    public async Task 通过设置接口保存申请平台后立即生效且兼容旧请求()
    {
        var directory = Directory.CreateTempSubdirectory("telegram-api-platform-");
        try
        {
            var path = Path.Combine(directory.FullName, "local.json");
            await File.WriteAllTextAsync(path, """{"Telegram":{"DefaultDeviceProfileKey":"random"}}""");
            using var config = (ConfigurationRoot)new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["LocalConfig:Path"] = path })
                .AddJsonFile(path, false, false).Build();
            var environment = new TestEnvironment { ContentRootPath = directory.FullName };
            var custom = new TelegramApiProfileDto("我的桌面端", "8001", HashA) { Platform = " Desktop " };
            var known = new TelegramApiProfileDto("已知 API", "2834", HashB) { Platform = "android" };
            var request = new TelegramApiSettingsDto("", "", new[] { custom, known }, false);
            async Task<int?> Save(TelegramApiSettingsDto input)
            {
                var response = await PanelAdminApiEndpoints.SaveTelegramApiSettingsAsync(input, config, environment, CancellationToken.None);
                return ((IStatusCodeHttpResult)response).StatusCode;
            }

            Assert.Equal(200, await Save(request));
            var read = PanelAdminApiEndpoints.ReadTelegramApiProfiles(config);
            Assert.Equal("desktop", read[0].Platform);
            Assert.Equal("macos", read[1].Platform);
            Assert.Equal("random", TelegramDeviceProfileCatalog.ResolveDefaultKey(config));
            Assert.Equal(200, await Save(request with { Profiles = new[] { custom with { Platform = null } } }));
            Assert.Equal("desktop", Assert.Single(PanelAdminApiEndpoints.ReadTelegramApiProfiles(config)).Platform);
            var previous = await File.ReadAllTextAsync(path);
            Assert.Equal(400, await Save(request with { Profiles = new[] { custom with { Platform = "bogus" } } }));
            Assert.Equal(400, await Save(request with { Profiles = new[] { custom, custom with { Name = "重复", Platform = "ios" } } }));
            Assert.Equal(previous, await File.ReadAllTextAsync(path));
            Assert.Equal(200, await Save(request with { Profiles = new[] { custom with { Platform = "unknown" } } }));
            Assert.False(new TelegramApiProfilePool(config).HasUsableApi());
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static IConfigurationRoot CustomApi(string? platform) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Telegram:OfficialApiEnabled"] = "false",
            ["Telegram:ApiProfiles:0:Name"] = "自建 API",
            ["Telegram:ApiProfiles:0:ApiId"] = "8001",
            ["Telegram:ApiProfiles:0:ApiHash"] = HashA,
            ["Telegram:ApiProfiles:0:Platform"] = platform
        }).Build();

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "TelegramPanel.Web.Tests";
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = string.Empty;
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static TelegramApiProfilePool CreatePool(params (string Name, int ApiId, string ApiHash, bool Enabled, int Weight)[] profiles)
    {
        return CreatePool(false, profiles);
    }

    private static TelegramApiProfilePool CreatePool(bool officialApiEnabled, params (string Name, int ApiId, string ApiHash, bool Enabled, int Weight)[] profiles)
    {
        var values = new Dictionary<string, string?>
        {
            ["Telegram:OfficialApiEnabled"] = officialApiEnabled.ToString()
        };
        for (var i = 0; i < profiles.Length; i++)
        {
            var profile = profiles[i];
            values[$"Telegram:ApiProfiles:{i}:Name"] = profile.Name;
            values[$"Telegram:ApiProfiles:{i}:ApiId"] = profile.ApiId.ToString();
            values[$"Telegram:ApiProfiles:{i}:ApiHash"] = profile.ApiHash;
            values[$"Telegram:ApiProfiles:{i}:Platform"] = "android";
            values[$"Telegram:ApiProfiles:{i}:Enabled"] = profile.Enabled.ToString();
            values[$"Telegram:ApiProfiles:{i}:Weight"] = profile.Weight.ToString();
        }

        return new TelegramApiProfilePool(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }
}
