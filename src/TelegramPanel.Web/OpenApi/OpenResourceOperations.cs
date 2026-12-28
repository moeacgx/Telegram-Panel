using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TelegramPanel.Data.Repositories;
using TelegramPanel.Web.Services;

namespace TelegramPanel.Web.OpenApi;

// 开放接口的资源域：账号、分类、频道/群组及其授权账号范围内的管理操作。
// 所有查询都按令牌授权的 AccountIds 收敛；任何响应都不包含手机号、会话、
// 访问哈希、二级密码或登录验证码。
internal static class OpenResourceOperations
{
    private const string Missing = "\u0001";

    public static IEnumerable<OpenOperation> All()
    {
        // ---- 账号与分类 ----
        yield return new("telegram_accounts", "GET", "/accounts", "accounts:read",
            "列出令牌授权范围内的账号",
            [
                new("page", "integer", "页码，从 1 开始，默认 1", false),
                new("page_size", "integer", "每页数量，1 至 200，默认 50", false),
                new("category_id", "integer", "按账号分类 ID 过滤", false),
                new("search", "string", "按昵称、用户名或备注搜索", false),
                new("only_waste", "boolean", "仅显示状态判定为废号的账号", false)
            ], QueryAccountsAsync);

        yield return new("telegram_me", "GET", "/accounts/{account}", "accounts:read",
            "查看授权账号详情",
            [new("account", "integer", "授权账号 ID")], AccountDetailAsync);

        yield return new("telegram_account_categories", "GET", "/account-categories", "accounts:read",
            "列出账号分类及授权范围内的账号数量",
            [], AccountCategoriesAsync);

        // ---- 账号关联的频道与群组 ----
        yield return new("telegram_channels", "GET", "/accounts/{account}/channels", "channels:read",
            "列出授权账号关联的频道",
            [
                new("account", "integer", "授权账号 ID"),
                new("page", "integer", "页码，从 1 开始，默认 1", false),
                new("page_size", "integer", "每页数量，1 至 500，默认 100", false),
                new("search", "string", "按标题、用户名或频道分组搜索", false),
                new("role", "string", "角色过滤：all、creator、admin、member，默认 all", false),
                new("channel_group_id", "integer", "按频道分组 ID 过滤", false)
            ], AccountChannelsAsync);

        yield return new("telegram_groups", "GET", "/accounts/{account}/groups", "groups:read",
            "列出授权账号关联的群组",
            [
                new("account", "integer", "授权账号 ID"),
                new("page", "integer", "页码，从 1 开始，默认 1", false),
                new("page_size", "integer", "每页数量，1 至 500，默认 100", false),
                new("search", "string", "按标题、用户名或群组分类搜索", false),
                new("role", "string", "角色过滤：all、creator、admin、member，默认 all", false),
                new("group_category_id", "integer", "按群组分类 ID 过滤", false)
            ], AccountGroupsAsync);

        yield return new("telegram_channel_groups", "GET", "/channel-groups", "channels:read",
            "列出频道分组",
            [], ChannelGroupsAsync);

        yield return new("telegram_group_categories", "GET", "/group-categories", "groups:read",
            "列出群组分类",
            [], GroupCategoriesAsync);

        // ---- 频道详情与管理员 ----
        yield return new("telegram_channel", "GET", "/channels/{channel}", "channels:read",
            "查看授权账号关联的频道详情",
            [new("channel", "integer", "频道 ID")], ChannelDetailAsync);

        yield return new("telegram_channel_admins", "GET", "/channels/{channel}/admins", "channels:read",
            "查询授权账号可执行的频道管理员列表",
            [new("channel", "integer", "频道 ID"), new("account", "integer", "执行账号 ID")], ChannelAdminsAsync);

        yield return new("telegram_group", "GET", "/groups/{group}", "groups:read",
            "查看授权账号关联的群组详情",
            [new("group", "integer", "群组 ID")], GroupDetailAsync);

        yield return new("telegram_group_admins", "GET", "/groups/{group}/admins", "groups:read",
            "查询授权账号可执行的群组管理员列表",
            [new("group", "integer", "群组 ID"), new("account", "integer", "执行账号 ID")], GroupAdminsAsync);

        // ---- 账号资料、分类、同步与状态 ----
        yield return new("telegram_account_refresh_status", "POST", "/accounts/{account}/refresh-status", "accounts:refresh",
            "刷新授权账号的 Telegram 状态",
            [new("account", "integer", "授权账号 ID")], RefreshStatusAsync);

        yield return new("telegram_account_sync", "POST", "/accounts/{account}/sync", "accounts:sync",
            "同步授权账号可见的频道和群组",
            [new("account", "integer", "授权账号 ID")], SyncAccountAsync);

        yield return new("telegram_join", "POST", "/accounts/{account}/join", "accounts:join",
            "通过用户名或邀请链接加入群组或订阅频道",
            [new("account", "integer", "授权账号 ID"), new("target", "string", "@用户名或 t.me 邀请链接"),
             new("confirm_risk", "boolean", "确认在登录时长不足 24 小时的账号上继续操作", false)], JoinAsync);

        yield return new("telegram_account_update_profile", "POST", "/accounts/{account}/profile", "accounts:profile",
            "修改授权账号的 Telegram 昵称、简介或用户名",
            [
                new("account", "integer", "授权账号 ID"),
                new("nickname", "string", "新昵称，不能为空", false),
                new("bio", "string", "新简介，传空字符串可清空", false),
                new("username", "string", "新用户名，传空字符串可清空", false),
                new("confirm_risk", "boolean", "确认在登录时长不足 24 小时的账号上继续操作", false)
            ], UpdateProfileAsync);

        yield return new("telegram_account_set_category", "POST", "/accounts/{account}/category", "accounts:category",
            "设置授权账号的本地分类",
            [
                new("account", "integer", "授权账号 ID"),
                new("category_id", "integer", "目标分类 ID，传 0 清除分类")
            ], SetCategoryAsync);

        yield return new("telegram_account_set_active", "POST", "/accounts/{account}/active", "accounts:active",
            "启用或停用授权账号",
            [
                new("account", "integer", "授权账号 ID"),
                new("is_active", "boolean", "true 启用，false 停用")
            ], SetActiveAsync);

        yield return new("telegram_account_set_remark", "POST", "/accounts/{account}/remark", "accounts:remark",
            "设置授权账号的本地备注",
            [
                new("account", "integer", "授权账号 ID"),
                new("remark", "string", "备注内容，省略或传空字符串表示清空", false)
            ], SetRemarkAsync);

        // ---- 频道管理 ----
        OpenField[] message = [new("account", "integer", "执行账号 ID"), new("text", "string", "消息文本，最多 4096 个字符"),
            new("confirm_risk", "boolean", "确认在登录时长不足 24 小时的账号上继续操作", false)];
        yield return new("telegram_channel_post", "POST", "/channels/{channel}/messages", "channels:post",
            "以指定管理员账号发布频道文本", [new("channel", "integer", "频道 ID"), .. message], PostChannelAsync);
        yield return new("telegram_group_send", "POST", "/groups/{group}/messages", "groups:send",
            "以指定成员账号发送群组文本", [new("group", "integer", "群组 ID"), .. message], SendGroupAsync);

        yield return new("telegram_channel_update", "POST", "/channels/{channel}", "channels:update",
            "修改频道标题、简介或公开状态",
            [
                new("channel", "integer", "频道 ID"),
                new("is_public", "boolean", "是否公开，省略时保持原值", false),
                new("title", "string", "新标题，省略时保持原值", false),
                new("about", "string", "新简介，省略时保持原值", false),
                new("username", "string", "公开用户名，is_public=true 时必填", false),
                new("account", "integer", "执行账号 ID"),
                new("confirm_risk", "boolean", "确认在登录时长不足 24 小时的账号上继续操作", false)
            ], UpdateChannelAsync);

        yield return new("telegram_channel_leave", "POST", "/channels/{channel}/leave", "channels:leave",
            "使用授权账号退出频道",
            [
                new("channel", "integer", "频道 ID"),
                new("account", "integer", "执行账号 ID"),
                new("confirm_risk", "boolean", "确认在登录时长不足 24 小时的账号上继续操作", false)
            ], LeaveChannelAsync);

        yield return new("telegram_channel_disband", "POST", "/channels/{channel}/disband", "channels:disband",
            "使用授权创建者账号解散频道",
            [
                new("channel", "integer", "频道 ID"),
                new("account", "integer", "执行账号 ID"),
                new("confirm_risk", "boolean", "确认在登录时长不足 24 小时的账号上继续操作", false)
            ], DisbandChannelAsync);

        yield return new("telegram_channel_export_link", "POST", "/channels/{channel}/export-link", "channels:export_link",
            "导出频道加入链接",
            [
                new("channel", "integer", "频道 ID"),
                new("account", "integer", "执行账号 ID")
            ], ExportChannelLinkAsync);

        yield return new("telegram_channel_set_admin", "POST", "/channels/{channel}/admins", "channels:set_admin",
            "设置频道管理员",
            [
                new("channel", "integer", "频道 ID"),
                new("username", "string", "目标用户名"),
                new("rights", "integer", "默认 127，Bot 默认 95。频道不支持管理话题", false),
                new("admin_title", "string", "管理员头衔，默认 Admin", false),
                new("account", "integer", "执行账号 ID"),
                new("confirm_risk", "boolean", "确认在登录时长不足 24 小时的账号上继续操作", false)
            ], SetChannelAdminAsync);

        yield return new("telegram_channel_kick_user", "POST", "/channels/{channel}/kick", "channels:kick",
            "从频道踢出用户",
            [
                new("channel", "integer", "频道 ID"),
                new("user", "string", "目标用户名或数字用户 ID"),
                new("permanent_ban", "boolean", "是否永久封禁，默认 false", false),
                new("account", "integer", "执行账号 ID"),
                new("confirm_risk", "boolean", "确认在登录时长不足 24 小时的账号上继续操作", false)
            ], KickChannelUserAsync);

        // ---- 群组管理 ----
        yield return new("telegram_group_update", "POST", "/groups/{group}", "groups:update",
            "修改群组标题、简介或公开状态",
            [
                new("group", "integer", "群组 ID"),
                new("is_public", "boolean", "是否公开，省略时保持原值", false),
                new("title", "string", "新标题，省略时保持原值", false),
                new("about", "string", "新简介，省略时保持原值", false),
                new("username", "string", "公开用户名，is_public=true 时必填", false),
                new("account", "integer", "执行账号 ID"),
                new("confirm_risk", "boolean", "确认在登录时长不足 24 小时的账号上继续操作", false)
            ], UpdateGroupAsync);

        yield return new("telegram_group_leave", "POST", "/groups/{group}/leave", "groups:leave",
            "使用授权账号退出群组",
            [
                new("group", "integer", "群组 ID"),
                new("account", "integer", "执行账号 ID"),
                new("confirm_risk", "boolean", "确认在登录时长不足 24 小时的账号上继续操作", false)
            ], LeaveGroupAsync);

        yield return new("telegram_group_disband", "POST", "/groups/{group}/disband", "groups:disband",
            "使用授权创建者账号解散群组",
            [
                new("group", "integer", "群组 ID"),
                new("account", "integer", "执行账号 ID"),
                new("confirm_risk", "boolean", "确认在登录时长不足 24 小时的账号上继续操作", false)
            ], DisbandGroupAsync);

        yield return new("telegram_group_export_link", "POST", "/groups/{group}/export-link", "groups:export_link",
            "导出群组加入链接",
            [
                new("group", "integer", "群组 ID"),
                new("account", "integer", "执行账号 ID")
            ], ExportGroupLinkAsync);

        yield return new("telegram_group_set_admin", "POST", "/groups/{group}/admins", "groups:set_admin",
            "设置群组管理员",
            [
                new("group", "integer", "群组 ID"),
                new("username", "string", "目标用户名"),
                new("rights", "integer", "超级群默认 121，禁止频道权限位 2、4，普通群请省略", false),
                new("admin_title", "string", "超级群默认 Admin，普通群请省略", false),
                new("account", "integer", "执行账号 ID"),
                new("confirm_risk", "boolean", "确认在登录时长不足 24 小时的账号上继续操作", false)
            ], SetGroupAdminAsync);

        yield return new("telegram_group_kick_user", "POST", "/groups/{group}/kick", "groups:kick",
            "从群组踢出用户",
            [
                new("group", "integer", "群组 ID"),
                new("user", "string", "目标用户名或数字用户 ID"),
                new("permanent_ban", "boolean", "仅超级群可永久封禁，默认 false", false),
                new("account", "integer", "执行账号 ID"),
                new("confirm_risk", "boolean", "确认在登录时长不足 24 小时的账号上继续操作", false)
            ], KickGroupUserAsync);
    }

    // ---------------- 账号与分类查询 ----------------

    private static async Task<object> QueryAccountsAsync(OpenCall call)
    {
        var (page, pageSize) = ReadPaging(call, 50, 200);
        var categoryId = call.Number("category_id", 0);
        if (categoryId < 0) throw OpenCall.Invalid("category_id 不能为负数");
        var search = call.Text("search").Trim();
        if (search.Length > 100) throw OpenCall.Invalid("search 最多 100 个字符");
        var onlyWaste = call.Flag("only_waste");
        var allowed = call.AccountIds;
        var db = call.Get<AppDbContext>();

        var query = db.Accounts.AsNoTracking().Include(a => a.Category)
            .Where(a => allowed.Contains(a.Id));
        if (categoryId > 0)
            query = query.Where(a => a.CategoryId == categoryId);
        if (search.Length > 0)
        {
            var pattern = "%" + EscapeLike(search) + "%";
            query = query.Where(a =>
                (a.Nickname != null && EF.Functions.Like(a.Nickname, pattern, "\\"))
                || (a.Username != null && EF.Functions.Like(a.Username, pattern, "\\"))
                || (a.Remark != null && EF.Functions.Like(a.Remark, pattern, "\\")));
        }
        if (onlyWaste) query = AccountRepository.FilterWaste(query);

        var total = await query.CountAsync(call.CancellationToken);
        var items = await query.OrderBy(a => a.DisplayNumber).ThenBy(a => a.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(call.CancellationToken);
        var counts = await GetAccountCountsAsync(db, items.Select(a => a.Id).ToArray(), call.CancellationToken);
        return new
        {
            total,
            page,
            page_size = pageSize,
            accounts = items.Select(a => DescribeAccount(a,
                counts.GetValueOrDefault(a.Id).Channels, counts.GetValueOrDefault(a.Id).Groups)).ToArray()
        };
    }

    private static async Task<object> AccountDetailAsync(OpenCall call)
    {
        var account = await GetAccountAsync(call);
        var counts = await GetAccountCountsAsync(call.Get<AppDbContext>(), [account.Id], call.CancellationToken);
        var count = counts.GetValueOrDefault(account.Id);
        return DescribeAccount(account, count.Channels, count.Groups);
    }

    private static async Task<object> AccountCategoriesAsync(OpenCall call)
    {
        var allowed = call.AccountIds;
        var db = call.Get<AppDbContext>();
        var includeEmpty = call.Can("account_categories:write") || call.Can("account_categories:delete") || call.Can("accounts:batch_category");
        var categories = await db.AccountCategories.AsNoTracking()
            .Where(c => (includeEmpty && !c.Accounts.Any()) || c.Accounts.Any(a => allowed.Contains(a.Id)))
            .OrderBy(c => c.Name)
            .Select(c => new
            {
                c.Id,
                c.Name,
                c.Color,
                c.Description,
                c.ExcludeFromOperations,
                AccountCount = c.Accounts.Count(a => allowed.Contains(a.Id)),
                c.CreatedAt
            })
            .ToListAsync(call.CancellationToken);
        return new
        {
            account_categories = categories.Select(c => new
            {
                id = c.Id,
                name = c.Name,
                color = c.Color,
                description = c.Description,
                exclude_from_operations = c.ExcludeFromOperations,
                account_count = c.AccountCount,
                created_at = c.CreatedAt
            }).ToArray()
        };
    }

    private static async Task<object> ChannelGroupsAsync(OpenCall call)
    {
        var includeEmpty = call.Can("channel_groups:write") || call.Can("channel_groups:delete") || call.Can("channels:group");
        var channels = OpenCategoryOperations.Channels(call);
        var groups = await call.Get<AppDbContext>().ChannelGroups.AsNoTracking()
            .Where(g => (includeEmpty && !g.Channels.Any()) || channels.Any(c => c.GroupId == g.Id))
            .ToListAsync(call.CancellationToken);
        return new
        {
            channel_groups = groups
                .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => new { id = g.Id, name = g.Name, description = g.Description, created_at = g.CreatedAt })
                .ToArray()
        };
    }

    private static async Task<object> GroupCategoriesAsync(OpenCall call)
    {
        var includeEmpty = call.Can("group_categories:write") || call.Can("group_categories:delete") || call.Can("groups:category");
        var groups = OpenCategoryOperations.Groups(call);
        var categories = await call.Get<AppDbContext>().GroupCategories.AsNoTracking()
            .Where(c => (includeEmpty && !c.Groups.Any()) || groups.Any(g => g.CategoryId == c.Id))
            .ToListAsync(call.CancellationToken);
        return new
        {
            group_categories = categories
                .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => new { id = c.Id, name = c.Name, description = c.Description, created_at = c.CreatedAt })
                .ToArray()
        };
    }

    private static async Task<object> AccountChannelsAsync(OpenCall call)
    {
        var account = await GetAccountAsync(call);
        var (page, pageSize) = ReadPaging(call, 100, 500);
        var role = ReadRole(call);
        var search = call.Text("search").Trim();
        if (search.Length > 100) throw OpenCall.Invalid("search 最多 100 个字符");
        var groupId = call.Number("channel_group_id", 0);

        var memberships = (await call.Get<ChannelManagementService>()
                .GetAccountChannelMembershipsAsync(account.Id, call.CancellationToken))
            .Where(m => m.Channel != null && m.Channel.IsBroadcast)
            .Where(m => MatchesRole(role, m.IsCreator, m.IsAdmin))
            .Where(m => groupId <= 0 || m.Channel.GroupId == groupId)
            .Where(m => search.Length == 0 || Matches(m.Channel.Title, search)
                || Matches(m.Channel.Username, search) || Matches(m.Channel.Group?.Name, search))
            .OrderByDescending(m => m.IsCreator)
            .ThenByDescending(m => m.IsAdmin)
            .ThenByDescending(m => m.SyncedAt)
            .ToList();

        var total = memberships.Count;
        var items = memberships.Skip((page - 1) * pageSize).Take(pageSize);
        return new
        {
            total,
            page,
            page_size = pageSize,
            channels = items.Select(m => new
            {
                id = m.Channel.Id,
                telegram_id = m.Channel.TelegramId,
                title = m.Channel.Title,
                username = m.Channel.Username,
                is_creator = m.IsCreator,
                is_admin = m.IsAdmin,
                channel_group_id = m.Channel.GroupId,
                channel_group = m.Channel.Group?.Name,
                member_count = m.Channel.MemberCount,
                synced_at = m.SyncedAt
            }).ToArray()
        };
    }

    private static async Task<object> AccountGroupsAsync(OpenCall call)
    {
        var account = await GetAccountAsync(call);
        var (page, pageSize) = ReadPaging(call, 100, 500);
        var role = ReadRole(call);
        var search = call.Text("search").Trim();
        if (search.Length > 100) throw OpenCall.Invalid("search 最多 100 个字符");
        var categoryId = call.Number("group_category_id", 0);

        var memberships = (await call.Get<GroupManagementService>()
                .GetAccountGroupMembershipsAsync(account.Id, call.CancellationToken))
            .Where(m => m.Group != null)
            .Where(m => MatchesRole(role, m.IsCreator, m.IsAdmin))
            .Where(m => categoryId <= 0 || m.Group.CategoryId == categoryId)
            .Where(m => search.Length == 0 || Matches(m.Group.Title, search)
                || Matches(m.Group.Username, search) || Matches(m.Group.Category?.Name, search))
            .OrderByDescending(m => m.IsCreator)
            .ThenByDescending(m => m.IsAdmin)
            .ThenByDescending(m => m.SyncedAt)
            .ToList();

        var total = memberships.Count;
        var items = memberships.Skip((page - 1) * pageSize).Take(pageSize);
        return new
        {
            total,
            page,
            page_size = pageSize,
            groups = items.Select(m => new
            {
                id = m.Group.Id,
                telegram_id = m.Group.TelegramId,
                title = m.Group.Title,
                username = m.Group.Username,
                is_creator = m.IsCreator,
                is_admin = m.IsAdmin,
                group_category_id = m.Group.CategoryId,
                group_category = m.Group.Category?.Name,
                member_count = m.Group.MemberCount,
                synced_at = m.SyncedAt
            }).ToArray()
        };
    }

    // ---------------- 频道与群组详情 / 管理员 ----------------

    private static async Task<object> ChannelDetailAsync(OpenCall call)
    {
        var channel = await LoadChannelAsync(call);
        var memberships = await call.Get<ChannelManagementService>()
            .GetChannelAccountMembershipsAsync(channel.Id, call.CancellationToken);
        var allowed = call.AccountIds.ToHashSet();
        var visible = memberships.Where(m => allowed.Contains(m.AccountId)).ToList();
        var creatorAllowed = channel.CreatorAccountId.HasValue && allowed.Contains(channel.CreatorAccountId.Value);
        if (visible.Count == 0 && !creatorAllowed)
            throw new OpenApiException(404, "channel_not_found", "频道不存在");
        return new
        {
            id = channel.Id,
            telegram_id = channel.TelegramId,
            title = channel.Title,
            username = channel.Username,
            is_broadcast = channel.IsBroadcast,
            member_count = channel.MemberCount,
            about = channel.About,
            creator_account_id = creatorAllowed ? channel.CreatorAccountId : null,
            channel_group_id = channel.GroupId,
            channel_group = channel.Group?.Name,
            created_at = channel.CreatedAt,
            system_created_at = channel.SystemCreatedAtUtc,
            synced_at = channel.SyncedAt,
            memberships = visible.Select(m => new
            {
                account_id = m.AccountId,
                display_number = m.Account?.DisplayNumber,
                name = m.Account == null ? null : AccountName(m.Account),
                is_creator = m.IsCreator,
                is_admin = m.IsAdmin,
                synced_at = m.SyncedAt
            }).ToArray()
        };
    }

    private static async Task<object> ChannelAdminsAsync(OpenCall call)
    {
        var channel = await LoadChannelAsync(call);
        var executor = await ResolveExecutorAsync(call, channel, checkRisk: false);
        var admins = await call.Get<IChannelService>().GetAdminsAsync(executor.Id, channel.TelegramId);
        return new
        {
            channel_id = channel.Id,
            admins = admins.Select(DescribeAdmin).ToArray()
        };
    }

    private static async Task<object> GroupDetailAsync(OpenCall call)
    {
        var group = await LoadGroupAsync(call);
        var memberships = await call.Get<GroupManagementService>()
            .GetGroupAccountMembershipsAsync(group.Id, call.CancellationToken);
        var allowed = call.AccountIds.ToHashSet();
        var visible = memberships.Where(m => allowed.Contains(m.AccountId)).ToList();
        var creatorAllowed = group.CreatorAccountId.HasValue && allowed.Contains(group.CreatorAccountId.Value);
        if (visible.Count == 0 && !creatorAllowed)
            throw new OpenApiException(404, "group_not_found", "群组不存在");
        return new
        {
            id = group.Id,
            telegram_id = group.TelegramId,
            title = group.Title,
            username = group.Username,
            member_count = group.MemberCount,
            about = group.About,
            creator_account_id = creatorAllowed ? group.CreatorAccountId : null,
            group_category_id = group.CategoryId,
            group_category = group.Category?.Name,
            created_at = group.CreatedAt,
            system_created_at = group.SystemCreatedAtUtc,
            synced_at = group.SyncedAt,
            memberships = visible.Select(m => new
            {
                account_id = m.AccountId,
                display_number = m.Account?.DisplayNumber,
                name = m.Account == null ? null : AccountName(m.Account),
                is_creator = m.IsCreator,
                is_admin = m.IsAdmin,
                synced_at = m.SyncedAt
            }).ToArray()
        };
    }

    private static async Task<object> GroupAdminsAsync(OpenCall call)
    {
        var group = await LoadGroupAsync(call);
        var executor = await ResolveExecutorAsync(call, group, checkRisk: false);
        var admins = await call.Get<IGroupService>().GetAdminsAsync(executor.Id, group.TelegramId);
        return new
        {
            group_id = group.Id,
            admins = admins.Select(DescribeAdmin).ToArray()
        };
    }

    // ---------------- 账号操作 ----------------

    private static async Task<object> RefreshStatusAsync(OpenCall call)
    {
        var account = await GetAccountAsync(call);
        EnsureOperable(call, account, checkRisk: false, confirmRisk: false);
        var status = await call.Get<AccountTelegramToolsService>()
            .RefreshAccountStatusAsync(account.Id, probeCreateChannel: false, cancellationToken: call.CancellationToken);
        return new
        {
            account_id = account.Id,
            ok = status.Ok,
            summary = status.Summary,
            checked_at = status.CheckedAtUtc
        };
    }

    private static async Task<object> SyncAccountAsync(OpenCall call)
    {
        var account = await GetAccountAsync(call);
        EnsureOperable(call, account, checkRisk: false, confirmRisk: false);
        var summary = await call.Get<DataSyncService>().SyncAccountAsync(account.Id, call.CancellationToken);
        return new
        {
            account_id = account.Id,
            total_accounts = summary.TotalAccounts,
            processed_accounts = summary.ProcessedAccounts,
            succeeded_accounts = summary.SucceededAccounts,
            failed_accounts = summary.FailedAccountsCount,
            channels_synced = summary.TotalChannelsSynced,
            groups_synced = summary.TotalGroupsSynced,
            skipped_accounts = summary.SkippedAccounts.Count()
        };
    }

    private static async Task<object> JoinAsync(OpenCall call)
    {
        var target = call.Text("target").Trim();
        if (!IsUsername(target.TrimStart('@')) && !target.StartsWith("https://t.me/", StringComparison.OrdinalIgnoreCase)
            && !target.StartsWith("t.me/", StringComparison.OrdinalIgnoreCase))
            throw OpenCall.Invalid("target 应为用户名或 t.me 邀请链接");
        var account = await GetAccountAsync(call);
        EnsureOperable(call, account, checkRisk: true, confirmRisk: call.Flag("confirm_risk"));
        var joined = await call.Get<AccountTelegramToolsService>()
            .JoinChatOrChannelAsync(account.Id, target, call.CancellationToken);
        if (!joined.Success) throw new OpenApiException(409, "telegram_rejected", "请检查目标链接和账号的加入状态");
        return new { account = account.Id, title = joined.JoinedTitle };
    }

    private static async Task<object> UpdateProfileAsync(OpenCall call)
    {
        var account = await GetAccountAsync(call);
        EnsureOperable(call, account, checkRisk: true, confirmRisk: call.Flag("confirm_risk"));

        var nicknameRaw = call.Text("nickname", Missing);
        var bioRaw = call.Text("bio", Missing);
        var usernameRaw = call.Text("username", Missing);
        if (nicknameRaw == Missing && bioRaw == Missing && usernameRaw == Missing)
            throw OpenCall.Invalid("请至少指定 nickname、bio、username 之一");

        string? nickname = null;
        if (nicknameRaw != Missing)
        {
            nickname = nicknameRaw.Trim();
            if (nickname.Length == 0) throw OpenCall.Invalid("nickname 不能为空");
            if (nickname.Length > 128) throw OpenCall.Invalid("nickname 最多 128 个字符");
        }

        var bio = bioRaw == Missing ? null : bioRaw.Trim();
        if (bio is { Length: > 255 }) throw OpenCall.Invalid("bio 最多 255 个字符");

        string? username = null;
        if (usernameRaw != Missing)
        {
            username = usernameRaw.Trim().TrimStart('@');
            if (username.Length > 32) throw OpenCall.Invalid("username 最多 32 个字符");
        }

        var tools = call.Get<AccountTelegramToolsService>();
        if (nicknameRaw != Missing || bioRaw != Missing)
        {
            var (success, _) = await tools.UpdateUserProfileAsync(account.Id, nickname, bio, call.CancellationToken);
            if (!success) throw new OpenApiException(400, "telegram_rejected", "资料保存失败");
            if (nicknameRaw != Missing)
            {
                account.Nickname = nickname;
                await UpdateAccountAsync(call, update => update.SetProperty(a => a.Nickname, nickname));
            }
        }

        if (usernameRaw != Missing)
        {
            var (success, _, normalized) = await tools.UpdateUsernameAsync(account.Id, username, call.CancellationToken);
            if (!success) throw new OpenApiException(400, "telegram_rejected", "用户名保存失败");
            account.Username = normalized;
            await UpdateAccountAsync(call, update => update.SetProperty(a => a.Username, normalized));
        }
        return new
        {
            ok = true,
            account_id = account.Id,
            nickname = account.Nickname,
            username = account.Username
        };
    }

    private static async Task<object> SetCategoryAsync(OpenCall call)
    {
        var account = await GetAccountAsync(call);
        if (account.Category?.ExcludeFromOperations == true)
            throw new OpenApiException(409, "account_unavailable", "请在面板调整已排除操作的账号分类");
        var categoryId = call.Number("category_id");
        if (categoryId < 0) throw OpenCall.Invalid("category_id 必须大于等于 0");
        AccountCategory? category = null;
        if (categoryId > 0)
        {
            category = await call.Get<AccountCategoryManagementService>().GetCategoryAsync(categoryId)
                ?? throw new OpenApiException(404, "category_not_found", "分类不存在");
        }
        var targetId = category?.Id;
        await UpdateAccountAsync(call, update => update.SetProperty(a => a.CategoryId, targetId), checkCategory: true);
        return new
        {
            ok = true,
            account_id = account.Id,
            category_id = category?.Id,
            category_name = category?.Name
        };
    }

    private static async Task<object> SetActiveAsync(OpenCall call)
    {
        var isActive = call.Flag("is_active");
        await UpdateAccountAsync(call, update => update.SetProperty(a => a.IsActive, isActive));
        return new { ok = true, account_id = call.AccountId, is_active = isActive };
    }

    private static async Task<object> SetRemarkAsync(OpenCall call)
    {
        var raw = call.Text("remark");
        var remark = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        if (remark is { Length: > 500 }) throw OpenCall.Invalid("remark 最多 500 个字符");
        await UpdateAccountAsync(call, update => update.SetProperty(a => a.Remark, remark));
        return new { ok = true, account_id = call.AccountId, remark };
    }

    // ---------------- 频道管理 ----------------

    private static async Task<object> PostChannelAsync(OpenCall call)
    {
        var channel = await LoadChannelAsync(call);
        await ResolveExecutorAsync(call, channel);
        return await SendTextAsync(call, channel.TelegramId, basicGroup: false);
    }

    private static async Task<object> SendGroupAsync(OpenCall call)
    {
        var group = await LoadGroupAsync(call);
        await ResolveExecutorAsync(call, group, requireAdmin: false);
        return await SendTextAsync(call, group.TelegramId, basicGroup: !group.AccessHash.HasValue);
    }

    private static async Task<object> SendTextAsync(OpenCall call, long telegramId, bool basicGroup)
    {
        var text = call.Text("text");
        if (text.Length > 4096) throw OpenCall.Invalid("text 最多 4096 个字符");
        var tools = call.Get<AccountTelegramToolsService>();
        // 通过执行账号自己的会话解析访问哈希，区分普通群组和频道类型的同号目标。
        var targetId = (basicGroup ? "-" : "-100") + telegramId.ToString(CultureInfo.InvariantCulture);
        var resolved = await tools.ResolveChatTargetAsync(call.AccountId, targetId, call.CancellationToken);
        if (resolved.Target == null || (basicGroup
                ? resolved.Target.Peer is not TL.InputPeerChat chat || chat.chat_id != telegramId
                : resolved.Target.Peer is not TL.InputPeerChannel channel || channel.channel_id != telegramId))
            throw new OpenApiException(409, "chat_unavailable", "当前账号无法访问目标，请同步账号后重试");
        var sent = await tools.SendMessageToResolvedChatAsync(call.AccountId, resolved.Target, text,
            cancellationToken: call.CancellationToken);
        if (!sent.Success) throw new OpenApiException(502, "telegram_error", "发送失败，请核对账号权限和实际发送结果");
        return new { account = call.AccountId, telegram_id = telegramId, message_id = sent.MessageId };
    }

    private static async Task<object> UpdateChannelAsync(OpenCall call)
    {
        var channel = await LoadChannelAsync(call);
        var executor = await ResolveExecutorAsync(call, channel);

        var patch = ReadProfileUpdate(call);
        var service = call.Get<IChannelService>();
        var db = call.Get<AppDbContext>();
        if (patch.Title != null)
        {
            if (!await service.UpdateChannelInfoAsync(executor.Id, channel.TelegramId, patch.Title, null))
                throw new OpenApiException(409, "telegram_rejected", "频道标题修改失败");
            channel.Title = patch.Title;
            await db.SaveChangesAsync();
        }
        if (patch.About != null)
        {
            if (!await service.UpdateChannelInfoAsync(executor.Id, channel.TelegramId, null, patch.About))
                throw new OpenApiException(409, "telegram_rejected", "频道简介修改失败");
            channel.About = patch.About;
            await db.SaveChangesAsync();
        }
        if (patch.IsPublic is bool isPublic)
        {
            if (!await service.SetChannelVisibilityAsync(executor.Id, channel.TelegramId, isPublic, patch.Username))
                throw new OpenApiException(409, "visibility_failed", "频道公开状态修改失败");
            channel.Username = patch.Username;
            await db.SaveChangesAsync();
        }
        await db.Entry(channel).ReloadAsync();
        return new
        {
            ok = true,
            channel_id = channel.Id,
            title = channel.Title,
            username = channel.Username,
            is_public = !string.IsNullOrWhiteSpace(channel.Username),
            about = channel.About
        };
    }

    private static async Task<object> LeaveChannelAsync(OpenCall call)
    {
        var channel = await LoadChannelAsync(call);
        var executor = await ResolveExecutorAsync(call, channel, requireAdmin: false);
        if (!await call.Get<IChannelService>().LeaveChannelAsync(executor.Id, channel.TelegramId))
            throw new OpenApiException(409, "telegram_rejected", "退出频道失败");
        await call.Get<ChannelManagementService>().RemoveAccountChannelAsync(channel.Id, executor.Id);
        return new { ok = true, channel_id = channel.Id, account_id = executor.Id };
    }

    private static async Task<object> DisbandChannelAsync(OpenCall call)
    {
        var channel = await LoadChannelAsync(call);
        var executor = await ResolveExecutorAsync(call, channel, requireCreator: true);
        if (!await call.Get<IChannelService>().DisbandChannelAsync(executor.Id, channel.TelegramId))
            throw new OpenApiException(409, "telegram_rejected", "解散频道失败");
        await call.Get<ChannelManagementService>().DeleteChannelAsync(channel.Id);
        return new { ok = true, channel_id = channel.Id, account_id = executor.Id };
    }

    private static async Task<object> ExportChannelLinkAsync(OpenCall call)
    {
        var channel = await LoadChannelAsync(call);
        var executor = await ResolveExecutorAsync(call, channel, checkRisk: false);
        var link = await call.Get<IChannelService>().ExportJoinLinkAsync(executor.Id, channel.TelegramId);
        return new { channel_id = channel.Id, link };
    }

    private static async Task<object> SetChannelAdminAsync(OpenCall call)
    {
        var channel = await LoadChannelAsync(call);
        var executor = await ResolveExecutorAsync(call, channel);
        var (username, rights, title) = ReadAdminInput(call);
        var grant = await call.Get<IChannelService>()
            .SetAdminAndVerifyAsync(executor.Id, channel.TelegramId, username, rights, title);
        return new { ok = true, channel_id = channel.Id, username, rights = (int?)grant.Rights, admin_title = grant.Title };
    }

    private static async Task<object> KickChannelUserAsync(OpenCall call)
    {
        var channel = await LoadChannelAsync(call);
        var executor = await ResolveExecutorAsync(call, channel);
        var (userId, username) = ParseUserTarget(call.Text("user"));
        if (userId == null && username == null)
            throw OpenCall.Invalid("user 应为有效的用户名或数字用户 ID");
        var permanentBan = call.Flag("permanent_ban");
        var service = call.Get<IChannelService>();
        var ok = userId.HasValue
            ? await service.KickUserByUserIdAsync(executor.Id, channel.TelegramId, userId.Value, permanentBan)
            : await service.KickUserAsync(executor.Id, channel.TelegramId, username!, permanentBan);
        if (!ok) throw new OpenApiException(400, "telegram_rejected", "踢出用户失败");
        return new { ok = true, channel_id = channel.Id, user_id = userId, username };
    }

    // ---------------- 群组管理 ----------------

    private static async Task<object> UpdateGroupAsync(OpenCall call)
    {
        var group = await LoadGroupAsync(call);
        var executor = await ResolveExecutorAsync(call, group);

        var patch = ReadProfileUpdate(call);
        var service = call.Get<IGroupService>();
        var db = call.Get<AppDbContext>();
        if (patch.Title != null)
        {
            if (!await service.UpdateGroupInfoAsync(executor.Id, group.TelegramId, patch.Title, null))
                throw new OpenApiException(409, "telegram_rejected", "群组标题修改失败");
            group.Title = patch.Title;
            await db.SaveChangesAsync();
        }
        if (patch.About != null)
        {
            if (!await service.UpdateGroupInfoAsync(executor.Id, group.TelegramId, null, patch.About))
                throw new OpenApiException(409, "telegram_rejected", "群组简介修改失败");
            group.About = patch.About;
            await db.SaveChangesAsync();
        }
        if (patch.IsPublic is bool isPublic)
        {
            if (!await service.SetGroupVisibilityAsync(executor.Id, group.TelegramId, isPublic, patch.Username))
                throw new OpenApiException(409, "visibility_failed", "群组公开状态修改失败");
            group.Username = patch.Username;
            await db.SaveChangesAsync();
        }
        await db.Entry(group).ReloadAsync();
        return new
        {
            ok = true,
            group_id = group.Id,
            title = group.Title,
            username = group.Username,
            is_public = !string.IsNullOrWhiteSpace(group.Username),
            about = group.About
        };
    }

    private static async Task<object> LeaveGroupAsync(OpenCall call)
    {
        var group = await LoadGroupAsync(call);
        var executor = await ResolveExecutorAsync(call, group, requireAdmin: false);
        if (!await call.Get<IGroupService>().LeaveGroupAsync(executor.Id, group.TelegramId))
            throw new OpenApiException(409, "telegram_rejected", "退出群组失败");
        await call.Get<GroupManagementService>().RemoveAccountGroupAsync(group.Id, executor.Id);
        return new { ok = true, group_id = group.Id, account_id = executor.Id };
    }

    private static async Task<object> DisbandGroupAsync(OpenCall call)
    {
        var group = await LoadGroupAsync(call);
        var executor = await ResolveExecutorAsync(call, group, requireCreator: true);
        if (!await call.Get<IGroupService>().DisbandGroupAsync(executor.Id, group.TelegramId))
            throw new OpenApiException(409, "telegram_rejected", "解散群组失败");
        await call.Get<GroupManagementService>().DeleteGroupAsync(group.Id);
        return new { ok = true, group_id = group.Id, account_id = executor.Id };
    }

    private static async Task<object> ExportGroupLinkAsync(OpenCall call)
    {
        var group = await LoadGroupAsync(call);
        var executor = await ResolveExecutorAsync(call, group, checkRisk: false);
        var link = await call.Get<IGroupService>().ExportJoinLinkAsync(executor.Id, group.TelegramId);
        return new { group_id = group.Id, link };
    }

    private static async Task<object> SetGroupAdminAsync(OpenCall call)
    {
        var group = await LoadGroupAsync(call);
        var executor = await ResolveExecutorAsync(call, group);
        var (username, rights, title) = ReadAdminInput(call);
        var grant = await call.Get<IGroupService>()
            .SetAdminAndVerifyAsync(executor.Id, group.TelegramId, username, rights, title);
        return new { ok = true, group_id = group.Id, username, rights = (int?)grant.Rights, admin_title = grant.Title };
    }

    private static async Task<object> KickGroupUserAsync(OpenCall call)
    {
        var group = await LoadGroupAsync(call);
        var executor = await ResolveExecutorAsync(call, group);
        var (userId, username) = ParseUserTarget(call.Text("user"));
        if (userId == null && username == null)
            throw OpenCall.Invalid("user 应为有效的用户名或数字用户 ID");
        var permanentBan = call.Flag("permanent_ban");
        var service = call.Get<IGroupService>();
        var ok = userId.HasValue
            ? await service.KickUserByUserIdAsync(executor.Id, group.TelegramId, userId.Value, permanentBan)
            : await service.KickUserAsync(executor.Id, group.TelegramId, username!, permanentBan);
        if (!ok) throw new OpenApiException(400, "telegram_rejected", "踢出用户失败");
        return new { ok = true, group_id = group.Id, user_id = userId, username };
    }

    // ---------------- 公共辅助 ----------------

    private static IQueryable<Account> BoundAccount(OpenCall call) => call.Get<AppDbContext>().Accounts
        .Where(a => a.Id == call.AccountId && a.UserId == call.TelegramUserId);

    private static async Task UpdateAccountAsync(OpenCall call,
        Expression<Func<SetPropertyCalls<Account>, SetPropertyCalls<Account>>> update, bool checkCategory = false)
    {
        var query = BoundAccount(call);
        if (checkCategory) query = query.Where(a => a.Category == null || !a.Category.ExcludeFromOperations);
        if (await query.ExecuteUpdateAsync(update, call.CancellationToken) != 1)
            throw new OpenApiException(409, "account_changed", "账号身份或分类已变化，请重新核对授权");
    }

    private static async Task<Account> GetAccountAsync(OpenCall call) =>
        await BoundAccount(call).AsNoTracking().Include(a => a.Category).FirstOrDefaultAsync(call.CancellationToken)
        ?? throw new OpenApiException(404, "account_not_found", "账号不存在");

    private sealed record Role(bool IsCreator, bool IsAdmin);

    private static Task<Account> ResolveExecutorAsync(OpenCall call, Channel channel,
        bool requireAdmin = true, bool requireCreator = false, bool checkRisk = true)
    {
        var role = call.Get<AppDbContext>().AccountChannels
            .Where(m => m.ChannelId == channel.Id && m.AccountId == call.AccountId)
            .Select(m => new Role(m.IsCreator, m.IsAdmin));
        return ResolveExecutorAsync(call, channel.CreatorAccountId, role, requireAdmin, requireCreator, checkRisk);
    }

    private static Task<Account> ResolveExecutorAsync(OpenCall call, Group group,
        bool requireAdmin = true, bool requireCreator = false, bool checkRisk = true)
    {
        var role = call.Get<AppDbContext>().AccountGroups
            .Where(m => m.GroupId == group.Id && m.AccountId == call.AccountId)
            .Select(m => new Role(m.IsCreator, m.IsAdmin));
        return ResolveExecutorAsync(call, group.CreatorAccountId, role, requireAdmin, requireCreator, checkRisk);
    }

    private static async Task<Account> ResolveExecutorAsync(OpenCall call, int? creatorId, IQueryable<Role> roles,
        bool requireAdmin, bool requireCreator, bool checkRisk)
    {
        var role = await roles.FirstOrDefaultAsync(call.CancellationToken);
        var creator = creatorId == call.AccountId || role?.IsCreator == true;
        if (!creator && role == null)
            throw new OpenApiException(404, "resource_not_found", "找不到该账号关联的资源");
        if (!creator && requireCreator)
            throw new OpenApiException(403, "creator_required", "需要指定创建者账号");
        if (!creator && requireAdmin && role?.IsAdmin != true)
            throw new OpenApiException(403, "admin_required", "需要指定管理员或创建者账号");
        var account = await GetAccountAsync(call);
        EnsureOperable(call, account, checkRisk, call.Flag("confirm_risk"));
        return account;
    }

    private static void EnsureOperable(OpenCall call, Account account, bool checkRisk, bool confirmRisk)
    {
        if (!account.IsActive || account.UserId <= 0)
            throw new OpenApiException(409, "account_unavailable", "账号不可用");
        if (account.Category?.ExcludeFromOperations == true)
            throw new OpenApiException(409, "account_unavailable", "账号所属分类已排除操作");
        EnsureRisk(call, account, checkRisk, confirmRisk);
    }

    private static void EnsureRisk(OpenCall call, Account account, bool checkRisk, bool confirmRisk)
    {
        if (!checkRisk || confirmRisk) return;
        var risk = call.Get<AccountRiskService>().CheckLoginDuration(account);
        if (risk.IsRisky)
            throw new OpenApiException(409, "account_risk_confirm_required",
                $"{risk.Message}。{risk.DetailedMessage}。如确需继续请传 confirm_risk=true");
    }

    private static async Task<Channel> LoadChannelAsync(OpenCall call)
    {
        var id = call.Number("channel");
        if (id <= 0) throw OpenCall.Invalid("channel 参数无效");
        var channel = await call.Get<ChannelManagementService>().GetChannelAsync(id);
        return channel is { IsBroadcast: true } ? channel : throw new OpenApiException(404, "channel_not_found", "频道不存在");
    }

    private static async Task<Group> LoadGroupAsync(OpenCall call)
    {
        var id = call.Number("group");
        if (id <= 0) throw OpenCall.Invalid("group 参数无效");
        return await call.Get<GroupManagementService>().GetGroupAsync(id)
            ?? throw new OpenApiException(404, "group_not_found", "群组不存在");
    }

    private static (int Page, int PageSize) ReadPaging(OpenCall call, int defaultPageSize, int maxPageSize)
    {
        var page = call.Number("page", 1);
        var pageSize = call.Number("page_size", defaultPageSize);
        if (page < 1) throw OpenCall.Invalid("page 必须大于等于 1");
        if (page > 100000) throw OpenCall.Invalid("page 过大");
        if (pageSize < 1 || pageSize > maxPageSize)
            throw OpenCall.Invalid($"page_size 必须在 1 至 {maxPageSize} 之间");
        return (page, pageSize);
    }

    private static string ReadRole(OpenCall call)
    {
        var role = call.Text("role", "all").Trim().ToLowerInvariant();
        if (role.Length == 0) role = "all";
        if (role is not ("all" or "creator" or "admin" or "member"))
            throw OpenCall.Invalid("role 只能是 all、creator、admin 或 member");
        return role;
    }

    private static bool MatchesRole(string role, bool isCreator, bool isAdmin) => role switch
    {
        "creator" => isCreator,
        "admin" => isAdmin && !isCreator,
        "member" => !isAdmin,
        _ => true
    };

    private static bool Matches(string? value, string search) =>
        !string.IsNullOrEmpty(value) && value.Contains(search, StringComparison.OrdinalIgnoreCase);

    private static string EscapeLike(string value) => value
        .Replace("\\", "\\\\")
        .Replace("%", "\\%")
        .Replace("_", "\\_");

    private static async Task<Dictionary<int, (int Channels, int Groups)>> GetAccountCountsAsync(
        AppDbContext db, int[] accountIds, CancellationToken cancellationToken)
    {
        var result = accountIds.Distinct().ToDictionary(id => id, _ => (Channels: 0, Groups: 0));
        if (result.Count == 0) return result;

        var channelPairs = db.AccountChannels.AsNoTracking()
            .Where(x => accountIds.Contains(x.AccountId) && x.Channel.IsBroadcast)
            .Select(x => new { x.AccountId, Id = x.ChannelId })
            .Union(db.Channels.Where(x => x.IsBroadcast && x.CreatorAccountId != null && accountIds.Contains(x.CreatorAccountId.Value))
                .Select(x => new { AccountId = x.CreatorAccountId!.Value, Id = x.Id }));
        var groupPairs = db.AccountGroups.AsNoTracking()
            .Where(x => accountIds.Contains(x.AccountId))
            .Select(x => new { x.AccountId, Id = x.GroupId })
            .Union(db.Groups.Where(x => x.CreatorAccountId != null && accountIds.Contains(x.CreatorAccountId.Value))
                .Select(x => new { AccountId = x.CreatorAccountId!.Value, Id = x.Id }));
        var channelCounts = await channelPairs.GroupBy(x => x.AccountId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
        var groupCounts = await groupPairs.GroupBy(x => x.AccountId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
        foreach (var id in result.Keys.ToArray())
            result[id] = (channelCounts.GetValueOrDefault(id), groupCounts.GetValueOrDefault(id));
        return result;
    }

    private static string AccountName(Account account)
    {
        if (!string.IsNullOrWhiteSpace(account.Nickname)) return account.Nickname!;
        if (!string.IsNullOrWhiteSpace(account.Username)) return account.Username!;
        if (!string.IsNullOrWhiteSpace(account.Remark)) return account.Remark!;
        return $"账号 {account.DisplayNumber}";
    }

    private static object DescribeAccount(Account account, int channelCount, int groupCount)
    {
        var category = account.Category;
        return new
        {
            id = account.Id,
            display_number = account.DisplayNumber,
            name = AccountName(account),
            nickname = account.Nickname,
            username = account.Username,
            remark = account.Remark,
            telegram_user_id = account.UserId,
            is_active = account.IsActive,
            category_id = account.CategoryId,
            category_name = category?.Name,
            category = category == null ? (object?)null : new
            {
                id = category.Id,
                name = category.Name,
                color = category.Color,
                description = category.Description,
                exclude_from_operations = category.ExcludeFromOperations
            },
            excluded_from_operations = category?.ExcludeFromOperations == true,
            can_operate = account.IsActive && account.UserId > 0 && category?.ExcludeFromOperations != true,
            channel_count = channelCount,
            group_count = groupCount,
            status_ok = account.TelegramStatusOk,
            status_summary = account.TelegramStatusSummary,
            status_checked_at = account.TelegramStatusCheckedAtUtc,
            last_sync_at = account.LastSyncAt,
            created_at = account.CreatedAt,
            last_login_at = account.LastLoginAt,
            estimated_registration_at = account.EstimatedRegistrationAt
        };
    }

    private static object DescribeAdmin(ChannelAdminInfo admin) => new
    {
        user_id = admin.UserId,
        username = admin.Username,
        display_name = admin.DisplayName,
        first_name = admin.FirstName,
        last_name = admin.LastName,
        is_creator = admin.IsCreator,
        rank = admin.Rank
    };

    private static (string? Title, string? About, bool? IsPublic, string? Username) ReadProfileUpdate(OpenCall call)
    {
        var title = call.Has("title") ? call.Text("title").Trim() : null;
        var about = call.Has("about") ? call.Text("about").Trim() : null;
        bool? isPublic = call.Has("is_public") ? call.Flag("is_public") : null;
        var username = call.Has("username") ? call.Text("username").Trim().TrimStart('@') : null;
        if (title is { Length: 0 or > 128 }) throw OpenCall.Invalid("title 应为 1 至 128 个字符");
        if (about is { Length: 0 or > 255 }) throw OpenCall.Invalid("about 应为 1 至 255 个字符");
        if (isPublic == true && (string.IsNullOrWhiteSpace(username) || username.Length > 32 || !IsUsername(username)))
            throw OpenCall.Invalid("is_public=true 时必须提供有效的 username");
        if (isPublic != true && username != null)
            throw OpenCall.Invalid("只有设置 is_public=true 才能指定 username");
        if (title == null && about == null && isPublic == null)
            throw OpenCall.Invalid("请至少指定 title、about 或 is_public 之一");
        return (title, about, isPublic, username);
    }

    private static (string Username, AdminRights? Rights, string? Title) ReadAdminInput(OpenCall call)
    {
        var username = call.Text("username").Trim().TrimStart('@');
        if (string.IsNullOrWhiteSpace(username) || !IsUsername(username))
            throw OpenCall.Invalid("username 不是有效的用户名");

        var rights = (AdminRights?)call.OptionalNumber("rights");
        const AdminRights allBits = AdminRights.FullAdmin | AdminRights.Anonymous | AdminRights.ManageTopics;
        if (rights is { } requested && (requested == AdminRights.None || (requested & ~allBits) != 0))
            throw OpenCall.Invalid("rights 包含无效的权限位");

        var title = call.Has("admin_title") ? call.Text("admin_title").Trim() : null;
        if (title is { Length: 0 or > 16 }) throw OpenCall.Invalid("admin_title 应为 1 至 16 个字符");
        return (username, rights, title);
    }

    private static (long? UserId, string? Username) ParseUserTarget(string target)
    {
        var text = (target ?? string.Empty).Trim();
        if (text.StartsWith("https://t.me/", StringComparison.OrdinalIgnoreCase))
            text = text["https://t.me/".Length..];
        else if (text.StartsWith("t.me/", StringComparison.OrdinalIgnoreCase))
            text = text["t.me/".Length..];
        text = text.Trim().TrimStart('@').TrimEnd('/');
        if (text.Length == 0) return (null, null);
        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var userId) && userId > 0)
            return (userId, null);
        return IsUsername(text) ? (null, text) : (null, null);
    }

    private static bool IsUsername(string value)
    {
        if (value.Length is < 1 or > 64) return false;
        foreach (var ch in value)
            if (!((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z')
                || (ch >= '0' && ch <= '9') || ch == '_'))
                return false;
        return true;
    }
}
