using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.Services;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Web.OpenApi;

internal static class OpenCategoryOperations
{
    public static IEnumerable<OpenOperation> All()
    {
        foreach (var operation in Categories<AccountCategory>("account_category", "account-categories", "账号分类"))
            yield return operation;
        foreach (var operation in Categories<ChannelGroup>("channel_group", "channel-groups", "频道分组"))
            yield return operation;
        foreach (var operation in Categories<GroupCategory>("group_category", "group-categories", "群组分类"))
            yield return operation;

        yield return new("telegram_channel_set_group", "POST", "/channels/{channel}/group", "channels:group",
            "设置授权频道在面板中的分组",
            [new("channel", "integer", "面板频道 ID"), new("channel_group_id", "integer", "频道分组 ID，0 表示取消分组")],
            SetChannelGroupAsync);
        yield return new("telegram_group_set_category", "POST", "/groups/{group}/category", "groups:category",
            "设置授权群组在面板中的分类",
            [new("group", "integer", "面板群组 ID"), new("category_id", "integer", "群组分类 ID，0 表示取消分类")],
            SetGroupCategoryAsync);
        var ids = new OpenField("ids", "array", "面板 ID 数组，每次 1 至 500 个");
        var category = new OpenField("category_id", "integer", "分类 ID，0 表示取消分类");
        yield return new("telegram_channels_set_group", "POST", "/channels/batch/group", "channels:group",
            "批量设置授权频道分组", [ids, new("channel_group_id", "integer", "分组 ID，0 表示取消分组")], SetChannelGroupAsync);
        yield return new("telegram_groups_set_category", "POST", "/groups/batch/category", "groups:category",
            "批量设置授权群组分类", [ids, category], SetGroupCategoryAsync);
        yield return new("telegram_accounts_set_category", "POST", "/accounts/batch/category", "accounts:batch_category",
            "批量设置授权账号分类", [ids, category], SetAccountCategoriesAsync);
    }

    private static IEnumerable<OpenOperation> Categories<T>(string tool, string path, string label)
        where T : class, IResourceCategory, new()
    {
        var scope = path.Replace('-', '_');
        var id = new OpenField("id", "integer", label + " ID");
        var name = new OpenField("name", "string", label + "名称，最多 100 个字符");
        OpenField[] extra = typeof(T) == typeof(AccountCategory)
            ? [new("color", "string", "分类颜色，空串清除", false),
               new("exclude_from_operations", "boolean", "是否在执行操作时排除此分类的账号", false)]
            : [];
        OpenField[] optional = [new("description", "string", "说明，最多 500 个字符，空串清除", false), .. extra];
        yield return new($"telegram_{tool}_create", "POST", $"/{path}", $"{scope}:write",
            "创建" + label, [name, .. optional], call => SaveAsync<T>(call, create: true));
        yield return new($"telegram_{tool}_update", "POST", $"/{path}/{{id}}", $"{scope}:write",
            "修改" + label, [id, name with { Required = false }, .. optional], call => SaveAsync<T>(call, create: false));
        yield return new($"telegram_{tool}_delete", "POST", $"/{path}/{{id}}/delete", $"{scope}:delete",
            "删除" + label + "并解除关联，保留资源", [id], DeleteAsync<T>);
    }

    internal static IQueryable<Channel> Channels(OpenCall call)
    {
        var ids = call.AccountIds;
        return call.Get<AppDbContext>().Channels.Where(c => c.IsBroadcast &&
            ((c.CreatorAccountId.HasValue && ids.Contains(c.CreatorAccountId.Value)) || c.AccountChannels.Any(m => ids.Contains(m.AccountId))));
    }

    internal static IQueryable<Group> Groups(OpenCall call)
    {
        var ids = call.AccountIds;
        return call.Get<AppDbContext>().Groups.Where(g =>
            (g.CreatorAccountId.HasValue && ids.Contains(g.CreatorAccountId.Value)) || g.AccountGroups.Any(m => ids.Contains(m.AccountId)));
    }

    // 分类可包含多个账号的资源。改名、取消排除或删除前按整个分类检查，避免波及未授权资源。
    private static async Task<T> EditableAsync<T>(OpenCall call) where T : class, IResourceCategory
    {
        var db = call.Get<AppDbContext>();
        var id = call.Number("id");
        var ct = call.CancellationToken;
        var category = await db.Set<T>().SingleOrDefaultAsync(c => c.Id == id, ct) ?? throw Missing();
        var allowed = call.AccountIds;
        var outside = category switch
        {
            AccountCategory => await db.Accounts.AnyAsync(a => a.CategoryId == id && !allowed.Contains(a.Id), ct),
            ChannelGroup => await db.Channels.Where(c => c.GroupId == id).Select(c => c.Id)
                .Except(Channels(call).Select(c => c.Id)).AnyAsync(ct),
            GroupCategory => await db.Groups.Where(g => g.CategoryId == id).Select(g => g.Id)
                .Except(Groups(call).Select(g => g.Id)).AnyAsync(ct),
            _ => throw new InvalidOperationException()
        };
        if (outside) throw new OpenApiException(403, "category_denied", "分类包含未授权资源，无法整体修改");
        return category;
    }

    private static async Task<object> SaveAsync<T>(OpenCall call, bool create) where T : class, IResourceCategory, new()
    {
        if (!call.Has("name") && !call.Has("description") && !call.Has("color") && !call.Has("exclude_from_operations"))
            throw OpenCall.Invalid("请至少指定一个要修改的字段");
        var db = call.Get<AppDbContext>();
        var ct = call.CancellationToken;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var category = create ? new T() : await EditableAsync<T>(call);
        if (call.Has("name"))
        {
            var name = call.Text("name").Trim();
            if (name.Length is < 1 or > 100) throw OpenCall.Invalid("名称应为 1 至 100 个字符");
            var duplicate = category switch
            {
                ChannelGroup => await call.Get<ChannelGroupManagementService>().IsNameTakenAsync(name, category.Id, ct),
                GroupCategory => await call.Get<GroupCategoryManagementService>().IsNameTakenAsync(name, category.Id, ct),
                _ => await db.AccountCategories.AnyAsync(c => c.Name == name && c.Id != category.Id, ct)
            };
            if (duplicate) throw new OpenApiException(409, "category_exists", "名称已存在");
            category.Name = name;
        }
        if (call.Has("description")) category.Description = OptionalText(call, "description", 500);
        if (category is AccountCategory account)
        {
            if (call.Has("color")) account.Color = OptionalText(call, "color", 20);
            if (create) account.Color ??= "#1976d2";
            if (call.Has("exclude_from_operations")) account.ExcludeFromOperations = call.Flag("exclude_from_operations");
        }
        if (create) db.Add(category);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (category is AccountCategory item)
            return new { item.Id, item.Name, item.Description, item.Color, exclude_from_operations = item.ExcludeFromOperations };
        return new { category.Id, category.Name, category.Description };
    }

    private static string? OptionalText(OpenCall call, string key, int limit)
    {
        var text = call.Text(key).Trim();
        if (text.Length > limit) throw OpenCall.Invalid($"{key} 最多 {limit} 个字符");
        return text.Length == 0 ? null : text;
    }

    private static async Task<object> DeleteAsync<T>(OpenCall call) where T : class, IResourceCategory
    {
        var db = call.Get<AppDbContext>();
        var ct = call.CancellationToken;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var category = await EditableAsync<T>(call);
        db.Remove(category);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new { category.Id, deleted = true };
    }

    private static async Task<object> SetChannelGroupAsync(OpenCall call)
    {
        var db = call.Get<AppDbContext>();
        var ct = call.CancellationToken;
        int[] ids = call.Has("ids") ? call.Ids("ids") : [call.Number("channel")];
        var target = ReadTarget(call, "channel_group_id");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var channels = Channels(call);
        if (target != null && !await db.ChannelGroups.AnyAsync(g => g.Id == target &&
            (!g.Channels.Any() || channels.Any(c => c.GroupId == g.Id)), ct)) throw Missing();
        if (await channels.Where(c => ids.Contains(c.Id)).ExecuteUpdateAsync(s => s.SetProperty(c => c.GroupId, target), ct) != ids.Length)
            throw new OpenApiException(404, "channel_not_found", "频道不存在或未授权");
        await transaction.CommitAsync(ct);
        if (call.Has("ids")) return new { ids, channel_group_id = target };
        return new { channel_id = ids[0], channel_group_id = target };
    }

    private static async Task<object> SetGroupCategoryAsync(OpenCall call)
    {
        var db = call.Get<AppDbContext>();
        var ct = call.CancellationToken;
        int[] ids = call.Has("ids") ? call.Ids("ids") : [call.Number("group")];
        var target = ReadTarget(call, "category_id");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var groups = Groups(call);
        if (target != null && !await db.GroupCategories.AnyAsync(c => c.Id == target &&
            (!c.Groups.Any() || groups.Any(g => g.CategoryId == c.Id)), ct)) throw Missing();
        if (await groups.Where(g => ids.Contains(g.Id)).ExecuteUpdateAsync(s => s.SetProperty(g => g.CategoryId, target), ct) != ids.Length)
            throw new OpenApiException(404, "group_not_found", "群组不存在或未授权");
        await transaction.CommitAsync(ct);
        if (call.Has("ids")) return new { ids, group_category_id = target };
        return new { group_id = ids[0], group_category_id = target };
    }

    private static async Task<object> SetAccountCategoriesAsync(OpenCall call)
    {
        var ids = call.Ids("ids");
        if (ids.Except(call.AccountIds).Any()) throw new OpenApiException(403, "account_denied", "包含未授权账号");
        var db = call.Get<AppDbContext>();
        var ct = call.CancellationToken;
        var target = ReadTarget(call, "category_id");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var allowed = call.AccountIds;
        if (target != null && !await db.AccountCategories.AnyAsync(c => c.Id == target &&
            (!c.Accounts.Any() || c.Accounts.Any(a => allowed.Contains(a.Id))), ct)) throw Missing();
        var accounts = db.Accounts.Where(a => ids.Contains(a.Id) && (a.Category == null || !a.Category.ExcludeFromOperations));
        var identities = await accounts.Select(a => new { a.Id, a.UserId }).ToListAsync(ct);
        if (identities.Count != ids.Length || identities.Any(a => !call.MatchesAccount(a.Id, a.UserId)))
            throw new OpenApiException(409, "account_changed", "账号身份或分类已变化，或账号已排除操作");
        await accounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.CategoryId, target), ct);
        await transaction.CommitAsync(ct);
        return new { ids, category_id = target };
    }

    private static int? ReadTarget(OpenCall call, string field) => call.Number(field) switch
    {
        < 0 => throw OpenCall.Invalid($"{field} 必须大于等于 0"),
        0 => null,
        var id => id
    };

    private static OpenApiException Missing() => new(404, "category_not_found", "分类或分组不存在或未授权");
}
