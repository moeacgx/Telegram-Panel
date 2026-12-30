using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Proxy;
using TL;

namespace TelegramPanel.Core.Services.Telegram;

/// <summary>每个正式账号客户端共用一个拨号入口，包含 SDK 克隆出的数据中心连接。</summary>
internal sealed class ManagedWarpConnection(
    int accountId,
    ProxyConnectionOptions proxy,
    IManagedWarpRecovery recovery,
    ILogger logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<TcpClient> _connections = [];
    private ProxyConnectionOptions _proxy = proxy;
    private (string Host, int Port, TcpClient Client)? _primary;
    private volatile int _generation;

    public void Stop() => _stopping.Cancel();

    public async Task<TcpClient> ConnectAsync(string host, int port)
    {
        var ct = _stopping.Token;
        await _gate.WaitAsync(ct);
        try
        {
            // SDK 在主连接意外中断后会自己重拨。新开的其它数据中心连接不算断线。
            var primaryClosed = _primary?.Client.Client?.Connected != true;
            var reconnecting = primaryClosed && _primary is { } previous && previous.Host == host && previous.Port == port;
            TcpClient? socket = reconnecting ? await RecoverAsync(host, port, ct) : null;
            if (socket == null)
            {
                try
                {
                    socket = await ProxyTcpConnector.ConnectAsync(host, port, _proxy, ct);
                }
                catch (Exception ex) when (!reconnecting && !ct.IsCancellationRequested && IsDialFailure(ex))
                {
                    socket = await RecoverAsync(host, port, ct);
                    if (socket == null) throw;
                }
            }

            _connections.RemoveAll(item => item.Client?.Connected != true);
            _connections.Add(socket);
            if (_primary == null || primaryClosed) _primary = (host, port, socket);
            return socket;
        }
        finally { _gate.Release(); }
    }

    public Task OnOtherAsync(IObject update) => update is ReactorError error && IsTransportFailure(error.Exception)
        ? HandleFailureAsync(_generation, _stopping.Token) : Task.CompletedTask;

    // 业务请求可能先于 SDK 重拨超时。只恢复传输层，写入类 RPC 不在这里重发。
    internal static Task WaitAsync(ITelegramClientPool pool, int accountId, Func<Task> action,
        TimeSpan timeout, CancellationToken ct) =>
        WaitAsync(pool, accountId, async () =>
        {
            await action();
            return true;
        }, timeout, ct);

    internal static async Task<T> WaitAsync<T>(ITelegramClientPool pool, int accountId, Func<Task<T>> action,
        TimeSpan timeout, CancellationToken ct)
    {
        // 发出请求前固定客户端和路由版本，避免同步失败或重拨后误伤刚切换的出口。
        var connection = pool.GetClient(accountId)?.TcpHandler.Target as ManagedWarpConnection;
        var generation = connection?._generation ?? 0;
        try { return await action().WaitAsync(timeout, ct); }
        catch (Exception ex) when (connection != null && !ct.IsCancellationRequested && IsTransportFailure(ex))
        {
            await connection.HandleFailureAsync(generation, ct);
            throw;
        }
    }

    private async Task HandleFailureAsync(int generation, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping.Token);
        try
        {
            await _gate.WaitAsync(linked.Token);
            try
            {
                if (generation != _generation || _primary is not { } primary) return;
                using var verified = await RecoverAsync(primary.Host, primary.Port, linked.Token);
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
    }

    private async Task<TcpClient?> RecoverAsync(string host, int port, CancellationToken ct)
    {
        TcpClient? candidate = null;
        try
        {
            var route = await recovery.RecoverAsync(accountId, _proxy, (host, port), TryConnectAsync, CloseOldConnections, ct);
            if (route == null) return null;
            _proxy = route;
            var connected = candidate;
            candidate = null;
            return connected;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning("账号 {AccountId} 轻量 WARP 故障恢复未完成（{ErrorType}）", accountId, ex.GetType().Name);
            return null;
        }
        finally
        {
            candidate?.Dispose();
            _generation++;
        }

        async Task<bool> TryConnectAsync(ProxyConnectionOptions options, CancellationToken token)
        {
            candidate?.Dispose();
            candidate = null;
            try
            {
                candidate = await ProxyTcpConnector.ConnectAsync(host, port, options, token);
                return true;
            }
            catch (Exception ex) when (!token.IsCancellationRequested && IsDialFailure(ex)) { return false; }
        }
    }

    private void CloseOldConnections()
    {
        // 回调本身就在 WTelegram 的连接栈中，不能在这里等待客户端释放自己。
        foreach (var socket in _connections) socket.Dispose();
        _connections.Clear();
        _primary = null;
    }

    private static bool IsDialFailure(Exception ex) =>
        ex is IOException or SocketException or TimeoutException or OperationCanceledException;

    private static bool IsTransportFailure(Exception ex) =>
        ex.GetBaseException() is not (OperationCanceledException or ObjectDisposedException)
        && TelegramTransientConnectionRetry.ShouldRetry(ex, CancellationToken.None);
}
