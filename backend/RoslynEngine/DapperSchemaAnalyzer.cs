using System.Collections.Frozen;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Specter.Daemon.Contracts;
using Specter.Daemon.SqlParser;

namespace Specter.Daemon.RoslynEngine;

public sealed record RoslynRepoAnalysis(
    List<DapperCallSite> DapperCalls,
    List<CSharpDtoInfo> Dtos,
    List<AspNetEndpointInfo> Endpoints,
    List<ParsedSqlStatement> ParsedSqls,
    List<DiagnosticIssue> Issues,
    List<HypergraphEdge> MethodCallEdges);

/// <summary>
/// Roslyn-based static analyzer for C# repositories using Dapper and ASP.NET Core.
/// Extracts DTOs, folds constant SQL expressions, parses SQL via <see cref="RecursiveDescentSqlParser"/>,
/// extracts Minimal API / MVC routes, maps method call edges, and checks rules SPC001–SPC006.
/// </summary>
public sealed class DapperSchemaAnalyzer
{
    private static readonly FrozenSet<string> DapperQueryMethods = new[]
    {
        "Query", "QueryAsync",
        "QueryFirst", "QueryFirstAsync",
        "QueryFirstOrDefault", "QueryFirstOrDefaultAsync",
        "QuerySingle", "QuerySingleAsync",
        "QuerySingleOrDefault", "QuerySingleOrDefaultAsync",
        "QueryUnbufferedAsync"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> DapperExecuteMethods = new[]
    {
        "Execute", "ExecuteAsync",
        "ExecuteScalar", "ExecuteScalarAsync",
        "ExecuteReader", "ExecuteReaderAsync",
        "QueryMultiple", "QueryMultipleAsync"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> IgnoredDirectories = new[]
    {
        "bin", "obj", "node_modules", ".next", ".git", "dist"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ConnectionTypeNames = new[]
    {
        "IDbConnection", "DbConnection", "SqlConnection", "NpgsqlConnection", "SqliteConnection", "MySqlConnection"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public RoslynRepoAnalysis AnalyzeRepository(
        string repoPath,
        IReadOnlyList<SqlColumnSchema> schemaColumns)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            return new RoslynRepoAnalysis([], [], [], [], [], []);
        }

        var csFiles = EnumerateCSharpFiles(repoPath);
        var trees = new List<(string FilePath, SyntaxTree Tree)>(csFiles.Count);
        foreach (var file in csFiles)
        {
            var text = File.ReadAllText(file);
            var tree = CSharpSyntaxTree.ParseText(text, path: file);
            trees.Add((file, tree));
        }

        var dtos = ExtractDtos(trees);
        var dtoMap = new Dictionary<string, CSharpDtoInfo>(StringComparer.Ordinal);
        foreach (var dto in dtos)
        {
            dtoMap.TryAdd(dto.Name, dto);
        }

        var repoConstants = BuildRepositoryConstants(trees);
        var methodReturnTypes = CollectMethodReturnTypes(trees);
        var endpoints = EndpointRouteExtractor.ExtractEndpoints(trees, methodReturnTypes);
        var methodCallEdges = ExtractMethodCallEdges(trees, endpoints);

        var dapperCalls = new List<DapperCallSite>();
        var parsedSqls = new List<ParsedSqlStatement>();
        var issues = new List<DiagnosticIssue>();
        var loopIssueLocations = new HashSet<(string FilePath, int LineNumber)>();

        foreach (var (filePath, tree) in trees)
        {
            var loopIssues = AsyncLoopNPlusOneDetector.Detect(filePath, tree);
            foreach (var li in loopIssues)
            {
                issues.Add(li);
                loopIssueLocations.Add((li.FilePath, li.LineNumber));
            }
        }

        var schemaByTable = BuildSchemaLookup(schemaColumns);

        foreach (var (filePath, tree) in trees)
        {
            var root = tree.GetRoot();
            var fileConstants = ConstantStringFolder.ExtractConstants(root, repoConstants);

            foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var (methodName, _, receiverText) = AsyncLoopNPlusOneDetector.InspectInvocation(inv);
                var isQuery = DapperQueryMethods.Contains(methodName);
                var isExecute = !isQuery && DapperExecuteMethods.Contains(methodName);
                if (!isQuery && !isExecute)
                {
                    continue;
                }

                if (!IsProbableDapperCall(inv, methodName, receiverText))
                {
                    continue;
                }

                var (sqlExpr, paramExpr, resultDtoTypeName) = ExtractDapperCallComponents(inv);
                if (sqlExpr is null)
                {
                    continue;
                }

                var methodConstants = BuildMethodConstants(inv, fileConstants);
                var resolvedSql = ConstantStringFolder.TryFold(sqlExpr, methodConstants);
                if (string.IsNullOrWhiteSpace(resolvedSql))
                {
                    continue;
                }

                var parsedSql = RecursiveDescentSqlParser.ParseStatement(resolvedSql);
                if (parsedSql.StatementType == "UNKNOWN")
                {
                    continue;
                }

                parsedSqls.Add(parsedSql);

                var (providedParams, paramsKnown) = ExtractProvidedParameters(paramExpr, inv, methodConstants, dtoMap);
                var lineNumber = tree.GetLineSpan(inv.Span).StartLinePosition.Line + 1;
                var enclosingMethod = AsyncLoopNPlusOneDetector.GetEnclosingMethodName(inv);
                var isInsideLoop = AsyncLoopNPlusOneDetector.IsInsideLoop(inv);

                var callSite = new DapperCallSite(
                    FilePath: filePath,
                    LineNumber: lineNumber,
                    EnclosingMethod: enclosingMethod,
                    DapperMethodName: methodName,
                    ResolvedSql: resolvedSql,
                    ResultDtoTypeName: resultDtoTypeName,
                    ProvidedParameterNames: providedParams,
                    IsInsideLoop: isInsideLoop);
                dapperCalls.Add(callSite);

                var snippet = inv.ToString().Trim();
                if (snippet.Length > 220)
                {
                    snippet = snippet[..217] + "...";
                }

                // SPC001 & SPC002: Projection vs DTO property checks
                if (resultDtoTypeName is not null &&
                    dtoMap.TryGetValue(resultDtoTypeName, out var targetDto) &&
                    (parsedSql.StatementType == "SELECT" || parsedSql.Projections.Count > 0))
                {
                    CheckProjectionMappings(
                        callSite,
                        snippet,
                        parsedSql,
                        targetDto,
                        schemaByTable,
                        issues);
                }

                // SPC003 & SPC004: Parameter binding checks
                if (paramsKnown)
                {
                    CheckParameterBindings(
                        callSite,
                        snippet,
                        parsedSql,
                        providedParams,
                        issues);
                }

                // SPC005: Unindexed WHERE / JOIN ON predicate columns
                CheckUnindexedPredicates(
                    callSite,
                    snippet,
                    parsedSql,
                    schemaByTable,
                    issues);

                // SPC006 fallback if inside loop and not yet flagged at this line
                if (isInsideLoop && loopIssueLocations.Add((filePath, lineNumber)))
                {
                    issues.Add(new DiagnosticIssue(
                        RuleId: "SPC006_N_PLUS_ONE_QUERY_LOOP",
                        Title: $"Potential N+1 Dapper call '{methodName}' inside loop",
                        Severity: IssueSeverity.Warning,
                        Layer: StackLayer.Dapper,
                        FilePath: filePath,
                        LineNumber: lineNumber,
                        CodeSnippet: snippet,
                        RootCause: $"Dapper call '{methodName}' inside a loop in '{enclosingMethod}' triggers repeated database round-trips.",
                        SuggestedFix: "Batch the loop lookup into a single set-based SQL query (e.g. WHERE id = ANY(@Ids)).",
                        RelatedSymbol: enclosingMethod));
                }
            }
        }

        return new RoslynRepoAnalysis(
            dapperCalls,
            dtos,
            endpoints,
            parsedSqls,
            issues,
            methodCallEdges);
    }

    #region File Discovery & Constants

    private static List<string> EnumerateCSharpFiles(string repoPath)
    {
        var results = new List<string>();
        foreach (var file in Directory.EnumerateFiles(repoPath, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(repoPath, file);
            var segments = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var skip = false;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (IgnoredDirectories.Contains(segments[i]))
                {
                    skip = true;
                    break;
                }
            }

            if (!skip)
            {
                results.Add(file);
            }
        }

        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    private static Dictionary<string, string> BuildRepositoryConstants(IReadOnlyList<(string FilePath, SyntaxTree Tree)> trees)
    {
        var all = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (_, tree) in trees)
        {
            var extracted = ConstantStringFolder.ExtractConstants(tree.GetRoot());
            foreach (var kv in extracted)
            {
                if (kv.Key.Contains('.'))
                {
                    all.TryAdd(kv.Key, kv.Value);
                }
            }
        }
        return all;
    }

    private static Dictionary<string, string> BuildMethodConstants(
        SyntaxNode callNode,
        IReadOnlyDictionary<string, string> fileConstants)
    {
        var constants = new Dictionary<string, string>(fileConstants, StringComparer.Ordinal);

        SyntaxNode? scope = callNode.FirstAncestorOrSelf<MethodDeclarationSyntax>()
            ?? (SyntaxNode?)callNode.FirstAncestorOrSelf<LocalFunctionStatementSyntax>()
            ?? callNode.FirstAncestorOrSelf<CompilationUnitSyntax>();

        if (scope is null)
        {
            return constants;
        }

        var localConsts = ConstantStringFolder.ExtractConstants(scope, constants);
        foreach (var kv in localConsts)
        {
            constants[kv.Key] = kv.Value;
        }

        // Also resolve effectively-constant local string/var variables declared prior to callNode
        // that are never reassigned inside the scope.
        var reassignedLocals = new HashSet<string>(StringComparer.Ordinal);
        foreach (var assign in scope.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            if (assign.Left is IdentifierNameSyntax id)
            {
                reassignedLocals.Add(id.Identifier.ValueText);
            }
        }

        foreach (var local in scope.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
        {
            if (local.IsConst || local.SpanStart >= callNode.SpanStart)
            {
                continue;
            }

            var typeStr = local.Declaration.Type.ToString().Trim();
            if (typeStr is not ("string" or "var" or "String" or "System.String"))
            {
                continue;
            }

            foreach (var variable in local.Declaration.Variables)
            {
                var name = variable.Identifier.ValueText;
                if (reassignedLocals.Contains(name) || variable.Initializer is null)
                {
                    continue;
                }

                var folded = ConstantStringFolder.TryFold(variable.Initializer.Value, constants);
                if (folded is not null)
                {
                    constants[name] = folded;
                }
            }
        }

        return constants;
    }

    #endregion

    #region DTO Extraction

    private static List<CSharpDtoInfo> ExtractDtos(IReadOnlyList<(string FilePath, SyntaxTree Tree)> trees)
    {
        var dtos = new List<CSharpDtoInfo>();

        foreach (var (filePath, tree) in trees)
        {
            var root = tree.GetRoot();
            foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (typeDecl is InterfaceDeclarationSyntax)
                {
                    continue;
                }

                if (IsControllerClass(typeDecl))
                {
                    continue;
                }

                var props = new List<CSharpPropertyInfo>();
                var seenPropNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var prop in typeDecl.Members.OfType<PropertyDeclarationSyntax>())
                {
                    if (!prop.Modifiers.Any(SyntaxKind.PublicKeyword) ||
                        prop.Modifiers.Any(SyntaxKind.StaticKeyword))
                    {
                        continue;
                    }

                    var propName = prop.Identifier.ValueText;
                    if (!seenPropNames.Add(propName))
                    {
                        continue;
                    }

                    var isNullable = IsTypeNullable(prop.Type);
                    var isRequired = prop.Modifiers.Any(SyntaxKind.RequiredKeyword) ||
                                     HasRequiredAttribute(prop.AttributeLists);

                    props.Add(new CSharpPropertyInfo(
                        Name: propName,
                        TypeName: prop.Type.ToString().Trim(),
                        IsNullable: isNullable,
                        IsRequired: isRequired));
                }

                if (typeDecl is RecordDeclarationSyntax rec && rec.ParameterList is not null)
                {
                    foreach (var param in rec.ParameterList.Parameters)
                    {
                        if (param.Type is null)
                        {
                            continue;
                        }

                        var paramName = param.Identifier.ValueText;
                        if (!seenPropNames.Add(paramName))
                        {
                            continue;
                        }

                        var isNullable = IsTypeNullable(param.Type);
                        var isRequired = HasRequiredAttribute(param.AttributeLists);

                        props.Add(new CSharpPropertyInfo(
                            Name: paramName,
                            TypeName: param.Type.ToString().Trim(),
                            IsNullable: isNullable,
                            IsRequired: isRequired));
                    }
                }

                if (props.Count == 0)
                {
                    continue;
                }

                var lineNumber = tree.GetLineSpan(typeDecl.Span).StartLinePosition.Line + 1;
                dtos.Add(new CSharpDtoInfo(
                    Name: typeDecl.Identifier.ValueText,
                    FilePath: filePath,
                    LineNumber: lineNumber,
                    Properties: props));
            }
        }

        return dtos;
    }

    private static bool IsControllerClass(TypeDeclarationSyntax typeDecl)
    {
        if (typeDecl.Identifier.ValueText.EndsWith("Controller", StringComparison.Ordinal))
        {
            return true;
        }

        if (typeDecl.BaseList is not null)
        {
            foreach (var bt in typeDecl.BaseList.Types)
            {
                var name = bt.Type.ToString();
                if (name is "ControllerBase" or "Controller" or "Microsoft.AspNetCore.Mvc.ControllerBase" or "Microsoft.AspNetCore.Mvc.Controller")
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsTypeNullable(TypeSyntax typeSyntax)
    {
        if (typeSyntax is NullableTypeSyntax)
        {
            return true;
        }

        if (typeSyntax is GenericNameSyntax gen && gen.Identifier.ValueText == "Nullable")
        {
            return true;
        }

        return false;
    }

    private static bool HasRequiredAttribute(SyntaxList<AttributeListSyntax> attributeLists)
    {
        foreach (var attr in attributeLists.SelectMany(al => al.Attributes))
        {
            var name = attr.Name switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                QualifiedNameSyntax q => q.Right.Identifier.ValueText,
                _ => attr.Name.ToString()
            };

            if (name is "Required" or "RequiredAttribute")
            {
                return true;
            }
        }
        return false;
    }

    #endregion

    #region Method Return Types & Call Graph Edges

    private static Dictionary<string, string> CollectMethodReturnTypes(IReadOnlyList<(string FilePath, SyntaxTree Tree)> trees)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (_, tree) in trees)
        {
            foreach (var method in tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var dto = EndpointRouteExtractor.UnwrapDtoTypeName(method.ReturnType);
                if (dto is null)
                {
                    continue;
                }

                var methodName = method.Identifier.ValueText;
                var ownerType = method.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Identifier.ValueText;
                if (!string.IsNullOrEmpty(ownerType))
                {
                    map[$"{ownerType}.{methodName}"] = dto;
                }
                map.TryAdd(methodName, dto);
            }
        }
        return map;
    }

    private static List<HypergraphEdge> ExtractMethodCallEdges(
        IReadOnlyList<(string FilePath, SyntaxTree Tree)> trees,
        IReadOnlyList<AspNetEndpointInfo> endpoints)
    {
        var knownMethods = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var typeFieldsMap = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        foreach (var (_, tree) in trees)
        {
            foreach (var typeDecl in tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                var typeName = typeDecl.Identifier.ValueText;
                if (!knownMethods.TryGetValue(typeName, out var methodsSet))
                {
                    methodsSet = new HashSet<string>(StringComparer.Ordinal);
                    knownMethods[typeName] = methodsSet;
                }

                if (!typeFieldsMap.TryGetValue(typeName, out var fieldTypes))
                {
                    fieldTypes = new Dictionary<string, string>(StringComparer.Ordinal);
                    typeFieldsMap[typeName] = fieldTypes;
                }

                foreach (var field in typeDecl.Members.OfType<FieldDeclarationSyntax>())
                {
                    var fieldType = CleanSimpleTypeName(field.Declaration.Type);
                    foreach (var v in field.Declaration.Variables)
                    {
                        fieldTypes[v.Identifier.ValueText] = fieldType;
                    }
                }

                foreach (var prop in typeDecl.Members.OfType<PropertyDeclarationSyntax>())
                {
                    fieldTypes[prop.Identifier.ValueText] = CleanSimpleTypeName(prop.Type);
                }

                if (typeDecl.ParameterList is not null)
                {
                    foreach (var p in typeDecl.ParameterList.Parameters)
                    {
                        if (p.Type is not null)
                        {
                            fieldTypes[p.Identifier.ValueText] = CleanSimpleTypeName(p.Type);
                        }
                    }
                }

                foreach (var ctor in typeDecl.Members.OfType<ConstructorDeclarationSyntax>())
                {
                    foreach (var p in ctor.ParameterList.Parameters)
                    {
                        if (p.Type is not null)
                        {
                            fieldTypes[p.Identifier.ValueText] = CleanSimpleTypeName(p.Type);
                        }
                    }
                }

                foreach (var method in typeDecl.Members.OfType<MethodDeclarationSyntax>())
                {
                    methodsSet.Add(method.Identifier.ValueText);
                }
            }
        }

        var edges = new List<HypergraphEdge>();
        var edgeSet = new HashSet<(string Source, string Target, string Relation)>();

        void AddEdge(string source, string target, string relation)
        {
            if (!string.IsNullOrWhiteSpace(source) &&
                !string.IsNullOrWhiteSpace(target) &&
                edgeSet.Add((source, target, relation)))
            {
                edges.Add(new HypergraphEdge(source, target, relation));
            }
        }

        foreach (var (_, tree) in trees)
        {
            foreach (var method in tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var ownerType = method.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Identifier.ValueText;
                if (string.IsNullOrEmpty(ownerType))
                {
                    continue;
                }

                var callerId = $"{ownerType}.{method.Identifier.ValueText}";
                var scopeTypes = typeFieldsMap.TryGetValue(ownerType, out var baseFields)
                    ? new Dictionary<string, string>(baseFields, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);

                foreach (var param in method.ParameterList.Parameters)
                {
                    if (param.Type is not null)
                    {
                        scopeTypes[param.Identifier.ValueText] = CleanSimpleTypeName(param.Type);
                    }
                }

                foreach (var local in method.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
                {
                    if (!local.Declaration.Type.IsVar)
                    {
                        var t = CleanSimpleTypeName(local.Declaration.Type);
                        foreach (var v in local.Declaration.Variables)
                        {
                            scopeTypes[v.Identifier.ValueText] = t;
                        }
                    }
                    else
                    {
                        foreach (var v in local.Declaration.Variables)
                        {
                            if (v.Initializer?.Value is ObjectCreationExpressionSyntax objCreate)
                            {
                                scopeTypes[v.Identifier.ValueText] = CleanSimpleTypeName(objCreate.Type);
                            }
                        }
                    }
                }

                foreach (var inv in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var (calleeName, _, receiverText) = AsyncLoopNPlusOneDetector.InspectInvocation(inv);
                    if (string.IsNullOrEmpty(calleeName))
                    {
                        continue;
                    }

                    if (string.IsNullOrEmpty(receiverText) || receiverText == "this")
                    {
                        if (knownMethods.TryGetValue(ownerType, out var ownerMethods) && ownerMethods.Contains(calleeName))
                        {
                            AddEdge($"cs:method:{callerId}", $"cs:method:{ownerType}.{calleeName}", "Calls");
                        }
                        continue;
                    }

                    var receiverKey = receiverText.StartsWith("this.", StringComparison.Ordinal)
                        ? receiverText["this.".Length..]
                        : receiverText;

                    if (scopeTypes.TryGetValue(receiverKey, out var targetType) &&
                        knownMethods.TryGetValue(targetType, out var targetMethods) &&
                        targetMethods.Contains(calleeName))
                    {
                        AddEdge($"cs:method:{callerId}", $"cs:method:{targetType}.{calleeName}", "Calls");
                    }
                    else if (knownMethods.TryGetValue(receiverKey, out var staticMethods) &&
                             staticMethods.Contains(calleeName))
                    {
                        AddEdge($"cs:method:{callerId}", $"cs:method:{receiverKey}.{calleeName}", "Calls");
                    }
                }
            }
        }

        // Connect handler methods defined in the repo to their endpoints in forward flow direction
        // (HandlerMethod -> Endpoint) when the handler isn't already linked via a DapperCallSite.
        foreach (var ep in endpoints)
        {
            if (string.IsNullOrWhiteSpace(ep.HandlerMethod) || !ep.HandlerMethod.Contains('.'))
            {
                continue;
            }

            var dotIdx = ep.HandlerMethod.IndexOf('.');
            var cls = ep.HandlerMethod[..dotIdx];
            var mth = ep.HandlerMethod[(dotIdx + 1)..];
            if (!knownMethods.TryGetValue(cls, out var mths) || !mths.Contains(mth))
            {
                continue;
            }

            var methodUpper = string.IsNullOrWhiteSpace(ep.HttpMethod) ? "GET" : ep.HttpMethod.ToUpperInvariant();
            var endpointLabel = $"{methodUpper} {ep.RouteTemplate}";
            AddEdge($"cs:method:{ep.HandlerMethod}", endpointLabel, "HANDLES_ENDPOINT");
        }

        return edges;
    }

    private static string CleanSimpleTypeName(TypeSyntax typeSyntax)
    {
        var unwrapped = typeSyntax switch
        {
            NullableTypeSyntax n => n.ElementType.ToString(),
            _ => typeSyntax.ToString()
        };

        unwrapped = unwrapped.Trim().TrimEnd('?');
        var ltIdx = unwrapped.IndexOf('<');
        if (ltIdx > 0)
        {
            unwrapped = unwrapped[..ltIdx];
        }
        var dotIdx = unwrapped.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx < unwrapped.Length - 1)
        {
            unwrapped = unwrapped[(dotIdx + 1)..];
        }
        return unwrapped;
    }

    #endregion

    #region Dapper Call Extraction

    private static bool IsProbableDapperCall(
        InvocationExpressionSyntax inv,
        string methodName,
        string receiverText)
    {
        if (inv.ArgumentList.Arguments.Count == 0)
        {
            return false;
        }

        if (inv.Expression is MemberAccessExpressionSyntax ma && ma.Name is GenericNameSyntax)
        {
            return true;
        }

        if (receiverText.Contains("conn", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("db", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("sql", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("tx", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("session", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (methodName.EndsWith("Async", StringComparison.Ordinal))
        {
            return true;
        }

        // For non-async Query/Execute on an arbitrary receiver, verify receiver declaration looks like DB connection
        if (!string.IsNullOrEmpty(receiverText))
        {
            var typeDecl = inv.FirstAncestorOrSelf<TypeDeclarationSyntax>();
            if (typeDecl is not null)
            {
                foreach (var field in typeDecl.Members.OfType<FieldDeclarationSyntax>())
                {
                    if (field.Declaration.Variables.Any(v => v.Identifier.ValueText == receiverText) &&
                        ConnectionTypeNames.Contains(CleanSimpleTypeName(field.Declaration.Type)))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static (ExpressionSyntax? SqlExpr, ExpressionSyntax? ParamExpr, string? ResultDtoTypeName) ExtractDapperCallComponents(
        InvocationExpressionSyntax inv)
    {
        string? resultDtoTypeName = null;
        var genericArgCount = 0;

        if (inv.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax gen })
        {
            genericArgCount = gen.TypeArgumentList.Arguments.Count;
            if (genericArgCount >= 1)
            {
                resultDtoTypeName = EndpointRouteExtractor.UnwrapDtoTypeName(gen.TypeArgumentList.Arguments[^1])
                    ?? CleanSimpleTypeName(gen.TypeArgumentList.Arguments[^1]);
            }
        }
        else if (inv.Expression is GenericNameSyntax directGen)
        {
            genericArgCount = directGen.TypeArgumentList.Arguments.Count;
            if (genericArgCount >= 1)
            {
                resultDtoTypeName = EndpointRouteExtractor.UnwrapDtoTypeName(directGen.TypeArgumentList.Arguments[^1])
                    ?? CleanSimpleTypeName(directGen.TypeArgumentList.Arguments[^1]);
            }
        }

        var args = inv.ArgumentList.Arguments;
        if (args.Count == 0)
        {
            return (null, null, resultDtoTypeName);
        }

        // Check `new CommandDefinition(sql, param, ...)`
        if (args.Count == 1 && args[0].Expression is ObjectCreationExpressionSyntax cmdObj &&
            CleanSimpleTypeName(cmdObj.Type) == "CommandDefinition" &&
            cmdObj.ArgumentList is not null &&
            cmdObj.ArgumentList.Arguments.Count >= 1)
        {
            var cmdArgs = cmdObj.ArgumentList.Arguments;
            var cmdSql = FindNamedOrPositionalArgument(cmdArgs, "commandText", 0);
            var cmdParam = FindNamedOrPositionalArgument(cmdArgs, "parameters", 1);
            return (cmdSql, cmdParam, resultDtoTypeName);
        }

        // Non-generic overload: QueryAsync(typeof(Dto), sql, param, ...)
        var sqlIndex = 0;
        var paramIndex = genericArgCount >= 3 ? 2 : 1; // Multi-map QueryAsync<T1, T2, TResult>(sql, map, param)

        if (args[0].NameColon is null && args[0].Expression is TypeOfExpressionSyntax typeOfExpr)
        {
            resultDtoTypeName ??= EndpointRouteExtractor.UnwrapDtoTypeName(typeOfExpr.Type)
                ?? CleanSimpleTypeName(typeOfExpr.Type);
            sqlIndex = 1;
            paramIndex = 2;
        }

        var sqlExpr = FindNamedOrPositionalArgument(args, "sql", sqlIndex);
        var paramExpr = FindNamedOrPositionalArgument(args, "param", paramIndex);

        return (sqlExpr, paramExpr, resultDtoTypeName);
    }

    private static ExpressionSyntax? FindNamedOrPositionalArgument(
        SeparatedSyntaxList<ArgumentSyntax> args,
        string name,
        int positionalIndex)
    {
        foreach (var arg in args)
        {
            if (arg.NameColon is not null &&
                string.Equals(arg.NameColon.Name.Identifier.ValueText, name, StringComparison.OrdinalIgnoreCase))
            {
                return arg.Expression;
            }
        }

        if (positionalIndex >= 0 && positionalIndex < args.Count && args[positionalIndex].NameColon is null)
        {
            return args[positionalIndex].Expression;
        }

        return null;
    }

    private static (List<string> ProvidedParams, bool ParamsAreKnown) ExtractProvidedParameters(
        ExpressionSyntax? paramExpr,
        InvocationExpressionSyntax inv,
        IReadOnlyDictionary<string, string> constants,
        IReadOnlyDictionary<string, CSharpDtoInfo> dtoMap)
    {
        if (paramExpr is null || paramExpr.IsKind(SyntaxKind.NullLiteralExpression))
        {
            return ([], true);
        }

        if (paramExpr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.DefaultLiteralExpression))
        {
            return ([], true);
        }

        if (paramExpr is AnonymousObjectCreationExpressionSyntax anon)
        {
            return (ExtractAnonymousObjectProperties(anon), true);
        }

        if (paramExpr is ObjectCreationExpressionSyntax objCreate)
        {
            return ExtractObjectCreationParams(objCreate.Type.ToString(), objCreate.ArgumentList, objCreate.Initializer, constants, dtoMap);
        }

        if (paramExpr is ImplicitObjectCreationExpressionSyntax implCreate)
        {
            return ExtractObjectCreationParams(string.Empty, implCreate.ArgumentList, implCreate.Initializer, constants, dtoMap);
        }

        if (paramExpr is IdentifierNameSyntax localId)
        {
            var varName = localId.Identifier.ValueText;
            var scope = inv.FirstAncestorOrSelf<MethodDeclarationSyntax>()
                ?? (SyntaxNode?)inv.FirstAncestorOrSelf<LocalFunctionStatementSyntax>()
                ?? inv.FirstAncestorOrSelf<CompilationUnitSyntax>();

            if (scope is not null)
            {
                // Look for `var param = ...` declared before `inv`
                foreach (var local in scope.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
                {
                    if (local.SpanStart >= inv.SpanStart)
                    {
                        continue;
                    }

                    foreach (var v in local.Declaration.Variables)
                    {
                        if (v.Identifier.ValueText != varName || v.Initializer is null)
                        {
                            continue;
                        }

                        var initExpr = v.Initializer.Value;
                        if (initExpr.IsKind(SyntaxKind.NullLiteralExpression))
                        {
                            return ([], true);
                        }

                        if (initExpr is AnonymousObjectCreationExpressionSyntax initAnon)
                        {
                            return (ExtractAnonymousObjectProperties(initAnon), true);
                        }

                        if (initExpr is ObjectCreationExpressionSyntax initObj)
                        {
                            var typeName = CleanSimpleTypeName(initObj.Type);
                            if (typeName == "DynamicParameters")
                            {
                                var dynParams = ExtractDynamicParameters(varName, initObj.ArgumentList, scope, inv.SpanStart, constants);
                                return (dynParams, true);
                            }

                            return ExtractObjectCreationParams(initObj.Type.ToString(), initObj.ArgumentList, initObj.Initializer, constants, dtoMap);
                        }
                    }
                }

                // Check if `varName` is a typed method parameter matching a known DTO
                if (scope is MethodDeclarationSyntax methodDecl)
                {
                    var paramDecl = methodDecl.ParameterList.Parameters
                        .FirstOrDefault(p => p.Identifier.ValueText == varName);
                    if (paramDecl?.Type is not null)
                    {
                        var paramType = CleanSimpleTypeName(paramDecl.Type);
                        if (dtoMap.TryGetValue(paramType, out var dto))
                        {
                            return (dto.Properties.Select(p => p.Name).ToList(), true);
                        }
                    }
                }
            }
        }

        return ([], false);
    }

    private static List<string> ExtractAnonymousObjectProperties(AnonymousObjectCreationExpressionSyntax anon)
    {
        var names = new List<string>();
        foreach (var member in anon.Initializers)
        {
            if (member.NameEquals is not null)
            {
                names.Add(member.NameEquals.Name.Identifier.ValueText);
            }
            else if (member.Expression is IdentifierNameSyntax id)
            {
                names.Add(id.Identifier.ValueText);
            }
            else if (member.Expression is MemberAccessExpressionSyntax ma)
            {
                names.Add(ma.Name.Identifier.ValueText);
            }
        }
        return names;
    }

    private static (List<string> Params, bool Known) ExtractObjectCreationParams(
        string rawTypeName,
        ArgumentListSyntax? argList,
        InitializerExpressionSyntax? initializer,
        IReadOnlyDictionary<string, string> constants,
        IReadOnlyDictionary<string, CSharpDtoInfo> dtoMap)
    {
        var names = new List<string>();
        var shortType = rawTypeName.Trim();
        var lt = shortType.IndexOf('<');
        if (lt > 0)
        {
            shortType = shortType[..lt];
        }
        var dot = shortType.LastIndexOf('.');
        if (dot >= 0 && dot < shortType.Length - 1)
        {
            shortType = shortType[(dot + 1)..];
        }

        if (shortType == "DynamicParameters")
        {
            if (argList is not null && argList.Arguments.Count > 0 &&
                argList.Arguments[0].Expression is AnonymousObjectCreationExpressionSyntax innerAnon)
            {
                return (ExtractAnonymousObjectProperties(innerAnon), true);
            }
            return ([], false);
        }

        if (initializer is not null)
        {
            foreach (var expr in initializer.Expressions)
            {
                if (expr is AssignmentExpressionSyntax assign)
                {
                    if (assign.Left is IdentifierNameSyntax id)
                    {
                        names.Add(id.Identifier.ValueText);
                    }
                    else if (assign.Left is ImplicitElementAccessSyntax elem &&
                             elem.ArgumentList.Arguments.Count == 1)
                    {
                        var key = ConstantStringFolder.TryFold(elem.ArgumentList.Arguments[0].Expression, constants);
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            names.Add(key.TrimStart('@', ':', '$'));
                        }
                    }
                }
                else if (expr is InitializerExpressionSyntax pair && pair.Expressions.Count >= 1)
                {
                    var key = ConstantStringFolder.TryFold(pair.Expressions[0], constants);
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        names.Add(key.TrimStart('@', ':', '$'));
                    }
                }
            }

            if (names.Count > 0)
            {
                return (names, true);
            }
        }

        if (!string.IsNullOrEmpty(shortType) && dtoMap.TryGetValue(shortType, out var dto))
        {
            return (dto.Properties.Select(p => p.Name).ToList(), true);
        }

        return ([], false);
    }

    private static List<string> ExtractDynamicParameters(
        string varName,
        ArgumentListSyntax? ctorArgs,
        SyntaxNode scope,
        int beforeSpanStart,
        IReadOnlyDictionary<string, string> constants)
    {
        var names = new List<string>();
        if (ctorArgs is not null && ctorArgs.Arguments.Count > 0 &&
            ctorArgs.Arguments[0].Expression is AnonymousObjectCreationExpressionSyntax innerAnon)
        {
            names.AddRange(ExtractAnonymousObjectProperties(innerAnon));
        }

        foreach (var inv in scope.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (inv.SpanStart >= beforeSpanStart)
            {
                continue;
            }

            if (inv.Expression is MemberAccessExpressionSyntax ma &&
                ma.Expression is IdentifierNameSyntax recv &&
                recv.Identifier.ValueText == varName &&
                ma.Name.Identifier.ValueText is "Add" or "AddDynamicParams" &&
                inv.ArgumentList.Arguments.Count >= 1)
            {
                var firstArg = inv.ArgumentList.Arguments[0].Expression;
                var folded = ConstantStringFolder.TryFold(firstArg, constants);
                if (!string.IsNullOrWhiteSpace(folded))
                {
                    names.Add(folded.TrimStart('@', ':', '$'));
                }
                else if (firstArg is AnonymousObjectCreationExpressionSyntax extraAnon)
                {
                    names.AddRange(ExtractAnonymousObjectProperties(extraAnon));
                }
            }
        }

        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    #endregion

    #region Diagnostic Rules SPC001–SPC005

    private static void CheckProjectionMappings(
        DapperCallSite callSite,
        string snippet,
        ParsedSqlStatement parsedSql,
        CSharpDtoInfo dto,
        IReadOnlyDictionary<string, List<SqlColumnSchema>> schemaByTable,
        List<DiagnosticIssue> issues)
    {
        var projectedNames = new List<string>();
        var hasWildcard = false;

        foreach (var proj in parsedSql.Projections)
        {
            if (proj.ColumnName == "*")
            {
                hasWildcard = true;
                var expanded = ExpandWildcardColumns(proj, parsedSql, schemaByTable);
                projectedNames.AddRange(expanded);
                continue;
            }

            var exposedName = !string.IsNullOrWhiteSpace(proj.ExposedAlias)
                ? proj.ExposedAlias
                : proj.ColumnName;

            if (string.IsNullOrWhiteSpace(exposedName))
            {
                issues.Add(new DiagnosticIssue(
                    RuleId: "SPC001_UNMAPPED_SQL_COLUMN",
                    Title: $"Unaliased SQL expression '{proj.RawExpression}' cannot map to '{dto.Name}'",
                    Severity: IssueSeverity.Error,
                    Layer: StackLayer.Dapper,
                    FilePath: callSite.FilePath,
                    LineNumber: callSite.LineNumber,
                    CodeSnippet: snippet,
                    RootCause: $"SQL projection '{proj.RawExpression}' in '{callSite.EnclosingMethod}' has no column alias to bind to a property on '{dto.Name}'.",
                    SuggestedFix: $"Add an explicit AS alias matching a property on '{dto.Name}'.",
                    RelatedSymbol: proj.RawExpression));
                continue;
            }

            projectedNames.Add(exposedName);

            var matchesDto = dto.Properties.Any(prop => IdentifiersMatch(exposedName, prop.Name));
            if (!matchesDto)
            {
                issues.Add(new DiagnosticIssue(
                    RuleId: "SPC001_UNMAPPED_SQL_COLUMN",
                    Title: $"Projected SQL column '{exposedName}' has no matching property on '{dto.Name}'",
                    Severity: IssueSeverity.Error,
                    Layer: StackLayer.Dapper,
                    FilePath: callSite.FilePath,
                    LineNumber: callSite.LineNumber,
                    CodeSnippet: snippet,
                    RootCause: $"Query in '{callSite.EnclosingMethod}' projects column/alias '{exposedName}', which does not match any property on '{dto.Name}' (exact or snake_case->PascalCase).",
                    SuggestedFix: $"Alias the SQL expression to match a property on '{dto.Name}' or add the property to '{dto.Name}'.",
                    RelatedSymbol: exposedName));
            }
        }

        // If wildcard was used without schema info for the table, skip SPC002 to avoid false positives.
        var wildcardUnexpanded = hasWildcard && projectedNames.Count == 0;
        if (wildcardUnexpanded)
        {
            return;
        }

        foreach (var prop in dto.Properties)
        {
            if (!prop.IsRequired)
            {
                continue;
            }

            var isProjected = projectedNames.Any(p => IdentifiersMatch(p, prop.Name));
            if (!isProjected)
            {
                issues.Add(new DiagnosticIssue(
                    RuleId: "SPC002_UNFILLED_REQUIRED_PROPERTY",
                    Title: $"Required property '{dto.Name}.{prop.Name}' is missing from SQL SELECT projections",
                    Severity: IssueSeverity.Error,
                    Layer: StackLayer.Dapper,
                    FilePath: callSite.FilePath,
                    LineNumber: callSite.LineNumber,
                    CodeSnippet: snippet,
                    RootCause: $"'{dto.Name}.{prop.Name}' is marked required, but the SQL query in '{callSite.EnclosingMethod}' does not project '{prop.Name}'.",
                    SuggestedFix: $"Add a projection for '{prop.Name}' (or AS {prop.Name}) to the SELECT list.",
                    RelatedSymbol: $"{dto.Name}.{prop.Name}"));
            }
        }
    }

    private static List<string> ExpandWildcardColumns(
        SqlProjectionItem wildcardProj,
        ParsedSqlStatement parsedSql,
        IReadOnlyDictionary<string, List<SqlColumnSchema>> schemaByTable)
    {
        var cols = new List<string>();
        if (!string.IsNullOrWhiteSpace(wildcardProj.SourceTableAlias))
        {
            var tableName = parsedSql.TableAliases.TryGetValue(wildcardProj.SourceTableAlias, out var resolved)
                ? resolved
                : wildcardProj.SourceTableAlias;

            if (TryFindTableColumns(tableName, schemaByTable, out var tableCols))
            {
                cols.AddRange(tableCols.Select(c => c.ColumnName));
            }
            return cols;
        }

        foreach (var table in parsedSql.ReferencedTables)
        {
            if (TryFindTableColumns(table, schemaByTable, out var tableCols))
            {
                cols.AddRange(tableCols.Select(c => c.ColumnName));
            }
        }

        return cols;
    }

    private static void CheckParameterBindings(
        DapperCallSite callSite,
        string snippet,
        ParsedSqlStatement parsedSql,
        IReadOnlyList<string> providedParams,
        List<DiagnosticIssue> issues)
    {
        var providedSet = new HashSet<string>(
            providedParams.Select(p => p.TrimStart('@', ':', '$')),
            StringComparer.OrdinalIgnoreCase);

        var sqlParamSet = new HashSet<string>(
            parsedSql.Parameters.Select(p => p.TrimStart('@', ':', '$')),
            StringComparer.OrdinalIgnoreCase);

        foreach (var sqlParam in sqlParamSet)
        {
            if (int.TryParse(sqlParam, out _))
            {
                continue;
            }

            if (!providedSet.Contains(sqlParam))
            {
                issues.Add(new DiagnosticIssue(
                    RuleId: "SPC003_MISSING_SQL_PARAMETER",
                    Title: $"SQL parameter '@{sqlParam}' is not supplied by Dapper parameter object",
                    Severity: IssueSeverity.Error,
                    Layer: StackLayer.Dapper,
                    FilePath: callSite.FilePath,
                    LineNumber: callSite.LineNumber,
                    CodeSnippet: snippet,
                    RootCause: $"SQL query in '{callSite.EnclosingMethod}' references '@{sqlParam}', which is missing from the provided Dapper parameters ({(providedParams.Count == 0 ? "none" : string.Join(", ", providedParams))}).",
                    SuggestedFix: $"Add '{sqlParam}' to the Dapper parameter object passed to '{callSite.DapperMethodName}'.",
                    RelatedSymbol: $"@{sqlParam}"));
            }
        }

        foreach (var provided in providedParams)
        {
            var normalized = provided.TrimStart('@', ':', '$');
            if (!sqlParamSet.Contains(normalized))
            {
                issues.Add(new DiagnosticIssue(
                    RuleId: "SPC004_UNUSED_SQL_PARAMETER",
                    Title: $"Provided Dapper parameter '{provided}' is never used in SQL",
                    Severity: IssueSeverity.Warning,
                    Layer: StackLayer.Dapper,
                    FilePath: callSite.FilePath,
                    LineNumber: callSite.LineNumber,
                    CodeSnippet: snippet,
                    RootCause: $"Parameter property '{provided}' passed in '{callSite.EnclosingMethod}' is not referenced anywhere in the SQL command.",
                    SuggestedFix: $"Remove unused parameter '{provided}' or bind '@{provided}' in the SQL query.",
                    RelatedSymbol: provided));
            }
        }
    }

    private static void CheckUnindexedPredicates(
        DapperCallSite callSite,
        string snippet,
        ParsedSqlStatement parsedSql,
        IReadOnlyDictionary<string, List<SqlColumnSchema>> schemaByTable,
        List<DiagnosticIssue> issues)
    {
        if (schemaByTable.Count == 0 || parsedSql.WhereColumns.Count == 0)
        {
            return;
        }

        var emittedForCall = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var whereCol in parsedSql.WhereColumns)
        {
            var dotIdx = whereCol.LastIndexOf('.');
            if (dotIdx > 0 && dotIdx < whereCol.Length - 1)
            {
                var tableOrAlias = whereCol[..dotIdx];
                var colName = whereCol[(dotIdx + 1)..];

                var resolvedTable = parsedSql.TableAliases.TryGetValue(tableOrAlias, out var mapped)
                    ? mapped
                    : tableOrAlias;

                if (!IsTableReferenced(resolvedTable, parsedSql.ReferencedTables))
                {
                    continue;
                }

                if (TryFindTableColumns(resolvedTable, schemaByTable, out var tableCols))
                {
                    var match = tableCols.FirstOrDefault(c =>
                        string.Equals(c.ColumnName, colName, StringComparison.OrdinalIgnoreCase));
                    if (match is not null && !match.IsIndexed)
                    {
                        var key = $"{match.TableName}.{match.ColumnName}";
                        if (emittedForCall.Add(key))
                        {
                            issues.Add(CreateUnindexedPredicateIssue(callSite, snippet, match));
                        }
                    }
                }
            }
            else
            {
                // Unqualified column in multi-table query: match across referenced tables.
                var matchingCols = new List<SqlColumnSchema>();
                foreach (var refTable in parsedSql.ReferencedTables)
                {
                    if (TryFindTableColumns(refTable, schemaByTable, out var tableCols))
                    {
                        var match = tableCols.FirstOrDefault(c =>
                            string.Equals(c.ColumnName, whereCol, StringComparison.OrdinalIgnoreCase));
                        if (match is not null)
                        {
                            matchingCols.Add(match);
                        }
                    }
                }

                if (matchingCols.Count > 0 && matchingCols.All(c => !c.IsIndexed))
                {
                    var target = matchingCols[0];
                    var key = $"{target.TableName}.{target.ColumnName}";
                    if (emittedForCall.Add(key))
                    {
                        issues.Add(CreateUnindexedPredicateIssue(callSite, snippet, target));
                    }
                }
            }
        }
    }

    private static DiagnosticIssue CreateUnindexedPredicateIssue(
        DapperCallSite callSite,
        string snippet,
        SqlColumnSchema column) =>
        new(
            RuleId: "SPC005_UNINDEXED_PREDICATE",
            Title: $"Unindexed predicate column '{column.TableName}.{column.ColumnName}'",
            Severity: IssueSeverity.Warning,
            Layer: StackLayer.Sql,
            FilePath: callSite.FilePath,
            LineNumber: callSite.LineNumber,
            CodeSnippet: snippet,
            RootCause: $"Predicate in '{callSite.EnclosingMethod}' filters on '{column.TableName}.{column.ColumnName}', which has no PRIMARY KEY, UNIQUE, or CREATE INDEX coverage in schema DDL.",
            SuggestedFix: $"CREATE INDEX idx_{ShortTableName(column.TableName)}_{column.ColumnName} ON {column.TableName}({column.ColumnName});",
            RelatedSymbol: $"{column.TableName}.{column.ColumnName}");

    private static Dictionary<string, List<SqlColumnSchema>> BuildSchemaLookup(
        IReadOnlyList<SqlColumnSchema> schemaColumns)
    {
        var map = new Dictionary<string, List<SqlColumnSchema>>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in schemaColumns)
        {
            if (!map.TryGetValue(col.TableName, out var list))
            {
                list = [];
                map[col.TableName] = list;
            }
            list.Add(col);

            var shortName = ShortTableName(col.TableName);
            if (!string.Equals(shortName, col.TableName, StringComparison.OrdinalIgnoreCase))
            {
                if (!map.TryGetValue(shortName, out var shortList))
                {
                    shortList = [];
                    map[shortName] = shortList;
                }
                shortList.Add(col);
            }
        }
        return map;
    }

    private static bool TryFindTableColumns(
        string tableName,
        IReadOnlyDictionary<string, List<SqlColumnSchema>> schemaByTable,
        out List<SqlColumnSchema> columns)
    {
        if (schemaByTable.TryGetValue(tableName, out columns!))
        {
            return true;
        }

        var shortName = ShortTableName(tableName);
        if (schemaByTable.TryGetValue(shortName, out columns!))
        {
            return true;
        }

        columns = [];
        return false;
    }

    private static bool IsTableReferenced(string tableName, IReadOnlyList<string> referencedTables)
    {
        var shortTarget = ShortTableName(tableName);
        foreach (var t in referencedTables)
        {
            if (string.Equals(t, tableName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ShortTableName(t), shortTarget, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string ShortTableName(string tableName)
    {
        var dotIdx = tableName.LastIndexOf('.');
        return dotIdx >= 0 && dotIdx < tableName.Length - 1
            ? tableName[(dotIdx + 1)..]
            : tableName;
    }

    internal static bool IdentifiersMatch(string sqlName, string csharpName)
    {
        if (string.Equals(sqlName, csharpName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(
            NormalizeIdentifier(sqlName),
            NormalizeIdentifier(csharpName),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch != '_')
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }
        return sb.ToString();
    }

    #endregion
}
