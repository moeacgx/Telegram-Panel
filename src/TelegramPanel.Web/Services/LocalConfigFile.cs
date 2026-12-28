using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace TelegramPanel.Web.Services;

public static class LocalConfigFile
{
    private static readonly SemaphoreSlim UpdateGate = new(1, 1);

    // 自动同步写入完成时间和管理员保存设置可能同时发生，整个读改写过程需要串行。
    internal static async Task UpdateSectionAsync(
        string path, string section, Action<JsonObject> update, CancellationToken cancellationToken)
    {
        await UpdateGate.WaitAsync(cancellationToken);
        try
        {
            await EnsureExistsAsync(path, cancellationToken);
            var json = await File.ReadAllTextAsync(path, cancellationToken);
            var root = string.IsNullOrWhiteSpace(json) ? new JsonObject() : JsonNode.Parse(json)?.AsObject() ?? new JsonObject();
            if (root[section] is not JsonObject values)
            {
                values = new JsonObject();
                root[section] = values;
            }

            update(values);
            await WriteJsonAtomicallyAsync(path, ToIndentedJson(root), cancellationToken);
        }
        finally
        {
            UpdateGate.Release();
        }
    }

    public static JsonSerializerOptions CreateIndentedJsonSerializerOptions()
    {
        return new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        };
    }

    public static string ToIndentedJson(JsonNode? node)
    {
        return (node ?? new JsonObject()).ToJsonString(CreateIndentedJsonSerializerOptions());
    }

    public static string ResolvePath(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var configured = (configuration["LocalConfig:Path"] ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(configured))
            return StoragePathResolver.ResolveRelativeToBase(configured, environment.ContentRootPath);

        var persistentRoot = StoragePathResolver.ResolvePersistentRoot(configuration);
        if (!string.IsNullOrWhiteSpace(persistentRoot))
            return Path.Combine(persistentRoot, "appsettings.local.json");

        // Docker 部署默认持久化目录为 /data（docker-compose 挂载 ./docker-data:/data）
        // 即便没有显式配置，也优先写到 /data，避免写入镜像层 /app 导致丢失或权限问题。
        if (Directory.Exists("/data"))
            return "/data/appsettings.local.json";

        return Path.Combine(environment.ContentRootPath, "appsettings.local.json");
    }

    public static async Task EnsureExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        if (File.Exists(path))
            return;

        await File.WriteAllTextAsync(path, "{}", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
    }

    public static async Task WriteJsonAtomicallyAsync(string path, string json, CancellationToken cancellationToken = default)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var tmp = $"{path}.tmp";
        await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
        File.Move(tmp, path, overwrite: true);
    }
}

