using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using TelegramPanel.Data;
using TelegramPanel.Web.Services;

namespace TelegramPanel.Web.OpenApi;

internal sealed record OpenAccountIdentity(int Id, long UserId, string? Nickname, string? Username)
{
    public string DisplayName => !string.IsNullOrWhiteSpace(Nickname) ? Nickname.Trim()
        : !string.IsNullOrWhiteSpace(Username) ? "@" + Username.Trim().TrimStart('@') : "未命名账号";
}

internal sealed record OpenToken(string Id, string Name, string Prefix, byte[] Digest, Dictionary<int, long>? Bindings,
    string[] Scopes, DateTime CreatedAtUtc, DateTime? RevokedAtUtc = null)
{
    [JsonIgnore]
    public int[] AccountIds => Bindings?.Keys.ToArray() ?? [];

    public bool Matches(IReadOnlyDictionary<int, OpenAccountIdentity> current) => Bindings is { Count: > 0 }
        && Bindings.All(pair => pair.Value > 0 && current.TryGetValue(pair.Key, out var account) && account.UserId == pair.Value);
}
internal sealed record OpenLog(DateTime TimeUtc, string TokenId, string Operation, int Status);
internal sealed record OpenResponse(int Status, object Body);

internal sealed class OpenTokenStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly string _requests;
    private OpenToken[] _tokens;
    private readonly Queue<OpenLog> _logs = new();
    private readonly Dictionary<string, DateTime> _lastUsed = new();
    private DateTime _nextSweep;

    internal static string ResolveRoot(IConfiguration configuration, IWebHostEnvironment environment) =>
        StoragePathResolver.ResolveWritablePath(configuration, environment, null, "open-api");

    internal static bool IsReceipt(FileInfo file) => file.Name.Length == 69 && file.Name.EndsWith(".json", StringComparison.Ordinal)
        && file.Name.Take(64).All(char.IsAsciiHexDigit) && !file.Attributes.HasFlag(FileAttributes.ReparsePoint);

    public OpenTokenStore(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var root = ResolveRoot(configuration, environment);
        var web = environment.WebRootPath ?? Path.Combine(environment.ContentRootPath, "wwwroot");
        if (StoragePathResolver.IsPathWithin(StoragePathResolver.ResolvePhysicalPath(root),
                StoragePathResolver.ResolvePhysicalPath(web)))
            throw new InvalidOperationException("开放接口数据目录不能位于公开静态目录中");
        _path = Path.Combine(root, "tokens.json");
        _requests = Path.Combine(root, "requests");
        _tokens = File.Exists(_path) ? JsonSerializer.Deserialize<OpenToken[]>(File.ReadAllBytes(_path))
            ?? throw new InvalidDataException("令牌文件格式无效") : [];
        // 旧版令牌仍可使用已授权的业务操作，已下线的权限不再出现在授权摘要里。
        _tokens = _tokens.Select(t => t with { Scopes = t.Scopes.Where(OpenCatalog.Scopes.ContainsKey).ToArray() }).ToArray();
    }

    public object Overview(object accounts, OpenPanelCatalog catalog)
    {
        lock (_gate)
        {
            return new
            {
                tokens = _tokens.Select(t => new
                {
                    t.Id, t.Name, t.Prefix, t.AccountIds, t.Scopes, t.CreatedAtUtc, t.RevokedAtUtc,
                    lastUsedAtUtc = _lastUsed.TryGetValue(t.Id, out var time) ? time : (DateTime?)null
                }).ToArray(),
                accounts,
                scopes = OpenCatalog.Scopes.Select(item => new { key = item.Key, label = item.Value }),
                operations = OpenCatalog.All.Select(op => op.Describe()),
                panelActions = catalog.Actions.Select(action => action.Describe()),
                logs = _logs.Reverse().ToArray()
            };
        }
    }

    public string Create(string name, Dictionary<int, long> bindings, string[] scopes)
    {
        var secret = "tp_" + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var token = new OpenToken(Guid.NewGuid().ToString("N"), name, secret[..11], Hash(secret),
            new(bindings), scopes, DateTime.UtcNow);
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            SaveTokens([token, .. _tokens]);
        }
        return secret;
    }

    public bool Revoke(string id)
    {
        lock (_gate)
        {
            var token = _tokens.FirstOrDefault(t => t.Id == id);
            if (token == null) return false;
            if (token.RevokedAtUtc == null)
                SaveTokens(_tokens.Select(t => t == token ? t with { RevokedAtUtc = DateTime.UtcNow } : t).ToArray());
            return true;
        }
    }

    public OpenToken? Authenticate(string secret)
    {
        if (secret.Length != 46 || !secret.StartsWith("tp_", StringComparison.Ordinal)) return null;
        var digest = Hash(secret);
        lock (_gate)
            return _tokens.FirstOrDefault(t => t.RevokedAtUtc == null && CryptographicOperations.FixedTimeEquals(digest, t.Digest));
    }

    public OpenToken? Active(string id)
    {
        lock (_gate)
            return _tokens.FirstOrDefault(t => t.Id == id && t.RevokedAtUtc == null);
    }

    // 手机号重新注册后面板会复用主键。旧令牌缺少身份快照时同样要求重新授权。
    public async Task<Dictionary<int, OpenAccountIdentity>?> GetAuthorizedAccountsAsync(
        OpenToken token, AppDbContext db, CancellationToken ct)
    {
        var ids = token.AccountIds;
        var current = await db.Accounts.AsNoTracking().Where(a => ids.Contains(a.Id))
            .Select(a => new OpenAccountIdentity(a.Id, a.UserId, a.Nickname, a.Username))
            .ToDictionaryAsync(a => a.Id, ct);
        if (token.Matches(current)) return Active(token.Id) != null ? current : null;
        await RevokeAsync(token.Id, db);
        return null;
    }

    public async Task<bool> ValidateAsync(OpenToken token, AppDbContext db, CancellationToken ct) =>
        await GetAuthorizedAccountsAsync(token, db, ct) != null;

    public async Task<bool> RevokeAsync(string id, AppDbContext db)
    {
        if (!Revoke(id)) return false;
        await OpenTaskOperations.CancelPendingAsync(db, id);
        return true;
    }

    public OpenToken[] ActiveTokens()
    {
        lock (_gate) return _tokens.Where(t => t.RevokedAtUtc == null).ToArray();
    }

    public void Log(string tokenId, string operation, int status)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            _lastUsed[tokenId] = now;
            _logs.Enqueue(new(now, tokenId, operation, status));
            if (_logs.Count > 100) _logs.Dequeue();
        }
    }

    private void SaveTokens(OpenToken[] tokens)
    {
        AtomicWrite(_path, tokens);
        _tokens = tokens;
    }

    private static void AtomicWrite(string path, object value)
    {
        var temporary = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(temporary, options))
            JsonSerializer.Serialize(stream, value);
        File.Move(temporary, path, overwrite: true);
    }

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));
    private sealed record Receipt(string Fingerprint, OpenResponse? Result);

    // 先持久化占位，再执行外部写操作。中途退出时保留“结果待核对”，避免重发。
    public async Task<OpenResponse> ExecuteOnceAsync(OpenCall call, OpenOperation operation,
        Dictionary<string, object> values, Func<Task<OpenResponse>> execute)
    {
        var key = Convert.ToHexString(Hash(call.TokenId + ":" + call.RequestId));
        var path = Path.Combine(_requests, key + ".json");
        var fingerprint = Convert.ToHexString(Hash(operation.Name + JsonSerializer.Serialize(
            values.OrderBy(k => k.Key, StringComparer.Ordinal))));
        lock (_gate)
        {
            Directory.CreateDirectory(_requests);
            if (_nextSweep < DateTime.UtcNow)
            {
                var cutoff = DateTime.UtcNow.AddDays(-7);
                foreach (var file in new DirectoryInfo(_requests).EnumerateFiles("*.json"))
                    if (file.LastWriteTimeUtc < cutoff && IsReceipt(file)) file.Delete();
                _nextSweep = DateTime.UtcNow.AddHours(12);
            }
            if (File.Exists(path))
            {
                var prior = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(path))!;
                if (prior.Fingerprint != fingerprint)
                    throw new OpenApiException(409, "request_id_conflict", "请求编号已用于其他操作或参数");
                return prior.Result ?? throw new OpenApiException(409, "outcome_unknown", "请求正在执行或结果待核对，请沿用原请求编号查询");
            }
            AtomicWrite(path, new Receipt(fingerprint, null));
        }
        var response = await execute();
        // 登录二维码仅返回给本次调用，重复请求仍由占位回执阻止二次登录。
        if (operation.Scope == OpenPanelOperations.Scope && call.Text("action").StartsWith("POST /accounts/login/qr/", StringComparison.Ordinal))
            return response;
        // 将业务结果按对外 JSON 合同固化，重放时保持与首次响应相同的字段名。
        var result = JsonSerializer.SerializeToElement(response.Body, ResponseOptions);
        AtomicWrite(path, new Receipt(fingerprint, response with { Body = result }));
        return response;
    }

    private static readonly JsonSerializerOptions ResponseOptions = new(JsonSerializerDefaults.Web);
}
