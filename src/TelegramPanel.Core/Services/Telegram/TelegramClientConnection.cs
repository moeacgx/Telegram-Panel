using TelegramPanel.Core.Interfaces;
using WTelegram;

namespace TelegramPanel.Core.Services.Telegram;

internal static class TelegramClientConnection
{
    internal static async Task<Client> GetOrConnectAsync(
        ITelegramClientPool pool,
        int accountId,
        Func<Task<Client>> connect,
        CancellationToken cancellationToken)
    {
        using var connection = await TelegramConnectionGate.EnterAsync(accountId, cancellationToken);
        if (pool.GetClient(accountId) is { User: not null, Disconnected: false } restored)
            return restored;

        return await connect();
    }
}
