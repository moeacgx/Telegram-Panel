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
        yield return new("telegram_tasks", "GET", "/tasks", "tasks:read", "列出本令牌的任务",
            [new("limit", "integer", "最多 100 条", false), new("before_id", "integer", "按任务 ID 向前翻页", false)], ListAsync);
        OpenField[] task = [new("task_id", "string", "任务 ID")];
        yield return new("telegram_task_status", "GET", "/tasks/{task_id}", "tasks:read", "查看任务结果", task,
            async c => Describe(await FindAsync(c)));
        foreach (var (action, label) in new[] { ("pause", "暂停"), ("resume", "恢复"), ("cancel", "取消") })
            yield return new("telegram_task_" + action, "POST", "/tasks/{task_id}/" + action, "tasks:" + action,
                label + "本令牌的任务", task, c => ChangeAsync(c, action));
    }

    private static IQueryable<BatchTask> Owned(AppDbContext db, string tokenId)
    {
        var prefix = "{\"TokenId\":\"" + tokenId + "\",";
        return db.BatchTasks.AsNoTracking().Where(t => t.TaskType == BatchTaskTypes.OpenApiCreate
            && t.Config != null && t.Config.StartsWith(prefix));
    }

    public static Task<int> CancelPendingAsync(AppDbContext db, string tokenId) =>
        Owned(db, tokenId).Where(t => t.Status == "pending" || t.Status == "paused" || t.Status == "pausing")
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, "canceled")
                .SetProperty(t => t.CompletedAt, DateTime.UtcNow).SetProperty(t => t.NextEligibleAtUtc, (DateTime?)null));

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
        var task = await call.Get<BatchTaskManagementService>().CreateTaskAsync(new BatchTask
        {
            Name = $"开放接口 · {(kind == "channel" ? "频道" : "群组")} · {title[..Math.Min(title.Length, 70)]}",
            TaskType = BatchTaskTypes.OpenApiCreate, OwnerModuleId = "builtin.tasks", Total = 1,
            Config = JsonSerializer.Serialize(config), NextEligibleAtUtc = at.UtcDateTime
        });
        if (call.Get<OpenTokenStore>().Active(call.TokenId) == null)
        {
            await CancelPendingAsync(call.Get<AppDbContext>(), call.TokenId);
            throw new OpenApiException(401, "token_revoked", "令牌已撤销");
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

    private static async Task<object> ListAsync(OpenCall call)
    {
        var before = call.Number("before_id", int.MaxValue);
        var limit = call.Number("limit", 20);
        if (limit is < 1 or > 100) throw OpenCall.Invalid("limit 必须在 1 至 100 之间");
        var tasks = await Owned(call.Get<AppDbContext>(), call.TokenId).Where(t => t.Id < before)
            .OrderByDescending(t => t.Id).Take(limit).ToListAsync(call.CancellationToken);
        return new { tasks = tasks.Select(Describe).ToArray() };
    }

    private static async Task<BatchTask> FindAsync(OpenCall call)
    {
        if (!int.TryParse(call.Text("task_id"), out var id) || id < 1) throw OpenCall.Invalid("任务 ID 无效");
        return await Owned(call.Get<AppDbContext>(), call.TokenId).FirstOrDefaultAsync(t => t.Id == id, call.CancellationToken)
            ?? throw new OpenApiException(404, "task_not_found", "找不到可访问的任务");
    }

    private static async Task<object> ChangeAsync(OpenCall call, string action)
    {
        var task = await FindAsync(call);
        var query = Owned(call.Get<AppDbContext>(), call.TokenId).Where(t => t.Id == task.Id);
        var count = action switch
        {
            "resume" => await query.Where(t => t.Status == "paused").ExecuteUpdateAsync(s =>
                s.SetProperty(t => t.Status, "pending"), call.CancellationToken),
            "pause" => await query.Where(t => t.Status == "pending").ExecuteUpdateAsync(s =>
                s.SetProperty(t => t.Status, "paused"), call.CancellationToken),
            _ => await query.Where(t => t.Status == "pending" || t.Status == "paused").ExecuteUpdateAsync(s =>
                s.SetProperty(t => t.Status, "canceled").SetProperty(t => t.CompletedAt, DateTime.UtcNow)
                    .SetProperty(t => t.NextEligibleAtUtc, (DateTime?)null), call.CancellationToken)
        };
        if (count == 0) throw new OpenApiException(409, "invalid_task_state", "任务已执行或状态已变化，请刷新后重试");
        return Describe(await FindAsync(call));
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
