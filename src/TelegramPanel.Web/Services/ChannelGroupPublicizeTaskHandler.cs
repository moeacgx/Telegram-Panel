using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.BatchTasks;
using TelegramPanel.Core.Interfaces;
using TelegramPanel.Core.Services;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TelegramPanel.Modules;

namespace TelegramPanel.Web.Services;

/// <summary>
/// 将私密频道/群组公开化任务处理器。
/// </summary>
public sealed class ChannelGroupPublicizeTaskHandler : IModuleTaskHandler
{
    private static readonly Regex UsernameRegex = new("^[a-z][a-z0-9_]{4,31}$", RegexOptions.Compiled);

    public string TaskType => BatchTaskTypes.ChannelGroupPublicize;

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

        var accounts = await ChannelGroupTaskQueries.SelectedAccountsAsync(
            db, config.CategoryIds, config.AccountNumbers, cancellationToken);
        var publishChannels = config.TargetType == ChannelGroupAutomationTaskObjectTypes.Channel;
        var publicCounts = await ChannelGroupTaskQueries.CountByCreatorAsync(
            db, accounts, publishChannels, publicOnly: true, cancellationToken);
        var cutoff = DateTime.UtcNow.AddDays(-config.MinSystemCreatedDays);
        var processed = 0;
        var failed = 0;
        if (publishChannels)
        {
            var channels = await db.Channels
                .Where(x => x.IsBroadcast && x.CreatorAccountId.HasValue && accounts.Contains(x.CreatorAccountId.Value))
                .Where(x => string.IsNullOrWhiteSpace(x.Username) && x.GroupId == config.ChannelGroupId)
                .Where(x => x.SystemCreatedAtUtc <= cutoff)
                .OrderBy(x => x.SystemCreatedAtUtc).ThenBy(x => x.Id).ToListAsync(cancellationToken);
            var byCreator = channels.ToLookup(x => x.CreatorAccountId!.Value);
            foreach (var accountId in accounts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await host.IsStillRunningAsync(cancellationToken))
                    return;

                var publicCount = publicCounts.GetValueOrDefault(accountId);
                var candidates = byCreator[accountId];

                var processedForAccount = 0;
                foreach (var channel in candidates)
                {
                    if (processedForAccount >= config.PerAccountBatchSize || publicCount >= config.MaxPublicCount)
                        break;

                    try
                    {
                        var title = (await templateRendering.RenderTextTemplateAsync(config.TitleTemplate, cancellationToken)).Trim();
                        var about = string.IsNullOrWhiteSpace(config.DescriptionTemplate)
                            ? channel.About
                            : (await templateRendering.RenderTextTemplateAsync(config.DescriptionTemplate, cancellationToken)).Trim();
                        var username = NormalizeUsername(await templateRendering.RenderTextTemplateAsync(config.UsernameTemplate, cancellationToken));
                        ValidateUsername(username);

                        var titleChange = title == channel.Title ? null : title;
                        var aboutChange = about == channel.About ? null : about;
                        if (titleChange != null || aboutChange != null)
                            await channelService.UpdateChannelInfoAsync(accountId, channel.TelegramId, titleChange, aboutChange);
                        await ApplyAvatarIfNeededAsync(config, channel.TelegramId, true, accountId, templateRendering, assetStorage, channelService, groupService, cancellationToken);
                        if (!await channelService.SetChannelVisibilityAsync(accountId, channel.TelegramId, true, username))
                            throw new InvalidOperationException("公开用户名未设置成功");

                        channel.Title = title;
                        channel.About = about;
                        channel.Username = username;
                        if (config.TargetChannelGroupId.HasValue)
                            channel.GroupId = config.TargetChannelGroupId.Value > 0 ? config.TargetChannelGroupId.Value : null;
                        await channelManagement.SaveProfileChangesAsync(channel);

                        publicCount++;
                        processedForAccount++;
                        processed++;
                        await host.UpdateProgressAsync(processed, failed, cancellationToken);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        processedForAccount++;
                        processed++;
                        failed++;
                        await host.UpdateProgressAsync(processed, failed, cancellationToken);
                        if (TelegramRpcErrorTranslator.IsFloodWait(ex))
                            break;
                    }

                    if (processedForAccount < config.PerAccountBatchSize && publicCount < config.MaxPublicCount)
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
        }
        else
        {
            var groups = await db.Groups
                .Where(x => x.CreatorAccountId.HasValue && accounts.Contains(x.CreatorAccountId.Value))
                .Where(x => string.IsNullOrWhiteSpace(x.Username) && x.CategoryId == config.GroupCategoryId)
                .Where(x => x.SystemCreatedAtUtc <= cutoff)
                .OrderBy(x => x.SystemCreatedAtUtc).ThenBy(x => x.Id).ToListAsync(cancellationToken);
            var byCreator = groups.ToLookup(x => x.CreatorAccountId!.Value);
            foreach (var accountId in accounts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await host.IsStillRunningAsync(cancellationToken))
                    return;

                var publicCount = publicCounts.GetValueOrDefault(accountId);
                var candidates = byCreator[accountId];

                var processedForAccount = 0;
                foreach (var group in candidates)
                {
                    if (processedForAccount >= config.PerAccountBatchSize || publicCount >= config.MaxPublicCount)
                        break;

                    try
                    {
                        var title = (await templateRendering.RenderTextTemplateAsync(config.TitleTemplate, cancellationToken)).Trim();
                        var about = string.IsNullOrWhiteSpace(config.DescriptionTemplate)
                            ? group.About
                            : (await templateRendering.RenderTextTemplateAsync(config.DescriptionTemplate, cancellationToken)).Trim();
                        var username = NormalizeUsername(await templateRendering.RenderTextTemplateAsync(config.UsernameTemplate, cancellationToken));
                        ValidateUsername(username);

                        var titleChange = title == group.Title ? null : title;
                        var aboutChange = about == group.About ? null : about;
                        if (titleChange != null || aboutChange != null)
                            await groupService.UpdateGroupInfoAsync(accountId, group.TelegramId, titleChange, aboutChange);
                        await ApplyAvatarIfNeededAsync(config, group.TelegramId, false, accountId, templateRendering, assetStorage, channelService, groupService, cancellationToken);
                        if (!await groupService.SetGroupVisibilityAsync(accountId, group.TelegramId, true, username))
                            throw new InvalidOperationException("公开用户名未设置成功");

                        group.Title = title;
                        group.About = about;
                        group.Username = username;
                        if (config.TargetGroupCategoryId.HasValue)
                            group.CategoryId = config.TargetGroupCategoryId.Value > 0 ? config.TargetGroupCategoryId.Value : null;
                        await groupManagement.SaveProfileChangesAsync(group);

                        publicCount++;
                        processedForAccount++;
                        processed++;
                        await host.UpdateProgressAsync(processed, failed, cancellationToken);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        processedForAccount++;
                        processed++;
                        failed++;
                        await host.UpdateProgressAsync(processed, failed, cancellationToken);
                        if (TelegramRpcErrorTranslator.IsFloodWait(ex))
                            break;
                    }

                    if (processedForAccount < config.PerAccountBatchSize && publicCount < config.MaxPublicCount)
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
        }

        await taskManagement.UpdateTaskDraftAsync(host.TaskId, processed, host.Config);
    }

    private static async Task ApplyAvatarIfNeededAsync(
        ChannelGroupPublicizeTaskConfig config,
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

    private static ChannelGroupPublicizeTaskConfig Deserialize(string? config)
    {
        if (string.IsNullOrWhiteSpace(config))
            throw new InvalidOperationException("任务配置为空");

        return JsonSerializer.Deserialize<ChannelGroupPublicizeTaskConfig>(config)
               ?? throw new InvalidOperationException("任务配置解析失败");
    }

    private static void Validate(ChannelGroupPublicizeTaskConfig config)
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

        config.TargetType = string.Equals(config.TargetType, ChannelGroupAutomationTaskObjectTypes.Group, StringComparison.OrdinalIgnoreCase)
            ? ChannelGroupAutomationTaskObjectTypes.Group
            : ChannelGroupAutomationTaskObjectTypes.Channel;

        config.TitleTemplate = (config.TitleTemplate ?? string.Empty).Trim();
        config.DescriptionTemplate = (config.DescriptionTemplate ?? string.Empty).Trim();
        config.UsernameTemplate = (config.UsernameTemplate ?? string.Empty).Trim();
        if (config.TitleTemplate.Length == 0)
            throw new InvalidOperationException("标题模板不能为空");
        if (config.UsernameTemplate.Length == 0)
            throw new InvalidOperationException("公开用户名模板不能为空");

        config.MinSystemCreatedDays = Math.Max(0, config.MinSystemCreatedDays);
        config.MaxPublicCount = Math.Max(1, config.MaxPublicCount);
        config.PerAccountBatchSize = Math.Max(1, config.PerAccountBatchSize);
        config.MinDelaySeconds = ChannelGroupTaskDelayHelper.NormalizeMinDelay(config.MinDelaySeconds);
        config.MaxDelaySeconds = ChannelGroupTaskDelayHelper.NormalizeMaxDelay(config.MinDelaySeconds, config.MaxDelaySeconds);
        config.JitterPercent = ChannelGroupTaskDelayHelper.NormalizeJitterPercent(config.JitterPercent);
        config.AvatarSource = NormalizeAvatarSource(config.AvatarSource);
    }

    private static string NormalizeAvatarSource(string? value)
    {
        return string.Equals((value ?? string.Empty).Trim(), ChannelGroupAutomationAvatarSourceModes.Fixed, StringComparison.OrdinalIgnoreCase)
            ? ChannelGroupAutomationAvatarSourceModes.Fixed
            : string.Equals((value ?? string.Empty).Trim(), ChannelGroupAutomationAvatarSourceModes.Dictionary, StringComparison.OrdinalIgnoreCase)
                ? ChannelGroupAutomationAvatarSourceModes.Dictionary
                : ChannelGroupAutomationAvatarSourceModes.None;
    }

    private static string NormalizeUsername(string value)
    {
        return (value ?? string.Empty).Trim().TrimStart('@').ToLowerInvariant();
    }

    private static void ValidateUsername(string username)
    {
        if (!UsernameRegex.IsMatch(username))
            throw new InvalidOperationException("公开用户名不合法，必须为 5-32 位小写字母/数字/下划线，且以字母开头");
    }
}
