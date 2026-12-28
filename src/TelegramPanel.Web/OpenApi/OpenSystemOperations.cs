using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TelegramPanel.Core.Services;
using TelegramPanel.Core.Services.Proxy;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TelegramPanel.Web.Modules;
using TelegramPanel.Web.Services;

namespace TelegramPanel.Web.OpenApi;

/// <summary>
/// 全局资源（机器人、代理、设备画像、字典、仪表盘、面板设置、模块）。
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

        new("telegram_proxies", "GET", "/proxies", "proxies:read",
            "查看出站代理列表（不返回密码、密钥、管理令牌和管理后台 URL）",
            [
                new OpenField("usage", "string", "使用情况过滤：all、used 或 unused", false),
                new OpenField("category_id", "integer", "代理分类 ID", false)
            ],
            ListProxiesAsync),
        new("telegram_proxy_get", "GET", "/proxies/{id}", "proxies:read",
            "查看单个出站代理的安全信息",
            [new OpenField("id", "integer", "代理 ID")],
            GetProxyAsync),
        new("telegram_proxy_categories", "GET", "/proxy-categories", "proxies:read",
            "查看代理分类",
            [],
            ListProxyCategoriesAsync),

        new("telegram_device_profiles", "GET", "/device-profiles", "device_profiles:read",
            "查看可用的 Telegram 设备画像及默认画像",
            [],
            ListDeviceProfilesAsync),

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
            GetDashboardAsync),

        new("telegram_settings", "GET", "/settings", "settings:read",
            "查看面板安全设置摘要（不返回 API Hash、密钥、密码、Token、代理地址等）",
            [],
            GetSettingsAsync),

        new("telegram_modules", "GET", "/modules", "modules:read",
            "查看可用模块及模块声明的任务、接口、页面和导航能力元数据",
            [],
            ListModulesAsync)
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

    private static async Task<object> ListProxiesAsync(OpenCall call)
    {
        var usage = call.Text("usage", "all").Trim().ToLowerInvariant();
        if (usage is not ("all" or "used" or "unused"))
            throw OpenCall.Invalid("代理使用状态仅支持 all、used 或 unused");
        var categoryId = call.Number("category_id", 0);
        var service = call.Get<ProxyManagementService>();
        var proxies = await service.ListAsync(null, categoryId > 0 ? categoryId : null, call.CancellationToken);
        var globalId = service.GetEnabledGlobalProxyId();
        var authorized = call.AccountIds.ToHashSet();
        var globalAccountCount = await CountGlobalFallbackAccountsAsync(call.Get<AppDbContext>(), authorized, call.CancellationToken);
        var items = new List<object>();
        foreach (var proxy in proxies)
        {
            var isGlobal = proxy.Id == globalId;
            var accountCount = proxy.Accounts.Count(a => authorized.Contains(a.Id));
            var inUse = isGlobal || accountCount > 0;
            if (usage != "all" && (usage == "used") != inUse) continue;
            items.Add(MapProxy(proxy, isGlobal, globalAccountCount, accountCount));
        }
        return new { items };
    }

    private static async Task<object> GetProxyAsync(OpenCall call)
    {
        var id = call.Number("id");
        var service = call.Get<ProxyManagementService>();
        var proxy = await service.GetAsync(id, includeAccounts: true, call.CancellationToken);
        if (proxy == null)
            throw new OpenApiException(404, "not_found", "代理不存在");
        var isGlobal = service.GetEnabledGlobalProxyId() == id;
        var authorized = call.AccountIds.Where(x => x > 0).ToHashSet();
        var globalAccountCount = await CountGlobalFallbackAccountsAsync(call.Get<AppDbContext>(), authorized, call.CancellationToken);
        return MapProxy(proxy, isGlobal, globalAccountCount, proxy.Accounts.Count(a => authorized.Contains(a.Id)));
    }

    private static async Task<int> CountGlobalFallbackAccountsAsync(
        AppDbContext db,
        HashSet<int> authorizedAccountIds,
        CancellationToken cancellationToken)
    {
        if (authorizedAccountIds.Count == 0)
            return 0;
        var ids = authorizedAccountIds.ToArray();
        return await db.Accounts
            .AsNoTracking()
            .CountAsync(x => ids.Contains(x.Id) && x.ProxyId == null && x.UseGlobalProxy, cancellationToken);
    }

    private static async Task<object> ListProxyCategoriesAsync(OpenCall call)
    {
        var service = call.Get<ProxyManagementService>();
        var categories = await service.ListCategoriesAsync(call.CancellationToken);
        return new
        {
            items = categories.Select(x => new
            {
                id = x.Id,
                name = x.Name,
                color = x.Color,
                description = x.Description,
                proxy_count = x.Proxies?.Count ?? 0
            }).ToList()
        };
    }

    private static Task<object> ListDeviceProfilesAsync(OpenCall call)
    {
        var configuration = call.Get<IConfiguration>();
        object result = new
        {
            items = TelegramDeviceProfileCatalog.ReadProfiles(configuration)
                .Select(x => new
                {
                    key = x.Key,
                    name = x.Name,
                    family = x.Family,
                    app_version = x.AppVersion,
                    device_model = x.DeviceModel,
                    system_version = x.SystemVersion,
                    system_lang_code = x.SystemLangCode,
                    lang_code = x.LangCode,
                    built_in = x.BuiltIn,
                    notes = x.Notes
                }).ToList(),
            default_key = TelegramDeviceProfileCatalog.ResolveDefaultKey(configuration),
            random_key = TelegramDeviceProfileCatalog.RandomProfileKey
        };
        return Task.FromResult(result);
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

    private static async Task<object> GetSettingsAsync(OpenCall call)
    {
        var configuration = call.Get<IConfiguration>();
        var timeZoneService = call.Get<PanelTimeZoneService>();
        var tz = timeZoneService.Current;
        var offset = tz.BaseUtcOffset >= TimeSpan.Zero
            ? "+" + tz.BaseUtcOffset.ToString(@"hh\:mm")
            : "-" + tz.BaseUtcOffset.Duration().ToString(@"hh\:mm");
        var hasUsableApi = call.Get<TelegramApiProfilePool>().HasUsableApi();
        var proxyService = call.Get<ProxyManagementService>();
        var globalProxyEnabled = GlobalTelegramProxyConfiguration.IsEnabled(configuration);
        var globalProxySource = GlobalTelegramProxyConfiguration.GetSourceMode(configuration);
        var globalProxyId = GlobalTelegramProxyConfiguration.GetSelectedProxyId(configuration, requireEnabled: false);
        string? globalProxyName = null;
        string? globalProxyKind = null;
        if (globalProxyId is > 0)
        {
            var proxy = await proxyService.GetAsync(globalProxyId.Value, includeAccounts: false, call.CancellationToken);
            globalProxyName = proxy?.Name;
            globalProxyKind = proxy?.Kind;
        }

        return new
        {
            timezone = new
            {
                time_zone_id = configuration["System:TimeZoneId"] ?? string.Empty,
                current_time_zone = tz.Id,
                effective_hint = $"{tz.Id}（UTC{offset}）"
            },
            batch = new
            {
                default_delay_ms = configuration.GetValue("Telegram:DefaultDelayMs", 2000),
                max_concurrent = configuration.GetValue("BatchTasks:MaxConcurrent", 1),
                history_retention_limit = configuration.GetValue("BatchTasks:HistoryRetentionLimit", 0),
                auto_retry = configuration.GetValue("Telegram:MaxRetries", 0) > 0,
                max_retries = configuration.GetValue("Telegram:MaxRetries", 3)
            },
            sync = new
            {
                auto_sync_enabled = configuration.GetValue("Sync:AutoSyncEnabled", false),
                interval_hours = configuration.GetValue("Sync:IntervalHours", 6)
            },
            bot_auto_sync = new
            {
                enabled = configuration.GetValue("Telegram:BotAutoSyncEnabled", false),
                interval_seconds = configuration.GetValue("Telegram:BotAutoSyncIntervalSeconds", 2)
            },
            telegram_status = new
            {
                enabled = configuration.GetValue("TelegramStatus:AutoRefreshTransientFailures", true),
                interval_minutes = configuration.GetValue("TelegramStatus:AutoRefreshIntervalMinutes", 30),
                batch_size = configuration.GetValue("TelegramStatus:AutoRefreshBatchSize", 3),
                min_age_minutes = configuration.GetValue("TelegramStatus:AutoRefreshMinAgeMinutes", 10),
                delay_ms = configuration.GetValue("TelegramStatus:AutoRefreshDelayMs", 5000)
            },
            logging = new
            {
                enabled = configuration.GetValue("Serilog:Enabled", false),
                level = configuration["Serilog:MinimumLevel:Default"] ?? "Information",
                retention_days = configuration.GetValue("Serilog:RetainedFileCountLimit", 30)
            },
            telegram_api = new
            {
                official_api_enabled = TelegramApiProfilePool.IsOfficialApiEnabled(configuration),
                has_usable_api = hasUsableApi,
                default_device_profile_key = TelegramDeviceProfileCatalog.ResolveDefaultKey(configuration)
            },
            global_proxy = new
            {
                enabled = globalProxyEnabled,
                source_mode = globalProxySource,
                proxy_id = globalProxyId,
                proxy_name = globalProxyName,
                proxy_kind = globalProxyKind
            },
            system = new
            {
                version = VersionService.Version,
                runtime = ".NET 8.0",
                database = "SQLite"
            }
        };
    }

    private static async Task<object> ListModulesAsync(OpenCall call)
    {
        var installer = call.Get<ModuleInstallerService>();
        var contributions = call.Get<ModuleContributionRegistry>();
        var overviews = await installer.GetOverviewAsync();
        var tasksByModule = contributions.Tasks
            .GroupBy(x => x.Module.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var apisByModule = contributions.ApiTypes
            .GroupBy(x => x.Module.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var pagesByModule = contributions.Pages
            .GroupBy(x => x.Module.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var navsByModule = contributions.NavItems
            .GroupBy(x => x.Module.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        return new
        {
            items = overviews.Select(module =>
            {
                tasksByModule.TryGetValue(module.Id, out var tasks);
                apisByModule.TryGetValue(module.Id, out var apis);
                pagesByModule.TryGetValue(module.Id, out var pages);
                navsByModule.TryGetValue(module.Id, out var navs);
                var manifest = module.Manifest;
                return new
                {
                    id = module.Id,
                    enabled = module.Enabled,
                    active_version = module.ActiveVersion,
                    last_good_version = module.LastGoodVersion,
                    installed_versions = module.InstalledVersions,
                    built_in = module.BuiltIn,
                    manifest_valid = manifest != null,
                    manifest = manifest == null ? (object?)null : new
                    {
                        id = manifest.Id,
                        name = manifest.Name,
                        version = manifest.Version,
                        host = new
                        {
                            min = manifest.Host?.Min,
                            max = manifest.Host?.Max
                        },
                        dependencies = manifest.Dependencies
                            .Select(d => new { id = d.Id, range = d.Range })
                            .ToList()
                    },
                    capabilities = new
                    {
                        tasks = (tasks ?? []).Select(x => new
                        {
                            task_type = x.Definition.TaskType,
                            display_name = x.Definition.DisplayName,
                            description = x.Definition.Description,
                            category = x.Definition.Category,
                            execution_kind = x.Definition.ExecutionKind,
                            icon = x.Definition.Icon,
                            can_create = x.CanCreate,
                            order = x.Definition.Order,
                            task_center = new
                            {
                                can_pause = x.Definition.TaskCenter?.CanPause ?? false,
                                can_resume = x.Definition.TaskCenter?.CanResume ?? false,
                                can_edit = x.Definition.TaskCenter?.CanEdit ?? false,
                                can_rerun = x.Definition.TaskCenter?.CanRerun ?? false,
                                auto_pause_before_edit = x.Definition.TaskCenter?.AutoPauseBeforeEdit ?? false
                            }
                        }).ToList(),
                        apis = (apis ?? []).Select(x => new
                        {
                            type = x.Definition.Type,
                            display_name = x.Definition.DisplayName,
                            description = x.Definition.Description,
                            route = x.Definition.Route,
                            order = x.Definition.Order
                        }).ToList(),
                        pages = (pages ?? []).Select(x => new
                        {
                            key = x.Definition.Key,
                            title = x.Definition.Title,
                            icon = x.Definition.Icon,
                            group = x.Definition.Group,
                            order = x.Definition.Order
                        }).ToList(),
                        nav_items = (navs ?? []).Select(x => new
                        {
                            title = x.Definition.Title,
                            href = x.Definition.Href,
                            icon = x.Definition.Icon,
                            group = x.Definition.Group,
                            order = x.Definition.Order
                        }).ToList()
                    }
                };
            }).ToList()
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

    private static object MapProxy(
        OutboundProxy proxy,
        bool isGlobal,
        int globalAccountCount,
        int accountCount)
    {
        var category = proxy.Category;
        return new
        {
            id = proxy.Id,
            name = proxy.Name,
            kind = proxy.Kind,
            protocol = proxy.Protocol,
            host = proxy.Host,
            port = proxy.Port,
            has_password = !string.IsNullOrWhiteSpace(proxy.Password),
            has_secret = !string.IsNullOrWhiteSpace(proxy.Secret),
            resin_platform = proxy.ResinPlatform,
            has_resin_admin_token = !string.IsNullOrWhiteSpace(proxy.ResinAdminToken),
            is_enabled = proxy.IsEnabled,
            test_status = proxy.TestStatus,
            last_latency_ms = proxy.LastLatencyMs,
            egress_ip = proxy.EgressIp,
            egress_country = proxy.EgressCountry,
            egress_city = proxy.EgressCity,
            egress_isp = proxy.EgressIsp,
            warp_status = proxy.WarpProfile?.WarpStatus,
            warp_runtime_status = proxy.WarpProfile?.Status,
            warp_consecutive_failures = proxy.WarpProfile?.ConsecutiveFailures ?? 0,
            warp_last_recovery_attempt_at_utc = proxy.WarpProfile?.LastRecoveryAttemptAtUtc,
            warp_last_recovered_at_utc = proxy.WarpProfile?.LastRecoveredAtUtc,
            warp_recovery_count = proxy.WarpProfile?.RecoveryCount ?? 0,
            last_tested_at_utc = proxy.LastTestedAtUtc,
            first_bound_at_utc = proxy.FirstBoundAtUtc,
            account_count = accountCount,
            category = category == null ? (object?)null : new
            {
                id = category.Id,
                name = category.Name,
                color = category.Color,
                description = category.Description
            },
            is_global = isGlobal,
            is_in_use = isGlobal || accountCount > 0,
            usage_count = accountCount + (isGlobal ? globalAccountCount : 0),
            created_at_utc = proxy.CreatedAtUtc,
            updated_at_utc = proxy.UpdatedAtUtc
        };
    }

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
