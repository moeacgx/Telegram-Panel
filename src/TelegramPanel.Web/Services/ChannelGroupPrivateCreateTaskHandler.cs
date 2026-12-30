using System.Text.Json;
using TelegramPanel.Core.BatchTasks;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Services;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TelegramPanel.Modules;
using Regex = System.Text.RegularExpressions.Regex;
using RegexOptions = System.Text.RegularExpressions.RegexOptions;

namespace TelegramPanel.Web.Services;

/// <summary>
/// 自动创建私密频道/群组任务处理器。
/// </summary>
public sealed class ChannelGroupPrivateCreateTaskHandler : IModuleTaskHandler
{
    internal const int MaxRecentFailures = 20;
    internal const int MaxFailureReasonLength = 500;

    private static readonly JsonSerializerOptions PersistedConfigJsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly Regex UriUserInfoPattern = new(
        @"(?<scheme>\b(?:https?|socks4a?|socks5h?|mtproto)://)[^@\s/]+@",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex SecretAssignmentPattern = new(
        @"\b(?<name>password|passwd|token|secret|api[_-]?hash)\s*[:=]\s*[^\s,;]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public string TaskType => BatchTaskTypes.ChannelGroupPrivateCreate;

    public async Task ExecuteAsync(IModuleTaskExecutionHost host, CancellationToken cancellationToken)
    {
        var config = Deserialize(host.Config);
        Validate(config);

        var db = host.Services.GetRequiredService<AppDbContext>();
        var channelManagement = host.Services.GetRequiredService<ChannelManagementService>();
        var groupManagement = host.Services.GetRequiredService<GroupManagementService>();
        var channelService = host.Services.GetRequiredService<IChannelService>();
        var groupService = host.Services.GetRequiredService<IGroupService>();
        var taskManagement = host.Services.GetRequiredService<BatchTaskManagementService>();
        var templateRendering = host.Services.GetRequiredService<TemplateRenderingService>();
        var assetStorage = host.Services.GetRequiredService<ImageAssetStorageService>();
        var logger = host.Services.GetRequiredService<ILogger<ChannelGroupPrivateCreateTaskHandler>>();

        var accounts = await ChannelGroupTaskQueries.SelectedAccountsAsync(
            db, config.CategoryIds, config.AccountNumbers, cancellationToken);

        var created = 0;
        var failed = 0;
        var createChannels = config.CreateType == ChannelGroupAutomationTaskObjectTypes.Channel;
        var systemCreatedCountByAccount = await ChannelGroupTaskQueries.CountByCreatorAsync(
            db, accounts, createChannels, publicOnly: false, cancellationToken);

        foreach (var accountId in accounts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await host.IsStillRunningAsync(cancellationToken))
                return;

            var createdCount = systemCreatedCountByAccount.TryGetValue(accountId, out var current) ? current : 0;
            var processedForAccount = 0;
            while (processedForAccount < config.PerAccountBatchSize && createdCount < config.SystemCreatedLimit)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await host.IsStillRunningAsync(cancellationToken))
                    return;

                var attemptedTitle = string.Empty;
                try
                {
                    attemptedTitle = (await templateRendering.RenderTextTemplateAsync(config.TitleTemplate, cancellationToken)).Trim();
                    if (attemptedTitle.Length == 0)
                        throw new InvalidOperationException("标题模板解析结果为空");

                    if (createChannels)
                    {
                        var info = await channelService.CreateChannelAsync(accountId, attemptedTitle, string.Empty, isPublic: false);
                        var now = DateTime.UtcNow;
                        var channel = new Channel
                        {
                            TelegramId = info.TelegramId,
                            AccessHash = info.AccessHash,
                            Title = attemptedTitle,
                            Username = null,
                            IsBroadcast = true,
                            MemberCount = info.MemberCount,
                            About = string.Empty,
                            CreatorAccountId = accountId,
                            GroupId = config.ChannelGroupId,
                            CreatedAt = info.CreatedAt ?? now,
                            SystemCreatedAtUtc = now,
                            SyncedAt = now
                        };
                        var saved = await channelManagement.CreateOrUpdateChannelAsync(channel);
                        await channelManagement.UpsertAccountChannelAsync(accountId, saved.Id, true, true, now);
                        await ApplyAvatarIfNeededAsync(config, saved.TelegramId, isChannel: true, accountId, templateRendering, assetStorage, channelService, groupService, cancellationToken);
                    }
                    else
                    {
                        var info = await groupService.CreateGroupAsync(accountId, attemptedTitle, string.Empty, isPublic: false, username: null);
                        var now = DateTime.UtcNow;
                        var group = new Group
                        {
                            TelegramId = info.TelegramId,
                            AccessHash = info.AccessHash,
                            Title = attemptedTitle,
                            Username = null,
                            MemberCount = Math.Max(info.MemberCount, 1),
                            About = string.Empty,
                            CreatorAccountId = accountId,
                            CategoryId = config.GroupCategoryId,
                            CreatedAt = info.CreatedAt ?? now,
                            SystemCreatedAtUtc = now,
                            SyncedAt = now
                        };
                        var saved = await groupManagement.CreateOrUpdateGroupAsync(group);
                        await groupManagement.UpsertAccountGroupAsync(accountId, saved.Id, true, true, now);
                        await ApplyAvatarIfNeededAsync(config, saved.TelegramId, isChannel: false, accountId, templateRendering, assetStorage, channelService, groupService, cancellationToken);
                    }

                    processedForAccount++;
                    createdCount++;
                    systemCreatedCountByAccount[accountId] = createdCount;
                    created++;
                    await host.UpdateProgressAsync(created, failed, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    processedForAccount++;
                    created++;
                    failed++;
                    RecordFailure(config, accountId, config.CreateType, attemptedTitle, ex.Message);
                    logger.LogWarning(
                        ex,
                        "自动创建私密{TargetType}失败，任务 {TaskId}，账号 {AccountId}",
                        string.Equals(config.CreateType, ChannelGroupAutomationTaskObjectTypes.Group, StringComparison.OrdinalIgnoreCase) ? "群组" : "频道",
                        host.TaskId,
                        accountId);
                    await taskManagement.UpdateTaskConfigAsync(host.TaskId, SerializeConfig(config));
                    await host.UpdateProgressAsync(created, failed, cancellationToken);
                    if (TelegramRpcErrorTranslator.IsFloodWait(ex))
                        break;
                }

                if (processedForAccount < config.PerAccountBatchSize && createdCount < config.SystemCreatedLimit)
                {
                    var continued = await ChannelGroupTaskDelayHelper.DelayAsync(
                        host,
                        config.MinDelaySeconds,
                        config.MaxDelaySeconds,
                        config.JitterPercent,
                        cancellationToken);
                    if (!continued)
                        return;
                }
            }
        }

        await taskManagement.UpdateTaskDraftAsync(host.TaskId, created, SerializeConfig(config));
    }

    private static async Task ApplyAvatarIfNeededAsync(
        ChannelGroupPrivateCreateTaskConfig config,
        long telegramId,
        bool isChannel,
        int accountId,
        TemplateRenderingService templateRendering,
        ImageAssetStorageService assetStorage,
        IChannelService channelService,
        IGroupService groupService,
        CancellationToken cancellationToken)
    {
        if (string.Equals(config.AvatarSource, ChannelGroupAutomationAvatarSourceModes.None, StringComparison.OrdinalIgnoreCase))
            return;

        StoredImageAssetInfo? asset = null;
        if (string.Equals(config.AvatarSource, ChannelGroupAutomationAvatarSourceModes.Fixed, StringComparison.OrdinalIgnoreCase))
        {
            var path = (config.FixedAvatarAssetPath ?? string.Empty).Trim();
            if (path.Length == 0)
                throw new InvalidOperationException("固定头像路径为空");
            asset = new StoredImageAssetInfo(path, Path.GetFileName(path));
        }
        else if (string.Equals(config.AvatarSource, ChannelGroupAutomationAvatarSourceModes.Dictionary, StringComparison.OrdinalIgnoreCase))
        {
            asset = await templateRendering.ResolveImageTemplateAsync(config.AvatarDictionaryToken ?? string.Empty, cancellationToken);
        }

        if (asset == null)
            return;

        await using var stream = await assetStorage.OpenReadAsync(asset.AssetPath, cancellationToken);
        if (isChannel)
            await channelService.SetChannelPhotoAsync(accountId, telegramId, stream, asset.FileName, cancellationToken);
        else
            await groupService.SetGroupPhotoAsync(accountId, telegramId, stream, asset.FileName, cancellationToken);
    }

    private static ChannelGroupPrivateCreateTaskConfig Deserialize(string? config)
    {
        if (string.IsNullOrWhiteSpace(config))
            throw new InvalidOperationException("任务配置为空");

        return JsonSerializer.Deserialize<ChannelGroupPrivateCreateTaskConfig>(config)
               ?? throw new InvalidOperationException("任务配置解析失败");
    }

    private static void Validate(ChannelGroupPrivateCreateTaskConfig config)
    {
        config.CategoryIds = (config.CategoryIds ?? new List<int>())
            .Where(x => x > 0)
            .Distinct()
            .ToList();
        config.AccountNumbers = (config.AccountNumbers ?? new List<int>())
            .Where(x => x > 0)
            .Distinct()
            .ToList();
        if (config.CategoryIds.Count == 0 && config.AccountNumbers.Count == 0)
            throw new InvalidOperationException("请至少选择账号分类或填写账号编号");

        config.CreateType = string.Equals(config.CreateType, ChannelGroupAutomationTaskObjectTypes.Group, StringComparison.OrdinalIgnoreCase)
            ? ChannelGroupAutomationTaskObjectTypes.Group
            : ChannelGroupAutomationTaskObjectTypes.Channel;

        config.TitleTemplate = (config.TitleTemplate ?? string.Empty).Trim();
        if (config.TitleTemplate.Length == 0)
            throw new InvalidOperationException("标题模板不能为空");

        config.SystemCreatedLimit = Math.Max(1, config.SystemCreatedLimit);
        config.PerAccountBatchSize = Math.Max(1, config.PerAccountBatchSize);
        config.MinDelaySeconds = ChannelGroupTaskDelayHelper.NormalizeMinDelay(config.MinDelaySeconds);
        config.MaxDelaySeconds = ChannelGroupTaskDelayHelper.NormalizeMaxDelay(config.MinDelaySeconds, config.MaxDelaySeconds);
        config.JitterPercent = ChannelGroupTaskDelayHelper.NormalizeJitterPercent(config.JitterPercent);
        config.AvatarSource = NormalizeAvatarSource(config.AvatarSource);
        config.RecentFailures ??= new List<ChannelGroupAutomationTaskRuntimeFailure>();
    }

    internal static void RecordFailure(
        ChannelGroupPrivateCreateTaskConfig config,
        int accountId,
        string? targetType,
        string? target,
        string? reason,
        DateTime? timeUtc = null)
    {
        config.RecentFailures ??= new List<ChannelGroupAutomationTaskRuntimeFailure>();
        config.RecentFailures.Add(new ChannelGroupAutomationTaskRuntimeFailure
        {
            TimeUtc = timeUtc ?? DateTime.UtcNow,
            AccountId = accountId,
            TargetType = string.Equals(targetType, ChannelGroupAutomationTaskObjectTypes.Group, StringComparison.OrdinalIgnoreCase)
                ? ChannelGroupAutomationTaskObjectTypes.Group
                : ChannelGroupAutomationTaskObjectTypes.Channel,
            Target = string.IsNullOrWhiteSpace(target) ? "-" : target.Trim(),
            Reason = NormalizeFailureReason(reason)
        });

        if (config.RecentFailures.Count > MaxRecentFailures)
        {
            config.RecentFailures.RemoveRange(
                0,
                config.RecentFailures.Count - MaxRecentFailures);
        }
    }

    internal static string NormalizeFailureReason(string? reason)
    {
        var normalized = (reason ?? string.Empty)
            .Replace("\r\n", " ")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (normalized.Length == 0)
            return "失败";
        normalized = UriUserInfoPattern.Replace(normalized, "${scheme}***@");
        normalized = SecretAssignmentPattern.Replace(normalized, "${name}=***");
        return normalized.Length <= MaxFailureReasonLength
            ? normalized
            : normalized[..MaxFailureReasonLength];
    }

    internal static string SerializeConfig(ChannelGroupPrivateCreateTaskConfig config) =>
        JsonSerializer.Serialize(config, PersistedConfigJsonOptions);

    private static string NormalizeAvatarSource(string? value)
    {
        return string.Equals((value ?? string.Empty).Trim(), ChannelGroupAutomationAvatarSourceModes.Fixed, StringComparison.OrdinalIgnoreCase)
            ? ChannelGroupAutomationAvatarSourceModes.Fixed
            : string.Equals((value ?? string.Empty).Trim(), ChannelGroupAutomationAvatarSourceModes.Dictionary, StringComparison.OrdinalIgnoreCase)
                ? ChannelGroupAutomationAvatarSourceModes.Dictionary
                : ChannelGroupAutomationAvatarSourceModes.None;
    }
}
