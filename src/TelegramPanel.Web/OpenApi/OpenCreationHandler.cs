using System.Text.Json;
using TelegramPanel.Core.BatchTasks;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Services;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TelegramPanel.Modules;

namespace TelegramPanel.Web.OpenApi;

internal sealed class OpenCreationHandler : IModuleTaskHandler
{
    public string TaskType => BatchTaskTypes.OpenApiCreate;

    public async Task ExecuteAsync(IModuleTaskExecutionHost host, CancellationToken cancellationToken)
    {
        var tasks = host.Services.GetRequiredService<BatchTaskManagementService>();
        var request = JsonSerializer.Deserialize<OpenCreation>(host.Config!)!;
        if (request.TelegramId.HasValue)
        {
            await host.UpdateProgressAsync(1, 0, cancellationToken);
            return;
        }
        try
        {
            if (request.Started)
                throw new OpenApiException(409, "outcome_unknown", "上次执行中断，请先检查 Telegram 是否已创建");
            var db = host.Services.GetRequiredService<AppDbContext>();
            var store = host.Services.GetRequiredService<OpenTokenStore>();
            var active = store.Active(request.TokenId);
            var token = active == null ? null : (await store.AuthorizeAsync(active, db, cancellationToken))?.Token;
            if (token == null || !token.Bindings!.TryGetValue(request.Account, out var telegramUserId) || !token.Scopes.Contains(request.Scope))
            {
                await tasks.CancelTaskAsync(host.TaskId);
                return;
            }
            await OpenTaskOperations.CheckAccountAsync(db, host.Services.GetRequiredService<AccountRiskService>(),
                request, telegramUserId, cancellationToken);
            if (!await host.IsStillRunningAsync(cancellationToken)) return;
            // 在调用 Telegram 之前记录执行状态，重启恢复时避免重复创建。
            request = request with { Started = true };
            await tasks.UpdateTaskConfigAsync(host.TaskId, JsonSerializer.Serialize(request));
            cancellationToken.ThrowIfCancellationRequested();
            var current = store.Active(request.TokenId);
            if (current == null || !current.Scopes.Contains(request.Scope)
                || current.Bindings?.GetValueOrDefault(request.Account) != telegramUserId)
            {
                await tasks.CancelTaskAsync(host.TaskId);
                return;
            }
            var resource = request.Kind == "channel" ? await CreateChannelAsync(host.Services, request)
                : await CreateGroupAsync(host.Services, request);
            request = request with { ResourceId = resource.Id, TelegramId = resource.TelegramId };
            await tasks.UpdateTaskConfigAsync(host.TaskId, JsonSerializer.Serialize(request));
            await host.UpdateProgressAsync(1, 0, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            var message = e is OpenApiException ? e.Message : "创建失败或结果未确认，请检查账号状态和 Telegram 中的实际结果";
            await tasks.UpdateTaskConfigAsync(host.TaskId, JsonSerializer.Serialize(request with { Error = message }));
            await host.UpdateProgressAsync(0, 1, cancellationToken);
            await tasks.TryFailTaskTransitionAsync(host.TaskId, "running", message, DateTime.UtcNow, cancellationToken);
        }
    }

    private static async Task<(int Id, long TelegramId)> CreateChannelAsync(IServiceProvider services, OpenCreation request)
    {
        var manager = services.GetRequiredService<ChannelManagementService>();
        var info = await services.GetRequiredService<IChannelService>()
            .CreateChannelAsync(request.Account, request.Title, request.About, isPublic: false);
        var now = DateTime.UtcNow;
        var saved = await manager.CreateOrUpdateChannelAsync(new Channel
        {
            TelegramId = info.TelegramId, AccessHash = info.AccessHash, Title = request.Title,
            About = request.About, CreatorAccountId = request.Account, IsBroadcast = true,
            MemberCount = info.MemberCount, CreatedAt = info.CreatedAt ?? now, SystemCreatedAtUtc = now, SyncedAt = now
        });
        await manager.UpsertAccountChannelAsync(request.Account, saved.Id, true, true, now);
        return (saved.Id, saved.TelegramId);
    }

    private static async Task<(int Id, long TelegramId)> CreateGroupAsync(IServiceProvider services, OpenCreation request)
    {
        var manager = services.GetRequiredService<GroupManagementService>();
        var info = await services.GetRequiredService<IGroupService>()
            .CreatePrivateGroupAsync(request.Account, request.Title, request.About);
        var now = DateTime.UtcNow;
        var saved = await manager.CreateOrUpdateGroupAsync(new Group
        {
            TelegramId = info.TelegramId, AccessHash = info.AccessHash, Title = request.Title,
            About = request.About, CreatorAccountId = request.Account, MemberCount = Math.Max(1, info.MemberCount),
            CreatedAt = info.CreatedAt ?? now, SystemCreatedAtUtc = now, SyncedAt = now
        });
        await manager.UpsertAccountGroupAsync(request.Account, saved.Id, true, true, now);
        return (saved.Id, saved.TelegramId);
    }
}
