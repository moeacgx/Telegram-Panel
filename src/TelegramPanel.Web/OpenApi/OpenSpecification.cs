using TelegramPanel.Web.Services;

namespace TelegramPanel.Web.OpenApi;

internal static class OpenSpecification
{
    public static object Build(OpenToken token)
    {
        var paths = OpenCatalog.All.Where(op => op.Allowed(token)).GroupBy(op => op.Path)
            .ToDictionary(group => group.Key, group => group.ToDictionary(op => op.Method.ToLowerInvariant(), Describe));
        return new
        {
            openapi = "3.1.0",
            info = new { title = "Telegram Panel 开放接口", version = VersionService.Version },
            servers = new[] { new { url = "/api/v1" } },
            components = new { securitySchemes = new { bearerAuth = new { type = "http", scheme = "bearer" } } },
            security = new[] { new { bearerAuth = Array.Empty<string>() } },
            paths
        };
    }

    private static object Describe(OpenOperation op)
    {
        bool InPath(OpenField field) => op.Path.Contains("{" + field.Name + "}", StringComparison.Ordinal);
        var parameters = op.Fields.Where(f => !op.Write || InPath(f)).Select(f => new
        {
            name = f.Name, @in = InPath(f) ? "path" : "query", required = f.Required,
            description = f.Description, schema = f.Type == "object"
                ? (object)new { type = "string", contentMediaType = "application/json" }
                : new { type = f.Type }
        });
        var accepted = op.Name is "telegram_new_channel" or "telegram_new_group";
        var success = new Dictionary<string, object>
        {
            ["description"] = accepted ? "任务已加入队列" : "操作成功"
        };
        if (op.OutputSchema != null)
            success["content"] = new Dictionary<string, object> { ["application/json"] = new { schema = op.OutputSchema } };
        var description = new Dictionary<string, object>
        {
            ["operationId"] = op.Name,
            ["summary"] = op.Description,
            ["description"] = op.Scope == "" ? "有效访问令牌" : $"需要 {op.Scope} 权限",
            ["parameters"] = parameters,
            ["responses"] = new Dictionary<string, object>
            {
                [accepted ? "202" : "200"] = success,
                ["default"] = new { description = "失败时返回 error 和 message，retryable 表示可重试，已知限流时长时附 retry_after（秒）" }
            }
        };
        if (op.Write)
            description["requestBody"] = new
            {
                required = true,
                content = new Dictionary<string, object>
                {
                    ["application/json"] = new { schema = op.Schema(op.Fields.Where(f => !InPath(f))) }
                }
            };
        return description;
    }
}
