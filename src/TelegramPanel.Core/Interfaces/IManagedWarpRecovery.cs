using TelegramPanel.Core.Models;

namespace TelegramPanel.Core.Interfaces;

/// <summary>正式账号的实际 Telegram 连接故障。试通同一个目标后，才允许切换出口。</summary>
public interface IManagedWarpRecovery
{
    Task<ProxyConnectionOptions?> RecoverAsync(
        int accountId,
        ProxyConnectionOptions failed,
        (string Host, int Port) telegramTarget,
        Func<ProxyConnectionOptions, CancellationToken, Task<bool>> tryConnect,
        Action closeOldConnections,
        CancellationToken cancellationToken);
}
