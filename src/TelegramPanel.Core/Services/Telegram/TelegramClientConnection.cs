using System.Collections.Concurrent;
using TelegramPanel.Core.Interfaces;
using WTelegram;

namespace TelegramPanel.Core.Services.Telegram;

internal static class TelegramClientConnection
{
    // 客户端入池后还要恢复登录。常驻上报和业务操作同时启动时，后者等待前者完成恢复。
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> LoginGates = new();

    internal static async Task<Client> GetOrConnectAsync(
        ITelegramClientPool pool,
        int accountId,
        Func<Task<Client>> connect,
        CancellationToken cancellationToken)
    {
        var gate = LoginGates.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (pool.GetClient(accountId) is { User: not null, Disconnected: false } restored)
                return restored;

            return await connect();
        }
        finally
        {
            gate.Release();
        }
    }
}
