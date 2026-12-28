using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TelegramPanel.Web.OpenApi;

internal sealed class OpenApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public object Body => new { error = Code, message = Message };
}

internal sealed record OpenField(string Name, string Type, string Description, bool Required = true);

internal sealed record OpenOperation(string Name, string Method, string Path, string Scope,
    string Description, OpenField[] Fields, Func<OpenCall, Task<object>> Execute)
{
    public bool Write => Method == "POST";
    public bool Allowed(OpenToken token) => Scope.Length == 0 || token.Scopes.Contains(Scope);

    public object Schema(IEnumerable<OpenField> fields) => new
    {
        type = "object",
        properties = fields.ToDictionary(f => f.Name, f => new { type = f.Type, description = f.Description }),
        required = fields.Where(f => f.Required).Select(f => f.Name).ToArray(),
        additionalProperties = false
    };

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
    public string RequestId => Text("request_id");
    public CancellationToken CancellationToken => cancellationToken;
    public bool Has(string name) => args.ContainsKey(name);
    public string Text(string name, string fallback = "") => args.TryGetValue(name, out var v) ? (string)v : fallback;
    public int? OptionalNumber(string name) => args.TryGetValue(name, out var v) ? (int)v : null;
    public int Number(string name, int fallback = 0) => OptionalNumber(name) ?? fallback;
    public bool Flag(string name, bool fallback = false) => args.TryGetValue(name, out var v) ? (bool)v : fallback;
    public object Context()
    {
        var ids = AccountIds;
        return new
        {
            accounts = token.Scopes.Contains("accounts:read")
                ? ids.Select(id => new { id, nickname = accounts[id].DisplayName }).ToArray()
                : [],
            account_ids = ids,
            scopes = token.Scopes,
            tools = OpenCatalog.All.Where(op => op.Allowed(token)).Select(op => op.Name),
            operations = OpenCatalog.All.Where(op => op.Allowed(token)).Select(op => op.Describe())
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
                _ => throw Invalid($"参数 {key} 应为 {field.Type}")
            };
        }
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
        OpenOperation context = new("telegram_context", "GET", "/context", "", "查看授权账号（ID · 昵称）、权限和接口目录", [],
            c => Task.FromResult(c.Context()));
        return new[] { context }.Concat(OpenResourceOperations.All()).Concat(OpenChatOperations.All())
            .Concat(OpenTaskOperations.All()).Concat(OpenSystemOperations.All());
    }

    public static readonly Dictionary<string, string> Scopes = All.Where(op => op.Scope.Length > 0)
        .GroupBy(op => op.Scope).ToDictionary(g => g.Key, g => g.Key switch
        {
            "accounts:read" => "查看授权账号、详情和分类",
            "channels:read" => "查看频道、分组和管理员",
            "groups:read" => "查看群组、分类和管理员",
            "tasks:read" => "查看本令牌的任务和结果",
            "chats:read" => "查看私聊列表和未读数",
            "messages:read" => "读取私聊历史",
            "bots:write" => "启停机器人、修改名称和用户名",
            "proxies:read" => "查看代理和分类",
            "dictionaries:read" => "查看字典和内容项",
            "dictionaries:write" => "保存文本字典、启停和重置队列",
            _ => string.Join("、", g.Select(op => op.Description))
        });
}
