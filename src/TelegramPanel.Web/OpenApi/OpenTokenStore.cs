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
    public bool CanOperate { get; init; }
    public string DisplayName => !string.IsNullOrWhiteSpace(Nickname) ? Nickname.Trim()
        : !string.IsNullOrWhiteSpace(Username) ? "@" + Username.Trim().TrimStart('@') : "未命名账号";
}

internal sealed record OpenToken(string Id, string Name, string Prefix, byte[] Digest, Dictionary<int, long>? Bindings,
    string[] Scopes, DateTime CreatedAtUtc, DateTime? RevokedAtUtc = null,
    OpenMessageTarget[]? MessageTargets = null, OpenReplyPolicy? ReplyPolicy = null,
    DateTime? ExpiresAtUtc = null, string? RevocationReason = null, long Revision = 0)
{
    [JsonIgnore]
    public int[] AccountIds => Bindings?.Keys.ToArray() ?? [];

    [JsonIgnore]
    public bool IsActive => RevokedAtUtc == null && (ExpiresAtUtc == null || ExpiresAtUtc > DateTime.UtcNow);

    public string? IdentityError(IReadOnlyDictionary<int, OpenAccountIdentity> current)
    {
        if (Bindings is not { Count: > 0 }) return "旧令牌缺少授权账号的身份记录";
        foreach (var (id, userId) in Bindings)
        {
            if (userId <= 0) return $"授权账号 ID {id} 缺少原始身份记录";
            if (!current.TryGetValue(id, out var account)) return $"授权账号 ID {id} 已删除或缺少 Telegram 用户 ID";
            if (account.UserId != userId) return $"授权账号 ID {id} 的 Telegram 用户 ID 已变化";
        }
        return null;
    }
}
internal sealed record OpenLog(DateTime TimeUtc, string TokenId, string Operation, int Status);
internal sealed record OpenResponse(int Status, object Body);

internal sealed class OpenTokenStore
{
    private const string ManualRevocation = "管理员手动撤销";
    private readonly object _gate = new();
    private readonly string _path;
    private readonly string _replyPausePath;
    private readonly string _requests;
    private OpenToken[] _tokens;
    private bool _replyPaused;
    private readonly Queue<OpenLog> _logs = new();
    private readonly Dictionary<string, DateTime> _lastUsed = new();
    private DateTime _nextSweep;

    public bool ReplyPaused
    {
        get { lock (_gate) return _replyPaused; }
    }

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
        _replyPausePath = Path.Combine(root, "reply-pause.json");
        _requests = Path.Combine(root, "requests");
        // 全局暂停单独保存，以便旧版本仍能直接读取令牌数组。
        _replyPaused = File.Exists(_replyPausePath) && JsonSerializer.Deserialize<bool>(File.ReadAllBytes(_replyPausePath));
        _tokens = File.Exists(_path) ? JsonSerializer.Deserialize<OpenToken[]>(File.ReadAllBytes(_path))
            ?? throw new InvalidDataException("令牌文件格式无效") : [];
        // 旧版令牌仍可使用已授权的业务操作，已下线的权限不再出现在授权摘要里。
        _tokens = _tokens.Where(t => t != null).Select(t => t with
        {
            Scopes = (t.Scopes ?? []).Where(s => s != null && OpenCatalog.Scopes.ContainsKey(s)).ToArray(),
            MessageTargets = t.MessageTargets?.Where(target => target != null).ToArray()
        }).ToArray();
    }

    public object Overview(object accounts, OpenPanelCatalog catalog)
    {
        lock (_gate)
        {
            return new
            {
                replyPaused = _replyPaused,
                tokens = _tokens.Select(t => new
                {
                    t.Id, t.Name, t.Prefix, t.AccountIds, t.Scopes, t.CreatedAtUtc, t.RevokedAtUtc,
                    t.ExpiresAtUtc, t.RevocationReason, t.Revision,
                    messageTargets = t.MessageTargets?.Select(m => new OpenMessageTargetDto(m.AccountId, m.GroupId, m.UserId)).ToArray() ?? [],
                    t.ReplyPolicy,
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

    public string Create(string name, Dictionary<int, long> bindings, string[] scopes,
        OpenMessageTarget[]? messageTargets = null, OpenReplyPolicy? replyPolicy = null, DateTime? expiresAtUtc = null)
    {
        var secret = "tp_" + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var token = new OpenToken(Guid.NewGuid().ToString("N"), name, secret[..11], Hash(secret),
            new(bindings), scopes, DateTime.UtcNow, MessageTargets: messageTargets,
            ReplyPolicy: scopes.Contains(MessageScopes.Reply) ? replyPolicy ?? new OpenReplyPolicy() : null,
            ExpiresAtUtc: expiresAtUtc);
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            SaveTokens([token, .. _tokens]);
        }
        return secret;
    }

    public OpenToken? Editable(string id)
    {
        lock (_gate) return _tokens.FirstOrDefault(t => t.Id == id && t.RevokedAtUtc == null);
    }

    public bool Update(OpenToken original, string name, Dictionary<int, long> bindings, string[] scopes,
        OpenMessageTarget[]? targets, OpenReplyPolicy? policy, DateTime? expiresAtUtc)
    {
        lock (_gate)
        {
            // 校验账号和消息目标期间可能发生了撤销、暂停回复或其他管理员的编辑。
            if (!ReferenceEquals(Editable(original.Id), original)) return false;
            ReplaceToken(original with
            {
                Name = name, Bindings = bindings, Scopes = scopes, MessageTargets = targets,
                ReplyPolicy = scopes.Contains(MessageScopes.Reply) ? policy ?? new OpenReplyPolicy() : null,
                ExpiresAtUtc = expiresAtUtc, Revision = original.Revision + 1
            });
            return true;
        }
    }

    public bool Revoke(string id, string reason = ManualRevocation, long? expectedRevision = null)
    {
        lock (_gate)
        {
            var token = _tokens.FirstOrDefault(t => t.Id == id);
            if (token == null || (expectedRevision.HasValue && token.Revision != expectedRevision)) return false;
            if (token.RevokedAtUtc == null)
                ReplaceToken(token with { RevokedAtUtc = DateTime.UtcNow, RevocationReason = reason });
            return true;
        }
    }

    public bool SetReplyPaused(string id, bool paused)
    {
        lock (_gate)
        {
            var token = Active(id);
            if (token?.ReplyPolicy is not { } policy || !token.Scopes.Contains(MessageScopes.Reply)) return false;
            if (policy.Paused != paused)
                ReplaceToken(token with { ReplyPolicy = policy with { Paused = paused }, Revision = token.Revision + 1 });
            return true;
        }
    }

    public void SetReplyPaused(bool paused)
    {
        lock (_gate)
        {
            if (_replyPaused == paused) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_replyPausePath)!);
            AtomicWrite(_replyPausePath, paused);
            _replyPaused = paused;
        }
    }

    public OpenToken? Authenticate(string secret)
    {
        if (secret.Length != 46 || !secret.StartsWith("tp_", StringComparison.Ordinal)) return null;
        var digest = Hash(secret);
        lock (_gate)
            return _tokens.FirstOrDefault(t => t.IsActive && CryptographicOperations.FixedTimeEquals(digest, t.Digest));
    }

    public OpenToken? Active(string id)
    {
        lock (_gate)
            return _tokens.FirstOrDefault(t => t.Id == id && t.IsActive);
    }

    internal static Task<Dictionary<int, OpenAccountIdentity>> ReadAccountsAsync(AppDbContext db, int[] ids, CancellationToken ct) =>
        db.Accounts.AsNoTracking().Where(a => ids.Contains(a.Id) && a.UserId > 0)
            .Select(a => new OpenAccountIdentity(a.Id, a.UserId, a.Nickname, a.Username)
            {
                CanOperate = a.IsActive && (a.Category == null || !a.Category.ExcludeFromOperations)
            }).ToDictionaryAsync(a => a.Id, ct);

    // 手机号重新注册后面板会复用主键。旧令牌缺少身份快照时同样要求重新授权。
    public async Task<Dictionary<int, OpenAccountIdentity>?> GetAuthorizedAccountsAsync(
        OpenToken token, AppDbContext db, CancellationToken ct)
    {
        var current = await ReadAccountsAsync(db, token.AccountIds, ct);
        if (token.IdentityError(current) is not { } reason)
            return Active(token.Id)?.Revision == token.Revision ? current : null;
        await RevokeAsync(token.Id, db, reason, token.Revision);
        return null;
    }

    public async Task<bool> ValidateAsync(OpenToken token, AppDbContext db, CancellationToken ct) =>
        await GetAuthorizedAccountsAsync(token, db, ct) != null;

    public async Task<bool> RevokeAsync(string id, AppDbContext db, string reason = ManualRevocation, long? expectedRevision = null)
    {
        if (!Revoke(id, reason, expectedRevision)) return false;
        await OpenTaskOperations.CancelPendingAsync(db, id);
        return true;
    }

    public OpenToken[] ActiveTokens()
    {
        lock (_gate) return _tokens.Where(t => t.IsActive).ToArray();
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

    private void ReplaceToken(OpenToken updated) =>
        SaveTokens(_tokens.Select(t => t.Id == updated.Id ? updated : t).ToArray());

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
        // Windows 短暂占用刚写完的 JSON 时会拒绝替换。只重试同一份已写好的文件，绝不重放业务操作。
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temporary, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && attempt < 3
                && ex is IOException or UnauthorizedAccessException && (ex.HResult & 0xffff) is 5 or 32 or 33)
            {
                Thread.Sleep(25 * (attempt + 1));
            }
        }
    }

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));
    private sealed record Receipt(string Fingerprint, OpenResponse? Result, long Revision = 0);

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
            if (Active(call.TokenId)?.Revision != call.Token.Revision)
                throw new OpenApiException(401, "unauthorized", "令牌授权已变化或失效");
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
                // 缩小授权后不能重新返回旧范围的结果，也不能重复执行原来的写操作。
                if (prior.Revision != call.Token.Revision)
                    throw new OpenApiException(409, "authorization_changed", "令牌授权已变化，请在面板核对原操作结果");
                return prior.Result ?? throw new OpenApiException(409, "outcome_unknown", "请求正在执行或结果待核对，请沿用原请求编号查询");
            }
            AtomicWrite(path, new Receipt(fingerprint, null, call.Token.Revision));
        }
        var response = await execute();
        // 登录二维码仅返回给本次调用，重复请求仍由占位回执阻止二次登录。
        if (operation.Scope == OpenPanelOperations.Scope && call.Text("action").StartsWith("POST /accounts/login/qr/", StringComparison.Ordinal))
            return response;
        // 将业务结果按对外 JSON 合同固化，重放时保持与首次响应相同的字段名。
        var result = JsonSerializer.SerializeToElement(response.Body, ResponseOptions);
        try
        {
            // 与重放读取共用锁，避免 Windows 上读取占位文件时拒绝替换。执行外部操作期间仍然释放锁。
            lock (_gate)
                AtomicWrite(path, new Receipt(fingerprint, response with { Body = result }, call.Token.Revision));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            call.Get<ILoggerFactory>().CreateLogger("OpenApi").LogError(
                "开放接口 {Operation} 保存最终回执失败，已保留原占位，异常类型 {Type}", operation.Name, ex.GetType().Name);
            throw new OpenApiException(409, "outcome_unknown", "最终回执保存失败，请先核对实际结果，并沿用原请求编号");
        }
        return response;
    }

    private static readonly JsonSerializerOptions ResponseOptions = new(JsonSerializerDefaults.Web);
}
