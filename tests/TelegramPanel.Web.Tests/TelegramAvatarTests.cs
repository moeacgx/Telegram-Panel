using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TelegramPanel.Web.Services;
using Xunit;

namespace TelegramPanel.Web.Tests;

public sealed class TelegramAvatarTests
{
    [Fact]
    public async Task 同账号等待连接完成且取消等待不释放正在使用的连接()
    {
        Task<IDisposable> waiting;
        using (await TelegramConnectionGate.EnterAsync(71, default))
        {
            using var other = await TelegramConnectionGate.EnterAsync(72, default);
            using var cancellation = new CancellationTokenSource();
            var canceled = TelegramConnectionGate.EnterAsync(71, cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
            waiting = TelegramConnectionGate.EnterAsync(71, default);
            Assert.False(waiting.IsCompleted);
        }
        using var next = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task 同一频道的两种编号读取同一张图且不与群组混用()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var channel = new Channel { TelegramId = 456, Title = "频道", IsBroadcast = true };
        var managed = new BotChannel { TelegramId = -1000000000456, Title = "频道", IsBroadcast = true };
        managed.Members.Add(new BotChannelMember { Bot = new Bot { Name = "测试机器人", Token = "123:demo" } });
        db.AddRange(channel, managed);
        await db.SaveChangesAsync();

        using var cache = new TelegramAvatarCache(NullLogger<TelegramAvatarCache>.Instance);
        using var lists = new MemoryCache(new MemoryCacheOptions());
        var service = new PanelAvatarService(db, null!, null!, cache, lists);
        using var uploaded = new MemoryStream(new byte[] { 1, 2, 3 });
        cache.Uploaded(TelegramAvatarCache.ChatKey(channel.TelegramId, false), uploaded, chat: true);
        foreach (var (kind, id) in new[] { ("channel", channel.Id), ("bot-channel", managed.Id) })
        {
            var result = await PanelAvatarService.GetAsync(kind, id, null, new DefaultHttpContext(), service, default);
            Assert.Equal(uploaded.ToArray(), Assert.IsType<FileContentHttpResult>(result).FileContents.ToArray());
        }
        Assert.False(cache.TryRead(TelegramAvatarCache.ChatKey(456, true), default, out _));
        var unknownAdmin = await PanelAvatarService.GetAsync("channel", channel.Id, 123, new DefaultHttpContext(), service, default);
        Assert.IsType<NoContent>(unknownAdmin);
    }

    [Fact]
    public async Task 无权限来源的空结果不遮挡其他来源的真实头像()
    {
        using var cache = new TelegramAvatarCache(NullLogger<TelegramAvatarCache>.Instance);
        var key = TelegramAvatarCache.ChatKey(456, false);
        Assert.Null(await cache.GetAsync(key, 7, default, _ => Task.FromResult<byte[]?>(null), default));
        var picture = new byte[] { 1, 2, 3 };
        Assert.Equal(picture, await cache.GetAsync(key, -2, default, _ => Task.FromResult<byte[]?>(picture), default));
        Assert.True(cache.TryRead(key, default, out var shared));
        Assert.Equal(picture, shared);
    }

    [Fact]
    public void 换图后忽略其他账号的旧对话和本次保存时间直到重新同步()
    {
        using var cache = new TelegramAvatarCache(NullLogger<TelegramAvatarCache>.Instance);
        var key = TelegramAvatarCache.ChatKey(456, true);
        var old = DateTime.UtcNow.AddMinutes(-1);
        var peer = new TL.Chat { id = 456, title = "群组" };
        cache.RememberDialogs(7, [peer], old);
        Assert.True(cache.TryReadDialogs(7, key, out _));

        using var uploaded = new MemoryStream(new byte[] { 2 });
        cache.Uploaded(key, uploaded, chat: true);
        cache.RememberDialogs(8, [peer], old);
        Assert.False(cache.TryReadDialogs(7, key, out _));
        Assert.False(cache.TryReadDialogs(8, key, out _));
        var saved = DateTime.UtcNow.AddSeconds(1);
        Assert.True(cache.TryRead(key, saved, out var picture));
        Assert.Equal(uploaded.ToArray(), picture);

        cache.RememberDialogs(8, [peer], saved.AddSeconds(1));
        Assert.True(cache.TryReadDialogs(8, key, out _));
        Assert.False(cache.TryRead(key, saved.AddSeconds(2), out _));
    }

    [Fact]
    public async Task 空结果和连接故障都继续查下一个账号且命中后停止()
    {
        using var cache = new TelegramAvatarCache(NullLogger<TelegramAvatarCache>.Instance);
        var calls = new List<int>();
        Task<byte[]?> Download(int id, CancellationToken token)
        {
            calls.Add(id);
            if (id == 2)
                throw new IOException("代理不可用");
            return Task.FromResult<byte[]?>(id == 1 ? null : new byte[] { 3 });
        }

        var key = TelegramAvatarCache.ChatKey(456, false);
        Assert.Null(await cache.GetFromSourcesAsync(key, [1, 2], default, Download, default));
        var bytes = await cache.GetFromSourcesAsync(key, [1, 2, 3, 4], default, Download, default);
        Assert.Equal(new byte[] { 3 }, bytes);
        Assert.Equal(new[] { 1, 2, 3 }, calls);
    }

    [Fact]
    public async Task 首选机器人失效时切换备用机器人且刷新管理员后重新读图()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var chat = new BotChannel { TelegramId = -1000000000789, Title = "频道", IsBroadcast = true };
        var backup = new Bot { Name = "备用", Token = "222:demo" };
        chat.Members.Add(new BotChannelMember { Bot = backup });
        chat.Members.Add(new BotChannelMember { Bot = new Bot { Name = "首选", Token = "111:demo", LastSyncAt = DateTime.UtcNow } });
        db.Add(chat);
        await db.SaveChangesAsync();

        using var cache = new TelegramAvatarCache(NullLogger<TelegramAvatarCache>.Instance);
        using var lists = new MemoryCache(new MemoryCacheOptions());
        var handler = new AvatarHandler();
        using var http = new HttpClient(handler);
        var api = new TelegramBotApiClient(http, NullLogger<TelegramBotApiClient>.Instance);
        var bots = new BotTelegramService(null!, api, null!, null!, NullLogger<BotTelegramService>.Instance, cache);
        var service = new PanelAvatarService(db, null!, bots, cache, lists);
        async Task<byte[]> Read(long? userId)
        {
            var result = await PanelAvatarService.GetAsync("bot-channel", chat.Id, userId, new DefaultHttpContext(), service, default);
            return Assert.IsType<FileContentHttpResult>(result).FileContents.ToArray();
        }

        Assert.Equal(new byte[] { 1 }, await Read(null));
        Assert.Equal(1, handler.Rejected);
        var admin = new BotTelegramService.BotChatAdminInfo(77, null, "管理员", null, "administrator", null, false, false, false);
        service.RememberBotAdmins(chat.Id, backup.Id, [admin]);
        Assert.Equal(new byte[] { 2 }, await Read(77));
        Assert.Equal(new byte[] { 2 }, await Read(77));
        service.RememberBotAdmins(chat.Id, backup.Id, [admin]);
        Assert.Equal(new byte[] { 3 }, await Read(77));
    }

    private sealed class AvatarHandler : HttpMessageHandler
    {
        public int Rejected { get; private set; }
        private byte _downloads;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/bot111", StringComparison.Ordinal))
            {
                Rejected++;
                throw new HttpRequestException("机器人已离开频道");
            }
            HttpContent content = Path.GetFileName(path) switch
            {
                "getChat" => new StringContent("""{"ok":true,"result":{"photo":{"small_file_id":"a"}}}"""),
                "getUserProfilePhotos" => new StringContent("""{"ok":true,"result":{"photos":[[{"file_id":"b"}]]}}"""),
                "getFile" => new StringContent("""{"ok":true,"result":{"file_path":"photo.jpg"}}"""),
                "photo.jpg" => new ByteArrayContent([++_downloads]),
                _ => throw new InvalidOperationException("未知的模拟请求")
            };
            return Task.FromResult(new HttpResponseMessage { Content = content });
        }
    }

    [Fact]
    public async Task 换图后紧接同步时旧请求不能覆盖待刷新的新图()
    {
        using var cache = new TelegramAvatarCache(NullLogger<TelegramAvatarCache>.Instance);
        var key = TelegramAvatarCache.ChatKey(456, false);
        var pending = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = cache.GetAsync(key, 7, default, _ => pending.Task, default);
        using var uploaded = new MemoryStream(new byte[] { 2 });
        cache.Uploaded(key, uploaded, chat: true);
        var synced = DateTime.UtcNow.AddSeconds(1);
        cache.ChatSynced(key, synced);
        pending.SetResult(new byte[] { 1 });
        Assert.Equal(uploaded.ToArray(), await request);
        Assert.False(cache.TryRead(key, synced, out var retained));
        Assert.Equal(uploaded.ToArray(), retained);
    }

    [Fact]
    public async Task 新头像优先于尚未完成的旧图下载()
    {
        using var cache = new TelegramAvatarCache(NullLogger<TelegramAvatarCache>.Instance);
        var oldDownload = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loading = cache.GetAsync("account:7", 7, default, _ => oldDownload.Task, default);
        using var uploaded = new MemoryStream(new byte[] { 2 });
        cache.Uploaded("account:7", uploaded);
        oldDownload.SetResult(new byte[] { 1 });

        Assert.Equal(uploaded.ToArray(), await loading);
        Assert.True(cache.TryRead("account:7", default, out var cached));
        Assert.Equal(uploaded.ToArray(), cached);
    }
}
