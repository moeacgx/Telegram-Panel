using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Telegram;

namespace TelegramPanel.Core.Interfaces;

/// <summary>
/// 解析账号最终使用的 Telegram 连接路由。
/// </summary>
public interface IAccountProxyResolver
{
    Task<AccountProxyResolution> ResolveAsync(
        int accountId,
        CancellationToken cancellationToken = default);

    /// <summary>创建正式连接时一次读取账号的代理和固定设备，兼容只传账号 ID 的模块。</summary>
    async Task<(AccountProxyResolution Route, TelegramLoginParameters? Login)> ResolveClientAsync(
        int accountId, CancellationToken cancellationToken = default) =>
        (await ResolveAsync(accountId, cancellationToken), null);
}
