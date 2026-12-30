using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using TelegramPanel.Core.Services;
using TelegramPanel.Core.Utils;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Core.Services.Telegram;

public sealed record TelegramApiCredentials(int ApiId, string ApiHash, string? ProfileName = null)
{
    // 登录开始后使用选中时的申请平台，避免在配置重载后再次查询。
    public string? Platform { get; internal init; }
}

/// <summary>首次连接前确定的 API 和设备。手机号为空表示扫码，账号 ID 为空表示新账号。</summary>
public sealed record TelegramLoginParameters(
    TelegramApiCredentials Api, TelegramDeviceBinding Device, int? AccountId, string? Phone)
{
    internal long? UserId { get; init; }
    internal string? OriginalSessionPath { get; init; }

    public static TelegramLoginParameters ForExisting(Account account, IConfiguration configuration, string? phone = null)
    {
        var stored = TelegramApiProfilePool.RequireAccountCredentials(account);
        return new(stored, TelegramDeviceBinding.ForAccount(account, configuration), account.Id, phone)
        {
            UserId = account.UserId > 0 ? account.UserId : null,
            OriginalSessionPath = account.SessionPath
        };
    }

    public void EnsureTarget(Account? existing, string phone)
    {
        if (Phone != null && phone != Phone)
            throw new InvalidOperationException("登录手机号与本次选择不一致，请重新登录");
        if (AccountId == null && existing != null)
            throw new InvalidOperationException("该账号已存在，请先选择已有账号再生成二维码，沿用原设备参数");
        if (AccountId != existing?.Id)
            throw new InvalidOperationException("登录账号与所选账号不一致，已保留原设备和会话");
        if (existing != null && (existing.ApiId != Api.ApiId
            || !string.Equals(existing.ApiHash?.Trim(), Api.ApiHash, StringComparison.OrdinalIgnoreCase)
            || (TelegramDeviceBinding.ReadSnapshot(existing.DeviceProfileSnapshot) is { } stored && stored != Device.Profile)))
            throw new InvalidOperationException("账号的 API 或设备参数已变化，请重新发起登录");
    }
}

public sealed record TelegramApiProfile(
    string Name,
    int ApiId,
    string ApiHash,
    bool Enabled = true,
    int Weight = 1,
    string? Notes = null)
{
    public string Platform { get; init; } = TelegramApiPlatform.Normalize(ApiId, null);
    internal bool BuiltIn { get; init; }

    internal TelegramApiCredentials Credentials() => new(ApiId, ApiHash, Name) { Platform = Platform };
}

public sealed class TelegramApiProfilePool
{
    public const int OfficialAndroidApiId = 6;
    public const string OfficialAndroidApiHash = "eb06d4abfb49dc3eeb1aeb98ae0f581e";
    public const string OfficialAndroidApiName = "Telegram 官方 Android API";

    private static readonly TelegramApiProfile[] OfficialApis =
    [
        new(OfficialAndroidApiName, OfficialAndroidApiId, OfficialAndroidApiHash),
        new("Telegram 官方 Desktop API", 2040, "b18441a1ff607e10a989891a5462e627"),
        new("Telegram 官方 macOS API", 9, "3975f648bb682ee889f35483bc618d1c"),
        new("Telegram 官方 iOS API", 8, "7245de8e747a0d6fbe11f7cc14fcc0bb")
    ];

    private const int MaxWeight = 1000;
    private const string NoUsableApi = "请先在【系统设置】中启用内置官方 API，或为启用的自建 API 补选支持的申请平台";
    private readonly IConfiguration _configuration;
    private readonly ConcurrentDictionary<string, uint> _roundRobinCursors = new(StringComparer.Ordinal);

    public TelegramApiProfilePool(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public IReadOnlyList<TelegramApiProfile> GetConfiguredProfiles() => ReadConfiguredProfiles(_configuration);

    public IReadOnlyList<TelegramApiProfile> GetEnabledProfiles() => GetEnabledPoolProfiles(_configuration);

    public bool HasUsableApi() => GetEnabledPoolProfiles(_configuration).Count > 0;

    public Task<TelegramApiCredentials> SelectForAccountAsync(
        Account? existingAccount,
        AccountManagementService accountManagement)
    {
        if (existingAccount == null)
            return Task.FromResult(SelectForNewAccount(Array.Empty<Account>()));
        return Task.FromResult(RequireAccountCredentials(existingAccount));
    }

    public Task<TelegramApiCredentials> SelectForNewAccountAsync(AccountManagementService accountManagement)
    {
        return Task.FromResult(SelectForNewAccount(Array.Empty<Account>()));
    }

    public TelegramLoginParameters PrepareLogin(Account? account, string? profileKey, string? phone = null)
    {
        if (account != null)
            return TelegramLoginParameters.ForExisting(account, _configuration, phone);

        return PrepareNewAccount(profileKey, phone) with { Phone = phone };
    }

    internal TelegramLoginParameters PrepareNewAccount(string? profileKey, string? identity, TelegramApiCredentials? api = null)
    {
        // 只读取一次默认键，避免配置重载时按一个模板选 API、又按另一个模板创建设备。
        var key = TelegramDeviceProfileCatalog.ResolveKey(_configuration, profileKey);
        api ??= SelectForDevice(key);
        return new(api, TelegramDeviceBinding.Create(_configuration, api, key, identity), null, null);
    }

    public TelegramApiCredentials SelectForNewAccount(IReadOnlyList<Account> existingAccounts) => SelectWeighted(null);

    public TelegramApiCredentials SelectForDevice(string? profileKey)
    {
        var key = TelegramDeviceProfileCatalog.ResolveKey(_configuration, profileKey);
        if (TelegramDeviceProfileCatalog.IsAutomatic(key))
            return SelectWeighted(null);
        var definition = TelegramDeviceProfileCatalog.Find(_configuration, key)
            ?? throw new ArgumentException("设备指纹不存在或已停用，请重新选择");
        if (!TelegramDeviceProfileCatalog.HasConsistentSystem(definition))
            throw new ArgumentException("设备指纹的系统与申请平台不匹配，请核对设备模板");
        return SelectWeighted(definition.Family.ToLowerInvariant());
    }

    // 设置页预览与实际分配共用候选集，读取预览不推进轮询。
    internal static IReadOnlyList<TelegramApiProfile> MatchPlatform(IReadOnlyList<TelegramApiProfile> profiles, string family)
    {
        if (family == TelegramApiPlatform.MacOs && profiles.Any(p => p.Platform == TelegramApiPlatform.MacOs))
            return profiles.Where(p => p.Platform == TelegramApiPlatform.MacOs).ToList();
        return profiles.Where(p => TelegramApiPlatform.Supports(p.Platform, family)).ToList();
    }

    private TelegramApiCredentials SelectWeighted(string? family)
    {
        var profiles = GetEnabledPoolProfiles(_configuration);
        if (profiles.Count == 0)
            throw new InvalidOperationException(NoUsableApi);

        var eligible = family == null ? profiles : MatchPlatform(profiles, family);
        if (eligible.Count == 0)
            throw new InvalidOperationException("没有与所选设备匹配的 API，请核对申请平台或选择「跟随 API 申请平台」");

        // 只有可选平台集合相同的请求才共享进度，手选设备不会消耗其他平台的轮次。
        var poolKey = string.Join(',', eligible.Select(p => p.Platform).Distinct().Order(StringComparer.Ordinal));
        var cursor = _roundRobinCursors.AddOrUpdate(poolKey, 0u, static (_, previous) => unchecked(previous + 1));
        var index = (int)(cursor % (uint)eligible.Sum(p => p.Weight));
        foreach (var profile in eligible)
        {
            if (index < profile.Weight)
                return profile.Credentials();
            index -= profile.Weight;
        }
        throw new InvalidOperationException(NoUsableApi);
    }

    public static IReadOnlyList<TelegramApiProfile> ReadConfiguredProfiles(IConfiguration configuration)
    {
        var profiles = new List<TelegramApiProfile>();
        var index = 0;
        foreach (var child in configuration.GetSection("Telegram:ApiProfiles").GetChildren())
        {
            var name = (child["Name"] ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name))
                name = $"API {index + 1}";

            int.TryParse(child["ApiId"], out var apiId);
            var apiHash = (child["ApiHash"] ?? string.Empty).Trim();
            var enabledText = (child["Enabled"] ?? string.Empty).Trim();
            var weightText = (child["Weight"] ?? string.Empty).Trim();
            var notes = (child["Notes"] ?? string.Empty).Trim();

            profiles.Add(new TelegramApiProfile(
                name,
                apiId,
                apiHash,
                string.IsNullOrWhiteSpace(enabledText) || bool.TryParse(enabledText, out var enabled) && enabled,
                int.TryParse(weightText, out var weight) ? weight : 1,
                string.IsNullOrWhiteSpace(notes) ? null : notes)
            {
                Platform = TelegramApiPlatform.Normalize(apiId, child["Platform"])
            });
            index++;
        }

        return profiles;
    }


    public static IReadOnlyList<TelegramApiProfile> GetEnabledProfiles(IConfiguration configuration)
    {
        return ReadConfiguredProfiles(configuration)
            .Where(profile => profile.Enabled && TelegramApiPlatform.CanAssign(profile.Platform))
            .Select(profile => TryNormalize(profile, out var normalized) ? normalized : null)
            .Where(profile => profile != null)
            .Cast<TelegramApiProfile>()
            .ToList();
    }

    public static IReadOnlyList<TelegramApiProfile> GetEnabledPoolProfiles(IConfiguration configuration)
    {
        var profiles = ReadOfficialProfiles(configuration).Where(p => p.Enabled).ToList();

        if (TryGetCustomDefault(configuration, out var customDefault)
            && TelegramApiPlatform.CanAssign(customDefault.Platform)
            && !profiles.Any(profile => SameCredentials(profile, customDefault)))
        {
            profiles.Add(new TelegramApiProfile(
                customDefault.ProfileName ?? "旧版单 API",
                customDefault.ApiId,
                customDefault.ApiHash,
                Enabled: true,
                Weight: 1) { Platform = customDefault.Platform! });
        }

        foreach (var profile in GetEnabledProfiles(configuration))
        {
            if (!profiles.Any(existing => SameCredentials(existing, profile)))
                profiles.Add(profile);
        }

        return profiles;
    }

    public static bool IsOfficialApiEnabled(IConfiguration configuration) =>
        ReadOfficialProfiles(configuration).Any(p => p.Enabled);

    internal static bool MatchesOfficial(string? apiId, string? apiHash) =>
        int.TryParse(apiId, out var id) && OfficialApis.Any(p => p.ApiId == id
            && string.Equals(p.ApiHash, apiHash?.Trim(), StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyList<TelegramApiProfile> ReadOfficialProfiles(IConfiguration configuration)
    {
        // 每个平台只允许覆盖开关和权重，未配置的开关继承旧版总开关。
        var defaultEnabled = !bool.TryParse(configuration["Telegram:OfficialApiEnabled"], out var legacy) || legacy;
        var section = configuration.GetSection("Telegram:OfficialApiProfiles");
        return OfficialApis.Select(profile =>
        {
            var options = section.GetSection(profile.Platform);
            return profile with
            {
                BuiltIn = true,
                Enabled = bool.TryParse(options["Enabled"], out var enabled) ? enabled : defaultEnabled,
                Weight = int.TryParse(options["Weight"], out var weight) ? Math.Clamp(weight, 1, MaxWeight) : 1
            };
        }).ToArray();
    }


    internal static TelegramApiCredentials RequireAccountCredentials(Account account) =>
        TryGetAccountCredentials(account, out var credentials)
            ? credentials
            : throw new InvalidOperationException("账号原有的 Telegram API 配置无效，请先恢复原配置");

    public static bool TryGetAccountCredentials(Account? account, out TelegramApiCredentials credentials)
    {
        credentials = default!;
        if (account == null)
            return false;

        if (!TryNormalizeCredentials(account.ApiId, account.ApiHash, out var normalizedHash, out _))
            return false;

        credentials = new TelegramApiCredentials(account.ApiId, normalizedHash);
        return true;
    }

    public static bool TryGetGlobalFallback(IConfiguration configuration, out TelegramApiCredentials credentials)
    {
        if (TryGetCustomDefault(configuration, out credentials) && TelegramApiPlatform.CanAssign(credentials.Platform))
            return true;

        if (ReadOfficialProfiles(configuration).FirstOrDefault(p => p.Enabled) is { } official)
        {
            credentials = official.Credentials();
            return true;
        }

        credentials = default!;
        return false;
    }

    private static bool TryGetCustomDefault(IConfiguration configuration, out TelegramApiCredentials credentials)
    {
        credentials = default!;
        var apiIdText = (configuration["Telegram:ApiId"] ?? string.Empty).Trim();
        var apiHashText = (configuration["Telegram:ApiHash"] ?? string.Empty).Trim();
        if ((string.IsNullOrWhiteSpace(apiIdText) || apiIdText == "0") && string.IsNullOrWhiteSpace(apiHashText))
            return false;

        if (!int.TryParse(apiIdText, out var apiId)
            || !TryNormalizeCredentials(apiId, apiHashText, out var apiHash, out _))
            return false;

        credentials = new TelegramApiCredentials(apiId, apiHash, "旧版单 API")
        {
            Platform = TelegramApiPlatform.Normalize(apiId, configuration["Telegram:ApiPlatform"])
        };
        return true;
    }

    // 导入包、旧调用方自带 API 时只核对原凭据。停用轮询的 API 仍可提供申请平台。
    internal static string FindPlatform(IConfiguration configuration, int apiId, string? apiHash)
    {
        if (TelegramApiPlatform.Known.TryGetValue(apiId, out var known))
            return known;

        bool Matches(int id, string hash) => apiId == id && (apiHash == null
            || string.Equals(apiHash.Trim(), hash, StringComparison.OrdinalIgnoreCase));
        var platform = ReadConfiguredProfiles(configuration).FirstOrDefault(p => Matches(p.ApiId, p.ApiHash))?.Platform;
        if (platform == null && TryGetCustomDefault(configuration, out var legacy) && Matches(legacy.ApiId, legacy.ApiHash))
            platform = legacy.Platform;
        return platform ?? TelegramApiPlatform.Unknown;
    }

    internal static string RequirePlatform(IConfiguration configuration, int apiId, string? apiHash = null)
    {
        var platform = FindPlatform(configuration, apiId, apiHash);
        if (!TelegramApiPlatform.CanAssign(platform))
            throw new ArgumentException($"请在【系统设置】的 Telegram API 池中核对 API {apiId} 的凭据并补选支持的申请平台");
        return platform;
    }

    public static bool TrySelectDefault(IConfiguration configuration, out TelegramApiCredentials credentials, out string error)
    {
        var profiles = GetEnabledPoolProfiles(configuration);
        if (profiles.Count > 0)
        {
            var profile = profiles[0];
            credentials = profile.Credentials();
            error = string.Empty;
            return true;
        }

        credentials = default!;
        error = NoUsableApi;
        return false;
    }

    public static bool TryNormalizeCredentials(int apiId, string? apiHash, out string normalizedApiHash, out string? reason)
    {
        normalizedApiHash = string.Empty;
        if (apiId <= 0)
        {
            reason = "ApiId 无效（必须为正整数）";
            return false;
        }

        if (!TelegramApiConfigValidator.TryNormalizeApiHash(apiHash, out normalizedApiHash, out reason))
            return false;

        reason = null;
        return true;
    }

    private static bool TryNormalize(TelegramApiProfile profile, out TelegramApiProfile normalized)
    {
        normalized = profile;
        if (!TryNormalizeCredentials(profile.ApiId, profile.ApiHash, out var apiHash, out _))
            return false;

        normalized = profile with
        {
            Name = string.IsNullOrWhiteSpace(profile.Name) ? $"API {profile.ApiId}" : profile.Name.Trim(),
            ApiHash = apiHash,
            Weight = Math.Clamp(profile.Weight, 1, MaxWeight),
            Notes = string.IsNullOrWhiteSpace(profile.Notes) ? null : profile.Notes.Trim()
        };
        return true;
    }

    private static bool SameCredentials(TelegramApiProfile profile, TelegramApiCredentials credentials) =>
        profile.ApiId == credentials.ApiId
        && string.Equals(profile.ApiHash, credentials.ApiHash, StringComparison.OrdinalIgnoreCase);

    private static bool SameCredentials(TelegramApiProfile profile, TelegramApiProfile other) =>
        profile.ApiId == other.ApiId
        && string.Equals(profile.ApiHash, other.ApiHash, StringComparison.OrdinalIgnoreCase);
}
