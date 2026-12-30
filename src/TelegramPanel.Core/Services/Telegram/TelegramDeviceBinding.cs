using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Utils;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Core.Services.Telegram;

/// <summary>画像键记录来源，五个实际参数随账号保存，后续连接不再查询画像目录。</summary>
public sealed record TelegramDeviceBinding(string Key, TelegramClientDeviceProfile Profile)
{
    public static TelegramDeviceBinding Create(
        IConfiguration configuration, TelegramApiCredentials api, string? key, string? accountIdentity = null)
    {
        var platform = api.Platform ?? TelegramApiProfilePool.RequirePlatform(configuration, api.ApiId, api.ApiHash);
        var selected = TelegramDeviceProfileCatalog.ResolveKey(configuration, key);
        // 扫码前还没有手机号。只在创建此次登录时抽取一次，后续传递具体参数。
        var seed = string.IsNullOrWhiteSpace(accountIdentity) ? Guid.NewGuid().ToString("N") : accountIdentity;
        return new(selected, TelegramDeviceProfileCatalog.ResolveForPlatform(
            configuration, platform, selected, $"{api.ApiId}:{seed}"));
    }

    public static TelegramDeviceBinding ForPackage(
        IConfiguration configuration, JsonElement root, int apiId, string apiHash, string? key, string phone,
        Account? existing = null)
    {
        if (existing != null)
            return ForExistingImport(existing, configuration, apiId, apiHash);
        var platform = TelegramApiProfilePool.RequirePlatform(configuration, apiId, apiHash);
        return ReadPackage(root, platform)
            ?? Create(configuration, new TelegramApiCredentials(apiId, apiHash) { Platform = platform }, key, phone);
    }

    internal static TelegramDeviceBinding ForExistingImport(Account account, IConfiguration configuration, int apiId, string apiHash)
    {
        if (account.ApiId != apiId || !string.Equals(account.ApiHash.Trim(), apiHash.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("导入数据与账号原有 API 不匹配，已保留原账号和会话");
        return ForAccount(account, configuration);
    }

    public static TelegramDeviceBinding ForAccount(
        Account account, IConfiguration configuration, ISessionPathResolver? paths = null)
    {
        if (ReadSnapshot(account.DeviceProfileSnapshot) is { } snapshot)
            return new(account.DeviceProfileKey ?? TelegramDeviceProfileCatalog.RandomProfileKey, snapshot);

        // 旧账号只在升级时沿用旧客户端池的选取规则，避免升级本身导致机型变化。
        var definition = TelegramDeviceProfileCatalog.FindLegacy(configuration, account.DeviceProfileKey);
        if (definition != null)
            return new(definition.Key, definition.ToClientProfile());

        var phone = PhoneNumberFormatter.NormalizeToDigits(account.Phone);
        var sessionPath = string.IsNullOrWhiteSpace(account.SessionPath) ? $"{phone}.session" : account.SessionPath;
        var absolutePath = (paths ?? new SessionPathResolver(configuration)).Resolve(sessionPath);
        var apiId = account.ApiId;
        if (apiId <= 0 && int.TryParse(configuration["Telegram:ApiId"], out var fallback))
            apiId = fallback;
        // 旧版随机池尚未识别 8 和 9，首次固化仍按当时的 Android 回退规则还原。
        var seed = $"{apiId}:{phone}:{absolutePath}";
        return new(TelegramDeviceProfileCatalog.RandomProfileKey, apiId is 8 or 9
            ? TelegramClientDeviceProfile.ForStableKey(seed)
            : TelegramClientDeviceProfile.ForStableKey(apiId, seed));
    }

    internal static TelegramDeviceBinding? ReadPackage(JsonElement root, string platform)
    {
        if (!root.TryGetProperty("device_profile", out var value))
            return null;
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("Key", out var source)
            || source.ValueKind != JsonValueKind.String || !value.TryGetProperty("Profile", out var profile))
            throw new ArgumentException("导出包的设备参数格式无效");
        var key = TelegramDeviceProfileCatalog.NormalizeKey(source.GetString());
        if (key.Length is 0 or > 100 || key.Any(char.IsControl)
            || ReadSnapshot(profile.GetRawText()) is not { } snapshot)
            throw new ArgumentException("导出包的设备参数不完整");
        var fields = new[]
        {
            snapshot.AppVersion, snapshot.DeviceModel, snapshot.SystemVersion, snapshot.SystemLangCode, snapshot.LangCode
        };
        if (fields.Any(field => field.Length > 256 || field.Any(char.IsControl)))
            throw new ArgumentException("导出包的设备参数过长或含有控制字符");

        // 使用包内实际系统核对平台，避免在恢复时依赖可能已被更改或删除的模板。
        var family = TelegramApiPlatform.SystemFamily(snapshot.SystemVersion);
        if (family == null || !TelegramApiPlatform.Supports(platform, family))
            throw new ArgumentException("导出包的设备系统无法识别或与 API 申请平台不匹配，请核对原包和申请平台");
        return new(key, snapshot);
    }

    public static TelegramClientDeviceProfile? ReadSnapshot(string? json)
    {
        if (json == null)
            return null;
        try
        {
            var profile = JsonSerializer.Deserialize<TelegramClientDeviceProfile>(json);
            if (string.IsNullOrWhiteSpace(profile.DeviceModel) || string.IsNullOrWhiteSpace(profile.SystemVersion)
                || string.IsNullOrWhiteSpace(profile.AppVersion) || string.IsNullOrWhiteSpace(profile.SystemLangCode)
                || string.IsNullOrWhiteSpace(profile.LangCode))
                throw new JsonException();
            return profile;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("账号的设备参数快照损坏，请从备份恢复后重试", ex);
        }
    }

    public void Bind(Account account)
    {
        if (ReadSnapshot(account.DeviceProfileSnapshot) is { } stored)
        {
            if (stored != Profile)
                throw new InvalidOperationException("该账号已经绑定其他设备参数");
            return;
        }
        account.DeviceProfileKey = Key;
        account.DeviceProfileSnapshot = JsonSerializer.Serialize(Profile);
    }

    public static async Task PinExistingAccountsAsync(
        AppDbContext db, IConfiguration configuration, ISessionPathResolver paths, ILogger logger)
    {
        var accounts = await db.Accounts.Where(a => a.DeviceProfileSnapshot == null).ToListAsync();
        foreach (var account in accounts)
        {
            // 早期账号可能继承旧版单 API。只有原记录与配置相符时才补全，避免把两套凭据拼在一起。
            var apiId = account.ApiId;
            var hash = account.ApiHash;
            if (apiId <= 0 || string.IsNullOrWhiteSpace(hash))
            {
                if (!int.TryParse(configuration["Telegram:ApiId"], out var legacyId)
                    || !TelegramApiProfilePool.TryNormalizeCredentials(legacyId, configuration["Telegram:ApiHash"], out var legacyHash, out _)
                    || apiId > 0 && apiId != legacyId
                    || !string.IsNullOrWhiteSpace(hash) && !string.Equals(hash.Trim(), legacyHash, StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogWarning("账号 {AccountId} 的旧 API 凭据缺失或不一致，请恢复原单 API 配置后重启", account.Id);
                    continue;
                }
                apiId = legacyId;
                hash = legacyHash;
            }

            TelegramDeviceBinding binding;
            try
            {
                binding = ForAccount(account, configuration, paths);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or NotSupportedException)
            {
                logger.LogWarning("账号 {AccountId} 的旧会话路径无效，修复后重启以固定原设备参数", account.Id);
                continue;
            }

            account.ApiId = apiId;
            account.ApiHash = hash;
            binding.Bind(account);
        }
        if (accounts.Count == 0)
            return;
        var count = await db.SaveChangesAsync();
        logger.LogInformation("已按升级前的连接参数固定 {Count} 个账号的设备", count);
    }
}
