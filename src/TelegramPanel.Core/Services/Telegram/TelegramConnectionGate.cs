using System.Collections.Concurrent;

namespace TelegramPanel.Core.Services.Telegram;

// 客户端池只对创建和移除加锁。这里保护从检查已有客户端到恢复登录的整个过程，
// 避免另一个请求把正在连接的客户端误判为失效并释放。
internal static class TelegramConnectionGate
{
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> Gates = new();

    internal static async Task<IDisposable> EnterAsync(int accountId, CancellationToken cancellationToken)
    {
        var gate = Gates.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Lease(gate);
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
