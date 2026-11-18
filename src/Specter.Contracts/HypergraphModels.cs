using System.Text.Json.Serialization;

namespace Specter.Contracts;

/// <summary>
/// Granular symbol kind for a vertex in the cross-stack hypergraph.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NodeKind
{
    SqlTable = 0,
    SqlColumn = 1,
    SqlIndex = 2,
    DapperQuery = 3,
    CSharpMethod = 4,
    CSharpDto = 5,
    CSharpProperty = 6,
    AspNetEndpoint = 7,
    TsInterface = 8,
    TsProperty = 9,
    TsFetchCall = 10,
    TsFile = 11,
    TsComponent = 12
}

/// <summary>
/// Visual and architectural layer grouping for a hypergraph node.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NodeLayer
{
    Sql = 0,
    Dapper = 1,
    CSharp = 2,
    Endpoint = 3,
    TypeScript = 4
}

/// <summary>
/// Directed relationship kind connecting two hypergraph nodes.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EdgeKind
{
    ContainsColumn = 0,
    IndexedBy = 1,
    ReadsFrom = 2,
    WritesTo = 3,
    ExecutesQuery = 4,
    MapsToDto = 5,
    CallsMethod = 6,
    ExposesEndpoint = 7,
    ReturnsDto = 8,
    AcceptsDto = 9,
    ConsumesEndpoint = 10,
    BindsToInterface = 11,
    DefinedInFile = 12,
    DependsOn = 13,
    DataFlow = 14
}

/// <summary>
/// Vertex representing a SQL object, C# symbol, HTTP endpoint, or TypeScript artifact in the cross-stack hypergraph.
/// </summary>
public sealed record GraphNode
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public NodeKind Kind { get; init; }
    public NodeLayer Layer { get; init; }
    public string? NamespaceOrModule { get; init; }
    public string? FilePath { get; init; }
    public int StartLine { get; init; }
    public int EndLine { get; init; }
    public bool HasErrors { get; init; }
    public int ErrorCount { get; init; }
    public int WarningCount { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// Directed edge between two <see cref="GraphNode"/> instances.
/// </summary>
public sealed record GraphEdge
{
    public string Id { get; init; } = string.Empty;
    public string SourceId { get; init; } = string.Empty;
    public string TargetId { get; init; } = string.Empty;
    public EdgeKind Kind { get; init; } = EdgeKind.DataFlow;
    public string? Label { get; init; }
    public double Weight { get; init; } = 1.0;
}

/// <summary>
/// Strongly connected component (SCC with size &gt; 1) detected by Tarjan's algorithm.
/// </summary>
public sealed record ArchitecturalCycle
{
    public string CycleId { get; init; } = string.Empty;
    public IReadOnlyList<string> NodeIds { get; init; } = [];
    public IReadOnlyList<string> NodeNames { get; init; } = [];
    public IReadOnlyList<string> Namespaces { get; init; } = [];
    public string Description { get; init; } = string.Empty;
    public DiagnosticSeverity Severity { get; init; } = DiagnosticSeverity.Warning;
}

/// <summary>
/// Node reached during downstream BFS traversal for change blast-radius analysis.
/// </summary>
public sealed record BlastRadiusNode
{
    public string NodeId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public NodeKind Kind { get; init; }
    public NodeLayer Layer { get; init; }
    public int Depth { get; init; }
    public string? FilePath { get; init; }
    public int Line { get; init; }
    public IReadOnlyList<string> ImpactPath { get; init; } = [];
}

/// <summary>
/// Full blast-radius calculation report for a Git diff or simulated symbol change.
/// </summary>
public sealed record BlastRadiusReport
{
    public string BaseRef { get; init; } = string.Empty;
    public string TargetRef { get; init; } = "HEAD";
    public IReadOnlyList<string> ChangedFiles { get; init; } = [];
    public IReadOnlyList<BlastRadiusNode> RootChangedNodes { get; init; } = [];
    public IReadOnlyList<BlastRadiusNode> ImpactedNodes { get; init; } = [];
    public IReadOnlyList<string> ImpactedEndpoints { get; init; } = [];
    public IReadOnlyList<string> ImpactedFrontendFiles { get; init; } = [];
    public IReadOnlyList<string> ImpactedFrontendComponents { get; init; } = [];
    public double RiskScore { get; init; }
    public string RiskLevel { get; init; } = "Low";
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// Node fragility score combining PageRank centrality and downstream dependent count.
/// </summary>
public sealed record FragileNodeScore
{
    public string NodeId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public NodeKind Kind { get; init; }
    public NodeLayer Layer { get; init; }
    public double PageRankScore { get; init; }
    public int DownstreamDependentCount { get; init; }
    public double CombinedFragilityScore { get; init; }
    public string? FilePath { get; init; }
    public int Rank { get; init; }
}
