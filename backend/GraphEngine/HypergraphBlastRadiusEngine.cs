using System.Diagnostics;
using System.Numerics;
using System.Text.RegularExpressions;
using Specter.Daemon.Contracts;
using Specter.Daemon.TsEngine;

namespace Specter.Daemon.GraphEngine;

public sealed class HypergraphBlastRadiusEngine
{
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules",
        ".next",
        "dist",
        "bin",
        "obj",
        ".git"
    };

    public ScanReportDto BuildReport(
        string repoPath,
        int totalFilesScanned,
        IReadOnlyList<SqlColumnSchema> sqlSchemas,
        IReadOnlyList<DapperCallSite> dapperCalls,
        IReadOnlyList<ParsedSqlStatement> parsedSqls,
        IReadOnlyList<CSharpDtoInfo> csharpDtos,
        IReadOnlyList<AspNetEndpointInfo> endpoints,
        IReadOnlyList<TsInterfaceInfo> tsInterfaces,
        IReadOnlyList<TsApiCallSite> tsApiCalls,
        IReadOnlyList<DiagnosticIssue> initialIssues,
        IEnumerable<HypergraphEdge>? extraEdges = null)
    {
        ArgumentNullException.ThrowIfNull(sqlSchemas);
        ArgumentNullException.ThrowIfNull(dapperCalls);
        ArgumentNullException.ThrowIfNull(parsedSqls);
        ArgumentNullException.ThrowIfNull(csharpDtos);
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(tsInterfaces);
        ArgumentNullException.ThrowIfNull(tsApiCalls);
        ArgumentNullException.ThrowIfNull(initialIssues);

        var nodeMap = new Dictionary<string, HypergraphNode>(StringComparer.Ordinal);
        var edgeSet = new HashSet<(string SourceId, string TargetId, string RelationType)>();
        var edges = new List<HypergraphEdge>();

        void AddNode(HypergraphNode node)
        {
            if (!nodeMap.TryGetValue(node.Id, out var existing))
            {
                nodeMap[node.Id] = node;
            }
            else if (string.IsNullOrEmpty(existing.FilePath) && !string.IsNullOrEmpty(node.FilePath))
            {
                nodeMap[node.Id] = existing with
                {
                    FilePath = node.FilePath,
                    LineNumber = node.LineNumber > 0 ? node.LineNumber : existing.LineNumber
                };
            }
        }

        void AddEdge(string sourceId, string targetId, string relationType)
        {
            if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(targetId))
            {
                return;
            }

            if (edgeSet.Add((sourceId, targetId, relationType)))
            {
                edges.Add(new HypergraphEdge(sourceId, targetId, relationType));
            }
        }

        // Locate SQL schema file locations for accurate FilePath/LineNumber on SQL nodes
        var sqlLocations = LocateSqlTables(repoPath);
        var distinctSqlFiles = sqlLocations.Values
            .Select(v => v.FilePath)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToList();
        var singleSqlFallbackPath = distinctSqlFiles.Count == 1 ? distinctSqlFiles[0] : string.Empty;

        // 1. SqlTable -> SqlColumn
        var columnsByTable = new Dictionary<string, List<SqlColumnSchema>>(StringComparer.OrdinalIgnoreCase);
        var canonicalTableNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var col in sqlSchemas)
        {
            canonicalTableNames.TryAdd(col.TableName, col.TableName);
            var tableName = canonicalTableNames[col.TableName];

            if (!columnsByTable.TryGetValue(tableName, out var list))
            {
                list = [];
                columnsByTable[tableName] = list;
            }
            list.Add(col);

            TryGetSqlLocation(sqlLocations, tableName, out var loc);
            var tableNodeId = $"sql:table:{tableName}";
            AddNode(new HypergraphNode(
                Id: tableNodeId,
                Label: tableName,
                Layer: StackLayer.Sql,
                FilePath: loc.FilePath ?? singleSqlFallbackPath,
                LineNumber: loc.LineNumber > 0 ? loc.LineNumber : 1,
                FragilityPageRank: 0,
                DownstreamDependents: 0,
                HasError: false));

            var colNodeId = $"sql:column:{tableName}.{col.ColumnName}";
            AddNode(new HypergraphNode(
                Id: colNodeId,
                Label: $"{tableName}.{col.ColumnName}",
                Layer: StackLayer.Sql,
                FilePath: loc.FilePath ?? singleSqlFallbackPath,
                LineNumber: loc.LineNumber > 0 ? loc.LineNumber : 1,
                FragilityPageRank: 0,
                DownstreamDependents: 0,
                HasError: false));

            AddEdge(tableNodeId, colNodeId, "HAS_COLUMN");
        }

        // 2. CSharpDto nodes
        var dtoByExactName = new Dictionary<string, CSharpDtoInfo>(StringComparer.OrdinalIgnoreCase);
        var dtoByNormalizedName = new Dictionary<string, CSharpDtoInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var dto in csharpDtos)
        {
            dtoByExactName.TryAdd(dto.Name, dto);
            dtoByNormalizedName.TryAdd(CrossStackContractUnifier.NormalizeContractName(dto.Name), dto);

            AddNode(new HypergraphNode(
                Id: $"cs:dto:{dto.Name}",
                Label: dto.Name,
                Layer: StackLayer.CSharp,
                FilePath: dto.FilePath,
                LineNumber: dto.LineNumber,
                FragilityPageRank: 0,
                DownstreamDependents: 0,
                HasError: false));
        }

        // 3. DapperQuery -> CSharpMethod -> CSharpDto (and SqlTable/SqlColumn -> DapperQuery)
        var methodNodeByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pairedSqls = PairDapperCallsWithParsedSqls(dapperCalls, parsedSqls);

        for (var i = 0; i < dapperCalls.Count; i++)
        {
            var call = dapperCalls[i];
            var parsedSql = pairedSqls[i];

            var dapperNodeId = $"dapper:{call.EnclosingMethod}:{call.LineNumber}";
            if (nodeMap.ContainsKey(dapperNodeId))
            {
                dapperNodeId = $"{dapperNodeId}#{i}";
            }

            AddNode(new HypergraphNode(
                Id: dapperNodeId,
                Label: $"{call.DapperMethodName} ({call.EnclosingMethod})",
                Layer: StackLayer.Dapper,
                FilePath: call.FilePath,
                LineNumber: call.LineNumber,
                FragilityPageRank: 0,
                DownstreamDependents: 0,
                HasError: false));

            var methodNodeId = $"cs:method:{call.EnclosingMethod}";
            AddNode(new HypergraphNode(
                Id: methodNodeId,
                Label: call.EnclosingMethod,
                Layer: StackLayer.CSharp,
                FilePath: call.FilePath,
                LineNumber: call.LineNumber,
                FragilityPageRank: 0,
                DownstreamDependents: 0,
                HasError: false));
            methodNodeByName.TryAdd(call.EnclosingMethod, methodNodeId);

            // Also index short method name (e.g. "GetOrderSummaryAsync" for "OrderRepository.GetOrderSummaryAsync")
            var dotIdx = call.EnclosingMethod.LastIndexOf('.');
            if (dotIdx >= 0 && dotIdx < call.EnclosingMethod.Length - 1)
            {
                methodNodeByName.TryAdd(call.EnclosingMethod[(dotIdx + 1)..], methodNodeId);
            }

            AddEdge(dapperNodeId, methodNodeId, "EXECUTED_IN");

            // Link CSharpMethod -> CSharpDto
            var unwrappedResultDto = CrossStackContractUnifier.UnwrapCSharpTypeName(call.ResultDtoTypeName);
            if (!string.IsNullOrWhiteSpace(unwrappedResultDto) &&
                dtoByExactName.TryGetValue(unwrappedResultDto, out var resultDto))
            {
                AddEdge(methodNodeId, $"cs:dto:{resultDto.Name}", "MAPS_TO_DTO");
            }

            // Link SqlTable / SqlColumn -> DapperQuery
            if (parsedSql is not null)
            {
                var linkedColumnTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var proj in parsedSql.Projections)
                {
                    if (proj.ColumnName == "*")
                    {
                        continue;
                    }

                    var matchedTable = ResolveColumnTable(
                        proj.SourceTableAlias,
                        proj.ColumnName,
                        parsedSql,
                        columnsByTable,
                        canonicalTableNames);

                    if (matchedTable is not null)
                    {
                        var colMatch = FindColumnInTable(matchedTable, proj.ColumnName, columnsByTable);
                        if (colMatch is not null)
                        {
                            AddEdge($"sql:column:{matchedTable}.{colMatch.ColumnName}", dapperNodeId, "READS_COLUMN");
                            linkedColumnTables.Add(matchedTable);
                        }
                    }
                }

                foreach (var whereCol in parsedSql.WhereColumns)
                {
                    string? alias = null;
                    var colName = whereCol;
                    var dot = whereCol.LastIndexOf('.');
                    if (dot > 0 && dot < whereCol.Length - 1)
                    {
                        alias = whereCol[..dot];
                        colName = whereCol[(dot + 1)..];
                    }

                    var matchedTable = ResolveColumnTable(
                        alias,
                        colName,
                        parsedSql,
                        columnsByTable,
                        canonicalTableNames);

                    if (matchedTable is not null)
                    {
                        var colMatch = FindColumnInTable(matchedTable, colName, columnsByTable);
                        if (colMatch is not null)
                        {
                            AddEdge($"sql:column:{matchedTable}.{colMatch.ColumnName}", dapperNodeId, "FILTERS_COLUMN");
                            linkedColumnTables.Add(matchedTable);
                        }
                    }
                }

                foreach (var rawTable in parsedSql.ReferencedTables)
                {
                    var tableName = ResolveCanonicalTableName(rawTable, canonicalTableNames, columnsByTable) ?? rawTable;
                    var tableNodeId = $"sql:table:{tableName}";
                    if (!nodeMap.ContainsKey(tableNodeId))
                    {
                        TryGetSqlLocation(sqlLocations, tableName, out var tLoc);
                        AddNode(new HypergraphNode(
                            Id: tableNodeId,
                            Label: tableName,
                            Layer: StackLayer.Sql,
                            FilePath: tLoc.FilePath ?? string.Empty,
                            LineNumber: tLoc.LineNumber > 0 ? tLoc.LineNumber : 1,
                            FragilityPageRank: 0,
                            DownstreamDependents: 0,
                            HasError: false));
                    }

                    if (!linkedColumnTables.Contains(tableName))
                    {
                        AddEdge(tableNodeId, dapperNodeId, "QUERIED_BY");
                    }
                }
            }
        }

        // 4. AspNetEndpoint nodes
        var endpointNodes = new List<(AspNetEndpointInfo Endpoint, string NodeId)>();
        foreach (var ep in endpoints)
        {
            var normRoute = CrossStackContractUnifier.NormalizeRouteString(ep.RouteTemplate);
            var methodUpper = string.IsNullOrWhiteSpace(ep.HttpMethod) ? "GET" : ep.HttpMethod.ToUpperInvariant();
            var epNodeId = $"endpoint:{methodUpper}:{normRoute}";
            if (nodeMap.ContainsKey(epNodeId))
            {
                var lineId = $"{epNodeId}@{ep.LineNumber}";
                var suffix = 2;
                while (nodeMap.ContainsKey(lineId))
                {
                    lineId = $"{epNodeId}@{ep.LineNumber}#{suffix++}";
                }
                epNodeId = lineId;
            }

            AddNode(new HypergraphNode(
                Id: epNodeId,
                Label: $"{methodUpper} {ep.RouteTemplate}",
                Layer: StackLayer.AspNetEndpoint,
                FilePath: ep.FilePath,
                LineNumber: ep.LineNumber,
                FragilityPageRank: 0,
                DownstreamDependents: 0,
                HasError: false));
            endpointNodes.Add((ep, epNodeId));

            var respDtoName = CrossStackContractUnifier.UnwrapCSharpTypeName(ep.ResponseDtoType);
            if (!string.IsNullOrWhiteSpace(respDtoName) && dtoByExactName.TryGetValue(respDtoName, out var respDto))
            {
                AddEdge($"cs:dto:{respDto.Name}", epNodeId, "EXPOSED_BY");
            }

            var reqDtoName = CrossStackContractUnifier.UnwrapCSharpTypeName(ep.RequestBodyType);
            if (!string.IsNullOrWhiteSpace(reqDtoName) && dtoByExactName.TryGetValue(reqDtoName, out var reqDto))
            {
                AddEdge($"cs:dto:{reqDto.Name}", epNodeId, "ACCEPTED_BY");
            }

            if (!string.IsNullOrWhiteSpace(ep.HandlerMethod) &&
                methodNodeByName.TryGetValue(ep.HandlerMethod, out var handlerMethodNodeId))
            {
                AddEdge(handlerMethodNodeId, epNodeId, "HANDLES_ENDPOINT");
            }
        }

        // 5. TsInterface -> TsFile (and AspNetEndpoint -> TsInterface)
        var tsInterfaceNodeIds = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var tsInterfacesLinkedFromEndpoint = new HashSet<string>(StringComparer.Ordinal);
        var tsInterfaceFileById = new Dictionary<string, string>(StringComparer.Ordinal);

        string EnsureTsFileNode(string filePath)
        {
            var rel = GetRelativePathOrName(repoPath, filePath);
            var fileNodeId = $"ts:file:{rel}";
            AddNode(new HypergraphNode(
                Id: fileNodeId,
                Label: Path.GetFileName(filePath),
                Layer: StackLayer.TypeScript,
                FilePath: filePath,
                LineNumber: 1,
                FragilityPageRank: 0,
                DownstreamDependents: 0,
                HasError: false));
            return fileNodeId;
        }

        foreach (var tsIf in tsInterfaces)
        {
            var ifNodeId = $"ts:interface:{tsIf.Name}";
            if (nodeMap.ContainsKey(ifNodeId))
            {
                var relPath = GetRelativePathOrName(repoPath, tsIf.FilePath);
                ifNodeId = $"ts:interface:{relPath}:{tsIf.Name}";
                if (nodeMap.ContainsKey(ifNodeId))
                {
                    var withLine = $"ts:interface:{relPath}:{tsIf.Name}:{tsIf.LineNumber}";
                    var suffix = 2;
                    while (nodeMap.ContainsKey(withLine))
                    {
                        withLine = $"ts:interface:{relPath}:{tsIf.Name}:{tsIf.LineNumber}#{suffix++}";
                    }
                    ifNodeId = withLine;
                }
            }

            AddNode(new HypergraphNode(
                Id: ifNodeId,
                Label: tsIf.Name,
                Layer: StackLayer.TypeScript,
                FilePath: tsIf.FilePath,
                LineNumber: tsIf.LineNumber,
                FragilityPageRank: 0,
                DownstreamDependents: 0,
                HasError: false));

            if (!tsInterfaceNodeIds.TryGetValue(tsIf.Name, out var list))
            {
                list = [];
                tsInterfaceNodeIds[tsIf.Name] = list;
            }
            list.Add(ifNodeId);
            tsInterfaceFileById[ifNodeId] = tsIf.FilePath;

            var tsFileNodeId = EnsureTsFileNode(tsIf.FilePath);
            AddEdge(ifNodeId, tsFileNodeId, "DECLARED_IN");
        }

        foreach (var call in tsApiCalls)
        {
            var callFileNodeId = EnsureTsFileNode(call.FilePath);
            var matchingEps = endpointNodes
                .Where(e =>
                    CrossStackContractUnifier.RoutesMatch(call.NormalizedRoute, e.Endpoint.RouteTemplate) &&
                    (string.IsNullOrWhiteSpace(call.HttpMethod) ||
                     string.IsNullOrWhiteSpace(e.Endpoint.HttpMethod) ||
                     string.Equals(e.Endpoint.HttpMethod, call.HttpMethod, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(e => string.Equals(e.Endpoint.HttpMethod, call.HttpMethod, StringComparison.OrdinalIgnoreCase))
                .ThenBy(e => e.NodeId, StringComparer.Ordinal)
                .ToList();

            if (!string.IsNullOrWhiteSpace(call.ExpectedTsInterface) &&
                tsInterfaceNodeIds.TryGetValue(call.ExpectedTsInterface, out var matchedIfIds))
            {
                foreach (var (_, epNodeId) in matchingEps)
                {
                    foreach (var ifNodeId in matchedIfIds)
                    {
                        AddEdge(epNodeId, ifNodeId, "CONSUMED_BY_TS");
                        tsInterfacesLinkedFromEndpoint.Add(ifNodeId);

                        if (tsInterfaceFileById.TryGetValue(ifNodeId, out var declFile) &&
                            !PathsEqual(declFile, call.FilePath))
                        {
                            AddEdge(ifNodeId, callFileNodeId, "USED_IN");
                        }
                    }
                }
            }
            else
            {
                foreach (var (_, epNodeId) in matchingEps)
                {
                    AddEdge(epNodeId, callFileNodeId, "CALLED_BY_TS");
                }
            }
        }

        // Fallback CSharpDto -> TsInterface link for name-matched interfaces without endpoint calls
        foreach (var tsIf in tsInterfaces)
        {
            if (!tsInterfaceNodeIds.TryGetValue(tsIf.Name, out var ifIds))
            {
                continue;
            }

            var normTs = CrossStackContractUnifier.NormalizeContractName(tsIf.Name);
            if (!dtoByExactName.TryGetValue(tsIf.Name, out var matchedDto) &&
                !dtoByNormalizedName.TryGetValue(normTs, out matchedDto))
            {
                continue;
            }

            foreach (var ifNodeId in ifIds)
            {
                if (!tsInterfacesLinkedFromEndpoint.Contains(ifNodeId))
                {
                    AddEdge($"cs:dto:{matchedDto.Name}", ifNodeId, "UNIFIED_CONTRACT");
                }
            }
        }

        // 6. Extra edges (e.g. C# method->method call edges or injected test edges)
        if (extraEdges is not null)
        {
            foreach (var extra in extraEdges)
            {
                var srcId = ResolveOrCreateExtraNode(extra.SourceId, nodeMap, AddNode);
                var dstId = ResolveOrCreateExtraNode(extra.TargetId, nodeMap, AddNode);
                AddEdge(srcId, dstId, extra.RelationType);
            }
        }

        // 7. Tarjan SCC Cycle Detection -> emit SPC010_ARCHITECTURAL_CYCLE
        var initialNodeList = nodeMap.Values.OrderBy(n => n.Id, StringComparer.Ordinal).ToList();
        var cycles = DetectCyclesTarjan(initialNodeList, edges);

        var allIssues = new List<DiagnosticIssue>(initialIssues);
        var cycleNodeIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var cycle in cycles)
        {
            foreach (var id in cycle)
            {
                cycleNodeIds.Add(id);
            }

            var anchor = cycle
                .Select(id => nodeMap.TryGetValue(id, out var n) ? n : null)
                .FirstOrDefault(n => n is not null && !string.IsNullOrEmpty(n.FilePath));

            var cyclePath = string.Join(" -> ", cycle) + " -> " + cycle[0];
            allIssues.Add(new DiagnosticIssue(
                RuleId: "SPC010_ARCHITECTURAL_CYCLE",
                Title: $"Architectural dependency cycle detected ({cycle.Count} node{(cycle.Count == 1 ? string.Empty : "s")})",
                Severity: IssueSeverity.Critical,
                Layer: StackLayer.Architecture,
                FilePath: anchor?.FilePath ?? repoPath,
                LineNumber: anchor?.LineNumber > 0 ? anchor.LineNumber : 1,
                CodeSnippet: cyclePath,
                RootCause: $"Tarjan strongly connected component analysis detected a dependency cycle: {cyclePath}.",
                SuggestedFix: $"Break the cycle at '{cycle[0]}' by introducing an abstraction boundary or decoupling the circular call.",
                RelatedSymbol: cycle[0]));
        }

        // 8. Mark HasError = true on nodes referenced by diagnostics
        var errorNodeIds = FindErrorNodeIds(initialNodeList, allIssues, cycleNodeIds);

        // 9. Compute PageRank (d = 0.85, 40 iterations) and DownstreamDependents (BFS)
        var pageRanks = ComputePageRank(initialNodeList, edges, damping: 0.85, iterations: 40);
        var downstreamCounts = ComputeAllDownstreamCounts(initialNodeList, edges);

        var finalNodes = new List<HypergraphNode>(initialNodeList.Count);
        foreach (var node in initialNodeList)
        {
            pageRanks.TryGetValue(node.Id, out var pr);
            downstreamCounts.TryGetValue(node.Id, out var downCount);
            finalNodes.Add(node with
            {
                FragilityPageRank = Math.Round(pr, 6),
                DownstreamDependents = downCount,
                HasError = errorNodeIds.Contains(node.Id)
            });
        }

        var prRiskScore = ComputeOverallPrRiskScore(allIssues, cycles, finalNodes);

        return new ScanReportDto(
            RepoPath: repoPath,
            ScannedAtUtc: DateTime.UtcNow,
            TotalFilesScanned: totalFilesScanned,
            PrRiskScore: prRiskScore,
            Issues: allIssues,
            Nodes: finalNodes,
            Edges: edges,
            Cycles: cycles);
    }

    public static List<List<string>> DetectCyclesTarjan(
        IReadOnlyList<HypergraphNode> nodes,
        IReadOnlyList<HypergraphEdge> edges)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(edges);

        var orderedIds = new List<string>();
        var knownIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in nodes)
        {
            if (node is null || string.IsNullOrWhiteSpace(node.Id))
            {
                continue;
            }

            if (knownIds.Add(node.Id))
            {
                orderedIds.Add(node.Id);
            }
        }

        foreach (var edge in edges)
        {
            if (edge is null || string.IsNullOrWhiteSpace(edge.SourceId) || string.IsNullOrWhiteSpace(edge.TargetId))
            {
                continue;
            }

            if (knownIds.Add(edge.SourceId))
            {
                orderedIds.Add(edge.SourceId);
            }
            if (knownIds.Add(edge.TargetId))
            {
                orderedIds.Add(edge.TargetId);
            }
        }

        orderedIds.Sort(StringComparer.Ordinal);

        var adj = new Dictionary<string, List<string>>(orderedIds.Count, StringComparer.Ordinal);
        var adjSets = new Dictionary<string, HashSet<string>>(orderedIds.Count, StringComparer.Ordinal);
        foreach (var id in orderedIds)
        {
            adj[id] = [];
            adjSets[id] = new HashSet<string>(StringComparer.Ordinal);
        }

        foreach (var edge in edges)
        {
            if (edge is null || string.IsNullOrWhiteSpace(edge.SourceId) || string.IsNullOrWhiteSpace(edge.TargetId))
            {
                continue;
            }

            if (adjSets[edge.SourceId].Add(edge.TargetId))
            {
                adj[edge.SourceId].Add(edge.TargetId);
            }
        }

        foreach (var list in adj.Values)
        {
            list.Sort(StringComparer.Ordinal);
        }

        var currentIndex = 0;
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowlink = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var sccStack = new Stack<string>();
        var callStack = new Stack<TarjanFrame>();
        var cycles = new List<List<string>>();

        foreach (var startId in orderedIds)
        {
            if (indices.ContainsKey(startId))
            {
                continue;
            }

            indices[startId] = currentIndex;
            lowlink[startId] = currentIndex;
            currentIndex++;
            sccStack.Push(startId);
            onStack.Add(startId);
            callStack.Push(new TarjanFrame(startId, adj[startId]));

            while (callStack.Count > 0)
            {
                var frame = callStack.Peek();
                if (frame.NextIndex < frame.Neighbors.Count)
                {
                    var w = frame.Neighbors[frame.NextIndex++];
                    if (!indices.ContainsKey(w))
                    {
                        indices[w] = currentIndex;
                        lowlink[w] = currentIndex;
                        currentIndex++;
                        sccStack.Push(w);
                        onStack.Add(w);
                        callStack.Push(new TarjanFrame(w, adj[w]));
                    }
                    else if (onStack.Contains(w))
                    {
                        if (indices[w] < lowlink[frame.NodeId])
                        {
                            lowlink[frame.NodeId] = indices[w];
                        }
                    }
                }
                else
                {
                    callStack.Pop();
                    var v = frame.NodeId;

                    if (callStack.Count > 0)
                    {
                        var parent = callStack.Peek().NodeId;
                        if (lowlink[v] < lowlink[parent])
                        {
                            lowlink[parent] = lowlink[v];
                        }
                    }

                    if (lowlink[v] == indices[v])
                    {
                        var component = new List<string>();
                        while (true)
                        {
                            var w = sccStack.Pop();
                            onStack.Remove(w);
                            component.Add(w);
                            if (string.Equals(w, v, StringComparison.Ordinal))
                            {
                                break;
                            }
                        }

                        if (component.Count > 1 ||
                            (component.Count == 1 && adjSets[v].Contains(v)))
                        {
                            component.Reverse();
                            cycles.Add(component);
                        }
                    }
                }
            }
        }

        cycles.Sort((a, b) => StringComparer.Ordinal.Compare(a[0], b[0]));
        return cycles;
    }

    private sealed class TarjanFrame(string nodeId, List<string> neighbors)
    {
        public string NodeId { get; } = nodeId;
        public List<string> Neighbors { get; } = neighbors;
        public int NextIndex { get; set; }
    }

    public static Dictionary<string, double> ComputePageRank(
        IReadOnlyList<HypergraphNode> nodes,
        IReadOnlyList<HypergraphEdge> edges,
        double damping = 0.85,
        int iterations = 40)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(edges);
        if (!double.IsFinite(damping) || damping < 0.0 || damping > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(damping), damping, "Damping factor must be finite and within [0.0, 1.0].");
        }

        var allIds = new List<string>();
        var idSet = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in nodes)
        {
            if (node is null || string.IsNullOrWhiteSpace(node.Id))
            {
                continue;
            }

            if (idSet.Add(node.Id))
            {
                allIds.Add(node.Id);
            }
        }

        foreach (var edge in edges)
        {
            if (edge is null || string.IsNullOrWhiteSpace(edge.SourceId) || string.IsNullOrWhiteSpace(edge.TargetId))
            {
                continue;
            }

            if (idSet.Add(edge.SourceId))
            {
                allIds.Add(edge.SourceId);
            }
            if (idSet.Add(edge.TargetId))
            {
                allIds.Add(edge.TargetId);
            }
        }

        var n = allIds.Count;
        var ranks = new Dictionary<string, double>(n, StringComparer.Ordinal);
        if (n == 0)
        {
            return ranks;
        }

        var initialRank = 1.0 / n;
        foreach (var id in allIds)
        {
            ranks[id] = initialRank;
        }

        if (iterations <= 0)
        {
            return ranks;
        }

        var outEdges = new Dictionary<string, List<string>>(n, StringComparer.Ordinal);
        var outEdgeSets = new Dictionary<string, HashSet<string>>(n, StringComparer.Ordinal);
        foreach (var id in allIds)
        {
            outEdges[id] = [];
            outEdgeSets[id] = new HashSet<string>(StringComparer.Ordinal);
        }

        foreach (var edge in edges)
        {
            if (edge is null || string.IsNullOrWhiteSpace(edge.SourceId) || string.IsNullOrWhiteSpace(edge.TargetId))
            {
                continue;
            }

            if (outEdgeSets[edge.SourceId].Add(edge.TargetId))
            {
                outEdges[edge.SourceId].Add(edge.TargetId);
            }
        }

        var nextRanks = new Dictionary<string, double>(n, StringComparer.Ordinal);

        for (var iter = 0; iter < iterations; iter++)
        {
            var danglingSum = 0.0;
            foreach (var id in allIds)
            {
                if (outEdges[id].Count == 0)
                {
                    danglingSum += ranks[id];
                }
            }

            var baseScore = (1.0 - damping) / n + damping * (danglingSum / n);
            foreach (var id in allIds)
            {
                nextRanks[id] = baseScore;
            }

            foreach (var src in allIds)
            {
                var targets = outEdges[src];
                if (targets.Count == 0)
                {
                    continue;
                }

                var share = damping * (ranks[src] / targets.Count);
                foreach (var dst in targets)
                {
                    nextRanks[dst] += share;
                }
            }

            foreach (var id in allIds)
            {
                ranks[id] = nextRanks[id];
            }
        }

        return ranks;
    }

    public static BlastRadiusReport ComputeBlastRadius(
        string targetNodeId,
        IReadOnlyList<HypergraphNode> nodes,
        IReadOnlyList<HypergraphEdge> edges,
        IReadOnlyList<List<string>> cycles)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(edges);
        ArgumentNullException.ThrowIfNull(cycles);

        if (string.IsNullOrWhiteSpace(targetNodeId))
        {
            return new BlastRadiusReport(string.Empty, 0, [], [], [], []);
        }

        var nodeMap = new Dictionary<string, HypergraphNode>(StringComparer.Ordinal);
        var validNodes = new List<HypergraphNode>(nodes.Count);
        foreach (var node in nodes)
        {
            if (node is null || string.IsNullOrWhiteSpace(node.Id))
            {
                continue;
            }

            validNodes.Add(node);
            nodeMap.TryAdd(node.Id, node);
        }

        var resolvedId = ResolveTargetNodeId(targetNodeId, validNodes);
        if (resolvedId is null)
        {
            return new BlastRadiusReport(targetNodeId, 0, [], [], [], []);
        }

        return ComputeBlastRadiusForSeedNodes(
            resolvedId,
            [resolvedId],
            validNodes,
            nodeMap,
            edges,
            cycles);
    }

    public static BlastRadiusReport ComputeBlastRadiusFromGitDiff(
        string repoPath,
        ScanReportDto scanReport)
    {
        ArgumentNullException.ThrowIfNull(scanReport);

        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            return new BlastRadiusReport("git-diff", 0, [], [], [], []);
        }

        var changedFiles = GetGitChangedFiles(repoPath);
        if (changedFiles.Count == 0)
        {
            return new BlastRadiusReport("git-diff", 0, [], [], [], []);
        }

        var seedIds = new List<string>();
        var seedSet = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in scanReport.Nodes)
        {
            if (string.IsNullOrWhiteSpace(node.FilePath))
            {
                continue;
            }

            if (changedFiles.Any(cf => PathsMatchRelativeOrAbsolute(repoPath, node.FilePath, cf)))
            {
                if (seedSet.Add(node.Id))
                {
                    seedIds.Add(node.Id);
                }
            }
        }

        if (seedIds.Count == 0)
        {
            return new BlastRadiusReport("git-diff", 0, [], [], [], []);
        }

        var nodeMap = scanReport.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var label = seedIds.Count == 1 ? seedIds[0] : $"git-diff:{string.Join(",", changedFiles.Take(3))}";

        return ComputeBlastRadiusForSeedNodes(
            label,
            seedIds,
            scanReport.Nodes,
            nodeMap,
            scanReport.Edges,
            scanReport.Cycles);
    }

    // -------------------------------------------------------------------------
    // Internal Graph & Helpers
    // -------------------------------------------------------------------------

    private static BlastRadiusReport ComputeBlastRadiusForSeedNodes(
        string reportTargetId,
        IReadOnlyList<string> seedNodeIds,
        IReadOnlyList<HypergraphNode> allNodes,
        IReadOnlyDictionary<string, HypergraphNode> nodeMap,
        IReadOnlyList<HypergraphEdge> edges,
        IReadOnlyList<List<string>> cycles)
    {
        var adj = BuildAdjacency(edges);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();

        foreach (var seed in seedNodeIds)
        {
            if (visited.Add(seed))
            {
                queue.Enqueue(seed);
            }
        }

        var impactedIds = new List<string>();
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!adj.TryGetValue(current, out var neighbors))
            {
                continue;
            }

            foreach (var next in neighbors)
            {
                if (visited.Add(next))
                {
                    impactedIds.Add(next);
                    queue.Enqueue(next);
                }
            }
        }

        var impactedNodes = new List<HypergraphNode>();
        var impactedEndpoints = new List<string>();
        var endpointSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var impactedTsFiles = new List<string>();
        var tsFileSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in impactedIds)
        {
            if (!nodeMap.TryGetValue(id, out var node))
            {
                continue;
            }

            impactedNodes.Add(node);
            if (node.Layer == StackLayer.AspNetEndpoint && endpointSet.Add(node.Label))
            {
                impactedEndpoints.Add(node.Label);
            }
            else if (node.Layer == StackLayer.TypeScript &&
                     !string.IsNullOrWhiteSpace(node.FilePath) &&
                     tsFileSet.Add(node.FilePath))
            {
                impactedTsFiles.Add(node.FilePath);
            }
        }

        var touchedSet = new HashSet<string>(visited, StringComparer.Ordinal);
        var detectedCycles = cycles
            .Where(c => c.Any(touchedSet.Contains))
            .Select(c => c.ToList())
            .ToList();

        var seedErrorCount = seedNodeIds.Count(id => nodeMap.TryGetValue(id, out var n) && n.HasError);
        var impactedErrorCount = impactedNodes.Count(n => n.HasError);
        var maxSeedPr = seedNodeIds
            .Select(id =>
            {
                if (!nodeMap.TryGetValue(id, out var n)) return 0.0;
                if (double.IsNaN(n.FragilityPageRank)) return 0.0;
                if (double.IsPositiveInfinity(n.FragilityPageRank)) return 1.0;
                if (double.IsNegativeInfinity(n.FragilityPageRank)) return 0.0;
                return Math.Max(0.0, n.FragilityPageRank);
            })
            .DefaultIfEmpty(0.0)
            .Max();

        var denominator = Math.Max(1.0, allNodes.Count - seedNodeIds.Count);
        var ratioScore = (impactedNodes.Count / denominator) * 40.0;
        var breadthScore = Math.Min(20.0, impactedNodes.Count * 3.0);
        var endpointScore = Math.Min(15.0, impactedEndpoints.Count * 8.0);
        var tsScore = Math.Min(15.0, impactedTsFiles.Count * 8.0);
        var errorScore = Math.Min(20.0, (seedErrorCount + impactedErrorCount) * 5.0);
        var cycleScore = Math.Min(25.0, detectedCycles.Count * 15.0);
        var prScore = maxSeedPr * 35.0;

        var rawRisk = ratioScore + breadthScore + endpointScore + tsScore + errorScore + cycleScore + prScore;
        var boundedRisk = double.IsFinite(rawRisk) ? Math.Clamp(rawRisk, 0.0, 100.0) : 100.0;
        var riskScore = Math.Clamp((int)Math.Round(boundedRisk), 0, 100);

        return new BlastRadiusReport(
            TargetNodeId: reportTargetId,
            RiskScore0To100: riskScore,
            ImpactedNodes: impactedNodes,
            ImpactedEndpoints: impactedEndpoints,
            ImpactedTsFiles: impactedTsFiles,
            DetectedCycles: detectedCycles);
    }

    private static string? ResolveTargetNodeId(string targetNodeId, IReadOnlyList<HypergraphNode> nodes)
    {
        foreach (var n in nodes)
        {
            if (string.Equals(n.Id, targetNodeId, StringComparison.Ordinal))
            {
                return n.Id;
            }
        }

        foreach (var n in nodes)
        {
            if (string.Equals(n.Id, targetNodeId, StringComparison.OrdinalIgnoreCase))
            {
                return n.Id;
            }
        }

        foreach (var n in nodes)
        {
            if (string.Equals(n.Label, targetNodeId, StringComparison.OrdinalIgnoreCase) ||
                n.Id.EndsWith(":" + targetNodeId, StringComparison.OrdinalIgnoreCase))
            {
                return n.Id;
            }
        }

        return null;
    }

    private static Dictionary<string, List<string>> BuildAdjacency(IReadOnlyList<HypergraphEdge> edges)
    {
        var adj = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var seen = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var edge in edges)
        {
            if (edge is null || string.IsNullOrWhiteSpace(edge.SourceId) || string.IsNullOrWhiteSpace(edge.TargetId))
            {
                continue;
            }

            if (!adj.TryGetValue(edge.SourceId, out var list))
            {
                list = [];
                adj[edge.SourceId] = list;
                seen[edge.SourceId] = new HashSet<string>(StringComparer.Ordinal);
            }

            if (seen[edge.SourceId].Add(edge.TargetId))
            {
                list.Add(edge.TargetId);
            }
        }

        return adj;
    }

    private static Dictionary<string, int> ComputeAllDownstreamCounts(
        IReadOnlyList<HypergraphNode> nodes,
        IReadOnlyList<HypergraphEdge> edges)
    {
        var counts = new Dictionary<string, int>(nodes.Count, StringComparer.Ordinal);
        if (nodes.Count == 0)
        {
            return counts;
        }

        // Index all vertices participating in nodes + edges so reachability counts match BFS exactly.
        var idToIndex = new Dictionary<string, int>(nodes.Count, StringComparer.Ordinal);
        var indexToId = new List<string>(nodes.Count);

        foreach (var node in nodes)
        {
            if (node is null || string.IsNullOrWhiteSpace(node.Id))
            {
                continue;
            }

            if (idToIndex.TryAdd(node.Id, indexToId.Count))
            {
                indexToId.Add(node.Id);
            }
        }

        foreach (var edge in edges)
        {
            if (edge is null || string.IsNullOrWhiteSpace(edge.SourceId) || string.IsNullOrWhiteSpace(edge.TargetId))
            {
                continue;
            }

            if (idToIndex.TryAdd(edge.SourceId, indexToId.Count))
            {
                indexToId.Add(edge.SourceId);
            }
            if (idToIndex.TryAdd(edge.TargetId, indexToId.Count))
            {
                indexToId.Add(edge.TargetId);
            }
        }

        var totalVertices = indexToId.Count;
        var adj = new List<int>[totalVertices];
        for (var i = 0; i < totalVertices; i++)
        {
            adj[i] = [];
        }

        foreach (var edge in edges)
        {
            if (edge is null || string.IsNullOrWhiteSpace(edge.SourceId) || string.IsNullOrWhiteSpace(edge.TargetId))
            {
                continue;
            }

            var u = idToIndex[edge.SourceId];
            var v = idToIndex[edge.TargetId];
            adj[u].Add(v);
        }

        // Iterative Tarjan SCC condensation (pops SCCs in reverse topological order: sinks first).
        var currentIndex = 0;
        var indices = new int[totalVertices];
        Array.Fill(indices, -1);
        var lowlink = new int[totalVertices];
        var onStack = new bool[totalVertices];
        var sccStack = new Stack<int>();
        var callStack = new Stack<(int Node, int NextIdx)>();

        var sccOfVertex = new int[totalVertices];
        var sccMembers = new List<List<int>>();

        for (var start = 0; start < totalVertices; start++)
        {
            if (indices[start] != -1)
            {
                continue;
            }

            indices[start] = currentIndex;
            lowlink[start] = currentIndex;
            currentIndex++;
            sccStack.Push(start);
            onStack[start] = true;
            callStack.Push((start, 0));

            while (callStack.Count > 0)
            {
                var (u, nextIdx) = callStack.Pop();
                var neighbors = adj[u];

                if (nextIdx < neighbors.Count)
                {
                    callStack.Push((u, nextIdx + 1));
                    var w = neighbors[nextIdx];
                    if (indices[w] == -1)
                    {
                        indices[w] = currentIndex;
                        lowlink[w] = currentIndex;
                        currentIndex++;
                        sccStack.Push(w);
                        onStack[w] = true;
                        callStack.Push((w, 0));
                    }
                    else if (onStack[w] && indices[w] < lowlink[u])
                    {
                        lowlink[u] = indices[w];
                    }
                }
                else
                {
                    if (callStack.Count > 0)
                    {
                        var parent = callStack.Peek().Node;
                        if (lowlink[u] < lowlink[parent])
                        {
                            lowlink[parent] = lowlink[u];
                        }
                    }

                    if (lowlink[u] == indices[u])
                    {
                        var sccId = sccMembers.Count;
                        var members = new List<int>();
                        while (true)
                        {
                            var w = sccStack.Pop();
                            onStack[w] = false;
                            sccOfVertex[w] = sccId;
                            members.Add(w);
                            if (w == u)
                            {
                                break;
                            }
                        }
                        sccMembers.Add(members);
                    }
                }
            }
        }

        var numSccs = sccMembers.Count;
        var sccAdj = new List<int>[numSccs];
        var seenSccEdge = new HashSet<int>();
        for (var c = 0; c < numSccs; c++)
        {
            seenSccEdge.Clear();
            var targets = new List<int>();
            foreach (var u in sccMembers[c])
            {
                foreach (var v in adj[u])
                {
                    var d = sccOfVertex[v];
                    if (d != c && seenSccEdge.Add(d))
                    {
                        targets.Add(d);
                    }
                }
            }
            sccAdj[c] = targets;
        }

        // Chunked bitset propagation (4096 vertices = 64 ulongs per SCC per batch) keeps memory O(V) even on huge graphs.
        const int batchWords = 64;
        const int batchBits = batchWords * 64;
        var sccReachableCount = new int[numSccs];
        var bits = new ulong[numSccs * batchWords];

        for (var batchStart = 0; batchStart < totalVertices; batchStart += batchBits)
        {
            var batchEnd = Math.Min(totalVertices, batchStart + batchBits);
            var activeWords = ((batchEnd - batchStart) + 63) / 64;
            Array.Clear(bits, 0, numSccs * activeWords);

            for (var c = 0; c < numSccs; c++)
            {
                var baseOffset = c * activeWords;
                foreach (var v in sccMembers[c])
                {
                    if (v >= batchStart && v < batchEnd)
                    {
                        var rel = v - batchStart;
                        bits[baseOffset + (rel >> 6)] |= 1UL << (rel & 63);
                    }
                }

                foreach (var d in sccAdj[c])
                {
                    var dOffset = d * activeWords;
                    for (var w = 0; w < activeWords; w++)
                    {
                        bits[baseOffset + w] |= bits[dOffset + w];
                    }
                }

                var pop = 0;
                for (var w = 0; w < activeWords; w++)
                {
                    pop += BitOperations.PopCount(bits[baseOffset + w]);
                }
                sccReachableCount[c] += pop;
            }
        }

        foreach (var node in nodes)
        {
            if (node is null || string.IsNullOrWhiteSpace(node.Id))
            {
                continue;
            }

            var v = idToIndex[node.Id];
            var reachable = sccReachableCount[sccOfVertex[v]];
            counts[node.Id] = Math.Max(0, reachable - 1);
        }

        return counts;
    }

    private static int ComputeOverallPrRiskScore(
        IReadOnlyList<DiagnosticIssue> issues,
        IReadOnlyList<List<string>> cycles,
        IReadOnlyList<HypergraphNode> nodes)
    {
        if (issues.Count == 0 && cycles.Count == 0)
        {
            return 0;
        }

        var score = 0.0;
        foreach (var issue in issues)
        {
            score += issue.Severity switch
            {
                IssueSeverity.Critical => 20.0,
                IssueSeverity.Error => 10.0,
                IssueSeverity.Warning => 4.0,
                IssueSeverity.Info => 1.0,
                _ => 2.0
            };
        }

        if (issues.Count == 0 && cycles.Count > 0)
        {
            score += Math.Min(50.0, cycles.Count * 20.0);
        }

        var errorPrWeight = nodes
            .Where(n => n.HasError && double.IsFinite(n.FragilityPageRank))
            .Sum(n => Math.Max(0.0, n.FragilityPageRank) * 40.0);

        score += Math.Min(25.0, errorPrWeight);

        var bounded = double.IsFinite(score) ? Math.Clamp(score, 0.0, 100.0) : 100.0;
        return Math.Clamp((int)Math.Round(bounded), 0, 100);
    }

    private static HashSet<string> FindErrorNodeIds(
        IReadOnlyList<HypergraphNode> nodes,
        IReadOnlyList<DiagnosticIssue> issues,
        IReadOnlySet<string> cycleNodeIds)
    {
        var errorIds = new HashSet<string>(cycleNodeIds, StringComparer.Ordinal);
        if (nodes.Count == 0 || issues.Count == 0)
        {
            return errorIds;
        }

        // Pre-normalize paths and build O(V) indexes to avoid O(Issues * Nodes) Path.GetFullPath calls.
        var normalizedNodePaths = new string[nodes.Count];
        var byIdCI = new Dictionary<string, List<int>>(nodes.Count, StringComparer.OrdinalIgnoreCase);
        var byLabelCI = new Dictionary<string, List<int>>(nodes.Count, StringComparer.OrdinalIgnoreCase);
        var byNormPathCI = new Dictionary<string, List<int>>(nodes.Count, StringComparer.OrdinalIgnoreCase);
        var sqlNodes = new List<(int Index, HypergraphNode Node)>();

        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            var normPath = NormalizePathCached(node.FilePath);
            normalizedNodePaths[i] = normPath;

            if (!byIdCI.TryGetValue(node.Id, out var idList))
            {
                idList = [];
                byIdCI[node.Id] = idList;
            }
            idList.Add(i);

            if (!byLabelCI.TryGetValue(node.Label, out var labelList))
            {
                labelList = [];
                byLabelCI[node.Label] = labelList;
            }
            labelList.Add(i);

            if (!string.IsNullOrEmpty(normPath))
            {
                if (!byNormPathCI.TryGetValue(normPath, out var pathList))
                {
                    pathList = [];
                    byNormPathCI[normPath] = pathList;
                }
                pathList.Add(i);
            }

            if (node.Layer == StackLayer.Sql)
            {
                sqlNodes.Add((i, node));
            }
        }

        foreach (var issue in issues)
        {
            var sym = issue.RelatedSymbol?.Trim().TrimStart('@');
            var lastDot = sym is not null ? sym.LastIndexOf('.') : -1;
            var symPrefix = lastDot > 0 ? sym![..lastDot] : sym;
            var normIssuePath = NormalizePathCached(issue.FilePath);

            if (!string.IsNullOrWhiteSpace(sym))
            {
                if (byIdCI.TryGetValue(sym, out var idMatches))
                {
                    foreach (var idx in idMatches) errorIds.Add(nodes[idx].Id);
                }

                if (byLabelCI.TryGetValue(sym, out var labelMatches))
                {
                    foreach (var idx in labelMatches) errorIds.Add(nodes[idx].Id);
                }

                if (!string.IsNullOrWhiteSpace(symPrefix) && byLabelCI.TryGetValue(symPrefix, out var prefixMatches))
                {
                    var hasQualifiedDot = sym.Contains('.', StringComparison.Ordinal);
                    foreach (var idx in prefixMatches)
                    {
                        var normNodePath = normalizedNodePaths[idx];
                        if (hasQualifiedDot ||
                            string.IsNullOrEmpty(normIssuePath) ||
                            string.IsNullOrEmpty(normNodePath) ||
                            string.Equals(normNodePath, normIssuePath, StringComparison.OrdinalIgnoreCase))
                        {
                            errorIds.Add(nodes[idx].Id);
                        }
                    }
                }

                var dotSuffix = "." + sym;
                foreach (var (idx, sqlNode) in sqlNodes)
                {
                    if (!errorIds.Contains(sqlNode.Id) &&
                        (string.Equals(sqlNode.Label, sym, StringComparison.OrdinalIgnoreCase) ||
                         sqlNode.Label.EndsWith(dotSuffix, StringComparison.OrdinalIgnoreCase)))
                    {
                        errorIds.Add(sqlNode.Id);
                    }
                }
            }

            if (!string.IsNullOrEmpty(normIssuePath) &&
                byNormPathCI.TryGetValue(normIssuePath, out var pathMatches))
            {
                foreach (var idx in pathMatches)
                {
                    var node = nodes[idx];
                    if (errorIds.Contains(node.Id))
                    {
                        continue;
                    }

                    if (node.Layer == StackLayer.TypeScript && node.Id.StartsWith("ts:file:", StringComparison.Ordinal))
                    {
                        if (issue.Layer == StackLayer.TypeScript)
                        {
                            errorIds.Add(node.Id);
                        }
                    }
                    else if (issue.LineNumber > 0 && node.LineNumber == issue.LineNumber)
                    {
                        errorIds.Add(node.Id);
                    }
                }
            }
        }

        return errorIds;
    }

    private static string NormalizePathCached(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path).Replace('\\', '/');
        }
        catch
        {
            return path.Replace('\\', '/');
        }
    }

    private static string ResolveOrCreateExtraNode(
        string rawId,
        Dictionary<string, HypergraphNode> nodeMap,
        Action<HypergraphNode> addNode)
    {
        if (nodeMap.ContainsKey(rawId))
        {
            return rawId;
        }

        var labelMatches = nodeMap.Values
            .Where(n => string.Equals(n.Label, rawId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (labelMatches.Count == 1)
        {
            return labelMatches[0].Id;
        }

        var inferredLayer = InferLayerFromId(rawId);
        addNode(new HypergraphNode(
            Id: rawId,
            Label: StripIdPrefix(rawId),
            Layer: inferredLayer,
            FilePath: string.Empty,
            LineNumber: 1,
            FragilityPageRank: 0,
            DownstreamDependents: 0,
            HasError: false));

        return rawId;
    }

    private static StackLayer InferLayerFromId(string id)
    {
        if (id.StartsWith("sql:", StringComparison.OrdinalIgnoreCase)) return StackLayer.Sql;
        if (id.StartsWith("dapper:", StringComparison.OrdinalIgnoreCase)) return StackLayer.Dapper;
        if (id.StartsWith("cs:", StringComparison.OrdinalIgnoreCase)) return StackLayer.CSharp;
        if (id.StartsWith("endpoint:", StringComparison.OrdinalIgnoreCase)) return StackLayer.AspNetEndpoint;
        if (id.StartsWith("ts:", StringComparison.OrdinalIgnoreCase)) return StackLayer.TypeScript;
        return StackLayer.Architecture;
    }

    private static string StripIdPrefix(string id)
    {
        var lastColon = id.LastIndexOf(':');
        return lastColon >= 0 && lastColon < id.Length - 1 ? id[(lastColon + 1)..] : id;
    }

    private static List<ParsedSqlStatement?> PairDapperCallsWithParsedSqls(
        IReadOnlyList<DapperCallSite> dapperCalls,
        IReadOnlyList<ParsedSqlStatement> parsedSqls)
    {
        var result = new List<ParsedSqlStatement?>(dapperCalls.Count);
        if (dapperCalls.Count == 0)
        {
            return result;
        }

        if (dapperCalls.Count == parsedSqls.Count)
        {
            for (var i = 0; i < dapperCalls.Count; i++)
            {
                result.Add(parsedSqls[i]);
            }
            return result;
        }

        for (var i = 0; i < dapperCalls.Count; i++)
        {
            var call = dapperCalls[i];
            ParsedSqlStatement? best = null;
            var bestScore = -1;

            foreach (var sql in parsedSqls)
            {
                var score = 0;
                foreach (var t in sql.ReferencedTables)
                {
                    if (call.ResolvedSql.Contains(t, StringComparison.OrdinalIgnoreCase))
                    {
                        score += 3;
                    }
                }

                foreach (var p in sql.Parameters)
                {
                    if (call.ResolvedSql.Contains(p, StringComparison.OrdinalIgnoreCase))
                    {
                        score += 2;
                    }
                }

                if (!string.IsNullOrEmpty(sql.StatementType) &&
                    call.ResolvedSql.Contains(sql.StatementType, StringComparison.OrdinalIgnoreCase))
                {
                    score += 1;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    best = sql;
                }
            }

            result.Add(bestScore > 0 ? best : (i < parsedSqls.Count ? parsedSqls[i] : null));
        }

        return result;
    }

    private static string? ResolveCanonicalTableName(
        string rawTable,
        IReadOnlyDictionary<string, string> canonicalTableNames,
        IReadOnlyDictionary<string, List<SqlColumnSchema>> columnsByTable)
    {
        if (canonicalTableNames.TryGetValue(rawTable, out var canon))
        {
            return canon;
        }

        if (!rawTable.Contains('.', StringComparison.Ordinal))
        {
            var suffix = "." + rawTable;
            string? uniqueMatch = null;
            foreach (var candidate in columnsByTable.Keys)
            {
                if (candidate.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    if (uniqueMatch is not null)
                    {
                        return null;
                    }
                    uniqueMatch = candidate;
                }
            }
            if (uniqueMatch is not null)
            {
                return uniqueMatch;
            }
        }

        return null;
    }

    private static string? ResolveColumnTable(
        string? sourceAlias,
        string columnName,
        ParsedSqlStatement parsedSql,
        IReadOnlyDictionary<string, List<SqlColumnSchema>> columnsByTable,
        IReadOnlyDictionary<string, string> canonicalTableNames)
    {
        if (!string.IsNullOrWhiteSpace(sourceAlias))
        {
            var rawTable = parsedSql.TableAliases.TryGetValue(sourceAlias, out var mapped)
                ? mapped
                : sourceAlias;

            var direct = ResolveCanonicalTableName(rawTable, canonicalTableNames, columnsByTable);
            if (direct is not null)
            {
                return direct;
            }

            if (!rawTable.Contains('.', StringComparison.Ordinal))
            {
                var suffix = "." + rawTable;
                string? refMatch = null;
                foreach (var refTable in parsedSql.ReferencedTables)
                {
                    var canonRef = ResolveCanonicalTableName(refTable, canonicalTableNames, columnsByTable) ?? refTable;
                    if (string.Equals(canonRef, rawTable, StringComparison.OrdinalIgnoreCase) ||
                        canonRef.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        if (refMatch is not null && !string.Equals(refMatch, canonRef, StringComparison.OrdinalIgnoreCase))
                        {
                            refMatch = null;
                            break;
                        }
                        refMatch = canonRef;
                    }
                }
                if (refMatch is not null)
                {
                    return refMatch;
                }
            }

            return rawTable;
        }

        foreach (var rawTable in parsedSql.ReferencedTables)
        {
            var tableName = ResolveCanonicalTableName(rawTable, canonicalTableNames, columnsByTable) ?? rawTable;
            if (FindColumnInTable(tableName, columnName, columnsByTable) is not null)
            {
                return tableName;
            }
        }

        return null;
    }

    private static SqlColumnSchema? FindColumnInTable(
        string tableName,
        string columnName,
        IReadOnlyDictionary<string, List<SqlColumnSchema>> columnsByTable)
    {
        if (!columnsByTable.TryGetValue(tableName, out var cols))
        {
            return null;
        }

        foreach (var col in cols)
        {
            if (string.Equals(col.ColumnName, columnName, StringComparison.OrdinalIgnoreCase))
            {
                return col;
            }
        }

        return null;
    }

    private static bool TryGetSqlLocation(
        IReadOnlyDictionary<string, (string FilePath, int LineNumber)> sqlLocations,
        string tableName,
        out (string FilePath, int LineNumber) location)
    {
        if (sqlLocations.TryGetValue(tableName, out location))
        {
            return true;
        }

        var dot = tableName.LastIndexOf('.');
        if (dot >= 0 && dot < tableName.Length - 1)
        {
            var shortName = tableName[(dot + 1)..];
            return sqlLocations.TryGetValue(shortName, out location);
        }

        location = default;
        return false;
    }

    private static string UnquoteSqlIdentifier(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length >= 2)
        {
            if ((trimmed.StartsWith('"') && trimmed.EndsWith('"')) ||
                (trimmed.StartsWith('`') && trimmed.EndsWith('`')) ||
                (trimmed.StartsWith('[') && trimmed.EndsWith(']')))
            {
                return trimmed[1..^1].Trim();
            }
        }
        return trimmed;
    }

    private static Dictionary<string, (string FilePath, int LineNumber)> LocateSqlTables(string repoPath)
    {
        var map = new Dictionary<string, (string FilePath, int LineNumber)>(StringComparer.OrdinalIgnoreCase);
        var ambiguousShortNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            return map;
        }

        foreach (var sqlFile in EnumerateSqlFiles(repoPath))
        {
            string[] lines;
            try
            {
                lines = File.ReadAllLines(sqlFile);
            }
            catch
            {
                continue;
            }

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var match = Regex.Match(
                    line,
                    @"^\s*CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(?:(""[^""]+""|`[^`]+`|\[[^\]]+\]|[A-Za-z_][A-Za-z0-9_]*)\s*\.\s*)?(""[^""]+""|`[^`]+`|\[[^\]]+\]|[A-Za-z_][A-Za-z0-9_]*)",
                    RegexOptions.IgnoreCase);

                if (match.Success)
                {
                    var schemaPart = match.Groups[1].Success ? UnquoteSqlIdentifier(match.Groups[1].Value) : null;
                    var tablePart = UnquoteSqlIdentifier(match.Groups[2].Value);
                    var fullName = string.IsNullOrWhiteSpace(schemaPart)
                        ? tablePart
                        : $"{schemaPart}.{tablePart}";

                    map.TryAdd(fullName, (sqlFile, i + 1));

                    if (!string.IsNullOrWhiteSpace(schemaPart))
                    {
                        if (!ambiguousShortNames.Contains(tablePart))
                        {
                            if (!map.TryAdd(tablePart, (sqlFile, i + 1)))
                            {
                                map.Remove(tablePart);
                                ambiguousShortNames.Add(tablePart);
                            }
                        }
                    }
                }
            }
        }

        return map;
    }

    private static IEnumerable<string> EnumerateSqlFiles(string repoPath)
    {
        var pending = new Stack<string>();
        var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootFull = Path.GetFullPath(repoPath);
        visitedDirs.Add(rootFull);
        pending.Push(rootFull);

        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir);
            }
            catch
            {
                continue;
            }

            foreach (var sub in subDirs)
            {
                if (ExcludedDirectories.Contains(Path.GetFileName(sub)))
                {
                    continue;
                }

                try
                {
                    var attrs = File.GetAttributes(sub);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    var fullSub = Path.GetFullPath(sub);
                    if (visitedDirs.Add(fullSub))
                    {
                        pending.Push(fullSub);
                    }
                }
                catch
                {
                    // Skip inaccessible directory
                }
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.sql");
            }
            catch
            {
                continue;
            }

            foreach (var f in files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                yield return f;
            }
        }
    }

    private static List<string> GetGitChangedFiles(string repoPath)
    {
        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var args in new[]
        {
            new[] { "-c", "core.quotepath=false", "-C", repoPath, "diff", "--relative", "--name-only" },
            new[] { "-c", "core.quotepath=false", "-C", repoPath, "diff", "--relative", "--cached", "--name-only" }
        })
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "git",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                foreach (var arg in args)
                {
                    psi.ArgumentList.Add(arg);
                }

                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    continue;
                }

                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();

                if (!proc.WaitForExit(5000))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    continue;
                }

                var stdout = stdoutTask.GetAwaiter().GetResult();
                _ = stderrTask.GetAwaiter().GetResult();

                if (proc.ExitCode != 0)
                {
                    continue;
                }

                foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = line.Trim().Replace('\\', '/');
                    if (!string.IsNullOrEmpty(trimmed))
                    {
                        results.Add(trimmed);
                    }
                }
            }
            catch
            {
                // Safely ignore missing git binary or non-git directories
            }
        }

        return results.ToList();
    }

    private static bool PathsMatchRelativeOrAbsolute(string repoPath, string nodeFilePath, string gitRelativePath)
    {
        var normNode = nodeFilePath.Replace('\\', '/');
        var normGit = gitRelativePath.Replace('\\', '/').TrimStart('/');

        try
        {
            var combined = Path.GetFullPath(Path.Combine(repoPath, gitRelativePath)).Replace('\\', '/');
            var fullNode = Path.IsPathRooted(nodeFilePath)
                ? Path.GetFullPath(nodeFilePath).Replace('\\', '/')
                : Path.GetFullPath(Path.Combine(repoPath, nodeFilePath)).Replace('\\', '/');
            if (string.Equals(combined, fullNode, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch
        {
            // Fallback below if path normalization fails
        }

        if (!Path.IsPathRooted(nodeFilePath) &&
            string.Equals(normNode.TrimStart('/'), normGit, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool PathsEqual(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(a).Replace('\\', '/'),
                Path.GetFullPath(b).Replace('\\', '/'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string GetRelativePathOrName(string repoPath, string filePath)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            return Path.GetFileName(filePath);
        }

        try
        {
            var rel = Path.GetRelativePath(repoPath, filePath).Replace('\\', '/');
            return rel.StartsWith("..", StringComparison.Ordinal) ? Path.GetFileName(filePath) : rel;
        }
        catch
        {
            return Path.GetFileName(filePath);
        }
    }
}
