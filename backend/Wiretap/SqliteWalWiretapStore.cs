using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Specter.Daemon.Contracts;

namespace Specter.Daemon.Wiretap;

/// <summary>
/// SQLite WAL-backed HTTP wiretap cassette store with synchronized external-content FTS5 full-text search.
/// </summary>
public sealed class SqliteWalWiretapStore : IDisposable, IAsyncDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SqliteConnection? _inMemoryKeepAlive;
    private readonly bool _isInMemory;
    private int _disposed;

    public string DatabasePath { get; }

    public SqliteWalWiretapStore(string dbPath = "specter_wiretap.db")
    {
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            throw new ArgumentException("Database path cannot be empty.", nameof(dbPath));
        }

        if (string.Equals(dbPath, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            var memId = Guid.NewGuid().ToString("N");
            DatabasePath = dbPath;
            _isInMemory = true;
            _connectionString = $"Data Source=specter_wiretap_{memId};Mode=Memory;Cache=Shared";
            _inMemoryKeepAlive = new SqliteConnection(_connectionString);
            _inMemoryKeepAlive.Open();
        }
        else
        {
            DatabasePath = Path.GetFullPath(dbPath);
            _isInMemory = false;
            var directory = Path.GetDirectoryName(DatabasePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            _connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true
            }.ToString();
        }

        InitializeSchemaAndSeed();
    }

    public async Task<List<WiretapCassetteDto>> SearchAsync(
        string? query = null,
        int limit = 50,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var clampedLimit = Math.Clamp(limit, 1, 500);

        if (_isInMemory)
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(query))
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT id, captured_at_utc, http_method, path_and_query, status_code,
                           duration_ms, request_headers_json, request_body, response_body, merkle_hash
                    FROM cassettes
                    ORDER BY captured_at_utc DESC
                    LIMIT $limit;
                    """;
                cmd.Parameters.AddWithValue("$limit", clampedLimit);
                return await ReadCassettesAsync(cmd, ct).ConfigureAwait(false);
            }

            var ftsQuery = BuildFts5Query(query);
            if (!string.IsNullOrEmpty(ftsQuery))
            {
                try
                {
                    await using var ftsCmd = conn.CreateCommand();
                    ftsCmd.CommandText = """
                        SELECT c.id, c.captured_at_utc, c.http_method, c.path_and_query, c.status_code,
                               c.duration_ms, c.request_headers_json, c.request_body, c.response_body, c.merkle_hash
                        FROM cassettes c
                        INNER JOIN cassettes_fts f ON c.rowid = f.rowid
                        WHERE cassettes_fts MATCH $ftsQuery
                        ORDER BY bm25(cassettes_fts), c.captured_at_utc DESC
                        LIMIT $limit;
                        """;
                    ftsCmd.Parameters.AddWithValue("$ftsQuery", ftsQuery);
                    ftsCmd.Parameters.AddWithValue("$limit", clampedLimit);

                    return await ReadCassettesAsync(ftsCmd, ct).ConfigureAwait(false);
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 1 && ex.Message.Contains("fts5", StringComparison.OrdinalIgnoreCase))
                {
                    // Fall back to LIKE search below if user input cannot be tokenized cleanly by FTS5.
                }
            }

            await using var fallbackCmd = conn.CreateCommand();
            fallbackCmd.CommandText = """
                SELECT id, captured_at_utc, http_method, path_and_query, status_code,
                       duration_ms, request_headers_json, request_body, response_body, merkle_hash
                FROM cassettes
                WHERE http_method LIKE $pattern ESCAPE '\'
                   OR path_and_query LIKE $pattern ESCAPE '\'
                   OR request_body LIKE $pattern ESCAPE '\'
                   OR response_body LIKE $pattern ESCAPE '\'
                ORDER BY captured_at_utc DESC
                LIMIT $limit;
                """;
            fallbackCmd.Parameters.AddWithValue("$pattern", $"%{EscapeLikePattern(query.Trim())}%");
            fallbackCmd.Parameters.AddWithValue("$limit", clampedLimit);

            return await ReadCassettesAsync(fallbackCmd, ct).ConfigureAwait(false);
        }
        finally
        {
            if (_isInMemory)
            {
                _writeLock.Release();
            }
        }
    }

    public async Task<WiretapCassetteDto?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var trimmedId = id.Trim();
        if (_isInMemory)
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, captured_at_utc, http_method, path_and_query, status_code,
                       duration_ms, request_headers_json, request_body, response_body, merkle_hash
                FROM cassettes
                WHERE id = $id
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$id", trimmedId);

            var items = await ReadCassettesAsync(cmd, ct).ConfigureAwait(false);
            return items.Count > 0 ? items[0] : null;
        }
        finally
        {
            if (_isInMemory)
            {
                _writeLock.Release();
            }
        }
    }

    public async Task<WiretapCassetteDto> RecordAsync(WiretapCassetteDto cassette, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(cassette);

        var normalized = NormalizeCassette(cassette);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = conn.BeginTransaction(deferred: false);

            await UpsertCassetteSynchronizedAsync(conn, tx, normalized, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);

            return normalized;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var trimmedId = id.Trim();
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = conn.BeginTransaction(deferred: false);

            int rowsDeleted;
            await using (var delMain = conn.CreateCommand())
            {
                delMain.Transaction = tx;
                delMain.CommandText = "DELETE FROM cassettes WHERE id = $id;";
                delMain.Parameters.AddWithValue("$id", trimmedId);
                rowsDeleted = await delMain.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return rowsDeleted > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void InitializeSchemaAndSeed()
    {
        _writeLock.Wait();
        try
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();

            using (var pragmaCmd = conn.CreateCommand())
            {
                pragmaCmd.CommandText = _isInMemory
                    ? "PRAGMA busy_timeout=5000; PRAGMA read_uncommitted=ON;"
                    : """
                      PRAGMA busy_timeout=5000;
                      PRAGMA journal_mode=WAL;
                      PRAGMA synchronous=NORMAL;
                      """;
                pragmaCmd.ExecuteNonQuery();
            }

            using var tx = conn.BeginTransaction(deferred: false);

            using (var ddlCmd = conn.CreateCommand())
            {
                ddlCmd.Transaction = tx;
                ddlCmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS cassettes (
                        id TEXT PRIMARY KEY,
                        captured_at_utc TEXT NOT NULL,
                        http_method TEXT NOT NULL,
                        path_and_query TEXT NOT NULL,
                        status_code INTEGER NOT NULL,
                        duration_ms REAL NOT NULL,
                        request_headers_json TEXT NOT NULL,
                        request_body TEXT NOT NULL,
                        response_body TEXT NOT NULL,
                        merkle_hash TEXT NOT NULL
                    );
                    """;
                ddlCmd.ExecuteNonQuery();
            }

            EnsureExternalContentFtsSchema(conn, tx);

            long count;
            using (var countCmd = conn.CreateCommand())
            {
                countCmd.Transaction = tx;
                countCmd.CommandText = "SELECT COUNT(*) FROM cassettes;";
                count = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            if (count == 0)
            {
                foreach (var seed in CreateSeedCassettes())
                {
                    UpsertCassetteSynchronizedAsync(conn, tx, seed, CancellationToken.None).GetAwaiter().GetResult();
                }
            }

            tx.Commit();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static void EnsureExternalContentFtsSchema(SqliteConnection conn, SqliteTransaction tx)
    {
        string? existingFtsSql = null;
        using (var checkCmd = conn.CreateCommand())
        {
            checkCmd.Transaction = tx;
            checkCmd.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name='cassettes_fts';";
            existingFtsSql = checkCmd.ExecuteScalar() as string;
        }

        var needsRebuild = false;
        if (existingFtsSql is not null &&
            !existingFtsSql.Contains("content='cassettes'", StringComparison.OrdinalIgnoreCase))
        {
            using var dropCmd = conn.CreateCommand();
            dropCmd.Transaction = tx;
            dropCmd.CommandText = """
                DROP TRIGGER IF EXISTS cassettes_ai;
                DROP TRIGGER IF EXISTS cassettes_ad;
                DROP TRIGGER IF EXISTS cassettes_au;
                DROP TABLE IF EXISTS cassettes_fts;
                """;
            dropCmd.ExecuteNonQuery();
            needsRebuild = true;
        }

        using (var ftsDdl = conn.CreateCommand())
        {
            ftsDdl.Transaction = tx;
            ftsDdl.CommandText = """
                CREATE VIRTUAL TABLE IF NOT EXISTS cassettes_fts USING fts5(
                    http_method,
                    path_and_query,
                    request_body,
                    response_body,
                    content='cassettes',
                    content_rowid='rowid'
                );

                CREATE TRIGGER IF NOT EXISTS cassettes_ai AFTER INSERT ON cassettes BEGIN
                    INSERT INTO cassettes_fts(rowid, http_method, path_and_query, request_body, response_body)
                    VALUES (new.rowid, new.http_method, new.path_and_query, new.request_body, new.response_body);
                END;

                CREATE TRIGGER IF NOT EXISTS cassettes_ad AFTER DELETE ON cassettes BEGIN
                    INSERT INTO cassettes_fts(cassettes_fts, rowid, http_method, path_and_query, request_body, response_body)
                    VALUES ('delete', old.rowid, old.http_method, old.path_and_query, old.request_body, old.response_body);
                END;

                CREATE TRIGGER IF NOT EXISTS cassettes_au AFTER UPDATE ON cassettes BEGIN
                    INSERT INTO cassettes_fts(cassettes_fts, rowid, http_method, path_and_query, request_body, response_body)
                    VALUES ('delete', old.rowid, old.http_method, old.path_and_query, old.request_body, old.response_body);
                    INSERT INTO cassettes_fts(rowid, http_method, path_and_query, request_body, response_body)
                    VALUES (new.rowid, new.http_method, new.path_and_query, new.request_body, new.response_body);
                END;
                """;
            ftsDdl.ExecuteNonQuery();
        }

        if (needsRebuild)
        {
            using var rebuildCmd = conn.CreateCommand();
            rebuildCmd.Transaction = tx;
            rebuildCmd.CommandText = "INSERT INTO cassettes_fts(cassettes_fts) VALUES('rebuild');";
            rebuildCmd.ExecuteNonQuery();
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var pragma = conn.CreateCommand();
        pragma.CommandText = _isInMemory
            ? "PRAGMA busy_timeout=5000; PRAGMA read_uncommitted=ON;"
            : "PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";
        await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        return conn;
    }

    private static async Task UpsertCassetteSynchronizedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        WiretapCassetteDto cassette,
        CancellationToken ct)
    {
        await using var upsertMain = conn.CreateCommand();
        upsertMain.Transaction = tx;
        upsertMain.CommandText = """
            INSERT INTO cassettes (
                id, captured_at_utc, http_method, path_and_query, status_code,
                duration_ms, request_headers_json, request_body, response_body, merkle_hash
            ) VALUES (
                $id, $capturedAtUtc, $httpMethod, $pathAndQuery, $statusCode,
                $durationMs, $requestHeadersJson, $requestBody, $responseBody, $merkleHash
            )
            ON CONFLICT(id) DO UPDATE SET
                captured_at_utc = excluded.captured_at_utc,
                http_method = excluded.http_method,
                path_and_query = excluded.path_and_query,
                status_code = excluded.status_code,
                duration_ms = excluded.duration_ms,
                request_headers_json = excluded.request_headers_json,
                request_body = excluded.request_body,
                response_body = excluded.response_body,
                merkle_hash = excluded.merkle_hash;
            """;
        upsertMain.Parameters.AddWithValue("$id", cassette.Id);
        upsertMain.Parameters.AddWithValue("$capturedAtUtc", cassette.CapturedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        upsertMain.Parameters.AddWithValue("$httpMethod", cassette.HttpMethod);
        upsertMain.Parameters.AddWithValue("$pathAndQuery", cassette.PathAndQuery);
        upsertMain.Parameters.AddWithValue("$statusCode", cassette.StatusCode);
        upsertMain.Parameters.AddWithValue("$durationMs", cassette.DurationMs);
        upsertMain.Parameters.AddWithValue("$requestHeadersJson", cassette.RequestHeadersJson);
        upsertMain.Parameters.AddWithValue("$requestBody", cassette.RequestBody);
        upsertMain.Parameters.AddWithValue("$responseBody", cassette.ResponseBody);
        upsertMain.Parameters.AddWithValue("$merkleHash", cassette.MerkleHash);
        await upsertMain.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<List<WiretapCassetteDto>> ReadCassettesAsync(SqliteCommand cmd, CancellationToken ct)
    {
        var results = new List<WiretapCassetteDto>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var capturedText = reader.GetString(1);
            var capturedAt = DateTime.TryParse(
                capturedText,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed)
                ? parsed.ToUniversalTime()
                : DateTime.UtcNow;

            var duration = reader.GetDouble(5);
            if (!double.IsFinite(duration) || duration < 0.0)
            {
                duration = 0.0;
            }

            results.Add(new WiretapCassetteDto(
                Id: reader.GetString(0),
                CapturedAtUtc: capturedAt,
                HttpMethod: reader.GetString(2),
                PathAndQuery: reader.GetString(3),
                StatusCode: reader.GetInt32(4),
                DurationMs: duration,
                RequestHeadersJson: reader.GetString(6),
                RequestBody: reader.GetString(7),
                ResponseBody: reader.GetString(8),
                MerkleHash: reader.GetString(9)));
        }

        return results;
    }

    private static WiretapCassetteDto NormalizeCassette(WiretapCassetteDto cassette)
    {
        var id = string.IsNullOrWhiteSpace(cassette.Id)
            ? $"cassette-{Guid.NewGuid():N}"
            : cassette.Id.Trim();
        var method = string.IsNullOrWhiteSpace(cassette.HttpMethod)
            ? "GET"
            : cassette.HttpMethod.Trim().ToUpperInvariant();
        var path = string.IsNullOrWhiteSpace(cassette.PathAndQuery)
            ? "/"
            : cassette.PathAndQuery.Trim();
        var headers = string.IsNullOrWhiteSpace(cassette.RequestHeadersJson)
            ? "{}"
            : cassette.RequestHeadersJson;
        var reqBody = cassette.RequestBody ?? string.Empty;
        var respBody = cassette.ResponseBody ?? string.Empty;
        var hash = string.IsNullOrWhiteSpace(cassette.MerkleHash)
            ? StructuralJsonDiffer.ComputeMerkleHash(respBody)
            : cassette.MerkleHash;
        var duration = double.IsFinite(cassette.DurationMs)
            ? Math.Max(0.0, cassette.DurationMs)
            : 0.0;

        return cassette with
        {
            Id = id,
            CapturedAtUtc = cassette.CapturedAtUtc == default ? DateTime.UtcNow : cassette.CapturedAtUtc.ToUniversalTime(),
            HttpMethod = method,
            PathAndQuery = path,
            DurationMs = duration,
            RequestHeadersJson = headers,
            RequestBody = reqBody,
            ResponseBody = respBody,
            MerkleHash = hash
        };
    }

    private static string BuildFts5Query(string rawQuery)
    {
        const int maxTerms = 64;
        var parts = new List<string>();
        var current = new StringBuilder();
        var hasAlphaNum = false;

        foreach (var ch in rawQuery)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_')
            {
                current.Append(ch);
                if (char.IsLetterOrDigit(ch))
                {
                    hasAlphaNum = true;
                }
            }
            else if (current.Length > 0)
            {
                if (hasAlphaNum)
                {
                    parts.Add($"\"{current}\"*");
                    if (parts.Count >= maxTerms)
                    {
                        current.Clear();
                        hasAlphaNum = false;
                        break;
                    }
                }
                current.Clear();
                hasAlphaNum = false;
            }
        }

        if (current.Length > 0 && hasAlphaNum && parts.Count < maxTerms)
        {
            parts.Add($"\"{current}\"*");
        }

        return string.Join(' ', parts);
    }

    private static string EscapeLikePattern(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch is '%' or '_' or '\\')
            {
                sb.Append('\\');
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static List<WiretapCassetteDto> CreateSeedCassettes()
    {
        var now = DateTime.UtcNow;

        var items = new[]
        {
            new WiretapCassetteDto(
                Id: "cassette-order-get-42",
                CapturedAtUtc: now.AddMinutes(-18),
                HttpMethod: "GET",
                PathAndQuery: "/api/orders/42",
                StatusCode: 200,
                DurationMs: 18.4,
                RequestHeadersJson: "{\"Accept\":\"application/json\",\"X-Correlation-Id\":\"corr-order-42\"}",
                RequestBody: string.Empty,
                ResponseBody: "{\"id\":42,\"orderNumber\":\"ORD-1042\",\"customerEmail\":\"alice@commerce.example\",\"statusCode\":\"PAID\",\"totalCents\":14990,\"couponCode\":\"SPRING15\",\"items\":[{\"sku\":\"SKU-KB-01\",\"qty\":1,\"unitPriceCents\":14990}]}",
                MerkleHash: string.Empty),
            new WiretapCassetteDto(
                Id: "cassette-checkout-confirm",
                CapturedAtUtc: now.AddMinutes(-12),
                HttpMethod: "POST",
                PathAndQuery: "/api/checkout/confirm",
                StatusCode: 201,
                DurationMs: 64.2,
                RequestHeadersJson: "{\"Content-Type\":\"application/json\",\"Authorization\":\"Bearer demo-token\"}",
                RequestBody: "{\"cartId\":\"cart-881\",\"customerId\":107,\"couponCode\":\"VIP20\",\"paymentMethod\":\"card_visa\"}",
                ResponseBody: "{\"orderId\":1094,\"status\":\"CONFIRMED\",\"chargedCents\":23920,\"discountApplied\":true,\"currency\":\"USD\"}",
                MerkleHash: string.Empty),
            new WiretapCassetteDto(
                Id: "cassette-inventory-reserve",
                CapturedAtUtc: now.AddMinutes(-7),
                HttpMethod: "PUT",
                PathAndQuery: "/api/inventory/sku-kb-01/reserve",
                StatusCode: 200,
                DurationMs: 27.8,
                RequestHeadersJson: "{\"Content-Type\":\"application/json\",\"X-Idempotency-Key\":\"idem-991\"}",
                RequestBody: "{\"warehouse\":\"us-east-1\",\"quantity\":2,\"orderRef\":\"ORD-1042\"}",
                ResponseBody: "{\"sku\":\"sku-kb-01\",\"reserved\":2,\"remainingStock\":48,\"warehouse\":\"us-east-1\"}",
                MerkleHash: string.Empty),
            new WiretapCassetteDto(
                Id: "cassette-orders-search",
                CapturedAtUtc: now.AddMinutes(-3),
                HttpMethod: "GET",
                PathAndQuery: "/api/orders?customerId=107&status=PAID",
                StatusCode: 200,
                DurationMs: 41.5,
                RequestHeadersJson: "{\"Accept\":\"application/json\"}",
                RequestBody: string.Empty,
                ResponseBody: "{\"items\":[{\"id\":42,\"totalCents\":14990,\"couponCode\":\"SPRING15\",\"status\":\"PAID\"},{\"id\":43,\"totalCents\":8900,\"couponCode\":null,\"status\":\"PAID\"}],\"totalCount\":2,\"page\":1}",
                MerkleHash: string.Empty)
        };

        return items.Select(NormalizeCassette).ToList();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _inMemoryKeepAlive?.Dispose();
        _writeLock.Dispose();

        if (!_isInMemory)
        {
            using var clearConn = new SqliteConnection(_connectionString);
            SqliteConnection.ClearPool(clearConn);
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
