using Microsoft.Extensions.Configuration;

namespace TelegramPanel.Core.Services.Telegram;

public sealed record TelegramDeviceProfileDefinition(
    string Key,
    string Name,
    string Family,
    string AppVersion,
    string DeviceModel,
    string SystemVersion,
    string SystemLangCode = "en-US",
    string LangCode = "en",
    bool Enabled = true,
    bool BuiltIn = false,
    string? Notes = null)
{
    public TelegramClientDeviceProfile ToClientProfile() => new(
        AppVersion,
        DeviceModel,
        SystemVersion,
        SystemLangCode,
        LangCode);
}

public static class TelegramDeviceProfileCatalog
{
    public const string DefaultProfileKey = "auto";
    private const string LegacyDefaultProfileKey = "android-default";
    public const string RandomProfileKey = "random";

    private static readonly TelegramDeviceProfileDefinition[] LegacyProfiles =
    {
        new(LegacyDefaultProfileKey, "Android 默认指纹", "android", "12.7.3", "Samsung SM-G991B", "Android 14", BuiltIn: true),
        new("ios-default", "iOS 默认指纹", "ios", "10.15.0", "iPhone 15", "iOS 17.5", BuiltIn: true),
        new("macos-default", "macOS 默认指纹", "macos", "10.15.4", "MacBook Pro", "macOS 14.6", BuiltIn: true),
        new("windows-default", "Windows 默认指纹", "windows", "5.16.4 x64", "PC 64bit", "Windows 11", BuiltIn: true),
    };

    private static readonly TelegramDeviceProfileDefinition[] BuiltInProfiles =
    [
        .. LegacyProfiles,
        new("linux-default", "Linux 默认指纹", "linux", "5.15.4 x64", "PC 64bit", "GNU/Linux 12 (bookworm)", BuiltIn: true)
    ];

    public static IReadOnlyList<TelegramDeviceProfileDefinition> ReadProfiles(IConfiguration configuration) =>
        ReadProfiles(configuration, legacy: false);

    private static IReadOnlyList<TelegramDeviceProfileDefinition> ReadProfiles(IConfiguration configuration, bool legacy)
    {
        var builtIns = legacy ? LegacyProfiles : BuiltInProfiles;
        var configured = new List<TelegramDeviceProfileDefinition>();
        foreach (var child in configuration.GetSection("Telegram:DeviceProfiles").GetChildren())
        {
            var key = NormalizeKey(child["Key"]);
            if (key.Length == 0 || key == RandomProfileKey || (!legacy && key == DefaultProfileKey))
                continue;

            var fallback = builtIns.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
            configured.Add(new TelegramDeviceProfileDefinition(
                key,
                NormalizeText(child["Name"], fallback?.Name ?? key),
                NormalizeText(child["Family"], fallback?.Family ?? "custom"),
                NormalizeText(child["AppVersion"], fallback?.AppVersion ?? "5.16.4"),
                NormalizeText(child["DeviceModel"], fallback?.DeviceModel ?? "PC 64bit"),
                NormalizeText(child["SystemVersion"], fallback?.SystemVersion ?? "Windows 11"),
                NormalizeText(child["SystemLangCode"], fallback?.SystemLangCode ?? "en-US"),
                NormalizeText(child["LangCode"], fallback?.LangCode ?? "en"),
                !bool.TryParse(child["Enabled"], out var enabled) || enabled,
                fallback?.BuiltIn == true,
                NormalizeNullable(child["Notes"])));
        }

        foreach (var builtIn in builtIns)
        {
            if (configured.All(x => !string.Equals(x.Key, builtIn.Key, StringComparison.OrdinalIgnoreCase)))
                configured.Insert(0, builtIn);
        }

        return configured
            .Where(x => x.Enabled)
            .OrderBy(x => x.BuiltIn ? 0 : 1)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // 旧版允许名为 auto 的自定义模板，也没有内置 Linux 模板。首次固化需按旧目录还原。
    internal static TelegramDeviceProfileDefinition? FindLegacy(IConfiguration configuration, string? profileKey)
    {
        var key = NormalizeKey(string.IsNullOrWhiteSpace(profileKey) ? configuration["Telegram:DefaultDeviceProfileKey"] : profileKey);
        if (key.Length == 0)
            key = LegacyDefaultProfileKey;
        return key == RandomProfileKey ? null : ReadProfiles(configuration, legacy: true).FirstOrDefault(p => p.Key == key);
    }

    public static string ResolveDefaultKey(IConfiguration configuration) =>
        NormalizeText(configuration["Telegram:DefaultDeviceProfileKey"], DefaultProfileKey).ToLowerInvariant();

    internal static bool IsAutomatic(string key) => key is DefaultProfileKey or RandomProfileKey;

    internal static string ResolveKey(IConfiguration configuration, string? key) =>
        string.IsNullOrWhiteSpace(key) ? ResolveDefaultKey(configuration) : NormalizeKey(key);

    public static TelegramDeviceProfileDefinition? Find(IConfiguration configuration, string? key)
    {
        var normalized = ResolveKey(configuration, key);
        if (IsAutomatic(normalized))
            return null;
        return ReadProfiles(configuration).FirstOrDefault(x => string.Equals(x.Key, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public static TelegramClientDeviceProfile ResolveClientProfile(
        IConfiguration configuration,
        int apiId,
        string? profileKey,
        string stableKey)
    {
        var platform = TelegramApiProfilePool.RequirePlatform(configuration, apiId);
        var key = ResolveKey(configuration, profileKey);
        // 此旧接口允许已停用的键回退到同平台设备。
        if (!IsAutomatic(key) && Find(configuration, key) == null)
            key = RandomProfileKey;
        return ResolveForPlatform(configuration, platform, key, stableKey);
    }

    internal static TelegramClientDeviceProfile ResolveForPlatform(
        IConfiguration configuration, string platform, string key, string stableKey)
    {
        if (key == RandomProfileKey && platform != TelegramApiPlatform.Ios)
            return TelegramClientDeviceProfile.ForPlatform(platform, stableKey);

        var profiles = ReadProfiles(configuration);
        TelegramDeviceProfileDefinition? selected;
        if (IsAutomatic(key))
        {
            var preferredKey = platform == TelegramApiPlatform.Desktop ? "windows-default" : $"{platform}-default";
            var compatible = profiles.Where(p => TelegramApiPlatform.Supports(platform, p.Family.ToLowerInvariant())).ToList();
            if (compatible.Count == 0)
                throw new ArgumentException("申请平台缺少可用的设备指纹，请检查设备指纹配置");
            // iOS 使用目录中的 iPhone 模板，避免落到旧版的 Android 随机池。
            if (key == RandomProfileKey)
                selected = TelegramClientDeviceProfile.PickProfile(compatible, stableKey);
            else
                selected = compatible.FirstOrDefault(p => p.Key == preferredKey) ?? compatible[0];
        }
        else
        {
            selected = profiles.FirstOrDefault(p => p.Key == key)
                ?? throw new ArgumentException("设备指纹不存在或已停用，请重新选择");
        }

        var family = selected.Family.ToLowerInvariant();
        var system = TelegramApiPlatform.SystemFamily(selected.SystemVersion);
        if (!TelegramApiPlatform.Supports(platform, family)
            || system != null && (family == TelegramApiPlatform.Desktop
                ? !TelegramApiPlatform.Supports(platform, system) : system != family))
            throw new ArgumentException("设备指纹的系统与 API 申请平台不匹配，请核对设备模板或选择「跟随 API 申请平台」");
        return selected.ToClientProfile();
    }

    public static string NormalizeKey(string? value) =>
        (value ?? string.Empty).Trim().ToLowerInvariant();

    public static bool IsRandomProfileKey(string? value) =>
        string.Equals(NormalizeKey(value), RandomProfileKey, StringComparison.Ordinal);

    public static bool TryNormalizeSelectableKey(IConfiguration configuration, string? key, out string? normalizedKey)
    {
        var requested = NormalizeKey(key);
        if (string.IsNullOrWhiteSpace(requested))
        {
            normalizedKey = null;
            return true;
        }

        if (IsAutomatic(requested))
        {
            normalizedKey = requested;
            return true;
        }

        var profile = Find(configuration, requested);
        if (profile == null)
        {
            normalizedKey = null;
            return false;
        }

        normalizedKey = profile.Key;
        return true;
    }

    private static string NormalizeText(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string? NormalizeNullable(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
