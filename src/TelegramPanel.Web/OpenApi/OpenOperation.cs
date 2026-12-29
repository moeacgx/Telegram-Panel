using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TelegramPanel.Core.Services.Telegram;

namespace TelegramPanel.Web.OpenApi;

internal sealed record OpenError(
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("retryable")] bool Retryable,
    [property: JsonPropertyName("retry_after"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RetryAfter)
{
    [JsonPropertyName("group"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Group { get; init; }
}

internal sealed class OpenApiException(int status, string code, string message,
    bool? retryable = null, int? retryAfter = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public OpenError Body { get; } = new(code, message, retryable ?? false, retryAfter is > 0 ? retryAfter : null);

    // 单会话失败和多群汇总中的逐群错误使用同一组状态码及等待秒数。
    public static OpenApiException? FromTelegram(Exception exception, bool mutates)
    {
        if (exception.GetBaseException() is TL.RpcException rpc &&
            (rpc.Code is 420 or 429 || TelegramRpcErrorTranslator.IsFloodWait(rpc) ||
                rpc.Message.StartsWith("SLOWMODE_WAIT", StringComparison.Ordinal)))
        {
            var seconds = TelegramRpcErrorTranslator.FloodWaitSeconds(rpc);
            if (seconds == 0) TelegramRpcErrorTranslator.TryGetRpcWaitSeconds(rpc.Message, "SLOWMODE_WAIT_", out seconds);
            var wait = seconds > 0 ? $"等待 {seconds} 秒后再试" : "稍后再试";
            return new(429, "flood_wait", $"Telegram 限流，请{wait}", !mutates, seconds);
        }
        if (exception is not AgentMessageException error) return null;
        var status = error.Code switch
        {
            "message_not_found" or "chat_not_found" => 404,
            "invalid_arguments" or "invalid_query" or "invalid_text" => 400,
            "peer_unavailable" or "write_forbidden" or "telegram_forbidden" => 403,
            "account_changed" or "account_unavailable" or "chat_unavailable" or "outcome_unknown" => 409,
            "flood_wait" => 429,
            _ => 502
        };
        return new(status, error.Code, error.Message, !mutates && (status >= 500 || status == 429));
    }
}

internal sealed record OpenField(string Name, string Type, string Description, bool Required = true);

internal sealed record OpenOperation(string Name, string Method, string Path, string Scope,
    string Description, OpenField[] Fields, Func<OpenCall, Task<object>> Execute)
{
    public bool Write => Method == "POST";
    // 预览通过 POST 传递草稿，避免正文进入 URL。每次都读取最新状态，禁止重放旧预览。
    public bool Preview { get; init; }
    public bool Mutates => Write && !Preview;
    public object? OutputSchema { get; init; }
    public bool Allowed(OpenToken token) => Scope.Length == 0 || token.Scopes.Contains(Scope);

    public object Schema(IEnumerable<OpenField> fields)
    {
        var schema = new Dictionary<string, object>
        {
            ["type"] = "object",
            ["properties"] = fields.ToDictionary(f => f.Name, f => f.Type == "array"
                ? (object)new { type = f.Type, description = f.Description, items = new { type = "integer", minimum = 1 }, minItems = 1, maxItems = 500 }
                : new { type = f.Type, description = f.Description }),
            ["required"] = fields.Where(f => f.Required).Select(f => f.Name).ToArray(),
            ["additionalProperties"] = false
        };
        if (Scope is MessageScopes.Send or MessageScopes.Reply)
            schema["oneOf"] = new[] { new { required = new[] { "group" } }, new { required = new[] { "user_id" } } };
        return schema;
    }

    public object Describe() => new
    {
        name = Name, method = Method, path = Path, scope = Scope, description = Description,
        inputSchema = Schema(Fields)
    };
}

internal sealed class OpenCall(IServiceProvider services, OpenToken token,
    IReadOnlyDictionary<int, OpenAccountIdentity> accounts,
    IReadOnlyDictionary<string, object> args, CancellationToken cancellationToken)
{
    public T Get<T>() where T : notnull => services.GetRequiredService<T>();
    public int AccountId => Number("account");
    public long TelegramUserId => token.Bindings![AccountId];
    public int[] AccountIds => token.AccountIds;
    public string TokenId => token.Id;
    public OpenToken Token => token;
    public bool Can(string scope) => token.Scopes.Contains(scope);
    public bool MatchesAccount(int id, long userId) => accounts.TryGetValue(id, out var account) && account.UserId == userId;
    public string RequestId => Text("request_id");
    public CancellationToken CancellationToken => cancellationToken;
    public bool Has(string name) => args.ContainsKey(name);
    public JsonElement Object(string name) => args.TryGetValue(name, out var value) ? (JsonElement)value : default;
    public int[] Ids(string name) => (int[])args[name];
    public string Text(string name, string fallback = "") => args.TryGetValue(name, out var v) ? (string)v : fallback;
    public int? OptionalNumber(string name) => args.TryGetValue(name, out var v) ? (int)v : null;
    public int Number(string name, int fallback = 0) => OptionalNumber(name) ?? fallback;
    public bool Flag(string name, bool fallback = false) => args.TryGetValue(name, out var v) ? (bool)v : fallback;
    public object Context()
    {
        var ids = AccountIds;
        var names = token.Scopes.Contains("accounts:read")
            ? ids.Select(id => new { id, nickname = accounts[id].DisplayName }).ToArray()
            : [];
        if (Flag("compact"))
            return new { accounts = names, account_ids = ids, scopes = token.Scopes };

        var visible = OpenCatalog.All.Where(op => op.Allowed(token)).ToArray();
        return new
        {
            accounts = names,
            account_ids = ids,
            scopes = token.Scopes,
            message_targets = (token.MessageTargets ?? []).Select(t => new
            {
                account = t.AccountId, group = t.GroupId, user_id = t.UserId
            }),
            tools = visible.Select(op => op.Name),
            operations = visible.Select(op => op.Describe())
        };
    }

    public static Dictionary<string, object> Parse(OpenOperation op, JsonElement body,
        IEnumerable<KeyValuePair<string, string?>>? parameters = null)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        if (parameters != null)
            foreach (var (key, value) in parameters)
                Add(key, value, null);
        if (body.ValueKind != JsonValueKind.Undefined)
        {
            if (body.ValueKind != JsonValueKind.Object)
                throw Invalid("参数必须是 JSON 对象");
            foreach (var property in body.EnumerateObject())
                Add(property.Name, property.Value.ToString(), property.Value.ValueKind);
        }
        foreach (var field in op.Fields.Where(f => f.Required))
            if (!values.ContainsKey(field.Name))
                throw Invalid($"缺少参数 {field.Name}");
        return values;

        void Add(string key, string? value, JsonValueKind? kind)
        {
            var field = op.Fields.FirstOrDefault(f => f.Name == key);
            if (field == null || values.ContainsKey(key))
                throw Invalid("存在未知或重复的参数");
            if (value == null || (field.Required && string.IsNullOrWhiteSpace(value)))
                throw Invalid($"参数 {key} 不能为空");
            if (key == "request_id" && !Regex.IsMatch(value, @"\A[a-zA-Z0-9_.:-]{1,128}\z"))
                throw Invalid("request_id 应为 1 至 128 个英文字母、数字或 _ . : -");
            values[key] = field.Type switch
            {
                "integer" when (kind is null or JsonValueKind.Number) &&
                    int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => number,
                "boolean" when (kind is null or JsonValueKind.True or JsonValueKind.False) &&
                    bool.TryParse(value, out var flag) => flag,
                "string" when kind is null or JsonValueKind.String => value,
                "object" when kind is null or JsonValueKind.Object => ParseObject(key, value),
                "array" when kind is JsonValueKind.Array => ParseIds(value),
                _ => throw Invalid($"参数 {key} 应为 {field.Type}")
            };
        }
    }

    private static int[] ParseIds(string value)
    {
        var array = JsonSerializer.Deserialize<JsonElement>(value);
        if (array.GetArrayLength() is < 1 or > 500) throw Invalid("请指定 1 至 500 个 ID");
        var ids = new HashSet<int>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var id) || id <= 0)
                throw Invalid("ID 必须是正整数");
            ids.Add(id);
        }
        return ids.ToArray();
    }

    private static JsonElement ParseObject(string key, string value)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<JsonElement>(value);
            if (parsed.ValueKind == JsonValueKind.Object) return parsed;
        }
        catch (JsonException) { }
        throw Invalid($"参数 {key} 应为 JSON 对象");
    }

    public static OpenApiException Invalid(string message) => new(400, "invalid_arguments", message);
}

internal static class OpenCatalog
{
    public static readonly OpenOperation[] All = Build().Select(op => op.Write ? op with
    {
        Fields = [.. op.Fields, new("request_id", "string", "本次操作的唯一编号，重试时沿用")]
    } : op).ToArray();

    private static IEnumerable<OpenOperation> Build()
    {
        OpenOperation context = new("telegram_context", "GET", "/context", "", "查看授权账号（ID · 昵称）、权限和接口目录",
            [new("compact", "boolean", "只返回授权账号和权限。省略时返回会话范围及完整工具目录", false)],
            c => Task.FromResult(c.Context()));
        return new[] { context }.Concat(OpenResourceOperations.All()).Concat(OpenChatOperations.All())
            .Concat(OpenMessageReads.All().Select(op => op with { OutputSchema = OpenMessageSchema.For(op) }))
            .Concat(OpenMessageWrites.All())
            .Concat(OpenTaskOperations.All()).Concat(OpenSystemOperations.All())
            .Concat(OpenCategoryOperations.All()).Concat(OpenPanelOperations.All());
    }

    public static readonly Dictionary<string, string> Scopes = All.Where(op => op.Scope.Length > 0)
        .GroupBy(op => op.Scope).ToDictionary(g => g.Key, g => g.Key switch
        {
            "accounts:read" => "查看授权账号、详情和分类",
            OpenPanelOperations.Scope => "面板业务管理（全部账号、频道、群组、机器人和字典）",
            "channels:read" => "查看频道、分组和管理员",
            "groups:read" => "查看群组、分类和管理员",
            "chats:read" => "查看私聊列表和未读数",
            "messages:read" => "读取私聊历史",
            MessageScopes.Groups => "读取指定群的消息、未读提醒和前后文",
            MessageScopes.Direct => "读取指定私聊的消息和前后文",
            MessageScopes.Send => "向指定会话发送消息和预览草稿",
            MessageScopes.Reply => "按规则预览并回复指定会话的来信",
            "bots:write" => "启停机器人、修改名称和用户名",
            "dictionaries:read" => "查看字典和内容项",
            "dictionaries:write" => "保存文本字典、启停和重置队列",
            _ => string.Join("、", g.Select(op => op.Description))
        });
}
