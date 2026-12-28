using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using TL;

namespace TelegramPanel.Core.Services.Telegram;

/// <summary>按 Telegram 身份共享小图，按执行账号隔离带访问凭据的对话信息。</summary>
public sealed class TelegramAvatarCache(ILogger<TelegramAvatarCache> logger) : IDisposable
{
    private sealed record Picture(byte[] Bytes, DateTime CheckedAt, bool UploadedChat);
    private sealed record Miss(DateTime CheckedAt, bool Failed);
    private sealed record DialogSnapshot(DateTime StartedAt, IReadOnlyDictionary<string, ChatBase> Peers);

    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 64 * 1024 * 1024 });
    private readonly object _writeLock = new();
    // 同一账号的首次连接和对话列表拉取串行执行，同时限制整页面触发的并发下载。
    private readonly SemaphoreSlim[] _slots = Enumerable.Range(0, 8).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal static string ChatKey(long telegramId, bool group)
    {
        // Bot API 的频道和超级群 ID 为 -1000000000000 - 原始 ID，普通群仅取负号。
        var id = telegramId <= -1_000_000_000_000L ? -1_000_000_000_000L - telegramId : Math.Abs(telegramId);
        return group ? $"group:{id}" : $"channel:{id}";
    }

    internal void RememberDialogs(int accountId, IEnumerable<ChatBase> chats, DateTime startedAt, bool syncAvatars = true)
    {
        var snapshot = StoreDialogs(accountId, chats, startedAt);
        if (!syncAvatars) return;
        foreach (var key in snapshot.Peers.Keys)
            ChatSynced(key, startedAt);
    }

    private DialogSnapshot StoreDialogs(int accountId, IEnumerable<ChatBase> chats, DateTime startedAt)
    {
        var peers = new Dictionary<string, ChatBase>();
        foreach (var chat in chats)
        {
            if (chat.IsActive && chat is Chat or Channel)
                peers[ChatKey(chat.ID, !chat.IsChannel)] = chat;
        }
        var snapshot = new DialogSnapshot(startedAt, peers);
        lock (_writeLock)
        {
            if (_cache.TryGetValue(("dialogs", accountId), out DialogSnapshot? current) && current!.StartedAt > startedAt)
                return current;
            _cache.Set(("dialogs", accountId), snapshot, new MemoryCacheEntryOptions()
                .SetSize(512L + peers.Count * 1024L).SetAbsoluteExpiration(TimeSpan.FromMinutes(3)));
        }
        return snapshot;
    }

    internal bool TryReadDialogs(int accountId, string key, out ChatBase? chat)
    {
        chat = null;
        if (!_cache.TryGetValue(("dialogs", accountId), out DialogSnapshot? snapshot)
            || snapshot!.StartedAt < _cache.Get<DateTime>(("changed", key)))
            return false;
        return snapshot.Peers.TryGetValue(key, out chat);
    }

    internal async Task<ChatBase?> GetChatAsync(int accountId, string key, WTelegram.Client client, CancellationToken token)
    {
        if (TryReadDialogs(accountId, key, out var chat))
            return chat;
        var started = DateTime.UtcNow;
        var dialogs = await client.Messages_GetAllDialogs().WaitAsync(token);
        return StoreDialogs(accountId, dialogs.chats.Values, started).Peers.GetValueOrDefault(key);
    }

    // 只有实际从 Telegram 同步才能覆盖刚上传的图。保存标题等操作也会更新数据库的 SyncedAt。
    internal void ChatSynced(string key, DateTime startedAt)
    {
        lock (_writeLock)
        {
            if (_cache.Get<DateTime>(("changed", key)) > startedAt)
                return;
            MarkChanged(key, startedAt);
            if (_cache.TryGetValue(key, out Picture? picture) && picture!.CheckedAt != DateTime.MinValue && picture.CheckedAt < startedAt)
                Store(key, picture with { UploadedChat = false, CheckedAt = DateTime.MinValue });
        }
    }

    private void MarkChanged(string key, DateTime time) =>
        _cache.Set(("changed", key), time, new MemoryCacheEntryOptions()
            .SetSize(96).SetAbsoluteExpiration(TimeSpan.FromMinutes(4)));

    internal void Uploaded(string key, MemoryStream jpeg, bool chat = false)
    {
        var bytes = jpeg.ToArray();
        lock (_writeLock)
        {
            var now = DateTime.UtcNow;
            if (chat)
                MarkChanged(key, now);
            Store(key, new Picture(bytes, now, chat));
        }
    }

    internal bool TryRead(string key, DateTime syncedAt, out byte[]? bytes)
    {
        _cache.TryGetValue(key, out Picture? hit);
        bytes = hit?.Bytes;
        return hit != null && (hit.UploadedChat || hit.CheckedAt >= syncedAt);
    }

    private void Store(string key, Picture picture) =>
        _cache.Set(key, picture, new MemoryCacheEntryOptions()
            .SetSize(128 + picture.Bytes.Length).SetAbsoluteExpiration(TimeSpan.FromHours(1)));

    // 同步会把旧图标为待刷新，仍需按变更时间阻止同步前发出的请求覆盖或清除它。
    private bool ChangedDuringDownload(string key, DateTime started, out byte[]? latest) =>
        TryRead(key, started, out latest) || _cache.Get<DateTime>(("changed", key)) > started;

    internal Task<byte[]?> GetAsync(string key, int sourceId, DateTime syncedAt,
        Func<CancellationToken, Task<byte[]?>> download, CancellationToken cancellationToken) =>
        GetFromSourcesAsync(key, [sourceId], syncedAt, (_, token) => download(token), cancellationToken);

    internal async Task<byte[]?> GetFromSourcesAsync(string key, IEnumerable<int> sources, DateTime syncedAt,
        Func<int, CancellationToken, Task<byte[]?>> download, CancellationToken cancellationToken)
    {
        if (TryRead(key, syncedAt, out var previous))
            return previous;

        var started = DateTime.UtcNow;
        var failed = false;
        var attempted = false;
        var changed = _cache.Get<DateTime>(("changed", key));
        if (changed > syncedAt)
            syncedAt = changed;
        foreach (var sourceId in sources)
        {
            var slot = _slots[(uint)sourceId % _slots.Length];
            await slot.WaitAsync(cancellationToken);
            try
            {
                if (TryRead(key, syncedAt, out previous))
                    return previous;
                attempted = true;
                var (bytes, sourceFailed) = await DownloadAsync(key, sourceId, syncedAt, download, cancellationToken);
                if (bytes == null)
                {
                    failed |= sourceFailed;
                    continue;
                }
                lock (_writeLock)
                {
                    if (ChangedDuringDownload(key, started, out var newer))
                        return newer;
                    Store(key, new Picture(bytes, started, false));
                    return bytes;
                }
            }
            finally
            {
                slot.Release();
            }
        }

        lock (_writeLock)
        {
            if (ChangedDuringDownload(key, started, out previous) || failed || !attempted)
                return previous;
            _cache.Remove(key);
            return null;
        }
    }

    private async Task<(byte[]? Bytes, bool Failed)> DownloadAsync(string key, int sourceId, DateTime syncedAt,
        Func<int, CancellationToken, Task<byte[]?>> download, CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue((key, sourceId), out Miss? miss) && miss!.CheckedAt >= syncedAt)
            return (null, miss.Failed);

        var started = DateTime.UtcNow;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var failed = false;
        try
        {
            var bytes = await download(sourceId, timeout.Token);
            if (bytes is { Length: > 0 })
                return (bytes, false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Bot 文件地址含令牌，日志只记录错误类型。
            logger.LogDebug("读取头像 {Key} 失败：{ErrorType}", key, ex.GetBaseException().GetType().Name);
            failed = true;
        }

        _cache.Set((key, sourceId), new Miss(started, failed), new MemoryCacheEntryOptions()
            .SetSize(128).SetAbsoluteExpiration(failed ? TimeSpan.FromSeconds(45) : TimeSpan.FromMinutes(10)));
        return (null, failed);
    }

    public void Dispose()
    {
        _cache.Dispose();
        foreach (var slot in _slots)
            slot.Dispose();
    }
}
