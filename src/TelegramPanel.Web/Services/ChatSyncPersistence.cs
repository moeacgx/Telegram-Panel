using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.Models;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Web.Services;

/// <summary>按账号保存完整对话快照。所有网络请求结束后才开启写事务。</summary>
internal static class ChatSyncPersistence
{
    public static async Task SaveAsync(AppDbContext db, int accountId, IReadOnlyList<ChannelInfo> channels,
        IReadOnlyList<GroupInfo> groups, CancellationToken cancellationToken)
    {
        if (channels.Any(c => c.TelegramId <= 0) || groups.Any(g => g.TelegramId <= 0))
            throw new InvalidOperationException("同步结果包含无效的 Telegram ID");

        var now = DateTime.UtcNow;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await MergeChannelsAsync(db, accountId, channels, now, cancellationToken);
        await MergeGroupsAsync(db, accountId, groups, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        // 成员关系移除后再清理无主记录，其他账号仍可见的对象继续保留。
        await db.Channels.Where(c => c.CreatorAccountId == null && !c.AccountChannels.Any()).ExecuteDeleteAsync(cancellationToken);
        await db.Groups.Where(g => g.CreatorAccountId == null && !g.AccountGroups.Any()).ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task MergeChannelsAsync(AppDbContext db, int accountId, IReadOnlyList<ChannelInfo> channels,
        DateTime now, CancellationToken cancellationToken)
    {
        var ids = channels.Select(c => c.TelegramId).ToHashSet();
        var rows = await db.Channels.Where(c => c.CreatorAccountId == accountId || ids.Contains(c.TelegramId))
            .ToListAsync(cancellationToken);
        var byId = rows.Where(c => c.TelegramId > 0).ToDictionary(c => c.TelegramId);
        var links = await db.AccountChannels.Where(m => m.AccountId == accountId)
            .ToDictionaryAsync(m => m.ChannelId, cancellationToken);
        var placeholders = rows.Where(c => c.TelegramId == 0).OrderByDescending(c => c.SyncedAt).ToList();
        foreach (var info in channels)
        {
            if (!byId.TryGetValue(info.TelegramId, out var channel))
            {
                // 旧版可能只记下创建账号和标题，沿用原记录的本地分类与创建时间。
                if (info.IsCreator)
                    channel = placeholders.FirstOrDefault(c => c.TelegramId == 0 && (c.Title == info.Title
                        || (!string.IsNullOrWhiteSpace(info.Username) && c.Username == info.Username)));
                if (channel == null)
                {
                    channel = new Channel();
                    db.Channels.Add(channel);
                }
                channel.TelegramId = info.TelegramId;
            }

            channel.Title = info.Title;
            channel.Username = info.Username;
            channel.IsBroadcast = info.IsBroadcast;
            channel.AccessHash = info.AccessHash;
            if (info.DetailsAvailable) channel.About = info.About;
            if (info.DetailsAvailable || info.MemberCount > 0) channel.MemberCount = info.MemberCount;
            if (info.IsCreator) channel.CreatorAccountId ??= accountId;
            channel.CreatedAt = info.CreatedAt ?? channel.CreatedAt;
            channel.SyncedAt = now;

            if (!links.Remove(channel.Id, out var link))
            {
                link = new AccountChannel { AccountId = accountId, Channel = channel };
                db.AccountChannels.Add(link);
            }
            link.IsCreator = info.IsCreator;
            link.IsAdmin = info.IsAdmin;
            link.SyncedAt = now;
        }

        db.AccountChannels.RemoveRange(links.Values);
        foreach (var stale in rows.Where(c => c.CreatorAccountId == accountId && !ids.Contains(c.TelegramId)))
        {
            stale.CreatorAccountId = null;
            stale.SyncedAt = now;
        }
    }

    private static async Task MergeGroupsAsync(AppDbContext db, int accountId, IReadOnlyList<GroupInfo> groups,
        DateTime now, CancellationToken cancellationToken)
    {
        var ids = groups.Select(g => g.TelegramId).ToHashSet();
        var rows = await db.Groups.Where(g => g.CreatorAccountId == accountId || ids.Contains(g.TelegramId))
            .ToListAsync(cancellationToken);
        var byId = rows.ToDictionary(g => g.TelegramId);
        var links = await db.AccountGroups.Where(m => m.AccountId == accountId)
            .ToDictionaryAsync(m => m.GroupId, cancellationToken);
        foreach (var info in groups)
        {
            if (!byId.TryGetValue(info.TelegramId, out var group))
            {
                group = new Group { TelegramId = info.TelegramId };
                db.Groups.Add(group);
            }

            group.Title = info.Title;
            group.Username = info.Username;
            group.AccessHash = info.AccessHash;
            if (info.DetailsAvailable) group.About = info.About;
            if (info.DetailsAvailable || info.MemberCount > 0) group.MemberCount = info.MemberCount;
            if (info.IsCreator) group.CreatorAccountId ??= accountId;
            group.CreatedAt = info.CreatedAt ?? group.CreatedAt;
            group.SyncedAt = now;

            if (!links.Remove(group.Id, out var link))
            {
                link = new AccountGroup { AccountId = accountId, Group = group };
                db.AccountGroups.Add(link);
            }
            link.IsCreator = info.IsCreator;
            link.IsAdmin = info.IsAdmin;
            link.SyncedAt = now;
        }

        db.AccountGroups.RemoveRange(links.Values);
        foreach (var stale in rows.Where(g => g.CreatorAccountId == accountId && !ids.Contains(g.TelegramId)))
        {
            stale.CreatorAccountId = null;
            stale.SyncedAt = now;
        }
    }
}
