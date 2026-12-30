using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.BatchTasks;
using TelegramPanel.Core.Services;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Web.OpenApi;

// 令牌 ID 置于配置首字段，任务归属和创建参数随同一条任务记录持久化。
internal sealed record OpenCreation(string TokenId, int Account, string Kind, string Title,
    string About, DateTimeOffset At, bool Started = false, long? TelegramId = null, int? ResourceId = null,
    string? Error = null)
{
    public string Scope => Kind == "channel" ? "channels:create" : "groups:create";
}

internal static class OpenTaskOperations
{
    public static IEnumerable<OpenOperation> All()
    {
        OpenField[] create = [new("account", "integer", "授权账号 ID"), new("title", "string", "名称"),
            new("about", "string", "简介", false), new("at", "string", "带时区的 ISO 8601 时间，省略时立即入队", false)];
        yield return new("telegram_new_channel", "POST", "/accounts/{account}/channels", "channels:create",
            "立即或定时创建一个私密频道", create, c => CreateAsync(c, "channel"));
        yield return new("telegram_new_group", "POST", "/accounts/{account}/groups", "groups:create",
            "立即或定时创建一个私密群组", create, c => CreateAsync(c, "group"));
    }

    private static IQueryable<BatchTask> Owned(AppDbContext db, string tokenId)
    {
        var prefix = "{\"TokenId\":\"" + tokenId + "\",";
        return db.BatchTasks.AsNoTracking().Where(t => t.TaskType == BatchTaskTypes.OpenApiCreate
            && t.Config != null && t.Config.StartsWith(prefix));
    }

    public static async Task<int> CancelPendingAsync(AppDbContext db, string tokenId, int[]? removedAccounts = null)
    {
        var pending = Owned(db, tokenId).Where(t => t.Status == "pending" || t.Status == "paused" || t.Status == "pausing");
        if (removedAccounts != null)
        {
            var candidates = await pending.Select(t => new { t.Id, t.Config }).ToListAsync();
            var ids = candidates.Where(t => removedAccounts.Contains(JsonSerializer.Deserialize<OpenCreation>(t.Config!)!.Account))
                .Select(t => t.Id).ToArray();
            if (ids.Length == 0) return 0;
            pending = pending.Where(t => ids.Contains(t.Id));
        }
        return await pending.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, "canceled")
            .SetProperty(t => t.CompletedAt, DateTime.UtcNow).SetProperty(t => t.NextEligibleAtUtc, (DateTime?)null));
    }

    private static async Task<object> CreateAsync(OpenCall call, string kind)
    {
        if (!call.Get<IConfiguration>().GetValue("BatchTasks:Enabled", true))
            throw new OpenApiException(503, "runner_disabled", "任务执行器已关闭");
        var title = call.Text("title").Trim();
        var about = call.Text("about").Trim();
        if (title.Length > 128 || about.Length > 255)
            throw OpenCall.Invalid("名称最多 128 个字符，简介最多 255 个字符");
        var at = DateTimeOffset.UtcNow;
        var time = call.Text("at");
        if (time.Length > 0 && (!Regex.IsMatch(time, @"^\d{4}-\d\d-\d\dT\d\d:\d\d(:\d\d(\.\d{1,7})?)?(Z|[+-]\d\d:\d\d)$")
            || !DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.None, out at)
            || at <= DateTimeOffset.UtcNow))
            throw OpenCall.Invalid("at 必须是带时区的未来时间，例如 2030-01-01T09:00:00+08:00");
        var config = new OpenCreation(call.TokenId, call.AccountId, kind, title, about, at);
        await CheckAccountAsync(call.Get<AppDbContext>(), call.Get<AccountRiskService>(), config, call.TelegramUserId, call.CancellationToken);
        var tasks = call.Get<BatchTaskManagementService>();
        var task = await tasks.CreateTaskAsync(new BatchTask
        {
            Name = $"开放接口 · {(kind == "channel" ? "频道" : "群组")} · {title[..Math.Min(title.Length, 70)]}",
            TaskType = BatchTaskTypes.OpenApiCreate, OwnerModuleId = "builtin.tasks", Total = 1,
            Config = JsonSerializer.Serialize(config), NextEligibleAtUtc = at.UtcDateTime
        });
        var current = call.Get<OpenTokenStore>().Active(call.TokenId);
        if (current == null)
        {
            await CancelPendingAsync(call.Get<AppDbContext>(), call.TokenId);
            throw new OpenApiException(401, "token_revoked", "令牌已撤销");
        }
        if (current.Bindings?.GetValueOrDefault(call.AccountId) != call.TelegramUserId || !current.Scopes.Contains(config.Scope))
        {
            await tasks.CancelTaskAsync(task.Id);
            throw new OpenApiException(403, "account_denied", "任务授权已变化");
        }
        return new OpenResponse(202, Describe(task));
    }

    internal static async Task CheckAccountAsync(AppDbContext db, AccountRiskService riskService,
        OpenCreation creation, long telegramUserId, CancellationToken ct)
    {
        var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == creation.Account &&
            a.IsActive && a.UserId == telegramUserId && (a.Category == null || !a.Category.ExcludeFromOperations), ct);
        if (account == null) throw new OpenApiException(409, "account_unavailable", "账号不可用或已排除操作");
        var risk = riskService.CheckLoginDuration(account);
        if (risk.IsRisky) throw new OpenApiException(409, "account_risk", risk.Message);
    }

    private static object Describe(BatchTask task)
    {
        var c = JsonSerializer.Deserialize<OpenCreation>(task.Config!)!;
        var status = task.Status switch
        {
            "pending" when c.At > DateTimeOffset.UtcNow => "scheduled",
            "completed" => "succeeded",
            "canceled" => "cancelled",
            _ => task.Status
        };
        return new
        {
            task_id = task.Id.ToString(CultureInfo.InvariantCulture), account = c.Account, title = c.Title,
            kind = c.Kind, at = c.At, status, error = c.Error,
            telegram_id = c.TelegramId,
            channel_id = c.Kind == "channel" ? c.ResourceId : null,
            group_id = c.Kind == "group" ? c.ResourceId : null
        };
    }
}
