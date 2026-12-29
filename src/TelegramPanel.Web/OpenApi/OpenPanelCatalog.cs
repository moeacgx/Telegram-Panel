using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Metadata;

namespace TelegramPanel.Web.OpenApi;

// 只解析宿主已经注册的业务端点，操作名由固定的方法和路由模板组成。调用者不能指定 URL。
internal sealed class OpenPanelCatalog
{
    private readonly Dictionary<string, PanelAction> _actions = new(StringComparer.Ordinal);

    public OpenPanelCatalog(EndpointDataSource source)
    {
        const string prefix = "/api/panel";
        foreach (var endpoint in source.Endpoints.OfType<RouteEndpoint>())
        {
            var pattern = endpoint.RoutePattern.RawText?.TrimEnd('/');
            if (pattern == null || endpoint.RequestDelegate == null) continue;
            var download = pattern.StartsWith("/downloads/", StringComparison.Ordinal);
            if (!download && !pattern.StartsWith(prefix + "/", StringComparison.Ordinal)) continue;
            var path = Regex.Replace(download ? pattern : pattern[prefix.Length..], @":(int|long)\}", "}");
            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];
            foreach (var method in methods)
            {
                var key = method + " " + path;
                if (OpenPanelActions.Titles.TryGetValue(key, out var title))
                    _actions.Add(key, new PanelAction(endpoint, key, title, method, download));
            }
        }
    }

    public PanelAction Find(string key) => _actions.TryGetValue(key, out var action) ? action
        : throw new OpenApiException(404, "action_not_found", "面板操作不存在，请从 telegram_panel_actions 复制完整 action");

    public IEnumerable<PanelAction> Actions => _actions.Values;

    public object Describe(OpenCall call)
    {
        if (call.Has("action")) return Find(call.Text("action")).Describe();
        var search = call.Text("search").Trim();
        var actions = _actions.Values.Where(a => a.Key.Contains(search, StringComparison.OrdinalIgnoreCase)
            || a.Title.Contains(search, StringComparison.OrdinalIgnoreCase));
        return new { actions = actions.Select(a => new { action = a.Key, title = a.Title, tool = a.Tool }).ToArray() };
    }
}

internal sealed record PanelAction(RouteEndpoint Endpoint, string Key, string Title, string Method, bool Download)
{
    public bool Write => Method != "GET" || Download;
    public string Tool => Write ? "telegram_panel_execute" : "telegram_panel_query";
    public Type? BodyType => Endpoint.Metadata.GetMetadata<IAcceptsMetadata>()?.RequestType;
    public bool BodyRequired => Endpoint.Metadata.GetMetadata<IAcceptsMetadata>() is { RequestType: not null, IsOptional: false };

    // 登录和导入沿用宿主的全局网络配置，已有账号的设备绑定由宿主读取。
    public bool UsesGlobalProxy => Key is "POST /accounts/login/start" or "POST /accounts/login/qr/start"
        or "POST /accounts/import/string-session" or "POST /accounts/import/zip" or "POST /accounts/import/session-files";

    internal static bool IsConfigurationField(string name) =>
        name.StartsWith("proxy", StringComparison.OrdinalIgnoreCase)
        || name.Equals("useGlobalProxy", StringComparison.OrdinalIgnoreCase)
        || name.Equals("deviceProfileKey", StringComparison.OrdinalIgnoreCase)
        || name.Equals("deviceProfile", StringComparison.OrdinalIgnoreCase)
        || name.Equals("deviceProfileError", StringComparison.OrdinalIgnoreCase)
        || name.Equals("deviceProfileSnapshot", StringComparison.OrdinalIgnoreCase)
        || name.Equals("acceptWarpTerms", StringComparison.OrdinalIgnoreCase)
        || name.Equals("warpRequestId", StringComparison.OrdinalIgnoreCase);

    // 这些处理器通过 HttpRequest 读取表单，框架无法从 DTO 推断字段名。
    public string? FormFields => Key switch
    {
        "POST /accounts/{id}/profile" => "editNickname,nickname,editUsername,username,editBio,bio,editAvatar；文件 avatar",
        "POST /accounts/batch/avatar" => "accountIds,source,dictionaryName；文件 avatar",
        "POST /accounts/import/zip" => "categoryId,twoFactorPassword；文件 file",
        "POST /accounts/import/session-files" => "categoryId,accountId；文件 files",
        "PUT /channels/{id}" or "PUT /groups/{id}" => "title,about,isPublic,username,categoryId,forwardingAllowed；文件 photo",
        "PUT /bot-channels/{id}" => "title,about,editAvatar；文件 avatar",
        "POST /data-dictionaries/image" => "id,name,displayName,description,readMode,isEnabled,keepItemIds；文件 images",
        _ => null
    };

    public Dictionary<string, string> QueryFields()
    {
        var route = Endpoint.RoutePattern;
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in Endpoint.Metadata.GetMetadata<MethodInfo>()?.GetParameters() ?? [])
        {
            var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
            if (parameter.Name == null || IsConfigurationField(parameter.Name) || route.GetParameter(parameter.Name) != null || !IsScalar(type)) continue;
            query[parameter.Name] = FieldType(type);
        }
        if (Download)
        {
            query["ids"] = "逗号分隔的 Telegram ID";
            if (route.GetParameter("botId") == null) query["accountId"] = "int";
        }
        return query;
    }

    public Dictionary<string, string>? BodyFields() =>
        BodyType?.GetProperties().Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>() == null && !IsConfigurationField(p.Name))
            .ToDictionary(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(p.Name),
                p => FieldType(p.PropertyType), StringComparer.OrdinalIgnoreCase);

    public object Describe()
    {
        var route = Endpoint.RoutePattern.Parameters.ToDictionary(p => p.Name, p => p.ParameterPolicies.FirstOrDefault()?.Content ?? "string");
        return new
        {
            action = Key, title = Title, tool = Tool, route, query = QueryFields(), body = BodyFields(), form = FormFields,
            request_id_required = Write, body_required = BodyRequired
        };
    }

    private static bool IsScalar(Type type) => type.IsPrimitive || type.IsEnum || type == typeof(string)
        || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(Guid) || type == typeof(decimal);

    private static string FieldType(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying) return FieldType(underlying) + "?";
        if (type.IsArray) return FieldType(type.GetElementType()!) + "[]";
        if (type.IsGenericType && type.GetGenericArguments().Length == 1) return FieldType(type.GetGenericArguments()[0]) + "[]";
        if (type.IsEnum) return string.Join(" | ", Enum.GetNames(type));
        return type.Name;
    }
}
