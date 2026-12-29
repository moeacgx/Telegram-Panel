using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Net.Http.Headers;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Web.Services;

public sealed class PanelAvatarService(
    AppDbContext db,
    AccountTelegramToolsService accounts,
    BotTelegramService bots,
    TelegramAvatarCache images,
    IMemoryCache adminLists)
{
    private sealed record AdminList(int SourceId, Dictionary<long, TL.User?> Users, DateTime LoadedAt);

    // 管理员只能从刚刚查询过的该聊天管理员列表中取，不能用任意用户 ID 查询头像。
    public DateTime RememberAdmins(string kind, int id, int accountId, IReadOnlyList<ChannelAdminInfo> admins)
    {
        var list = new AdminList(accountId, admins.ToDictionary(x => x.UserId, x => x.AvatarPeer), DateTime.UtcNow);
        adminLists.Set((kind, id), list, TimeSpan.FromMinutes(15));
        return list.LoadedAt;
    }

    public DateTime RememberBotAdmins(int id, int botId, IReadOnlyList<BotTelegramService.BotChatAdminInfo> admins)
    {
        var list = new AdminList(botId, admins.ToDictionary(x => x.UserId, _ => (TL.User?)null), DateTime.UtcNow);
        adminLists.Set(("bot-channel", id), list, TimeSpan.FromMinutes(15));
        return list.LoadedAt;
    }

    public static async Task<IResult> GetAsync(string kind, int id, long? userId, HttpContext http,
        PanelAvatarService service, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "private, no-cache";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        if (id <= 0 || userId is <= 0)
            return Results.NotFound();

        var bytes = await service.ReadAsync(kind, id, userId, cancellationToken);
        if (bytes is not { Length: > 0 }) return Results.NoContent();

        // 保留每次鉴权与来源检查，头像内容相同时浏览器可以直接复用本地副本。
        var tag = new EntityTagHeaderValue($"\"{Convert.ToHexString(SHA256.HashData(bytes))}\"");
        return Results.File(bytes, "image/jpeg", entityTag: tag);
    }

    private async Task<byte[]?> ReadAsync(string kind, int id, long? userId, CancellationToken token)
    {
        if (userId.HasValue)
            return await ReadAdminAsync(kind, id, userId.Value, token);

        switch (kind)
        {
            case "account":
                var account = await db.Accounts.AsNoTracking().Where(x => x.Id == id)
                    .Select(x => new Account
                    {
                        IsActive = x.IsActive,
                        LastSyncAt = x.LastSyncAt,
                        TelegramStatusCheckedAtUtc = x.TelegramStatusCheckedAtUtc,
                        TelegramStatusSummary = x.TelegramStatusSummary,
                        TelegramStatusDetails = x.TelegramStatusDetails
                    }).FirstOrDefaultAsync(token);
                if (account == null)
                    return null;
                if (!account.IsActive || DataSyncService.HasUnusableSession(account))
                    return images.TryRead($"account:{id}", default, out var lastPicture) ? lastPicture : null;
                var synced = account.TelegramStatusCheckedAtUtc > account.LastSyncAt
                    ? account.TelegramStatusCheckedAtUtc.Value : account.LastSyncAt;
                return await images.GetAsync($"account:{id}", id, synced,
                    ct => accounts.DownloadAvatarAsync(id, null, null, ct), token);

            case "bot":
                var bot = await db.Bots.AsNoTracking().Where(x => x.Id == id)
                    .Select(x => new { x.Token, x.IsActive, x.LastSyncAt, x.CreatedAt }).FirstOrDefaultAsync(token);
                if (bot == null)
                    return null;
                // 更换令牌可能指向另一个机器人。只使用数字前缀区分身份，不缓存令牌。
                var separator = bot.Token.IndexOf(':');
                if (separator <= 0 || !long.TryParse(bot.Token.AsSpan(0, separator), out var botUserId))
                    return null;
                var botKey = $"bot:{id}:{botUserId}";
                if (!bot.IsActive)
                    return images.TryRead(botKey, default, out var botPicture) ? botPicture : null;
                return await images.GetAsync(botKey, -id, bot.LastSyncAt ?? bot.CreatedAt,
                    ct => bots.DownloadAvatarAsync(bot.Token, null, botUserId, ct), token);

            case "bot-channel":
                var chat = await db.BotChannels.AsNoTracking().AsSingleQuery().Where(x => x.Id == id)
                    .Select(x => new
                    {
                        x.TelegramId, x.IsBroadcast, x.SyncedAt,
                        Bots = x.Members.Where(m => m.Bot.IsActive).OrderByDescending(m => m.Bot.LastSyncAt)
                            .ThenByDescending(m => m.SyncedAt)
                            .ThenBy(m => m.BotId)
                            .Select(m => new { m.BotId, m.Bot.Token, m.Bot.LastSyncAt }).ToList()
                    }).FirstOrDefaultAsync(token);
                if (chat == null)
                    return null;
                var chatKey = TelegramAvatarCache.ChatKey(chat.TelegramId, !chat.IsBroadcast);
                if (chat.Bots.Count == 0)
                    return images.TryRead(chatKey, default, out var chatPicture) ? chatPicture : null;
                var lastSync = chat.Bots[0].LastSyncAt ?? default;
                var updated = lastSync > chat.SyncedAt ? lastSync : chat.SyncedAt;
                var tokens = chat.Bots.ToDictionary(b => -b.BotId, b => b.Token);
                return await images.GetFromSourcesAsync(chatKey, tokens.Keys, updated,
                    (source, ct) => bots.DownloadAvatarAsync(tokens[source], chat.TelegramId, null, ct), token);

            case "channel":
                var channel = await db.Channels.AsNoTracking().Where(x => x.Id == id)
                    .Select(x => new { x.TelegramId, x.SyncedAt, x.CreatorAccountId }).FirstOrDefaultAsync(token);
                if (channel == null)
                    return null;
                var subscribers = db.AccountChannels.Where(m => m.ChannelId == id)
                    .OrderByDescending(m => m.SyncedAt).Select(m => m.Account);
                return await ReadChatAsync(TelegramAvatarCache.ChatKey(channel.TelegramId, false), channel.SyncedAt,
                    channel.CreatorAccountId, subscribers, token);

            case "group":
                var group = await db.Groups.AsNoTracking().Where(x => x.Id == id)
                    .Select(x => new { x.TelegramId, x.SyncedAt, x.CreatorAccountId }).FirstOrDefaultAsync(token);
                if (group == null)
                    return null;
                var members = db.AccountGroups.Where(m => m.GroupId == id)
                    .OrderByDescending(m => m.SyncedAt).Select(m => m.Account);
                return await ReadChatAsync(TelegramAvatarCache.ChatKey(group.TelegramId, true), group.SyncedAt,
                    group.CreatorAccountId, members, token);

            default:
                return null;
        }
    }

    private async Task<byte[]?> ReadChatAsync(string key, DateTime synced, int? creatorId,
        IQueryable<Account> members, CancellationToken token)
    {
        if (images.TryRead(key, synced, out var cached))
            return cached;

        var sources = await ActiveAccountIdsAsync(members, token);
        if (creatorId.HasValue && !sources.Contains(creatorId.Value))
            sources.AddRange(await ActiveAccountIdsAsync(db.Accounts.Where(a => a.Id == creatorId), token));
        return await images.GetFromSourcesAsync(key, sources, synced,
            (source, ct) => accounts.DownloadAvatarAsync(source, key, null, ct), token);
    }

    private static async Task<List<int>> ActiveAccountIdsAsync(IQueryable<Account> members, CancellationToken token)
    {
        var candidates = members.Where(x => x.IsActive).Select(x => new Account
        {
            Id = x.Id,
            TelegramStatusSummary = x.TelegramStatusSummary,
            TelegramStatusDetails = x.TelegramStatusDetails
        });
        var accounts = await candidates.ToListAsync(token);
        return accounts.Where(a => !DataSyncService.HasUnusableSession(a)).Select(a => a.Id).ToList();
    }

    private async Task<byte[]?> ReadAdminAsync(string kind, int id, long userId, CancellationToken token)
    {
        if (!adminLists.TryGetValue((kind, id), out AdminList? list) || !list!.Users.TryGetValue(userId, out var user))
            return null;

        var key = $"admin:{kind}:{id}:{list.SourceId}:{userId}";
        if (kind == "bot-channel")
        {
            var botToken = await db.BotChannelMembers.Where(m => m.BotChannelId == id && m.BotId == list.SourceId && m.Bot.IsActive)
                .Select(m => m.Bot.Token).FirstOrDefaultAsync(token);
            if (botToken == null)
                return null;
            return await images.GetAsync(key, -list.SourceId, list.LoadedAt,
                ct => bots.DownloadAvatarAsync(botToken, null, userId, ct), token);
        }

        if (user == null || !await db.Accounts.AnyAsync(a => a.Id == list.SourceId && a.IsActive, token))
            return null;
        return await images.GetAsync(key, list.SourceId, list.LoadedAt,
            ct => accounts.DownloadAvatarAsync(list.SourceId, null, user, ct), token);
    }
}
