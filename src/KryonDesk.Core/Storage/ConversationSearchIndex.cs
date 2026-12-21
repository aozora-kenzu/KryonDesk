using System.Text;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;
using Microsoft.Data.Sqlite;

namespace KryonDesk.Core.Storage;

// Indeks pencarian full-text portable (SQLite FTS5) untuk pencarian Ctrl+K instan di seluruh riwayat percakapan
public sealed partial class ConversationSearchIndex : IDisposable
{
    private readonly string _connectionString;
    private readonly object _lock = new();
    private bool _available;

    public bool IsAvailable => _available;

    public ConversationSearchIndex(string dbPath)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        Initialize();
    }

    private void Initialize()
    {
        lock (_lock)
        {
            try
            {
                var dir = Path.GetDirectoryName(new SqliteConnectionStringBuilder(_connectionString).DataSource);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "CREATE VIRTUAL TABLE IF NOT EXISTS conversations_fts USING fts5(" +
                    "conversation_id UNINDEXED, title, body, tokenize='unicode61');";
                cmd.ExecuteNonQuery();
                _available = true;
            }
            catch
            {
                _available = false;
            }
        }
    }

    public void SyncAll(IEnumerable<ConversationRecord> conversations)
    {
        if (!_available) return;
        lock (_lock)
        {
            try
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                using var tx = conn.BeginTransaction();

                using (var delAll = conn.CreateCommand())
                {
                    delAll.Transaction = tx;
                    delAll.CommandText = "DELETE FROM conversations_fts;";
                    delAll.ExecuteNonQuery();
                }

                foreach (var conv in conversations)
                {
                    InsertRow(conn, tx, conv);
                }

                tx.Commit();
            }
            catch
            {
            }
        }
    }

    public void Upsert(ConversationRecord conversation)
    {
        if (!_available || string.IsNullOrWhiteSpace(conversation.Id)) return;
        lock (_lock)
        {
            try
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                using var tx = conn.BeginTransaction();

                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM conversations_fts WHERE conversation_id = $id;";
                    del.Parameters.AddWithValue("$id", conversation.Id);
                    del.ExecuteNonQuery();
                }

                InsertRow(conn, tx, conversation);
                tx.Commit();
            }
            catch
            {
            }
        }
    }

    public void Delete(string conversationId)
    {
        if (!_available || string.IsNullOrWhiteSpace(conversationId)) return;
        lock (_lock)
        {
            try
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                using var del = conn.CreateCommand();
                del.CommandText = "DELETE FROM conversations_fts WHERE conversation_id = $id;";
                del.Parameters.AddWithValue("$id", conversationId);
                del.ExecuteNonQuery();
            }
            catch
            {
            }
        }
    }

    public List<string> SearchIds(string rawQuery, int limit = 25)
    {
        var results = new List<string>();
        if (!_available) return results;

        var ftsQuery = BuildSafeFtsQuery(rawQuery);
        if (string.IsNullOrWhiteSpace(ftsQuery))
        {
            return results;
        }

        lock (_lock)
        {
            try
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "SELECT conversation_id FROM conversations_fts " +
                    "WHERE conversations_fts MATCH $q " +
                    "ORDER BY bm25(conversations_fts, 3.0, 1.0) " +
                    "LIMIT $limit;";
                cmd.Parameters.AddWithValue("$q", ftsQuery);
                cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(0))
                    {
                        results.Add(reader.GetString(0));
                    }
                }
            }
            catch
            {
                return [];
            }
        }

        return results;
    }

    // Membangun query FTS5 aman dari tanda baca agar input user tidak memicu error sintaks
    public static string BuildSafeFtsQuery(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return string.Empty;
        }

        var tokens = TokenRegex()
            .Matches(rawQuery)
            .Select(m => m.Value.Trim())
            .Where(t => t.Length > 0)
            .Take(8)
            .Select(t => $"\"{t}\"*")
            .ToList();

        return tokens.Count == 0 ? string.Empty : string.Join(" AND ", tokens);
    }

    private static void InsertRow(SqliteConnection conn, SqliteTransaction tx, ConversationRecord conv)
    {
        var sb = new StringBuilder();
        foreach (var msg in conv.Messages)
        {
            if (!string.IsNullOrWhiteSpace(msg.Content))
            {
                sb.AppendLine(msg.Content);
            }
        }

        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO conversations_fts (conversation_id, title, body) VALUES ($id, $title, $body);";
        ins.Parameters.AddWithValue("$id", conv.Id);
        ins.Parameters.AddWithValue("$title", conv.Title ?? string.Empty);
        ins.Parameters.AddWithValue("$body", sb.ToString());
        ins.ExecuteNonQuery();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _available = false;
            try { SqliteConnection.ClearAllPools(); }
            catch { }
        }
    }

    [GeneratedRegex(@"[\p{L}\p{N}_]+", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();
}
