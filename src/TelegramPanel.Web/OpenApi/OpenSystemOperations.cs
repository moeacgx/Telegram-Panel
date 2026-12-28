using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.Services;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TelegramPanel.Web.Services;

namespace TelegramPanel.Web.OpenApi;

/// <summary>
/// 提供机器人、字典和授权账号的仪表盘数据。
/// 这里只输出经过裁剪的安全字段，账号相关统计一律按令牌授权账号过滤。
/// </summary>
internal static class OpenSystemOperations
{
    private const string OptionalSentinel = "\u0000__missing__";

    public static IEnumerable<OpenOperation> All() =>
    [
        new("telegram_bots", "GET", "/bots", "bots:read",
            "查看机器人列表（不返回 Token）",
            [],
            ListBotsAsync),
        new("telegram_bot_set_active", "POST", "/bots/{id}/active", "bots:write",
            "启用或停用面板中的机器人",
            [
                new OpenField("id", "integer", "机器人 ID"),
                new OpenField("is_active", "boolean", "是否启用")
            ],
            SetBotActiveAsync),
        new("telegram_bot_update_profile", "POST", "/bots/{id}/profile", "bots:write",
            "修改机器人名称和用户名（不能修改 Token）",
            [
                new OpenField("id", "integer", "机器人 ID"),
                new OpenField("name", "string", "新名称；不传则保持原名称", false),
                new OpenField("username", "string", "新用户名；不传则保持不变，传空字符串清除", false)
            ],
            UpdateBotProfileAsync),

        new("telegram_dictionaries", "GET", "/dictionaries", "dictionaries:read",
            "查看数据字典及其内容项（图片只返回文件名，不返回存储路径）",
            [],
            ListDictionariesAsync),
        new("telegram_dictionary_get", "GET", "/dictionaries/{id}", "dictionaries:read",
            "查看单个数据字典的安全详情",
            [new OpenField("id", "integer", "字典 ID")],
            GetDictionaryAsync),
        new("telegram_dictionary_save_text", "POST", "/dictionaries/text", "dictionaries:write",
            "新建或完整替换文本字典内容",
            [
                new OpenField("id", "integer", "要更新的字典 ID；不传则新建", false),
                new OpenField("name", "string", "字典标识（唯一）；新建必填", false),
                new OpenField("display_name", "string", "显示名称；新建必填", false),
                new OpenField("description", "string", "说明；不传则保持原值", false),
                new OpenField("read_mode", "string", "读取模式：random 或 queue；不传则保持原值", false),
                new OpenField("enabled", "boolean", "是否启用；不传则保持原值", false),
                new OpenField("values", "string", "完整的文本内容，每行一条")
            ],
            SaveTextDictionaryAsync),
        new("telegram_dictionary_set_enabled", "POST", "/dictionaries/{id}/enabled", "dictionaries:write",
            "启用或停用数据字典",
            [
                new OpenField("id", "integer", "字典 ID"),
                new OpenField("enabled", "boolean", "是否启用")
            ],
            SetDictionaryEnabledAsync),
        new("telegram_dictionary_reset_queue", "POST", "/dictionaries/{id}/reset-queue", "dictionaries:write",
            "把数据字典的队列读取游标重置为 0",
            [new OpenField("id", "integer", "字典 ID")],
            ResetDictionaryQueueAsync),
        new("telegram_dictionary_delete", "POST", "/dictionaries/{id}/delete", "dictionaries:delete",
            "删除数据字典（含其内容项和图片资产）",
            [new OpenField("id", "integer", "字典 ID")],
            DeleteDictionaryAsync),

        new("telegram_dashboard", "GET", "/dashboard", "dashboard:read",
            "查看仪表盘统计，只统计令牌授权账号范围内的账号、频道和群组",
            [],
            GetDashboardAsync)
    ];

    private static async Task<object> ListBotsAsync(OpenCall call)
    {
        var service = call.Get<BotManagementService>();
        var bots = await service.GetAllBotsAsync();
        return new
        {
            items = bots.Select(MapBot).ToList()
        };
    }

    private static async Task<object> SetBotActiveAsync(OpenCall call)
    {
        var id = call.Number("id");
        var isActive = call.Flag("is_active");
        var service = call.Get<BotManagementService>();
        return await RunAsync(async () =>
        {
            if (await service.GetBotAsync(id) == null)
                throw new OpenApiException(404, "not_found", "机器人不存在");
            await service.SetBotActiveStatusAsync(id, isActive);
            return MapSavedBot(await service.GetAllBotsAsync(), id);
        });
    }

    private static async Task<object> UpdateBotProfileAsync(OpenCall call)
    {
        var id = call.Number("id");
        var nameArg = OptionalText(call, "name");
        var usernameArg = OptionalText(call, "username");
        var service = call.Get<BotManagementService>();
        return await RunAsync(async () =>
        {
            var existing = await service.GetBotAsync(id)
                ?? throw new OpenApiException(404, "not_found", "机器人不存在");
            var name = nameArg ?? existing.Name;
            var username = usernameArg ?? existing.Username ?? string.Empty;
            await service.UpdateBotProfileAsync(id, name, username, newToken: null);
            return MapSavedBot(await service.GetAllBotsAsync(), id);
        });
    }

    private static async Task<object> ListDictionariesAsync(OpenCall call)
    {
        var service = call.Get<DataDictionaryService>();
        var dictionaries = await service.GetAllAsync(call.CancellationToken);
        return new
        {
            items = dictionaries.Select(MapDictionary).ToList()
        };
    }

    private static async Task<object> GetDictionaryAsync(OpenCall call)
    {
        var id = call.Number("id");
        var service = call.Get<DataDictionaryService>();
        var dictionary = await service.GetAsync(id, call.CancellationToken);
        if (dictionary == null)
            throw new OpenApiException(404, "not_found", "字典不存在");
        return MapDictionary(dictionary);
    }

    private static async Task<object> SaveTextDictionaryAsync(OpenCall call)
    {
        var id = call.Number("id", 0);
        if (id < 0)
            throw new OpenApiException(400, "invalid_arguments", "字典 ID 无效");
        var nameArg = OptionalText(call, "name");
        var displayNameArg = OptionalText(call, "display_name");
        var descriptionArg = OptionalText(call, "description");
        var readModeArg = OptionalText(call, "read_mode");
        var values = call.Text("values").Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var service = call.Get<DataDictionaryService>();

        return await RunAsync(async () =>
        {
            DataDictionary? existing = null;
            if (id > 0)
            {
                existing = await service.GetAsync(id, call.CancellationToken)
                    ?? throw new OpenApiException(404, "not_found", "字典不存在");
                if (!string.Equals(existing.Type, DataDictionaryTypes.Text, StringComparison.OrdinalIgnoreCase))
                    throw new OpenApiException(400, "invalid_request", "字典类型不匹配，不能改为文本字典");
            }

            var name = nameArg ?? existing?.Name ?? string.Empty;
            var displayName = displayNameArg ?? existing?.DisplayName ?? string.Empty;
            var description = descriptionArg ?? existing?.Description ?? string.Empty;
            var readMode = readModeArg ?? existing?.ReadMode ?? DataDictionaryReadModes.Random;
            var isEnabled = call.Flag("enabled", existing?.IsEnabled ?? true);

            await using var transaction = await call.Get<AppDbContext>().Database.BeginTransactionAsync(call.CancellationToken);
            var saved = await service.SaveTextDictionaryAsync(
                id > 0 ? id : null,
                name,
                displayName,
                description,
                readMode,
                isEnabled,
                values.Select(x => new DataDictionaryTextItemInput(x)).ToList(),
                call.CancellationToken);
            await transaction.CommitAsync(call.CancellationToken);
            return new { id = saved.Id, saved = true };
        });
    }

    private static async Task<object> SetDictionaryEnabledAsync(OpenCall call)
    {
        var id = call.Number("id");
        var enabled = call.Flag("enabled");
        var service = call.Get<DataDictionaryService>();
        return await RunAsync(async () =>
        {
            await service.SetEnabledAsync(id, enabled, call.CancellationToken);
            return new { id, enabled };
        });
    }

    private static async Task<object> ResetDictionaryQueueAsync(OpenCall call)
    {
        var id = call.Number("id");
        var service = call.Get<DataDictionaryService>();
        return await RunAsync(async () =>
        {
            await service.ResetQueueAsync(id, call.CancellationToken);
            return new { id, reset = true };
        });
    }

    private static async Task<object> DeleteDictionaryAsync(OpenCall call)
    {
        var id = call.Number("id");
        var service = call.Get<DataDictionaryService>();
        return await RunAsync(async () =>
        {
            if (await service.GetAsync(id, call.CancellationToken) == null)
                throw new OpenApiException(404, "not_found", "字典不存在");
            await service.DeleteAsync(id, call.CancellationToken);
            object result = new { id, deleted = true };
            return result;
        });
    }

    private static async Task<object> GetDashboardAsync(OpenCall call)
    {
        var accountIds = call.AccountIds;
        var db = call.Get<AppDbContext>();
        var accounts = await db.Accounts.AsNoTracking().Where(a => accountIds.Contains(a.Id))
            .Select(a => new { a.TelegramStatusSummary, a.TelegramStatusOk, a.IsActive,
                Excluded = a.Category != null && a.Category.ExcludeFromOperations })
            .ToListAsync(call.CancellationToken);

        var total = accounts.Count;
        var normal = 0;
        var limited = 0;
        var invalid = 0;
        foreach (var account in accounts)
        {
            var summary = (account.TelegramStatusSummary ?? string.Empty).Trim();
            var isLimited = IsLimitedSummary(summary);
            var isInvalid = IsInvalidSummary(summary);
            if (isLimited) limited++;
            if (isInvalid) invalid++;
            if (account.IsActive
                && !account.Excluded
                && (account.TelegramStatusOk == true || summary.Length == 0 || summary.Contains("正常", StringComparison.OrdinalIgnoreCase))
                && !isLimited
                && !isInvalid)
            {
                normal++;
            }
        }

        var channelCount = 0;
        var groupCount = 0;
        if (accountIds.Length > 0)
        {
            var channels = db.AccountChannels
                .AsNoTracking()
                .Where(x => accountIds.Contains(x.AccountId) && x.Channel.IsBroadcast)
                .Select(x => x.ChannelId)
                .Concat(db.Channels
                    .AsNoTracking()
                    .Where(x => x.IsBroadcast && x.CreatorAccountId != null && accountIds.Contains(x.CreatorAccountId.Value))
                    .Select(x => x.Id));
            channelCount = await channels.Distinct().CountAsync(call.CancellationToken);

            var groups = db.AccountGroups
                .AsNoTracking()
                .Where(x => accountIds.Contains(x.AccountId))
                .Select(x => x.GroupId)
                .Concat(db.Groups
                    .AsNoTracking()
                    .Where(x => x.CreatorAccountId != null && accountIds.Contains(x.CreatorAccountId.Value))
                    .Select(x => x.Id));
            groupCount = await groups.Distinct().CountAsync(call.CancellationToken);
        }

        return new
        {
            account_count = total,
            normal_account_count = normal,
            limited_account_count = limited,
            invalid_account_count = invalid,
            channel_count = channelCount,
            group_count = groupCount
        };
    }

    private static object MapSavedBot(IEnumerable<Bot> bots, int id)
    {
        var bot = bots.FirstOrDefault(x => x.Id == id)
            ?? throw new OpenApiException(404, "not_found", "机器人不存在");
        return MapBot(bot);
    }

    private static object MapBot(Bot bot) => new
    {
        id = bot.Id,
        name = bot.Name,
        username = bot.Username,
        is_active = bot.IsActive,
        channel_count = bot.ChannelMembers?.Count ?? 0,
        created_at = bot.CreatedAt,
        last_sync_at = bot.LastSyncAt
    };

    private static object MapDictionary(DataDictionary dictionary) => new
    {
        id = dictionary.Id,
        name = dictionary.Name,
        display_name = dictionary.DisplayName,
        description = dictionary.Description,
        type = dictionary.Type,
        read_mode = dictionary.ReadMode,
        is_enabled = dictionary.IsEnabled,
        next_index = dictionary.NextIndex,
        enabled_item_count = dictionary.Items?.Count(x => x.IsEnabled) ?? 0,
        created_at = dictionary.CreatedAt,
        updated_at = dictionary.UpdatedAt,
        items = (dictionary.Items ?? [])
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Id)
            .Select(x => new
            {
                id = x.Id,
                text_value = x.TextValue,
                file_name = x.FileName,
                sort_order = x.SortOrder,
                is_enabled = x.IsEnabled,
                created_at = x.CreatedAt
            }).ToList()
    };

    private static bool IsLimitedSummary(string summary) =>
        summary.Contains("受限", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("冻结", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("Restricted", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("FROZEN_METHOD_INVALID", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("PEER_FLOOD", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("FLOOD_WAIT", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("创建频道接口被冻结", StringComparison.OrdinalIgnoreCase);

    private static bool IsInvalidSummary(string summary) =>
        summary.Contains("封禁", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("注销", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("停用", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("USER_DEACTIVATED", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("PHONE_NUMBER_BANNED", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("Session 失效", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("AUTH_KEY_UNREGISTERED", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("Session 冲突", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("AUTH_KEY_DUPLICATED", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("Session 已被撤销", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("SESSION_REVOKED", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("Session 无法读取", StringComparison.OrdinalIgnoreCase)
        || summary.Contains("Can't read session block", StringComparison.OrdinalIgnoreCase);

    private static string? OptionalText(OpenCall call, string name)
    {
        var value = call.Text(name, OptionalSentinel);
        return value == OptionalSentinel ? null : value;
    }

    private static async Task<object> RunAsync(Func<Task<object>> action)
    {
        try
        {
            return await action();
        }
        catch (OpenApiException)
        {
            throw;
        }
        catch (KeyNotFoundException ex)
        {
            throw new OpenApiException(404, "not_found", ex.Message);
        }
        catch (ArgumentException ex)
        {
            throw new OpenApiException(400, "invalid_arguments", ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            var notFound = ex.Message.Contains("不存在", StringComparison.Ordinal);
            throw new OpenApiException(notFound ? 404 : 400, notFound ? "not_found" : "invalid_request", ex.Message);
        }
    }
}
