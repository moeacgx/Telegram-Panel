using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Services;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data.Entities;
using static TelegramPanel.Core.Services.Telegram.BotTelegramService;

namespace TelegramPanel.Web.Services;

internal sealed record BotChannelAdminPermission(
    int Id, long TelegramId, string Title, int? ExecutorId, string? ExecutorName, ChannelGrant Grant)
{
    public BotTaskChannelItem ToTaskChannel() => new()
    {
        TelegramId = TelegramId,
        Title = Title,
        ExecutorAccountId = ExecutorId
    };
}

internal sealed record BotChannelAdminPreview(BotChannelAdminPermission[] Items, bool HasBotTarget)
{
    public string? Validate(AdminRights rights, bool manageChat = false, IReadOnlyDictionary<int, int>? expectedExecutors = null)
    {
        foreach (var item in Items)
        {
            var error = item.Grant.Validate(rights, manageChat);
            if (error != null) return $"{item.Title}：{error}";
            if (expectedExecutors != null && expectedExecutors.GetValueOrDefault(item.Id) != item.ExecutorId)
                return $"{item.Title}：执行账号已变化，请重新获取权限并确认";
        }
        return null;
    }
}

// 预览、创建任务和执行时使用同一套账号筛选与匹配规则。
internal sealed class BotChannelAdminAccounts
{
    private readonly Dictionary<int, Account> _byId;
    private readonly Dictionary<long, Account> _byUserId;

    internal BotChannelAdminAccounts(IEnumerable<Account> accounts)
    {
        _byId = accounts.Where(x => x.IsActive && x.UserId > 0 && x.Category?.ExcludeFromOperations != true)
            .ToDictionary(x => x.Id);
        _byUserId = _byId.Values.DistinctBy(x => x.UserId).ToDictionary(x => x.UserId);
    }

    public (Account? Account, ChannelGrant Grant) Resolve(IReadOnlyList<BotChatAdminInfo> admins, int selectedAccountId)
    {
        static (Account?, ChannelGrant) Failed(string error) => (null, new(AdminRights.None, Error: error));
        if (admins.Count == 0) return Failed("无法读取管理员列表，请确认关联机器人已是频道管理员");
        if (selectedAccountId > 0)
        {
            if (!_byId.TryGetValue(selectedAccountId, out var account)) return Failed("所选执行账号不可用");
            var admin = admins.FirstOrDefault(x => x.UserId == account.UserId);
            if (admin == null) return Failed("所选执行账号不是该频道管理员");
            if (!admin.IsCreator && !admin.CanPromoteMembers) return Failed("所选执行账号缺少“添加管理员”权限");
            return (account, new(admin.ChannelRights));
        }

        // GetChatAdminsAsync 已将创建者排在最前面。
        foreach (var admin in admins)
        {
            if ((admin.IsCreator || admin.CanPromoteMembers) && _byUserId.TryGetValue(admin.UserId, out var account))
                return (account, new(admin.ChannelRights));
        }
        return Failed("没有可用的执行账号具备“添加管理员”权限");
    }
}

internal sealed class BotChannelAdminPermissionService(
    BotManagementService botManagement,
    AccountManagementService accountManagement,
    BotTelegramService telegram,
    AccountTelegramToolsService accountTools,
    ILogger<BotChannelAdminPermissionService> logger)
{
    public async Task<BotChannelAdminPreview> ReadAsync(
        int botId, IReadOnlyList<int> ids, bool byBot, int selectedAccountId,
        IReadOnlyList<string> usernames, CancellationToken cancellationToken)
    {
        var bot = await botManagement.GetBotAsync(botId);
        if (bot == null || !bot.IsActive) throw new ChannelAccessException("关联机器人已停用或不存在，请重新选择");
        var channels = (await botManagement.GetSelectedChatsAsync(botId, ids, cancellationToken))
            .Where(x => x.IsBroadcast).ToDictionary(x => x.Id);
        var accounts = byBot ? null : new BotChannelAdminAccounts(await accountManagement.GetActiveAccountsAsync());
        var botUserId = byBot ? await telegram.GetBotUserIdAsync(bot.Token, cancellationToken) : 0;
        var items = new BotChannelAdminPermission[ids.Count];

        // 数据库查询在上面串行完成。这里仅并发读取 Telegram，结果按请求顺序返回。
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(Enumerable.Range(0, ids.Count), options, async (index, ct) =>
        {
            var id = ids[index];
            if (!channels.TryGetValue(id, out var channel))
            {
                items[index] = new(id, 0, $"频道 #{id}", null, null,
                    new(AdminRights.None, Error: "频道已移除或未绑定该机器人，请刷新列表"));
                return;
            }

            var title = channel.Title ?? channel.TelegramId.ToString();
            try
            {
                if (byBot)
                {
                    var grant = await telegram.GetBotChannelGrantAsync(bot.Token, channel.TelegramId, botUserId, ct);
                    items[index] = new(id, channel.TelegramId, title, null, bot.Name, grant);
                }
                else
                {
                    var admins = await telegram.GetChatAdminsAsync(bot, channel.TelegramId, ct);
                    var (account, grant) = accounts!.Resolve(admins, selectedAccountId);
                    var name = account == null ? null : $"#{account.DisplayNumber} {account.Nickname ?? account.Username ?? account.DisplayPhone}";
                    items[index] = new(id, channel.TelegramId, title, account?.Id, name, grant);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("读取机器人 {BotId} 频道 {ChannelId} 授权范围失败：{ErrorType}", botId, id, ex.GetType().Name);
                var error = ex is OperationCanceledException or TimeoutException
                    ? "读取权限超时，请重试" : "读取权限失败，请检查关联机器人的频道访问权限后重试";
                items[index] = new(id, channel.TelegramId, title, null, null, new(AdminRights.None, Error: error));
            }
        });

        // 用户名在所有频道中指向同一目标。仅当共同权限包含邀请用户时才需要额外解析。
        var hasBotTarget = false;
        if (!byBot && usernames.Count > 0 && items.All(x => x.Grant.Rights.HasFlag(AdminRights.InviteUsers)))
        {
            hasBotTarget = await accountTools.HasBotAdminTargetAsync(items[0].ExecutorId!.Value, usernames, cancellationToken);
            if (hasBotTarget)
            {
                for (var i = 0; i < items.Length; i++)
                {
                    var grant = items[i].Grant;
                    items[i] = items[i] with { Grant = grant with { Rights = grant.Rights & ~AdminRights.InviteUsers } };
                }
            }
        }
        return new(items, hasBotTarget);
    }
}
