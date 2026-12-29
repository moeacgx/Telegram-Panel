using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Core.Utils;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Core.Services.Proxy;

/// <summary>
/// 解析账号当前代理，并为 Resin 生成稳定的账号身份。
/// </summary>
public sealed class AccountProxyResolver : IAccountProxyResolver
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;

    public AccountProxyResolver(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration)
    {
        _scopeFactory = scopeFactory;
        _configuration = configuration;
    }

    public async Task<AccountProxyResolution> ResolveAsync(
        int accountId,
        CancellationToken cancellationToken = default) =>
        (await LoadRouteAsync(accountId, cancellationToken)).Route;

    public async Task<(AccountProxyResolution Route, TelegramLoginParameters? Login)> ResolveClientAsync(
        int accountId, CancellationToken cancellationToken = default)
    {
        var (route, account) = await LoadRouteAsync(accountId, cancellationToken);
        return (route, TelegramLoginParameters.ForExisting(account, _configuration, account.Phone));
    }

    internal async Task<(AccountProxyResolution Route, TelegramLoginParameters Login)> ResolveLegacySessionAsync(
        string phone, string sessionPath, CancellationToken cancellationToken)
    {
        var digits = PhoneNumberFormatter.NormalizeToDigits(phone);
        var (route, account) = await LoadRouteAsync(0, cancellationToken, digits);
        var expectedPath = new SessionPathResolver(_configuration).Resolve(account.SessionPath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(expectedPath, Path.GetFullPath(sessionPath), comparison))
            throw new InvalidOperationException("会话路径与原账号不一致，已停止转换");
        return (route, TelegramLoginParameters.ForExisting(account, _configuration, digits));
    }

    internal async Task<TelegramClientDeviceProfile> ResolveConversionDeviceAsync(
        string phone, long? userId, int apiId, string apiHash)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountManagementService>();
        var existing = await accounts.FindLoginTargetAsync(phone, userId);
        return existing == null
            ? TelegramDeviceBinding.Create(_configuration, new(apiId, apiHash), null, phone).Profile
            : TelegramDeviceBinding.ForExistingImport(existing, _configuration, apiId, apiHash).Profile;
    }

    private async Task<(AccountProxyResolution Route, Account Account)> LoadRouteAsync(
        int accountId, CancellationToken cancellationToken, string? phone = null)
    {
        if (accountId <= 0 && string.IsNullOrWhiteSpace(phone))
            throw new ArgumentOutOfRangeException(
                nameof(accountId), "必须提供已入库账号 ID，禁止为未知账号推断出口");

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var accounts = db.Accounts.AsNoTracking().Include(x => x.Proxy);
        var account = phone == null
            ? await accounts.FirstOrDefaultAsync(x => x.Id == accountId, cancellationToken)
            : await accounts.FirstOrDefaultAsync(x => x.Phone == phone, cancellationToken);

        if (account == null)
            throw new KeyNotFoundException($"账号 {accountId} 不存在，已阻止推断代理出口");
        accountId = account.Id;
        if (!account.ProxyId.HasValue)
        {
            var route = account.UseGlobalProxy
                ? await ResolveGlobalProxyAsync(db, accountId, cancellationToken)
                : new AccountProxyResolution(null, false);
            return (route, account);
        }
        if (account.Proxy is not { IsEnabled: true } proxy)
            throw new InvalidOperationException($"账号 {accountId} 绑定的代理不可用，已阻止降级为直连");

        return (new AccountProxyResolution(
            BuildConnectionOptions(proxy, $"tg_account_{accountId}"),
            false), account);
    }

    private async Task<AccountProxyResolution> ResolveGlobalProxyAsync(
        AppDbContext db,
        int accountId,
        CancellationToken cancellationToken) =>
        new(
            await new GlobalProxyResolver(db, _configuration).ResolveRequiredAsync(
                $"tg_account_{accountId}",
                cancellationToken),
            false);

    public static ProxyConnectionOptions BuildConnectionOptions(
        OutboundProxy proxy,
        string stableAccountKey)
    {
        RejectRetiredWarp(proxy);
        var username = proxy.Username;
        var password = proxy.Password;

        if (proxy.Kind == OutboundProxyKinds.Resin)
        {
            var platform = string.IsNullOrWhiteSpace(proxy.ResinPlatform)
                ? "Default"
                : proxy.ResinPlatform.Trim();
            username = $"{platform}.{NormalizeResinAccount(stableAccountKey)}";
        }

        return new ProxyConnectionOptions(
            proxy.Id,
            proxy.Name,
            proxy.Kind,
            proxy.Protocol,
            proxy.Host,
            proxy.Port,
            username,
            password,
            proxy.Secret)
        {
            ManagedWgcfProfile = proxy.ManagedWgcfProfile,
            EgressIp = proxy.ManagedWgcfProfile != null ? proxy.EgressIp : null
        };
    }

    private static string NormalizeResinAccount(string value)
    {
        var chars = value
            .Trim()
            .Select(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_')
            .ToArray();
        var normalized = new string(chars);
        return string.IsNullOrWhiteSpace(normalized) ? "telegram_panel" : normalized;
    }

    public static void RejectRetiredWarp(OutboundProxy proxy)
    {
        if (proxy.Kind == OutboundProxyKinds.Warp)
            throw new InvalidOperationException("旧版容器 WARP 已退役，请先迁移至轻量 WARP；已阻止连接或降级为直连");
    }
}
