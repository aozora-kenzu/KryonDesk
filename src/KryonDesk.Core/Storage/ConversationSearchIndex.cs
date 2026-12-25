using System.Text;
using System.Text.RegularExpressions;
using KryonDesk.Core.Models;
using Microsoft.Data.Sqlite;

namespace KryonDesk.Core.Storage;

// Indeks pencarian full-text portable (SQLite FTS5) untuk pencarian Ctrl+K instan di seluruh riwayat percakapan
public sealed partial class ConversationSearchIndex : IDisposable
{
    private readonly string _connectionString;
    private readonly Action<string, Exception>? _onError;
    private readonly object _lock = new();
    private bool _initialized;
    private bool _disposed;
    private volatile bool _available;

    public bool IsAvailable
    {
        get
        {
            lock (_lock)
            {
                return EnsureInitializedLocked();
            }
        }
    }

    public ConversationSearchIndex(string dbPath, Action<string, Exception>? onError = null)
    {
        _onError = onError;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
    }

    // Inisialisasi lazy agar proses anak seperti `--mcp-bridge` tidak membuka/membuat search-index.db
    private bool EnsureInitializedLocked()
    {
        if (_disposed)
        {
            return false;
        }

        if (_initialized)
        {
            return _available;
        }

        _initialized = true;
        try
        {
            var dir = Path.GetDirectoryName(new SqliteConnectionStringBuilder(_connectionString).DataSource);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var conn = OpenConfiguredConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "PRAGMA journal_mode=WAL; " +
                "CREATE VIRTUAL TABLE IF NOT EXISTS conversations_fts USING fts5(" +
                "conversation_id UNINDEXED, title, body, tokenize='unicode61');";
            cmd.ExecuteNonQuery();
            _available = true;
        }
        catch (Exception ex)
        {
            _available = false;
            ReportError("Failed to initialize conversation search index.", ex);
        }

        return _available;
    }

    private SqliteConnection OpenConfiguredConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void ReportError(string message, Exception ex)
    {
        try
        {
            _onError?.Invoke(message, ex);
        }
        catch
        {
            // Jangan biarkan callback logger merusak alur indeks pencarian
        }
    }

    public void SyncAll(IEnumerable<ConversationRecord> conversations)
    {
        lock (_lock)
        {
            if (!EnsureInitializedLocked()) return;
            try
            {
                using var conn = OpenConfiguredConnection();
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
            catch (Exception ex)
            {
                ReportError("Failed to sync conversation search index.", ex);
            }
        }
    }

    public void Upsert(ConversationRecord conversation)
    {
        if (string.IsNullOrWhiteSpace(conversation.Id)) return;
        lock (_lock)
        {
            if (!EnsureInitializedLocked()) return;
            try
            {
                using var conn = OpenConfiguredConnection();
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
            catch (Exception ex)
            {
                ReportError($"Failed to upsert conversation '{conversation.Id}' in search index.", ex);
            }
        }
    }

    public void Delete(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        lock (_lock)
        {
            if (!EnsureInitializedLocked()) return;
            try
            {
                using var conn = OpenConfiguredConnection();
                using var del = conn.CreateCommand();
                del.CommandText = "DELETE FROM conversations_fts WHERE conversation_id = $id;";
                del.Parameters.AddWithValue("$id", conversationId);
                del.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                ReportError($"Failed to delete conversation '{conversationId}' from search index.", ex);
            }
        }
    }

    public List<string> SearchIds(string rawQuery, int limit = 25)
    {
        var results = new List<string>();
        var ftsQuery = BuildSafeFtsQuery(rawQuery);
        if (string.IsNullOrWhiteSpace(ftsQuery))
        {
            return results;
        }

        lock (_lock)
        {
            if (!EnsureInitializedLocked()) return results;
            try
            {
                using var conn = OpenConfiguredConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "SELECT conversation_id FROM conversations_fts " +
                    "WHERE conversations_fts MATCH $q " +
                    "ORDER BY bm25(conversations_fts, 0.0, 3.0, 1.0) " +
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
            catch (Exception ex)
            {
                ReportError("Failed to query conversation search index.", ex);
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
            _disposed = true;
            _initialized = true;
            _available = false;
            try { SqliteConnection.ClearAllPools(); }
            catch { }
        }
    }

    [GeneratedRegex(@"[\p{L}\p{N}_]+", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();
}
