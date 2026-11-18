using System.Text.Json.Serialization;

namespace Specter.Daemon.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum IssueSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
    Critical = 3
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StackLayer
{
    Sql = 0,
    Dapper = 1,
    CSharp = 2,
    AspNetEndpoint = 3,
    TypeScript = 4,
    Architecture = 5
}

public record DiagnosticIssue(
    string RuleId,
    string Title,
    IssueSeverity Severity,
    StackLayer Layer,
    string FilePath,
    int LineNumber,
    string CodeSnippet,
    string RootCause,
    string SuggestedFix,
    string? RelatedSymbol = null);

public record SqlColumnSchema(
    string TableName,
    string ColumnName,
    string SqlType,
    bool IsNullable,
    bool IsIndexed);

public record SqlProjectionItem(
    string RawExpression,
    string? SourceTableAlias,
    string ColumnName,
    string ExposedAlias);

public record ParsedSqlStatement(
    string StatementType,
    List<string> ReferencedTables,
    Dictionary<string, string> TableAliases,
    List<SqlProjectionItem> Projections,
    List<string> WhereColumns,
    List<string> Parameters);

public record DapperCallSite(
    string FilePath,
    int LineNumber,
    string EnclosingMethod,
    string DapperMethodName,
    string ResolvedSql,
    string? ResultDtoTypeName,
    List<string> ProvidedParameterNames,
    bool IsInsideLoop);

public record CSharpPropertyInfo(
    string Name,
    string TypeName,
    bool IsNullable,
    bool IsRequired,
    string? JsonName = null,
    bool IsJsonIgnored = false);

public record CSharpDtoInfo(
    string Name,
    string FilePath,
    int LineNumber,
    List<CSharpPropertyInfo> Properties);

public record AspNetEndpointInfo(
    string HttpMethod,
    string RouteTemplate,
    string HandlerMethod,
    string? RequestBodyType,
    string? ResponseDtoType,
    string FilePath,
    int LineNumber);

public record TsPropertyInfo(
    string Name,
    string TsType,
    bool IsOptional,
    bool AllowsNull);

public record TsInterfaceInfo(
    string Name,
    string FilePath,
    int LineNumber,
    List<TsPropertyInfo> Properties);

public record TsApiCallSite(
    string HttpMethod,
    string NormalizedRoute,
    string? ExpectedTsInterface,
    string FilePath,
    int LineNumber);

public record HypergraphNode(
    string Id,
    string Label,
    StackLayer Layer,
    string FilePath,
    int LineNumber,
    double FragilityPageRank,
    int DownstreamDependents,
    bool HasError);

public record HypergraphEdge(
    string SourceId,
    string TargetId,
    string RelationType);

public record BlastRadiusReport(
    string TargetNodeId,
    int RiskScore0To100,
    List<HypergraphNode> ImpactedNodes,
    List<string> ImpactedEndpoints,
    List<string> ImpactedTsFiles,
    List<List<string>> DetectedCycles);

public record ScanReportDto(
    string RepoPath,
    DateTime ScannedAtUtc,
    int TotalFilesScanned,
    int PrRiskScore,
    List<DiagnosticIssue> Issues,
    List<HypergraphNode> Nodes,
    List<HypergraphEdge> Edges,
    List<List<string>> Cycles);

public record WiretapCassetteDto(
    string Id,
    DateTime CapturedAtUtc,
    string HttpMethod,
    string PathAndQuery,
    int StatusCode,
    double DurationMs,
    string RequestHeadersJson,
    string RequestBody,
    string ResponseBody,
    string MerkleHash);

public record JsonFieldDiff(
    string JsonPath,
    string DiffType,
    string? OldValue,
    string? NewValue);

public record ReplayComparisonDto(
    string CassetteId,
    string TargetUrl,
    int SamplesCount,
    double BaselineMs,
    double CandidateMeanMs,
    double CandidateP95Ms,
    double WelchTStatistic,
    double WelchPValue,
    bool IsPerformanceRegression,
    bool IsPayloadIdentical,
    List<JsonFieldDiff> PayloadDiffs);
