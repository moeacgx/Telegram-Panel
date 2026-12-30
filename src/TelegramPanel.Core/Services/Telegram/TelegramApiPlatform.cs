namespace TelegramPanel.Core.Services.Telegram;

/// <summary>申请平台由 API 配置声明，设备所属系统由画像描述。</summary>
public static class TelegramApiPlatform
{
    public const string Unknown = "unknown";
    public const string Android = "android";
    public const string Ios = "ios";
    public const string Desktop = "desktop";
    public const string MacOs = "macos";

    public static IReadOnlyDictionary<int, string> Known { get; } = new Dictionary<int, string>
    {
        [TelegramApiProfilePool.OfficialAndroidApiId] = Android,
        [8] = Ios,
        [9] = MacOs,
        [2040] = Desktop,
        [2834] = MacOs
    };

    public static string Normalize(int apiId, string? platform)
    {
        if (Known.TryGetValue(apiId, out var known))
            return known;
        return string.IsNullOrWhiteSpace(platform) ? Unknown : platform.Trim().ToLowerInvariant();
    }

    public static bool CanAssign(string? platform) => platform is Android or Ios or Desktop or MacOs;

    public static bool IsSelectable(string platform) => CanAssign(platform) || platform is Unknown or "web" or "other";

    internal static bool Supports(string platform, string family) => platform switch
    {
        Android => family == Android,
        Ios => family == Ios,
        Desktop => family is "windows" or "linux" or MacOs or Desktop,
        MacOs => family == MacOs,
        _ => false
    };

    internal static string? SystemFamily(string systemVersion) =>
        systemVersion.Trim().Split(' ', 2)[0].ToLowerInvariant() switch
        {
            "gnu/linux" or "linux" => "linux",
            "windows" => "windows",
            "macos" => MacOs,
            "android" => Android,
            "ios" => Ios,
            _ => null
        };
}
