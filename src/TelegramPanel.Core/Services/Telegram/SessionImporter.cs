using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Proxy;
using TelegramPanel.Core.Utils;
using TelegramPanel.Data.Entities;
using TL;
using WTelegram;

namespace TelegramPanel.Core.Services.Telegram;

/// <summary>
/// Session导入服务实现
/// </summary>
public class SessionImporter : ISessionImporter, IDeferredSessionImporter
{
    private readonly ILogger<SessionImporter> _logger;
    private readonly IConfiguration _configuration;
    private readonly AccountManagementService? _accounts;

    public SessionImporter(IConfiguration configuration, ILogger<SessionImporter> logger)
        : this(configuration, logger, null) { }

    public SessionImporter(IConfiguration configuration, ILogger<SessionImporter> logger, AccountManagementService? accounts)
    {
        _configuration = configuration;
        _logger = logger;
        _accounts = accounts;
    }

    public async Task<ImportResult> ImportFromSessionFileAsync(
        string filePath,
        int apiId,
        string apiHash,
        long? userId = null,
        string? phoneHint = null,
        string? sessionKey = null,
        ProxyConnectionOptions? proxy = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var phone = PhoneNumberFormatter.NormalizeToDigits(phoneHint);
            Account? existing = null;
            if (_accounts != null && phone.Length > 0)
                existing = await _accounts.FindLoginTargetAsync(phone, userId);
            if (_accounts != null && existing == null && userId > 0)
                existing = await _accounts.GetAccountByUserIdAsync(userId.Value);
            var login = existing == null
                ? DefaultLogin(apiId, apiHash, phoneHint ?? userId?.ToString())
                : TelegramLoginParameters.ForExisting(existing, _configuration, existing.Phone);
            return await ImportFromSessionFileCoreAsync(filePath, login, sessionKey, proxy, false, cancellationToken);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return new ImportResult(false, phoneHint, userId, null, null, ex.Message);
        }
    }

    async Task<long> IDeferredSessionImporter.ReadLocalUserIdAsync(string sessionPath, int apiId, string apiHash)
    {
        await using var local = new Client(what => what switch
        {
            "api_id" => apiId.ToString(),
            "api_hash" or "session_key" => apiHash,
            "session_pathname" => sessionPath,
            _ => null!
        });
        return local.UserId;
    }

    Task<ImportResult> IDeferredSessionImporter.ImportFromSessionFileDeferredAsync(
        string filePath, TelegramLoginParameters login, string? sessionKey,
        ProxyConnectionOptions? proxy, CancellationToken cancellationToken) =>
        ImportFromSessionFileCoreAsync(filePath, login, sessionKey, proxy, true, cancellationToken);

    private async Task<ImportResult> ImportFromSessionFileCoreAsync(
        string filePath, TelegramLoginParameters login, string? sessionKey,
        ProxyConnectionOptions? proxy, bool deferCommit, CancellationToken cancellationToken)
    {
        if (!File.Exists(filePath))
            return new ImportResult(false, null, null, null, null, "未找到 Session 文件");
        if (LooksLikeSqliteSession(filePath))
            return new ImportResult(false, null, null, null, null,
                "该 .session 为 SQLite 格式，请使用包含 .json + .session 的压缩包导入，或重新登录生成新的 Session。");

        try
        {
            var target = Path.Combine(_configuration["Telegram:SessionsPath"] ?? "sessions", Path.GetFileName(filePath));
            using var temporary = AtomicSessionFileReplacement.Create(target);
            File.Copy(filePath, temporary.StagingPath);
            return await ValidateAndSaveAsync(temporary.StagingPath, login, sessionKey, proxy,
                deferCommit, cancellationToken, originalFileName: Path.GetFileName(filePath));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "导入 Session 文件失败");
            return new ImportResult(false, null, null, null, null, ex.Message);
        }
    }

    public async Task<List<ImportResult>> BatchImportSessionFilesAsync(
        string[] filePaths,
        int apiId,
        string apiHash,
        ProxyConnectionOptions? proxy = null,
        CancellationToken cancellationToken = default)
    {
        var results = new List<ImportResult>();

        foreach (var filePath in filePaths)
        {
            var result = await ImportFromSessionFileAsync(
                filePath,
                apiId,
                apiHash,
                proxy: proxy,
                cancellationToken: cancellationToken);
            results.Add(result);
            await Task.Delay(500, cancellationToken);
        }

        var successCount = results.Count(r => r.Success);
        _logger.LogInformation("Batch import completed: {Success}/{Total} successful", successCount, results.Count);
        return results;
    }

    public Task<ImportResult> ImportFromStringSessionAsync(
        string sessionString,
        int apiId,
        string apiHash,
        ProxyConnectionOptions? proxy = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return ImportFromStringSessionCoreAsync(sessionString, DefaultLogin(apiId, apiHash, null), proxy, false, cancellationToken);
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult(new ImportResult(false, null, null, null, null, ex.Message));
        }
    }

    Task<ImportResult> IDeferredSessionImporter.ImportFromStringSessionDeferredAsync(
        string sessionString, TelegramLoginParameters login,
        ProxyConnectionOptions? proxy, CancellationToken cancellationToken) =>
        ImportFromStringSessionCoreAsync(sessionString, login, proxy, true, cancellationToken);

    private async Task<ImportResult> ImportFromStringSessionCoreAsync(
        string sessionString, TelegramLoginParameters login, ProxyConnectionOptions? proxy,
        bool deferCommit, CancellationToken cancellationToken)
    {
        try
        {
            var data = Convert.FromBase64String(sessionString);
            var directory = _configuration["Telegram:SessionsPath"] ?? "sessions";
            using var temporary = AtomicSessionFileReplacement.Create(Path.Combine(directory, "string-import.session"));
            await File.WriteAllBytesAsync(temporary.StagingPath, data, cancellationToken);
            return await ValidateAndSaveAsync(temporary.StagingPath, login, null, proxy, deferCommit, cancellationToken);
        }
        catch (FormatException)
        {
            return new ImportResult(false, null, null, null, null, "无效的 Base64 格式");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "导入 StringSession 失败");
            return new ImportResult(false, null, null, null, null, ex.Message);
        }
    }

    private TelegramLoginParameters DefaultLogin(int apiId, string apiHash, string? identity)
    {
        var api = new TelegramApiCredentials(apiId, apiHash);
        return new(api, TelegramDeviceBinding.Create(_configuration, api, null, identity), null, null);
    }

    private async Task<ImportResult> ValidateAndSaveAsync(
        string stagingPath, TelegramLoginParameters login, string? sessionKey,
        ProxyConnectionOptions? proxy, bool deferCommit, CancellationToken cancellationToken,
        string? originalFileName = null)
    {
        string Config(string what) => what switch
        {
            "api_id" or "app_id" => login.Api.ApiId.ToString(),
            "api_hash" or "app_hash" => login.Api.ApiHash,
            "session_pathname" => stagingPath,
            "session_key" => string.IsNullOrWhiteSpace(sessionKey) ? null! : sessionKey,
            _ => login.Device.Profile.GetConfigValue(what)!
        };

        // 单独上传的 Session 可能没有手机号。先从本地会话识别用户，再创建联网验证客户端。
        if (_accounts != null)
        {
            long localUserId;
            await using (var local = new Client(Config))
                localUserId = local.UserId;
            if (localUserId > 0 && login.UserId.HasValue && login.UserId != localUserId)
                throw new InvalidOperationException("Session 中的用户与所选账号不一致，已停止连接");
            if (localUserId > 0 && !login.UserId.HasValue && await _accounts.GetAccountByUserIdAsync(localUserId) is { } account)
            {
                if (login.AccountId.HasValue && login.AccountId != account.Id)
                    throw new InvalidOperationException("Session 属于其他账号，已停止连接");
                login = TelegramLoginParameters.ForExisting(account, _configuration, account.Phone);
            }
        }

        using var connection = _accounts == null
            ? null
            : await _accounts.PauseForSessionReplacementAsync(login.AccountId, cancellationToken);
        User? self;
        await using (var client = new Client(Config))
        {
            TelegramImportProxyConfigurator.Apply(client, proxy, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await client.ConnectAsync();
            self = client.User ?? (await client.Users_GetUsers(InputUser.Self)).OfType<User>().FirstOrDefault();
        }
        if (self == null)
            throw new InvalidOperationException("Session 未登录或已失效");
        var phone = PhoneNumberFormatter.NormalizeToDigits(self.phone);
        if (phone.Length == 0)
            throw new InvalidOperationException("导入结果缺少有效手机号");
        if ((login.UserId.HasValue && login.UserId != self.id) || (login.Phone != null && login.Phone != phone))
            throw new InvalidOperationException("Session 与所选账号不一致，已保留原会话");

        return StageValidatedSession(stagingPath, _configuration["Telegram:SessionsPath"] ?? "sessions",
            login, phone, self.id, self.MainUsername, _logger, deferCommit, originalFileName);
    }

    internal static ImportResult StageValidatedSession(string stagingPath, string sessionsPath,
        TelegramLoginParameters login, string phone, long userId, string? username, ILogger logger,
        bool deferCommit, string? originalFileName = null)
    {
        // 面板按已验证的手机号存放会话，批量上传同名文件也不会覆盖其他账号。
        var fileName = !deferCommit && originalFileName != null ? originalFileName : $"{phone}.session";
        var target = Path.Combine(sessionsPath, fileName);
        var replacement = AtomicSessionFileReplacement.Create(target);
        try
        {
            File.Move(stagingPath, replacement.StagingPath);
            var result = new ImportResult(true, phone, userId, username, target);
            if (deferCommit)
                return result with { PendingSessionReplacement = replacement, Login = login };

            replacement.Apply();
            replacement.Commit();
            if (replacement.CleanupError != null)
                logger.LogWarning(replacement.CleanupError, "导入成功，旧 Session 备份待清理");
            replacement.Dispose();
            return result;
        }
        catch
        {
            replacement.Dispose();
            throw;
        }
    }

    public Task<bool> ValidateSessionAsync(string sessionPath)
    {
        if (!File.Exists(sessionPath))
        {
            return Task.FromResult(false);
        }

        try
        {
            // 简单检查文件大小（有效session通常大于0字节）
            var fileInfo = new FileInfo(sessionPath);
            return Task.FromResult(fileInfo.Length > 0);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    private static bool LooksLikeSqliteSession(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> header = stackalloc byte[16];
            var read = fs.Read(header);
            if (read < 15) return false;
            var text = System.Text.Encoding.ASCII.GetString(header[..15]);
            return string.Equals(text, "SQLite format 3", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// 为导入阶段的短生命周期客户端应用与账号客户端池一致的代理连接方式。
/// </summary>
internal static class TelegramImportProxyConfigurator
{
    public static void Apply(
        Client client,
        ProxyConnectionOptions? proxy,
        CancellationToken cancellationToken = default) =>
        TelegramClientProxyConfigurator.Apply(client, proxy, cancellationToken);
}

/// <summary>
/// 为所有 WTelegram 客户端统一应用数据库代理快照。
/// </summary>
internal static class TelegramClientProxyConfigurator
{
    public static void Apply(
        Client client,
        ProxyConnectionOptions? proxy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        if (proxy is { Protocol: OutboundProxyProtocols.Http or OutboundProxyProtocols.Socks5 })
        {
            client.TcpHandler = (address, port) =>
                ProxyTcpConnector.ConnectAsync(address, port, proxy, cancellationToken);
            return;
        }

        if (proxy is not { Protocol: OutboundProxyProtocols.MtProto })
            return;
        if (string.IsNullOrWhiteSpace(proxy.Secret))
            throw new InvalidOperationException($"MTProxy {proxy.ProxyId} 缺少 Secret");

        client.MTProxyUrl = $"https://t.me/proxy?server={Uri.EscapeDataString(proxy.Host)}"
                            + $"&port={proxy.Port}"
                            + $"&secret={Uri.EscapeDataString(proxy.Secret)}";
    }
}
