using System.Text.Json.Serialization;

namespace Specter.Contracts;

/// <summary>
/// Kind of structural difference detected between baseline and candidate JSON payloads.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum JsonDiffKind
{
    Added = 0,
    Removed = 1,
    TypeChanged = 2,
    ValueChanged = 3,
    ArrayLengthChanged = 4
}

/// <summary>
/// Single structural or value discrepancy discovered at a JSONPath location.
/// </summary>
public sealed record JsonDiffEntry
{
    public string JsonPath { get; init; } = "$";
    public JsonDiffKind Kind { get; init; }
    public string? BaselineValue { get; init; }
    public string? CandidateValue { get; init; }
    public string? BaselineType { get; init; }
    public string? CandidateType { get; init; }
    public string Description { get; init; } = string.Empty;
}

/// <summary>
/// Descriptive latency distribution metrics across replay iterations.
/// </summary>
public sealed record LatencyStats
{
    public int SampleCount { get; init; }
    public double MinMs { get; init; }
    public double MaxMs { get; init; }
    public double MeanMs { get; init; }
    public double MedianMs { get; init; }
    public double P95Ms { get; init; }
    public double StdDevMs { get; init; }
    public IReadOnlyList<double> SamplesMs { get; init; } = [];
}

/// <summary>
/// Two-sample Welch's t-test result comparing baseline vs. candidate response latencies.
/// </summary>
public sealed record WelchTTestResult
{
    public double TStatistic { get; init; }
    public double DegreesOfFreedom { get; init; }
    public double PValue { get; init; } = 1.0;
    public double Alpha { get; init; } = 0.05;
    public bool IsStatisticallySignificant { get; init; }
    public bool IsRegression { get; init; }
    public double MeanDeltaMs { get; init; }
    public double PercentageChange { get; init; }
    public string Interpretation { get; init; } = string.Empty;
}

/// <summary>
/// Configuration parameters for differential shadow replay execution.
/// </summary>
public sealed record ReplayRequestOptions
{
    public string CandidateBaseUrl { get; init; } = string.Empty;
    public string? BaselineBaseUrl { get; init; }
    public int Iterations { get; init; } = 5;
    public int TimeoutMs { get; init; } = 10000;
    public IReadOnlyList<string> VolatileFields { get; init; } = ["timestamp", "traceId", "requestId"];
    public IReadOnlyDictionary<string, string>? ExtraHeaders { get; init; }
}

/// <summary>
/// Complete differential shadow replay comparison report (JSON diff + latency statistics + Welch's t-test).
/// </summary>
public sealed record ShadowDiffReport
{
    public string CassetteId { get; init; } = string.Empty;
    public string Method { get; init; } = "GET";
    public string Path { get; init; } = "/";
    public string TargetUrl { get; init; } = string.Empty;
    public DateTimeOffset ExecutedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public int BaselineStatusCode { get; init; }
    public int CandidateStatusCode { get; init; }
    public bool StatusCodeMatches { get; init; }
    public string? BaselineMerkleHash { get; init; }
    public string? CandidateMerkleHash { get; init; }
    public bool IsStructurallyIdentical { get; init; }
    public string? BaselineBody { get; init; }
    public string? CandidateBody { get; init; }
    public IReadOnlyList<JsonDiffEntry> Diffs { get; init; } = [];
    public LatencyStats BaselineLatency { get; init; } = new();
    public LatencyStats CandidateLatency { get; init; } = new();
    public WelchTTestResult LatencyTest { get; init; } = new();
    public bool HasBreakingChange { get; init; }
    public string Summary { get; init; } = string.Empty;
}
