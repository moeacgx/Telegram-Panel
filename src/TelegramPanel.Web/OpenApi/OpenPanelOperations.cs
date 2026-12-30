using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;
using TelegramPanel.Data;
using TelegramPanel.Web.Services;

namespace TelegramPanel.Web.OpenApi;

internal static class OpenPanelOperations
{
    internal const string Scope = "panel:admin";

    public static IEnumerable<OpenOperation> All()
    {
        yield return new("telegram_panel_actions", "GET", "/panel/actions", Scope,
            "按中文或路径搜索面板业务操作（账号、频道、群组、机器人、字典），传 action 查看参数",
            [new("search", "string", "操作名称或路径片段", false), new("action", "string", "目录中的完整操作名，含方法和路径模板", false)],
            call => Task.FromResult(call.Get<OpenPanelCatalog>().Describe(call)));
        OpenField[] fields = [new("action", "string", "从 telegram_panel_actions 复制完整操作名，保留 {id} 等占位符"),
            new("route", "object", "路径参数，例如 {\"id\":12}", false),
            new("query", "object", "查询参数，例如 {\"page\":1}", false)];
        yield return new("telegram_panel_query", "GET", "/panel/query", Scope,
            "执行面板查询，先用 telegram_panel_actions 确认参数", fields, call => InvokeAsync(call, false));
        yield return new("telegram_panel_execute", "POST", "/panel/execute", Scope,
            "执行面板管理操作，先用 telegram_panel_actions 核对操作、影响范围与参数",
            [.. fields, new("body", "object", "面板请求体，表单操作在此传普通字段", false),
             new("files", "object", "按字段名上传文件，如 {\"photo\":[{\"name\":\"photo.jpg\",\"base64\":\"...\"}]}", false)],
            call => InvokeAsync(call, true));
    }

    internal static async Task RequireAdminAsync(OpenCall call)
    {
        var auth = call.Get<AdminCredentialStore>();
        if (!auth.Enabled || auth.MustChangePassword)
            throw new OpenApiException(403, "panel_auth_required", "面板业务管理要求后台启用认证并完成初始改密");
        var ids = call.AccountIds;
        if (await call.Get<AppDbContext>().Accounts.AnyAsync(a => !ids.Contains(a.Id), call.CancellationToken))
            throw new OpenApiException(403, "panel_accounts_changed", "面板账号范围已变化，请为全部账号重新授权");
    }

    private static async Task<object> InvokeAsync(OpenCall call, bool write)
    {
        var action = call.Get<OpenPanelCatalog>().Find(call.Text("action"));
        if (action.Write != write) throw OpenCall.Invalid($"此操作请使用 {action.Tool}");

        // 在当前请求作用域内调用已登记的业务处理器，不转发地址、Cookie、认证头或其他请求头。
        var http = new DefaultHttpContext { RequestServices = call.Get<IServiceProvider>(), RequestAborted = call.CancellationToken };
        http.SetEndpoint(action.Endpoint);
        var request = http.Request;
        request.Method = action.Method;
        request.Path = action.Endpoint.RoutePattern.RawText;
        BindRoute(request, action, call.Object("route"));
        if (call.Has("query"))
        {
            var query = Values(call.Object("query"));
            var fields = action.QueryFields();
            if (query.Keys.Any(key => !fields.ContainsKey(key))) throw OpenCall.Invalid("query 中有未知字段，请核对操作目录");
            request.QueryString = QueryString.Create(query);
        }
        var body = call.Object("body");
        if (action.FormFields != null)
        {
            SetForm(request, action, body, call.Object("files"));
        }
        else
        {
            if (call.Has("files")) throw OpenCall.Invalid("该操作不接收文件");
            if (call.Has("body") && action.BodyType == null) throw OpenCall.Invalid("该操作不接收请求体");
            if (action.BodyRequired && !call.Has("body")) throw OpenCall.Invalid("请提供 body，参数见 telegram_panel_actions");
            if (call.Has("body"))
            {
                var bytes = await BuildBodyAsync(call, action, request, body);
                request.ContentType = "application/json";
                request.ContentLength = bytes.Length;
                request.Body = new MemoryStream(bytes, writable: false);
                http.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyPresent());
            }
        }
        using var output = new MemoryStream();
        http.Response.Body = output;
        try
        {
            await action.Endpoint.RequestDelegate!(http);
        }
        catch (BadHttpRequestException)
        {
            throw OpenCall.Invalid("请核对面板操作的路径、查询参数和请求体类型");
        }
        var status = http.Response.StatusCode;
        JsonNode? data = null;
        if (output.Length > 0)
        {
            output.Position = 0;
            if (http.Response.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                data = JsonNode.Parse(output);
                RemoveSecrets(data);
            }
            else if (action.Download)
            {
                data = Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
            }
            else if (http.Response.ContentType == "image/jpeg")
            {
                data = new JsonObject { ["content_type"] = "image/jpeg", ["base64"] = Convert.ToBase64String(output.GetBuffer(), 0, (int)output.Length) };
            }
        }
        if (status >= 400)
        {
            var message = (data as JsonObject)?["message"]?.ToString() ?? "面板未接受请求，请核对参数和操作条件";
            return new OpenResponse(status, new { error = "panel_request_failed", message, data });
        }
        return new { action = action.Key, status, data };
    }

    private static async Task<byte[]> BuildBodyAsync(OpenCall call, PanelAction action, HttpRequest request, JsonElement body)
    {
        var fields = action.BodyFields()!;
        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in body.EnumerateObject())
        {
            if (!fields.ContainsKey(property.Name) || !values.TryAdd(property.Name, property.Value))
                throw OpenCall.Invalid("body 中有未知或重复的字段，请核对操作目录");
        }
        if (action.UsesGlobalProxy) values["proxyStrategy"] = JsonSerializer.SerializeToElement("global");

        // 仅更新分类时也要保留账号原有的备注和两步验证密码。
        if (action.Key == "PUT /accounts/{id}")
        {
            if (!int.TryParse(request.RouteValues["id"]?.ToString(), out var id)) throw OpenCall.Invalid("账号 ID 无效");
            var account = await call.Get<AppDbContext>().Accounts.AsNoTracking().Where(a => a.Id == id)
                .Select(a => new { a.Remark, a.TwoFactorPassword }).SingleOrDefaultAsync(call.CancellationToken)
                ?? throw new OpenApiException(404, "account_not_found", "账号不存在");
            values.TryAdd("remark", JsonSerializer.SerializeToElement(account.Remark));
            values.TryAdd("twoFactorPassword", JsonSerializer.SerializeToElement(account.TwoFactorPassword));
        }
        return JsonSerializer.SerializeToUtf8Bytes(values);
    }

    private sealed class BodyPresent : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private static void BindRoute(HttpRequest request, PanelAction action, JsonElement values)
    {
        var parameters = action.Endpoint.RoutePattern.Parameters;
        if (values.ValueKind == JsonValueKind.Object)
        {
            foreach (var pair in values.EnumerateObject())
            {
                var parameter = parameters.FirstOrDefault(p => p.Name == pair.Name);
                var value = Scalar(pair.Value);
                if (parameter == null || string.IsNullOrWhiteSpace(value) || value is "." or ".."
                    || value.Contains('/') || value.Contains('\\') || !request.RouteValues.TryAdd(pair.Name, value))
                    throw OpenCall.Invalid("route 包含无效或重复的路径参数");
            }
        }
        if (request.RouteValues.Count != parameters.Count) throw OpenCall.Invalid("route 缺少路径参数");
    }

    private static string Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String or JsonValueKind.Number => value.ToString(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => throw OpenCall.Invalid("表单、查询和路径参数只接受字符串、数字或布尔值")
    };

    private static Dictionary<string, StringValues> Values(JsonElement fields)
    {
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
        if (fields.ValueKind == JsonValueKind.Undefined) return values;
        foreach (var field in fields.EnumerateObject())
        {
            StringValues value = field.Value.ValueKind == JsonValueKind.Array
                ? new StringValues(field.Value.EnumerateArray().Select(Scalar).ToArray()) : Scalar(field.Value);
            if (!values.TryAdd(field.Name, value)) throw OpenCall.Invalid("存在重复的参数");
        }
        return values;
    }

    private static void SetForm(HttpRequest request, PanelAction action, JsonElement fields, JsonElement files)
    {
        var values = Values(fields);
        if (values.Keys.Any(PanelAction.IsConfigurationField)) throw OpenCall.Invalid("账号导入仅使用面板的全局网络和默认设备配置");
        if (action.UsesGlobalProxy) values["proxyStrategy"] = "global";
        var uploads = new FormFileCollection();
        if (files.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in files.EnumerateObject())
            {
                if (field.Value.ValueKind != JsonValueKind.Array) throw OpenCall.Invalid("文件字段必须是数组");
                foreach (var file in field.Value.EnumerateArray())
                {
                    if (file.ValueKind != JsonValueKind.Object || !file.TryGetProperty("name", out var name)
                        || name.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(name.GetString())
                        || !file.TryGetProperty("base64", out var encoded) || encoded.ValueKind != JsonValueKind.String
                        || !encoded.TryGetBytesFromBase64(out var bytes)) throw OpenCall.Invalid("文件需要 name 和有效的 base64 内容");
                    var fileName = Path.GetFileName(name.GetString()!.Replace('\\', '/'));
                    uploads.Add(new FormFile(new MemoryStream(bytes, writable: false), 0, bytes.Length, field.Name, fileName)
                    {
                        Headers = new HeaderDictionary(), ContentType = "application/octet-stream"
                    });
                }
            }
        }
        request.ContentType = "multipart/form-data; boundary=panel";
        request.Form = new FormCollection(values, uploads);
    }

    // 面板 DTO 可能包含供浏览器回填的凭据。管理令牌仅返回业务字段。
    private static readonly HashSet<string> PrivateFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "apiHash", "apiKey", "token", "accessToken", "secret", "secretKey", "password", "twoFactorPassword",
        "sessionPath", "sessionString", "accessHash", "authorizationHeader", "botToken", "cloudMailToken",
        "currentPassword", "newPassword", "proxyPassword", "localConfigPath", "phone", "displayPhone",
        "resinAdminToken", "protectedToken", "connectionString", "uploadUrl", "proxyText", "session", "authKey"
    };

    private static void RemoveSecrets(JsonNode? node)
    {
        if (node is JsonArray items)
        {
            foreach (var item in items) RemoveSecrets(item);
        }
        if (node is not JsonObject fields) return;
        foreach (var (key, value) in fields.ToArray())
        {
            var normalized = key.Replace("_", "").Replace("-", "");
            if (PrivateFields.Contains(normalized) || PanelAction.IsConfigurationField(normalized)) fields.Remove(key);
            else if (key is "config" or "configJson" && value is JsonValue text && text.TryGetValue<string>(out var json))
            {
                try
                {
                    var config = JsonNode.Parse(json);
                    RemoveSecrets(config);
                    fields[key] = config?.ToJsonString();
                }
                catch (JsonException) { fields.Remove(key); }
            }
            else RemoveSecrets(value);
        }
    }
}
