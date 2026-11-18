namespace Specter.Contracts;

/// <summary>
/// Recorded HTTP request/response transaction captured by the Specter reverse proxy.
/// </summary>
public sealed record WiretapCassette
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    public string Method { get; init; } = "GET";
    public string Path { get; init; } = "/";
    public string QueryString { get; init; } = string.Empty;
    public string TargetBaseUrl { get; init; } = string.Empty;
    public IReadOnlyDictionary<string, string> RequestHeaders { get; init; } = new Dictionary<string, string>();
    public string? RequestBody { get; init; }
    public string? RequestContentType { get; init; }
    public int StatusCode { get; init; }
    public IReadOnlyDictionary<string, string> ResponseHeaders { get; init; } = new Dictionary<string, string>();
    public string? ResponseBody { get; init; }
    public string? ResponseContentType { get; init; }
    public double TtfbMs { get; init; }
    public double TotalDurationMs { get; init; }
    public long ResponseSizeBytes { get; init; }
    public string? MerkleHash { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
}

/// <summary>
/// Query criteria used to search and filter persisted wiretap cassettes (backed by SQLite FTS5).
/// </summary>
public sealed record WiretapQueryFilter
{
    public string? SearchText { get; init; }
    public string? Method { get; init; }
    public string? PathPrefix { get; init; }
    public int? MinStatusCode { get; init; }
    public int? MaxStatusCode { get; init; }
    public DateTimeOffset? FromUtc { get; init; }
    public DateTimeOffset? ToUtc { get; init; }
    public int Limit { get; init; } = 50;
    public int Offset { get; init; } = 0;
}

/// <summary>
/// Real-time SignalR notification emitted when the reverse proxy captures an HTTP transaction.
/// </summary>
public sealed record WiretapCaptureNotification
{
    public string CassetteId { get; init; } = string.Empty;
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    public string Method { get; init; } = "GET";
    public string Path { get; init; } = "/";
    public string QueryString { get; init; } = string.Empty;
    public int StatusCode { get; init; }
    public double TtfbMs { get; init; }
    public double TotalDurationMs { get; init; }
    public long ResponseSizeBytes { get; init; }
    public string? MerkleHash { get; init; }
    public string? PreviewSnippet { get; init; }
    public WiretapCassette? Cassette { get; init; }
}
