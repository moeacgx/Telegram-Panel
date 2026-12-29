namespace TelegramPanel.Web.OpenApi;

// 同一份成功响应定义同时用于 MCP 的 outputSchema 和 OpenAPI 3.1。
internal static class OpenMessageSchema
{
    private static readonly object Message = new
    {
        type = "object",
        required = new[] { "account", "message_id", "date", "text", "outgoing" },
        properties = new
        {
            account = new { type = "integer" },
            group = new { type = new[] { "integer", "null" } },
            group_name = new { type = new[] { "string", "null" } },
            user_id = new { type = new[] { "string", "null" } },
            message_id = new { type = "integer" },
            date = new { type = "string", format = "date-time" },
            text = new { type = "string" },
            outgoing = new { type = "boolean" },
            sender_user_id = new { type = new[] { "string", "null" } },
            sender_name = new { type = new[] { "string", "null" } },
            reply_to_message_id = new { type = new[] { "integer", "null" } },
            media_type = new { type = new[] { "string", "null" } },
            reason = new { type = new[] { "string", "null" } }
        }
    };

    public static object For(OpenOperation op)
    {
        var error = new
        {
            type = "object",
            required = new[] { "group", "error", "message", "retryable" },
            properties = new
            {
                group = new { type = "integer" },
                error = new { type = "string" },
                message = new { type = "string" },
                retryable = new { type = "boolean" },
                retry_after = new { type = "integer", minimum = 1 }
            }
        };
        var fields = new Dictionary<string, object>
        {
            ["messages"] = new { type = "array", items = Message },
            ["next_cursor"] = new { type = new[] { "string", "null" }, description = "本页处理成功后保存，原授权和条件下用 cursor 续读" },
            ["partial"] = new { type = "boolean", description = "部分授权群读取失败，请核对 errors" },
            ["errors"] = new { type = "array", items = error }
        };
        if (op.Name.EndsWith("_context", StringComparison.Ordinal))
            fields["target_message_id"] = new { type = "integer" };
        if (op.Name.EndsWith("_wait_new", StringComparison.Ordinal))
        {
            fields["timed_out"] = new { type = "boolean" };
            fields["has_more"] = new { type = "boolean" };
            fields["history_gap"] = new
            {
                type = new[] { "object", "null" },
                description = "上次定位的消息已不可见，请核对该消息与本批首条来信之间的记录",
                properties = new
                {
                    reason = new { type = "string" },
                    anchor_message_id = new { type = "integer" },
                    first_returned_message_id = new { type = new[] { "integer", "null" } }
                }
            };
        }
        return new { type = "object", required = fields.Keys.ToArray(), properties = fields };
    }
}
