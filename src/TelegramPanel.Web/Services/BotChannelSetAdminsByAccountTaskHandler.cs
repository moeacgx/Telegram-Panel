using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TelegramPanel.Core.BatchTasks;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Services;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data.Entities;
using TelegramPanel.Modules;

namespace TelegramPanel.Web.Services;

public sealed class BotChannelSetAdminsByAccountTaskHandler : IModuleTaskHandler
{
    public string TaskType => BatchTaskTypes.BotChannelSetAdminsByAccount;

    public async Task ExecuteAsync(IModuleTaskExecutionHost host, CancellationToken cancellationToken)
    {
        var logger = host.Services.GetRequiredService<ILogger<BotChannelSetAdminsByAccountTaskHandler>>();
        var taskManagement = host.Services.GetRequiredService<BatchTaskManagementService>();
        var accountManagement = host.Services.GetRequiredService<AccountManagementService>();
        var channelService = host.Services.GetRequiredService<IChannelService>();
        var botTelegram = host.Services.GetRequiredService<BotTelegramService>();
        var accountTools = host.Services.GetRequiredService<AccountTelegramToolsService>();

        var config = DeserializeConfig(host.Config);
        ValidateConfig(config);

        var channels = config.Channels
            .Where(x => x != null && x.TelegramId != 0)
            .GroupBy(x => x.TelegramId)
            .Select(x => x.First())
            .ToList();
        var usernames = config.Usernames
            .Select(x => (x ?? string.Empty).Trim().TrimStart('@'))
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (channels.Count == 0 || usernames.Count == 0)
            throw new InvalidOperationException("任务缺少有效的频道或用户名");

        var accounts = new BotChannelAdminAccounts(await accountManagement.GetActiveAccountsAsync());
        var botManagement = host.Services.GetRequiredService<BotManagementService>();
        var boundIds = (await botManagement.GetChannelsAsync(config.BotId)).Select(x => x.TelegramId).ToHashSet();

        var completed = 0;
        var failed = 0;
        var failures = new List<BotAdminTaskFailureItem>();
        var joinTried = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            foreach (var channel in channels)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await host.IsStillRunningAsync(cancellationToken))
                {
                    config.Canceled = true;
                    break;
                }

                var (executorId, reason) = await ResolveExecutorAsync(channel);
                if (!executorId.HasValue)
                {
                    completed += usernames.Count;
                    failed += usernames.Count;

                    failures.Add(new BotAdminTaskFailureItem
                    {
                        ChannelTelegramId = channel.TelegramId,
                        ChannelTitle = NormalizeChannelTitle(channel),
                        Reason = NormalizeReason(reason ?? "无可用执行账号")
                    });

                    await host.UpdateProgressAsync(completed, failed, cancellationToken);
                    continue;
                }

                foreach (var username in usernames)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!await host.IsStillRunningAsync(cancellationToken))
                    {
                        config.Canceled = true;
                        break;
                    }

                    try
                    {
                        await SetAdminAsync(channel, executorId.Value, username);
                    }
                    catch (Exception ex)
                        when (!joinTried.Contains($"{executorId.Value}:{channel.TelegramId}")
                              && BotChannelJoinRetryHelper.LooksLikeChannelNotFound(ex.Message))
                    {
                        var key = $"{executorId.Value}:{channel.TelegramId}";
                        joinTried.Add(key);

                        var joinFailures = new List<string>();
                        var joined = await BotChannelJoinRetryHelper.TryJoinChannelAsync(
                            botTelegram,
                            accountTools,
                            config.BotId,
                            executorId.Value,
                            new BotChannel
                            {
                                TelegramId = channel.TelegramId,
                                Title = NormalizeChannelTitle(channel)
                            },
                            joinFailures,
                            cancellationToken);

                        foreach (var joinFailure in joinFailures)
                        {
                            failures.Add(new BotAdminTaskFailureItem
                            {
                                ChannelTelegramId = channel.TelegramId,
                                ChannelTitle = NormalizeChannelTitle(channel),
                                Username = username,
                                Reason = TrimJoinFailurePrefix(joinFailure, NormalizeChannelTitle(channel))
                            });
                        }

                        if (!joined)
                        {
                            failed++;
                            if (joinFailures.Count == 0)
                            {
                                failures.Add(new BotAdminTaskFailureItem
                                {
                                    ChannelTelegramId = channel.TelegramId,
                                    ChannelTitle = NormalizeChannelTitle(channel),
                                    Username = username,
                                    Reason = NormalizeReason(ex.Message)
                                });
                            }
                        }
                        else
                        {
                            try
                            {
                                await SetAdminAsync(channel, executorId.Value, username);
                            }
                            catch (Exception ex2)
                            {
                                failed++;
                                failures.Add(new BotAdminTaskFailureItem
                                {
                                    ChannelTelegramId = channel.TelegramId,
                                    ChannelTitle = NormalizeChannelTitle(channel),
                                    Username = username,
                                    Reason = NormalizeReason(ex2.Message)
                                });
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        failures.Add(new BotAdminTaskFailureItem
                        {
                            ChannelTelegramId = channel.TelegramId,
                            ChannelTitle = NormalizeChannelTitle(channel),
                            Username = username,
                            Reason = NormalizeReason(ex.Message)
                        });
                    }
                    finally
                    {
                        completed++;
                    }

                    await host.UpdateProgressAsync(completed, failed, cancellationToken);

                    var wait = config.DelayMs;
                    if (wait < 0) wait = 0;
                    if (wait > 30000) wait = 30000;
                    var jitter = Random.Shared.Next(500, 1000);
                    await Task.Delay(TimeSpan.FromMilliseconds(wait + jitter), cancellationToken);
                }
            }
        }
        catch (Exception ex)
        {
            config.Error = ex.Message;
            config.Failures = failures;
            config.FailureLines = BotAdminTaskFailureFormatter.BuildLines(failures);
            await taskManagement.UpdateTaskConfigAsync(host.TaskId, SerializeIndented(config));
            throw;
        }

        config.Failures = failures;
        config.FailureLines = BotAdminTaskFailureFormatter.BuildLines(failures);
        await taskManagement.UpdateTaskConfigAsync(host.TaskId, SerializeIndented(config));

        async Task<(int? ExecutorId, string? Reason)> ResolveExecutorAsync(BotTaskChannelItem channel)
        {
            if (!boundIds.Contains(channel.TelegramId)) return (null, "频道已解除机器人绑定");
            try
            {
                var admins = await botTelegram.GetChatAdminsAsync(config.BotId, channel.TelegramId, cancellationToken);
                var (account, grant) = accounts.Resolve(admins, channel.ExecutorAccountId ?? config.SelectedAccountId);
                if (account == null) return (null, grant.Error);
                if (channel.ExecutorAccountId.HasValue && grant.Validate((AdminRights)config.Rights) is { } error)
                    return (null, error);
                return (account.Id, null);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("复核频道 {ChannelId} 的管理员权限失败：{ErrorType}", channel.TelegramId, ex.GetType().Name);
                return (null, "无法复核管理员权限，请检查机器人和执行账号后重试");
            }
        }

        async Task SetAdminAsync(BotTaskChannelItem channel, int executorId, string username)
        {
            var requested = (AdminRights)config.Rights;
            // 旧任务没有逐频道确认的执行账号，继续使用创建时的授权规则。
            if (!channel.ExecutorAccountId.HasValue)
            {
                if (!await channelService.SetAdminAsync(executorId, channel.TelegramId, username, requested, config.AdminTitle))
                    throw new InvalidOperationException("设置管理员失败");
                return;
            }

            var grant = await channelService.SetAdminAndVerifyAsync(
                executorId, channel.TelegramId, username, requested, config.AdminTitle);
            if (grant.Rights is { } actual && (requested & ~actual) != 0)
                throw new InvalidOperationException("部分管理员权限未生效，请核对频道管理员列表");
        }
    }

    private static BotChannelSetAdminsByAccountTaskConfig DeserializeConfig(string? rawConfig)
    {
        var raw = (rawConfig ?? string.Empty).Trim();
        if (raw.Length == 0)
            throw new InvalidOperationException("任务缺少 Config");

        try
        {
            return JsonSerializer.Deserialize<BotChannelSetAdminsByAccountTaskConfig>(raw)
                   ?? throw new InvalidOperationException("任务 Config JSON 为空");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"任务 Config JSON 无效：{ex.Message}");
        }
    }

    private static void ValidateConfig(BotChannelSetAdminsByAccountTaskConfig config)
    {
        if (config.BotId <= 0)
            throw new InvalidOperationException("任务 BotId 无效");
        if (string.IsNullOrWhiteSpace(config.AdminTitle))
            config.AdminTitle = "Admin";
        config.AdminTitle = config.AdminTitle.Trim();
        if (config.Usernames.Count == 0)
            throw new InvalidOperationException("任务缺少用户名列表");
        if (config.Channels.Count == 0)
            throw new InvalidOperationException("任务缺少频道列表");
    }

    private static string NormalizeReason(string? reason)
    {
        var text = (reason ?? string.Empty).Trim();
        return string.IsNullOrWhiteSpace(text) ? "失败" : text;
    }

    private static string NormalizeChannelTitle(BotTaskChannelItem channel)
    {
        var title = (channel.Title ?? string.Empty).Trim();
        return string.IsNullOrWhiteSpace(title) ? channel.TelegramId.ToString() : title;
    }

    private static string TrimJoinFailurePrefix(string reason, string channelTitle)
    {
        var normalized = NormalizeReason(reason);
        var prefix = $"{channelTitle}：";
        if (normalized.StartsWith(prefix, StringComparison.Ordinal))
            return normalized[prefix.Length..];
        return normalized;
    }

    private static string SerializeIndented(BotChannelSetAdminsByAccountTaskConfig config)
    {
        return JsonSerializer.Serialize(config, new JsonSerializerOptions
        {
            WriteIndented = true
        });
    }
}
