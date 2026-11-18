using System.Text.Json.Serialization;

namespace Specter.Contracts;

/// <summary>
/// Severity level for a cross-stack static analysis diagnostic.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
    Critical = 3
}

/// <summary>
/// Architectural stack layer where a diagnostic originates or manifests.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StackLayer
{
    Sql = 0,
    Dapper = 1,
    CSharp = 2,
    Endpoint = 3,
    TypeScript = 4,
    CrossStack = 5
}

/// <summary>
/// Canonical Specter diagnostic rule identifiers (SPC001 through SPC010).
/// </summary>
public static class DiagnosticRuleIds
{
    public const string UnmappedSqlColumn = "SPC001_UNMAPPED_SQL_COLUMN";
    public const string UnfilledRequiredProperty = "SPC002_UNFILLED_REQUIRED_PROPERTY";
    public const string MissingSqlParameter = "SPC003_MISSING_SQL_PARAMETER";
    public const string UnusedSqlParameter = "SPC004_UNUSED_SQL_PARAMETER";
    public const string UnindexedPredicate = "SPC005_UNINDEXED_PREDICATE";
    public const string NPlusOneQueryLoop = "SPC006_N_PLUS_ONE_QUERY_LOOP";
    public const string MissingFrontendField = "SPC007_MISSING_FRONTEND_FIELD";
    public const string NullabilityDrift = "SPC008_NULLABILITY_DRIFT";
    public const string TypeMismatch = "SPC009_TYPE_MISMATCH";
    public const string ArchitecturalCycle = "SPC010_ARCHITECTURAL_CYCLE";

    public const string SPC001 = UnmappedSqlColumn;
    public const string SPC002 = UnfilledRequiredProperty;
    public const string SPC003 = MissingSqlParameter;
    public const string SPC004 = UnusedSqlParameter;
    public const string SPC005 = UnindexedPredicate;
    public const string SPC006 = NPlusOneQueryLoop;
    public const string SPC007 = MissingFrontendField;
    public const string SPC008 = NullabilityDrift;
    public const string SPC009 = TypeMismatch;
    public const string SPC010 = ArchitecturalCycle;

    public static readonly IReadOnlyList<string> All =
    [
        SPC001,
        SPC002,
        SPC003,
        SPC004,
        SPC005,
        SPC006,
        SPC007,
        SPC008,
        SPC009,
        SPC010
    ];

    /// <summary>
    /// Extracts the short rule code (e.g. "SPC001") from a full rule identifier.
    /// </summary>
    public static string GetRuleCode(string ruleId)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return string.Empty;
        }

        var underscoreIndex = ruleId.IndexOf('_');
        return underscoreIndex > 0 ? ruleId[..underscoreIndex] : ruleId;
    }

    /// <summary>
    /// Returns a human-readable default title for a rule identifier.
    /// </summary>
    public static string GetDefaultTitle(string ruleId) => ruleId switch
    {
        SPC001 => "Unmapped SQL Column",
        SPC002 => "Unfilled Required C# Property",
        SPC003 => "Missing SQL Parameter",
        SPC004 => "Unused SQL Parameter",
        SPC005 => "Unindexed SQL Filter Predicate",
        SPC006 => "N+1 Query Inside Async Loop",
        SPC007 => "Missing Frontend DTO Field",
        SPC008 => "Cross-Stack Nullability Drift",
        SPC009 => "Cross-Stack Type Mismatch",
        SPC010 => "Architectural Dependency Cycle",
        _ => ruleId
    };
}

/// <summary>
/// Single diagnostic finding emitted by any Specter analysis engine.
/// </summary>
public sealed record DiagnosticIssue
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string RuleId { get; init; } = string.Empty;
    public string RuleCode => DiagnosticRuleIds.GetRuleCode(RuleId);
    public string Title { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public DiagnosticSeverity Severity { get; init; } = DiagnosticSeverity.Error;
    public StackLayer Layer { get; init; } = StackLayer.CrossStack;
    public string FilePath { get; init; } = string.Empty;
    public int Line { get; init; } = 1;
    public int Column { get; init; } = 1;
    public int? EndLine { get; init; }
    public int? EndColumn { get; init; }
    public string? SymbolName { get; init; }
    public string? CodeSnippet { get; init; }
    public string? SuggestedFix { get; init; }
    public string? RelatedNodeId { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// Aggregate counts and scan metadata for a full cross-stack repository analysis.
/// </summary>
public sealed record AnalysisSummary
{
    public string RepositoryPath { get; init; } = string.Empty;
    public DateTimeOffset AnalyzedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public double DurationMs { get; init; }
    public int TotalFilesScanned { get; init; }
    public int SqlFilesCount { get; init; }
    public int CSharpFilesCount { get; init; }
    public int TypeScriptFilesCount { get; init; }
    public int TotalIssues { get; init; }
    public int CriticalCount { get; init; }
    public int ErrorCount { get; init; }
    public int WarningCount { get; init; }
    public int InfoCount { get; init; }
    public int TotalGraphNodes { get; init; }
    public int TotalGraphEdges { get; init; }
    public int CycleCount { get; init; }
    public IReadOnlyDictionary<string, int> CountsByRule { get; init; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<StackLayer, int> CountsByLayer { get; init; } = new Dictionary<StackLayer, int>();
    public bool HasBlockingErrors => CriticalCount > 0 || ErrorCount > 0;

    /// <summary>
    /// Builds an <see cref="AnalysisSummary"/> from collected diagnostics and graph metrics.
    /// </summary>
    public static AnalysisSummary FromResults(
        string repositoryPath,
        IReadOnlyCollection<DiagnosticIssue> diagnostics,
        int totalGraphNodes,
        int totalGraphEdges,
        int cycleCount,
        int sqlFilesCount = 0,
        int csharpFilesCount = 0,
        int typeScriptFilesCount = 0,
        double durationMs = 0)
    {
        var byRule = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var byLayer = new Dictionary<StackLayer, int>();
        var critical = 0;
        var error = 0;
        var warning = 0;
        var info = 0;

        foreach (var issue in diagnostics)
        {
            switch (issue.Severity)
            {
                case DiagnosticSeverity.Critical:
                    critical++;
                    break;
                case DiagnosticSeverity.Error:
                    error++;
                    break;
                case DiagnosticSeverity.Warning:
                    warning++;
                    break;
                case DiagnosticSeverity.Info:
                    info++;
                    break;
            }

            if (!string.IsNullOrEmpty(issue.RuleId))
            {
                byRule[issue.RuleId] = byRule.GetValueOrDefault(issue.RuleId) + 1;
            }

            byLayer[issue.Layer] = byLayer.GetValueOrDefault(issue.Layer) + 1;
        }

        return new AnalysisSummary
        {
            RepositoryPath = repositoryPath,
            AnalyzedAtUtc = DateTimeOffset.UtcNow,
            DurationMs = durationMs,
            TotalFilesScanned = sqlFilesCount + csharpFilesCount + typeScriptFilesCount,
            SqlFilesCount = sqlFilesCount,
            CSharpFilesCount = csharpFilesCount,
            TypeScriptFilesCount = typeScriptFilesCount,
            TotalIssues = diagnostics.Count,
            CriticalCount = critical,
            ErrorCount = error,
            WarningCount = warning,
            InfoCount = info,
            TotalGraphNodes = totalGraphNodes,
            TotalGraphEdges = totalGraphEdges,
            CycleCount = cycleCount,
            CountsByRule = byRule,
            CountsByLayer = byLayer
        };
    }
}

/// <summary>
/// Full result of scanning a repository across SQL, C#/Dapper, ASP.NET Core, TypeScript, and the hypergraph.
/// </summary>
public sealed record CrossStackAnalysisResult
{
    public string RepositoryPath { get; init; } = string.Empty;
    public AnalysisSummary Summary { get; init; } = new();
    public IReadOnlyList<DiagnosticIssue> Diagnostics { get; init; } = [];
    public IReadOnlyList<GraphNode> Nodes { get; init; } = [];
    public IReadOnlyList<GraphEdge> Edges { get; init; } = [];
    public IReadOnlyList<ArchitecturalCycle> Cycles { get; init; } = [];
    public IReadOnlyList<FragileNodeScore> FragilityRanking { get; init; } = [];
}
