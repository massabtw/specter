using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Specter.Daemon.Contracts;

namespace Specter.Daemon.Wiretap;

/// <summary>
/// SQLite WAL-backed HTTP wiretap cassette store with synchronized FTS5 full-text search.
/// </summary>
public sealed class SqliteWalWiretapStore : IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SqliteConnection? _inMemoryKeepAlive;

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
            _connectionString = $"Data Source=specter_wiretap_{memId};Mode=Memory;Cache=Shared";
            _inMemoryKeepAlive = new SqliteConnection(_connectionString);
            _inMemoryKeepAlive.Open();
        }
        else
        {
            DatabasePath = Path.GetFullPath(dbPath);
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
        var clampedLimit = Math.Clamp(limit, 1, 500);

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
                    INNER JOIN cassettes_fts f ON c.id = f.id
                    WHERE cassettes_fts MATCH $ftsQuery
                    ORDER BY bm25(cassettes_fts), c.captured_at_utc DESC
                    LIMIT $limit;
                    """;
                ftsCmd.Parameters.AddWithValue("$ftsQuery", ftsQuery);
                ftsCmd.Parameters.AddWithValue("$limit", clampedLimit);

                return await ReadCassettesAsync(ftsCmd, ct).ConfigureAwait(false);
            }
            catch (SqliteException)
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

    public async Task<WiretapCassetteDto?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, captured_at_utc, http_method, path_and_query, status_code,
                   duration_ms, request_headers_json, request_body, response_body, merkle_hash
            FROM cassettes
            WHERE id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id);

        var items = await ReadCassettesAsync(cmd, ct).ConfigureAwait(false);
        return items.Count > 0 ? items[0] : null;
    }

    public async Task<WiretapCassetteDto> RecordAsync(WiretapCassetteDto cassette, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cassette);

        var normalized = NormalizeCassette(cassette);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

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
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using (var delFts = conn.CreateCommand())
            {
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM cassettes_fts WHERE id = $id;";
                delFts.Parameters.AddWithValue("$id", id);
                await delFts.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            int rowsDeleted;
            await using (var delMain = conn.CreateCommand())
            {
                delMain.Transaction = tx;
                delMain.CommandText = "DELETE FROM cassettes WHERE id = $id;";
                delMain.Parameters.AddWithValue("$id", id);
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
                pragmaCmd.CommandText = """
                    PRAGMA journal_mode=WAL;
                    PRAGMA synchronous=NORMAL;
                    PRAGMA busy_timeout=5000;
                    """;
                pragmaCmd.ExecuteNonQuery();
            }

            using (var ddlCmd = conn.CreateCommand())
            {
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

                    CREATE VIRTUAL TABLE IF NOT EXISTS cassettes_fts USING fts5(
                        id UNINDEXED,
                        http_method,
                        path_and_query,
                        request_body,
                        response_body
                    );
                    """;
                ddlCmd.ExecuteNonQuery();
            }

            long count;
            using (var countCmd = conn.CreateCommand())
            {
                countCmd.CommandText = "SELECT COUNT(*) FROM cassettes;";
                count = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            if (count == 0)
            {
                using var tx = conn.BeginTransaction();
                foreach (var seed in CreateSeedCassettes())
                {
                    UpsertCassetteSynchronizedAsync(conn, tx, seed, CancellationToken.None).GetAwaiter().GetResult();
                }
                tx.Commit();
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
        await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        return conn;
    }

    private static async Task UpsertCassetteSynchronizedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        WiretapCassetteDto cassette,
        CancellationToken ct)
    {
        await using (var delFts = conn.CreateCommand())
        {
            delFts.Transaction = tx;
            delFts.CommandText = "DELETE FROM cassettes_fts WHERE id = $id;";
            delFts.Parameters.AddWithValue("$id", cassette.Id);
            await delFts.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var delMain = conn.CreateCommand())
        {
            delMain.Transaction = tx;
            delMain.CommandText = "DELETE FROM cassettes WHERE id = $id;";
            delMain.Parameters.AddWithValue("$id", cassette.Id);
            await delMain.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var insertMain = conn.CreateCommand())
        {
            insertMain.Transaction = tx;
            insertMain.CommandText = """
                INSERT INTO cassettes (
                    id, captured_at_utc, http_method, path_and_query, status_code,
                    duration_ms, request_headers_json, request_body, response_body, merkle_hash
                ) VALUES (
                    $id, $capturedAtUtc, $httpMethod, $pathAndQuery, $statusCode,
                    $durationMs, $requestHeadersJson, $requestBody, $responseBody, $merkleHash
                );
                """;
            insertMain.Parameters.AddWithValue("$id", cassette.Id);
            insertMain.Parameters.AddWithValue("$capturedAtUtc", cassette.CapturedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            insertMain.Parameters.AddWithValue("$httpMethod", cassette.HttpMethod);
            insertMain.Parameters.AddWithValue("$pathAndQuery", cassette.PathAndQuery);
            insertMain.Parameters.AddWithValue("$statusCode", cassette.StatusCode);
            insertMain.Parameters.AddWithValue("$durationMs", cassette.DurationMs);
            insertMain.Parameters.AddWithValue("$requestHeadersJson", cassette.RequestHeadersJson);
            insertMain.Parameters.AddWithValue("$requestBody", cassette.RequestBody);
            insertMain.Parameters.AddWithValue("$responseBody", cassette.ResponseBody);
            insertMain.Parameters.AddWithValue("$merkleHash", cassette.MerkleHash);
            await insertMain.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var insertFts = conn.CreateCommand())
        {
            insertFts.Transaction = tx;
            insertFts.CommandText = """
                INSERT INTO cassettes_fts (
                    id, http_method, path_and_query, request_body, response_body
                ) VALUES (
                    $id, $httpMethod, $pathAndQuery, $requestBody, $responseBody
                );
                """;
            insertFts.Parameters.AddWithValue("$id", cassette.Id);
            insertFts.Parameters.AddWithValue("$httpMethod", cassette.HttpMethod);
            insertFts.Parameters.AddWithValue("$pathAndQuery", cassette.PathAndQuery);
            insertFts.Parameters.AddWithValue("$requestBody", cassette.RequestBody);
            insertFts.Parameters.AddWithValue("$responseBody", cassette.ResponseBody);
            await insertFts.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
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

            results.Add(new WiretapCassetteDto(
                Id: reader.GetString(0),
                CapturedAtUtc: capturedAt,
                HttpMethod: reader.GetString(2),
                PathAndQuery: reader.GetString(3),
                StatusCode: reader.GetInt32(4),
                DurationMs: reader.GetDouble(5),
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
            ? $"cassette-{Guid.NewGuid():N}"[..20]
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

        return cassette with
        {
            Id = id,
            CapturedAtUtc = cassette.CapturedAtUtc == default ? DateTime.UtcNow : cassette.CapturedAtUtc.ToUniversalTime(),
            HttpMethod = method,
            PathAndQuery = path,
            RequestHeadersJson = headers,
            RequestBody = reqBody,
            ResponseBody = respBody,
            MerkleHash = hash
        };
    }

    private static string BuildFts5Query(string rawQuery)
    {
        var parts = new List<string>();
        var current = new StringBuilder();

        foreach (var ch in rawQuery)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_')
            {
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                parts.Add($"\"{current}\"*");
                current.Clear();
            }
        }

        if (current.Length > 0)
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

    public void Dispose()
    {
        _inMemoryKeepAlive?.Dispose();
        _writeLock.Dispose();
    }
}
