using Microsoft.Data.Sqlite;
using TelegramPanel.Core.Services.Telegram;

namespace TelegramPanel.Web.OpenApi;

internal sealed class OpenReplyLedger(IConfiguration configuration, IWebHostEnvironment environment)
{
    private readonly string _path = Path.Combine(OpenTokenStore.ResolveRoot(configuration, environment), "reply-ledger.db");
    private readonly object _gate = new();

    // 单实例内将查重、检查额度和占位放在同一临界区。发送时不持锁，重启后空回执仍阻止重发。
    public (long EntryId, OpenApiException? Denial) CheckOrReserve(AgentPeer peer, int? replyTo,
        string tokenId, OpenReplyPolicy? policy, bool preview)
    {
        lock (_gate)
        {
            if (preview && !File.Exists(_path)) return (0, null);
            if (!preview) Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using var db = Connection(readOnly: preview);
            db.Open();
            if (!preview) EnsureSchema(db);

            using var command = PeerCommand(db, peer);
            command.Parameters.AddWithValue("$original", (object?)replyTo ?? DBNull.Value);
            if (replyTo.HasValue)
            {
                command.CommandText = """
                    SELECT COALESCE(sent_id, 0) FROM sends
                    WHERE owner = $owner AND kind = $kind AND peer = $peer AND original = $original
                    """;
                if (command.ExecuteScalar() is long previous)
                    return (0, previous == 0 ? UnknownOutcome() : AlreadyReplied());
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (policy != null && CheckRate(db, tokenId, policy, now) is { } limit)
                return (0, limit);
            if (preview) return (0, null);

            // 指定发送也记录回执，供人工接管判断使用。仅受限回复按令牌的公开编号计频。
            command.CommandText = """
                INSERT INTO sends (owner, kind, peer, original, token_id, started_at)
                VALUES ($owner, $kind, $peer, $original, $token, $now) RETURNING id
                """;
            command.Parameters.AddWithValue("$token", policy == null ? DBNull.Value : tokenId);
            command.Parameters.AddWithValue("$now", now);
            return ((long)command.ExecuteScalar()!, null);
        }
    }

    private static OpenApiException? CheckRate(SqliteConnection db, string tokenId, OpenReplyPolicy policy, long now)
    {
        const long hour = 3_600_000;
        var interval = policy.MinIntervalSeconds * 1000L;
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT started_at FROM sends WHERE token_id = $token AND started_at > $since
            ORDER BY started_at DESC LIMIT $limit
            """;
        query.Parameters.AddWithValue("$token", tokenId);
        query.Parameters.AddWithValue("$since", now - Math.Max(interval, hour));
        query.Parameters.AddWithValue("$limit", policy.MaxPerHour);
        using var rows = query.ExecuteReader();
        var next = now;
        var count = 0;
        while (rows.Read())
        {
            var at = rows.GetInt64(0);
            count++;
            if (count == 1) next = Math.Max(next, at + interval);
            if (count == policy.MaxPerHour) next = Math.Max(next, at + hour);
        }
        if (next == now) return null;
        var seconds = (int)Math.Ceiling((next - now) / 1000d);
        return new OpenApiException(429, "reply_rate_limited",
            $"已达到回复间隔或每小时上限，请等待 {seconds} 秒后重新预览", true, seconds);
    }

    public HashSet<int> SentIds(AgentPeer peer, int first, int last)
    {
        lock (_gate)
        {
            if (!File.Exists(_path)) return [];
            using var db = Connection(readOnly: true);
            db.Open();
            using var command = PeerCommand(db, peer);
            command.CommandText = """
                SELECT sent_id FROM sends WHERE owner = $owner AND kind = $kind AND peer = $peer
                AND sent_id BETWEEN $first AND $last
                """;
            command.Parameters.AddWithValue("$first", first);
            command.Parameters.AddWithValue("$last", last);
            using var rows = command.ExecuteReader();
            var ids = new HashSet<int>();
            while (rows.Read()) ids.Add(rows.GetInt32(0));
            return ids;
        }
    }

    // 只有已明确拒绝、确定未发出的请求才释放占位。
    public void Finish(long entryId, int? sentId)
    {
        lock (_gate)
        {
            using var db = Connection(readOnly: false);
            db.Open();
            using var command = db.CreateCommand();
            command.Parameters.AddWithValue("$id", entryId);
            if (sentId.HasValue)
            {
                command.CommandText = "UPDATE sends SET sent_id = $sent WHERE id = $id";
                command.Parameters.AddWithValue("$sent", sentId.Value);
            }
            else command.CommandText = "DELETE FROM sends WHERE id = $id";
            command.ExecuteNonQuery();
        }
    }

    public static OpenApiException UnknownOutcome() => new(409, "outcome_unknown",
        "消息正在发送或发送结果待核对，请先核对会话记录", false);

    public static OpenApiException AlreadyReplied() => new(409, "already_replied", "该消息已有回复", false);

    private SqliteConnection Connection(bool readOnly) => new(new SqliteConnectionStringBuilder
    {
        DataSource = _path,
        Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
        Pooling = false
    }.ToString());

    private static SqliteCommand PeerCommand(SqliteConnection db, AgentPeer peer)
    {
        var command = db.CreateCommand();
        command.Parameters.AddWithValue("$owner", peer.OwnerId);
        command.Parameters.AddWithValue("$kind", peer.Kind.ToString());
        command.Parameters.AddWithValue("$peer", peer.PeerId);
        return command;
    }

    private static void EnsureSchema(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS sends (
                id INTEGER PRIMARY KEY, owner INTEGER NOT NULL, kind TEXT NOT NULL, peer INTEGER NOT NULL,
                original INTEGER, token_id TEXT, started_at INTEGER NOT NULL, sent_id INTEGER,
                UNIQUE (owner, kind, peer, original)
            );
            CREATE INDEX IF NOT EXISTS sends_quota ON sends (token_id, started_at);
            CREATE INDEX IF NOT EXISTS sends_receipts ON sends (owner, kind, peer, sent_id);
            """;
        command.ExecuteNonQuery();
    }
}
