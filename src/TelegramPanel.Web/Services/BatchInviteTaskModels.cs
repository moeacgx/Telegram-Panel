using System.Text.Json;
using System.Text.Json.Nodes;

namespace TelegramPanel.Web.Services;

public sealed class ChatInviteTargetItem
{
    public int Id { get; set; }
    public long TelegramId { get; set; }
    public string Title { get; set; } = "";
}

public sealed class BatchInviteTaskConfig
{
    public int AccountId { get; set; }
    public int BotId { get; set; }
    public int SelectedAccountId { get; set; }
    public int? AccountCategoryId { get; set; }
    public string AccountScopeName { get; set; } = "";
    public List<int> ExecuteAccountIds { get; set; } = new();
    public int DelayMs { get; set; } = 2000;
    public List<string> Usernames { get; set; } = new();
    public List<ChatInviteTargetItem> Targets { get; set; } = new();
    public DateTime RequestedAtUtc { get; set; } = DateTime.UtcNow;
    public List<BatchInviteTaskFailureItem>? Failures { get; set; }
    public List<string>? FailureLines { get; set; }
    public bool Canceled { get; set; }
    public string? Error { get; set; }
}

public sealed class BatchInviteTaskFailureItem
{
    public int TargetId { get; set; }
    public long TargetTelegramId { get; set; }
    public string TargetTitle { get; set; } = "";
    public int? ExecutorAccountId { get; set; }
    public string? Username { get; set; }
    public string Reason { get; set; } = "";
}

public static class BatchInviteTaskFailureFormatter
{
    private const string LegacySessionFailure = "Telegram 会话加载失败：";

    // 历史任务保存了当时生成的文案。只重建详情中的显示行，保留原始失败记录和其他配置。
    public static string? FormatDetailConfig(string? config)
    {
        if (string.IsNullOrWhiteSpace(config))
            return config;

        try
        {
            if (JsonNode.Parse(config) is not JsonObject data || data["Failures"] is not JsonArray items)
                return config;

            var failures = items.Deserialize<List<BatchInviteTaskFailureItem>>();
            if (failures == null || failures.Any(item => item is null) || !failures.Any(IsLegacySessionFailure))
                return config;

            data["FailureLines"] = JsonSerializer.SerializeToNode(BuildLines(failures));
            return data.ToJsonString();
        }
        catch (JsonException)
        {
            return config;
        }
    }

    private static bool IsLegacySessionFailure(BatchInviteTaskFailureItem item) =>
        item.Reason?.StartsWith(LegacySessionFailure, StringComparison.Ordinal) == true;

    private static string FormatReason(BatchInviteTaskFailureItem item)
    {
        var reason = item.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
            return "失败";
        if (!IsLegacySessionFailure(item))
            return reason;

        var executor = item.ExecutorAccountId is > 0 ? $"执行账号 #{item.ExecutorAccountId}" : "执行账号";
        return $"{executor} 加载 Telegram 会话失败，尚未发出邀请";
    }

    public static List<string> BuildLines(IReadOnlyList<BatchInviteTaskFailureItem> failures)
    {
        if (failures.Count == 0)
            return new List<string>();

        static string NormalizeText(string? value, string fallback)
        {
            var text = (value ?? string.Empty).Trim();
            return string.IsNullOrWhiteSpace(text) ? fallback : text;
        }

        return failures
            .GroupBy(x => new
            {
                x.TargetId,
                x.TargetTelegramId,
                Title = NormalizeText(x.TargetTitle, "未命名目标")
            })
            .OrderBy(x => x.Key.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Key.TargetId)
            .Select(group =>
            {
                var targetLabel = group.Key.TargetTelegramId == 0
                    ? group.Key.Title
                    : $"{group.Key.Title}（{group.Key.TargetTelegramId}）";
                var userSegments = group
                    .Where(x => !string.IsNullOrWhiteSpace(x.Username))
                    .GroupBy(x => "@" + x.Username!.Trim().TrimStart('@'), StringComparer.OrdinalIgnoreCase)
                    .Select(x =>
                    {
                        var reasons = x.Select(FormatReason)
                            .Distinct(StringComparer.Ordinal);
                        return $"{x.Key}（{string.Join(" / ", reasons)}）";
                    })
                    .ToList();
                var targetReasons = group
                    .Where(x => string.IsNullOrWhiteSpace(x.Username))
                    .Select(FormatReason)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var segments = new List<string>();
                if (targetReasons.Count > 0)
                    segments.Add(string.Join(" / ", targetReasons));
                if (userSegments.Count > 0)
                    segments.Add($"邀请失败：{string.Join("；", userSegments)}");
                return $"{targetLabel}：{(segments.Count == 0 ? "失败" : string.Join("；", segments))}";
            })
            .ToList();
    }
}
