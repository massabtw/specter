using System.Collections.Frozen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Specter.Daemon.Contracts;

namespace Specter.Daemon.RoslynEngine;

/// <summary>
/// Extracts ASP.NET Core Minimal API routes (<c>MapGet</c>, <c>MapPost</c>, <c>MapGroup</c>, etc.)
/// and MVC Controller endpoints (<c>[Route]</c>, <c>[HttpGet]</c>, etc.) from Roslyn syntax trees,
/// resolving request body types and response DTO types.
/// </summary>
public static class EndpointRouteExtractor
{
    private static readonly FrozenDictionary<string, string> MinimalApiMethods =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["MapGet"] = "GET",
            ["MapPost"] = "POST",
            ["MapPut"] = "PUT",
            ["MapDelete"] = "DELETE",
            ["MapPatch"] = "PATCH"
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> MvcHttpAttributes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HttpGet"] = "GET",
            ["HttpGetAttribute"] = "GET",
            ["HttpPost"] = "POST",
            ["HttpPostAttribute"] = "POST",
            ["HttpPut"] = "PUT",
            ["HttpPutAttribute"] = "PUT",
            ["HttpDelete"] = "DELETE",
            ["HttpDeleteAttribute"] = "DELETE",
            ["HttpPatch"] = "PATCH",
            ["HttpPatchAttribute"] = "PATCH"
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenSet<string> VoidOrUntypedReturnTypes = new[]
    {
        "void", "Task", "ValueTask", "IResult", "IActionResult", "ActionResult",
        "HttpResponseMessage", "ObjectResult", "StatusCodeResult", "NoContentResult",
        "OkResult", "NotFoundResult", "BadRequestResult", "EmptyResult"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> PrimitiveOrFrameworkTypes = new[]
    {
        "bool", "Boolean", "byte", "sbyte", "short", "ushort", "int", "Int32", "uint", "UInt32",
        "long", "Int64", "ulong", "UInt64", "float", "Single", "double", "Double", "decimal", "Decimal",
        "char", "Char", "string", "String", "object", "Object", "dynamic",
        "Guid", "DateTime", "DateTimeOffset", "DateOnly", "TimeOnly", "TimeSpan",
        "CancellationToken", "HttpContext", "HttpRequest", "HttpResponse",
        "ClaimsPrincipal", "IFormFile", "IFormFileCollection", "IFormCollection", "Stream"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ServiceSuffixes = new[]
    {
        "Repository", "Service", "Context", "DbContext", "Logger", "Client",
        "Factory", "Handler", "Manager", "Store", "Provider", "Cache",
        "Validator", "Mediator", "Bus", "Publisher", "Channel", "Options"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static List<AspNetEndpointInfo> ExtractEndpoints(
        IEnumerable<(string FilePath, SyntaxTree Tree)> trees,
        IReadOnlyDictionary<string, string>? methodReturnTypes = null)
    {
        var treeList = trees.ToList();
        var combinedReturnTypes = BuildMethodReturnTypeMap(treeList, methodReturnTypes);
        var methodNodes = IndexMethodDeclarations(treeList);
        var allCallableNodes = treeList
            .SelectMany(t => t.Tree.GetRoot().DescendantNodes().Where(n => n is MethodDeclarationSyntax or LocalFunctionStatementSyntax))
            .ToList();
        var nodeSeedPrefixes = PropagateGroupPrefixesAcrossMethods(treeList, methodNodes, allCallableNodes);
        var endpoints = new List<AspNetEndpointInfo>();

        foreach (var (filePath, tree) in treeList)
        {
            var root = tree.GetRoot();
            var constants = ConstantStringFolder.ExtractConstants(root, seed: null, includeMethodLocals: false);

            ExtractMinimalApiEndpoints(filePath, tree, root, constants, combinedReturnTypes, methodNodes, nodeSeedPrefixes, endpoints);
            ExtractMvcControllerEndpoints(filePath, tree, root, constants, endpoints);
        }

        return endpoints;
    }

    private static Dictionary<SyntaxNode, Dictionary<string, string>> PropagateGroupPrefixesAcrossMethods(
        IReadOnlyList<(string FilePath, SyntaxTree Tree)> treeList,
        IReadOnlyDictionary<string, MethodDeclarationSyntax> methodNodes,
        IReadOnlyList<SyntaxNode> allCallableNodes)
    {
        var nodeSeeds = new Dictionary<SyntaxNode, Dictionary<string, string>>();
        foreach (var n in allCallableNodes)
        {
            nodeSeeds[n] = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        static LocalFunctionStatementSyntax? ResolveTargetLocalFunction(InvocationExpressionSyntax inv, string calleeName)
        {
            if (inv.Expression is not IdentifierNameSyntax)
            {
                return null;
            }

            foreach (var ancestor in inv.Ancestors())
            {
                switch (ancestor)
                {
                    case BlockSyntax block:
                        foreach (var lf in block.Statements.OfType<LocalFunctionStatementSyntax>())
                        {
                            if (lf.Identifier.ValueText == calleeName)
                            {
                                return lf;
                            }
                        }
                        break;

                    case BaseMethodDeclarationSyntax:
                    case AccessorDeclarationSyntax:
                        return null;

                    case CompilationUnitSyntax unit:
                        foreach (var gs in unit.Members.OfType<GlobalStatementSyntax>())
                        {
                            if (gs.Statement is LocalFunctionStatementSyntax topLf &&
                                topLf.Identifier.ValueText == calleeName)
                            {
                                return topLf;
                            }
                        }
                        return null;
                }
            }

            return null;
        }

        void RecordCallSiteSeeds(
            InvocationExpressionSyntax inv,
            IReadOnlyDictionary<string, string> constants,
            IReadOnlyDictionary<string, string> groupPrefixes)
        {
            var calleeName = inv.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                _ => null
            };
            if (string.IsNullOrEmpty(calleeName) || MinimalApiMethods.ContainsKey(calleeName) || calleeName is "MapGroup" or "MapMethods")
            {
                return;
            }

            SyntaxNode? targetNode = ResolveTargetLocalFunction(inv, calleeName);
            ParameterListSyntax? targetParams = targetNode is LocalFunctionStatementSyntax localFn
                ? localFn.ParameterList
                : null;
            var isExtension = false;

            if (targetNode is null && methodNodes.TryGetValue(calleeName, out var targetMethod))
            {
                targetNode = targetMethod;
                targetParams = targetMethod.ParameterList;
                isExtension = targetParams.Parameters.Count > 0 &&
                              targetParams.Parameters[0].Modifiers.Any(SyntaxKind.ThisKeyword);
            }

            if (targetNode is null || targetParams is null || !nodeSeeds.TryGetValue(targetNode, out var targetSeedMap))
            {
                return;
            }

            if (isExtension && inv.Expression is MemberAccessExpressionSyntax extMa)
            {
                var recvPrefix = TryResolveGroupPrefix(extMa.Expression, constants, groupPrefixes);
                if (recvPrefix is not null)
                {
                    var pName = targetParams.Parameters[0].Identifier.ValueText;
                    targetSeedMap[pName] = recvPrefix;
                }
            }

            var paramOffset = isExtension ? 1 : 0;
            var args = inv.ArgumentList.Arguments;
            for (var i = 0; i < args.Count; i++)
            {
                var argPrefix = TryResolveGroupPrefix(args[i].Expression, constants, groupPrefixes);
                if (argPrefix is null)
                {
                    continue;
                }

                string? targetParamName = null;
                if (args[i].NameColon is not null)
                {
                    targetParamName = args[i].NameColon!.Name.Identifier.ValueText;
                }
                else
                {
                    var paramIdx = i + paramOffset;
                    if (paramIdx < targetParams.Parameters.Count)
                    {
                        targetParamName = targetParams.Parameters[paramIdx].Identifier.ValueText;
                    }
                }

                if (!string.IsNullOrEmpty(targetParamName))
                {
                    targetSeedMap[targetParamName] = argPrefix;
                }
            }
        }

        for (var pass = 0; pass < 4; pass++)
        {
            var changed = false;
            foreach (var (_, tree) in treeList)
            {
                var root = tree.GetRoot();
                var constants = ConstantStringFolder.ExtractConstants(root, seed: null, includeMethodLocals: false);
                var topPrefixes = new Dictionary<string, string>(StringComparer.Ordinal);

                if (root is CompilationUnitSyntax unit)
                {
                    foreach (var globalStmt in unit.Members.OfType<GlobalStatementSyntax>())
                    {
                        CollectPrefixesInNode(globalStmt.Statement, constants, topPrefixes, inv =>
                        {
                            var prevCount = nodeSeeds.Values.Sum(d => d.Count);
                            RecordCallSiteSeeds(inv, constants, topPrefixes);
                            if (nodeSeeds.Values.Sum(d => d.Count) != prevCount)
                            {
                                changed = true;
                            }
                        });
                    }
                }

                foreach (var localFn in root.DescendantNodes().OfType<LocalFunctionStatementSyntax>())
                {
                    var localPrefixes = new Dictionary<string, string>(topPrefixes, StringComparer.Ordinal);
                    if (nodeSeeds.TryGetValue(localFn, out var seedMap))
                    {
                        foreach (var kv in seedMap)
                        {
                            localPrefixes[kv.Key] = kv.Value;
                        }
                    }

                    SyntaxNode? body = (SyntaxNode?)localFn.Body ?? localFn.ExpressionBody;
                    if (body is not null)
                    {
                        CollectPrefixesInNode(body, constants, localPrefixes, inv =>
                        {
                            var prevCount = nodeSeeds.Values.Sum(d => d.Count);
                            RecordCallSiteSeeds(inv, constants, localPrefixes);
                            if (nodeSeeds.Values.Sum(d => d.Count) != prevCount)
                            {
                                changed = true;
                            }
                        });
                    }
                }

                foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    var localPrefixes = new Dictionary<string, string>(topPrefixes, StringComparer.Ordinal);
                    if (nodeSeeds.TryGetValue(method, out var seedMap))
                    {
                        foreach (var kv in seedMap)
                        {
                            localPrefixes[kv.Key] = kv.Value;
                        }
                    }

                    SyntaxNode? body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
                    if (body is not null)
                    {
                        CollectPrefixesInNode(body, constants, localPrefixes, inv =>
                        {
                            var prevCount = nodeSeeds.Values.Sum(d => d.Count);
                            RecordCallSiteSeeds(inv, constants, localPrefixes);
                            if (nodeSeeds.Values.Sum(d => d.Count) != prevCount)
                            {
                                changed = true;
                            }
                        });
                    }
                }
            }

            if (!changed)
            {
                break;
            }
        }

        return nodeSeeds;
    }

    private static void CollectPrefixesInNode(
        SyntaxNode rootNode,
        IReadOnlyDictionary<string, string> constants,
        Dictionary<string, string> prefixes,
        Action<InvocationExpressionSyntax> onInvocation)
    {
        foreach (var node in rootNode.DescendantNodesAndSelf(n => n is not LocalFunctionStatementSyntax))
        {
            if (node is LocalDeclarationStatementSyntax localDecl)
            {
                foreach (var variable in localDecl.Declaration.Variables)
                {
                    if (variable.Initializer is null)
                    {
                        continue;
                    }

                    var prefix = TryResolveGroupPrefix(variable.Initializer.Value, constants, prefixes);
                    if (prefix is not null)
                    {
                        prefixes[variable.Identifier.ValueText] = prefix;
                    }
                }
            }
            else if (node is AssignmentExpressionSyntax assign && assign.Left is IdentifierNameSyntax targetId)
            {
                var prefix = TryResolveGroupPrefix(assign.Right, constants, prefixes);
                if (prefix is not null)
                {
                    prefixes[targetId.Identifier.ValueText] = prefix;
                }
            }
            else if (node is InvocationExpressionSyntax inv)
            {
                onInvocation(inv);
            }
        }
    }

    #region Minimal API Extraction

    private static void ExtractMinimalApiEndpoints(
        string filePath,
        SyntaxTree tree,
        SyntaxNode root,
        IReadOnlyDictionary<string, string> constants,
        IReadOnlyDictionary<string, string> methodReturnTypes,
        IReadOnlyDictionary<string, MethodDeclarationSyntax> methodNodes,
        IReadOnlyDictionary<SyntaxNode, Dictionary<string, string>> nodeSeedPrefixes,
        List<AspNetEndpointInfo> endpoints)
    {
        // Track MapGroup variables across top-level statements and per-method scopes.
        var topLevelGroupPrefixes = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenInvocations = new HashSet<TextSpan>();

        // Walk statements in source order for top-level CompilationUnit and for each method/local function.
        if (root is CompilationUnitSyntax unit)
        {
            var topParamTypes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var globalStmt in unit.Members.OfType<GlobalStatementSyntax>())
            {
                ScanStatementForGroupsAndEndpoints(
                    globalStmt.Statement,
                    filePath,
                    tree,
                    constants,
                    topLevelGroupPrefixes,
                    topParamTypes,
                    methodReturnTypes,
                    methodNodes,
                    nodeSeedPrefixes,
                    seenInvocations,
                    endpoints);
            }
        }

        foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            var localPrefixes = new Dictionary<string, string>(topLevelGroupPrefixes, StringComparer.Ordinal);
            if (nodeSeedPrefixes.TryGetValue(method, out var seeded))
            {
                foreach (var kv in seeded)
                {
                    localPrefixes[kv.Key] = kv.Value;
                }
            }
            var paramTypes = ExtractParameterTypeMap(method.ParameterList);
            if (method.Body is not null)
            {
                foreach (var stmt in method.Body.Statements)
                {
                    ScanStatementForGroupsAndEndpoints(
                        stmt,
                        filePath,
                        tree,
                        constants,
                        localPrefixes,
                        paramTypes,
                        methodReturnTypes,
                        methodNodes,
                        nodeSeedPrefixes,
                        seenInvocations,
                        endpoints);
                }
            }
            else if (method.ExpressionBody is not null)
            {
                ScanExpressionForEndpoints(
                    method.ExpressionBody.Expression,
                    filePath,
                    tree,
                    constants,
                    localPrefixes,
                    paramTypes,
                    methodReturnTypes,
                    methodNodes,
                    seenInvocations,
                    endpoints);
            }
        }
    }

    private static void ScanStatementForGroupsAndEndpoints(
        StatementSyntax stmt,
        string filePath,
        SyntaxTree tree,
        IReadOnlyDictionary<string, string> constants,
        Dictionary<string, string> groupPrefixes,
        Dictionary<string, string> scopeTypes,
        IReadOnlyDictionary<string, string> methodReturnTypes,
        IReadOnlyDictionary<string, MethodDeclarationSyntax> methodNodes,
        IReadOnlyDictionary<SyntaxNode, Dictionary<string, string>> nodeSeedPrefixes,
        HashSet<TextSpan> seenInvocations,
        List<AspNetEndpointInfo> endpoints)
    {
        foreach (var node in stmt.DescendantNodesAndSelf(n => n is not LocalFunctionStatementSyntax || n == stmt))
        {
            if (node is LocalFunctionStatementSyntax localFn)
            {
                var fnPrefixes = new Dictionary<string, string>(groupPrefixes, StringComparer.Ordinal);
                if (nodeSeedPrefixes.TryGetValue(localFn, out var seededFn))
                {
                    foreach (var kv in seededFn)
                    {
                        fnPrefixes[kv.Key] = kv.Value;
                    }
                }
                var fnTypes = new Dictionary<string, string>(scopeTypes, StringComparer.Ordinal);
                foreach (var kv in ExtractParameterTypeMap(localFn.ParameterList))
                {
                    fnTypes[kv.Key] = kv.Value;
                }

                if (localFn.Body is not null)
                {
                    foreach (var innerStmt in localFn.Body.Statements)
                    {
                        ScanStatementForGroupsAndEndpoints(
                            innerStmt, filePath, tree, constants, fnPrefixes, fnTypes,
                            methodReturnTypes, methodNodes, nodeSeedPrefixes, seenInvocations, endpoints);
                    }
                }
                else if (localFn.ExpressionBody is not null)
                {
                    ScanExpressionForEndpoints(
                        localFn.ExpressionBody.Expression, filePath, tree, constants, fnPrefixes, fnTypes,
                        methodReturnTypes, methodNodes, seenInvocations, endpoints);
                }
                continue;
            }

            if (node is LocalDeclarationStatementSyntax nestedLocal)
            {
                var nestedType = nestedLocal.Declaration.Type.IsVar ? null : nestedLocal.Declaration.Type.ToString().Trim();
                foreach (var variable in nestedLocal.Declaration.Variables)
                {
                    if (variable.Initializer is null)
                    {
                        continue;
                    }

                    var prefix = TryResolveGroupPrefix(variable.Initializer.Value, constants, groupPrefixes);
                    if (prefix is not null)
                    {
                        groupPrefixes[variable.Identifier.ValueText] = prefix;
                    }

                    if (!string.IsNullOrWhiteSpace(nestedType))
                    {
                        scopeTypes[variable.Identifier.ValueText] = UnwrapRawTypeName(nestedType);
                    }
                    else if (variable.Initializer.Value is ObjectCreationExpressionSyntax objCreate)
                    {
                        scopeTypes[variable.Identifier.ValueText] = UnwrapRawTypeName(objCreate.Type.ToString());
                    }
                }
            }
            else if (node is AssignmentExpressionSyntax nestedAssign && nestedAssign.Left is IdentifierNameSyntax targetId)
            {
                var prefix = TryResolveGroupPrefix(nestedAssign.Right, constants, groupPrefixes);
                if (prefix is not null)
                {
                    groupPrefixes[targetId.Identifier.ValueText] = prefix;
                }
            }
            else if (node is InvocationExpressionSyntax inv)
            {
                TryProcessMinimalApiInvocation(
                    inv,
                    filePath,
                    tree,
                    constants,
                    groupPrefixes,
                    scopeTypes,
                    methodReturnTypes,
                    methodNodes,
                    seenInvocations,
                    endpoints);
            }
        }
    }

    private static void ScanExpressionForEndpoints(
        ExpressionSyntax expr,
        string filePath,
        SyntaxTree tree,
        IReadOnlyDictionary<string, string> constants,
        Dictionary<string, string> groupPrefixes,
        Dictionary<string, string> scopeTypes,
        IReadOnlyDictionary<string, string> methodReturnTypes,
        IReadOnlyDictionary<string, MethodDeclarationSyntax> methodNodes,
        HashSet<TextSpan> seenInvocations,
        List<AspNetEndpointInfo> endpoints)
    {
        foreach (var inv in expr.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            TryProcessMinimalApiInvocation(
                inv,
                filePath,
                tree,
                constants,
                groupPrefixes,
                scopeTypes,
                methodReturnTypes,
                methodNodes,
                seenInvocations,
                endpoints);
        }
    }

    private static void TryProcessMinimalApiInvocation(
        InvocationExpressionSyntax inv,
        string filePath,
        SyntaxTree tree,
        IReadOnlyDictionary<string, string> constants,
        Dictionary<string, string> groupPrefixes,
        Dictionary<string, string> scopeTypes,
        IReadOnlyDictionary<string, string> methodReturnTypes,
        IReadOnlyDictionary<string, MethodDeclarationSyntax> methodNodes,
        HashSet<TextSpan> seenInvocations,
        List<AspNetEndpointInfo> endpoints)
    {
        if (seenInvocations.Contains(inv.Span))
        {
            return;
        }

        if (inv.Expression is not MemberAccessExpressionSyntax ma)
        {
            return;
        }

        var methodName = ma.Name.Identifier.ValueText;
        List<string> httpMethods;

        if (MinimalApiMethods.TryGetValue(methodName, out var singleMethod))
        {
            httpMethods = [singleMethod];
        }
        else if (methodName == "MapMethods" && inv.ArgumentList.Arguments.Count >= 3)
        {
            httpMethods = ExtractHttpMethodsArray(inv.ArgumentList.Arguments[1].Expression, constants);
        }
        else
        {
            return;
        }

        seenInvocations.Add(inv.Span);

        var args = inv.ArgumentList.Arguments;
        if (args.Count < 2)
        {
            return;
        }

        var routeArg = FindMinimalApiArg(args, "pattern", 0);
        var handlerArg = methodName == "MapMethods"
            ? (FindMinimalApiArg(args, "handler", 2) ?? FindMinimalApiArg(args, "requestDelegate", 2) ?? args[^1].Expression)
            : (FindMinimalApiArg(args, "handler", 1) ?? FindMinimalApiArg(args, "requestDelegate", 1) ?? args[^1].Expression);

        if (routeArg is null)
        {
            return;
        }

        if (methodName == "MapMethods")
        {
            var methodsArg = FindMinimalApiArg(args, "httpMethods", 1);
            if (methodsArg is not null)
            {
                httpMethods = ExtractHttpMethodsArray(methodsArg, constants);
            }
        }

        var rawRoute = ConstantStringFolder.TryFold(routeArg, constants);
        if (rawRoute is null)
        {
            return;
        }

        var groupPrefix = TryResolveGroupPrefix(ma.Expression, constants, groupPrefixes) ?? string.Empty;
        var fullRoute = NormalizeRoute(CombineRoutes(groupPrefix, rawRoute));
        var lineNumber = tree.GetLineSpan(inv.Span).StartLinePosition.Line + 1;

        foreach (var httpMethod in httpMethods)
        {
            var (handlerMethod, requestBodyType, responseDtoType) = AnalyzeMinimalApiHandler(
                handlerArg,
                inv,
                httpMethod,
                fullRoute,
                scopeTypes,
                methodReturnTypes,
                methodNodes);

            endpoints.Add(new AspNetEndpointInfo(
                HttpMethod: httpMethod,
                RouteTemplate: fullRoute,
                HandlerMethod: handlerMethod,
                RequestBodyType: requestBodyType,
                ResponseDtoType: responseDtoType,
                FilePath: filePath,
                LineNumber: lineNumber));
        }
    }

    private static ExpressionSyntax? FindMinimalApiArg(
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

    private static string? TryResolveGroupPrefix(
        ExpressionSyntax expr,
        IReadOnlyDictionary<string, string> constants,
        IReadOnlyDictionary<string, string> groupPrefixes)
    {
        switch (expr)
        {
            case IdentifierNameSyntax id:
                return groupPrefixes.TryGetValue(id.Identifier.ValueText, out var existing)
                    ? existing
                    : null;

            case InvocationExpressionSyntax inv when inv.Expression is MemberAccessExpressionSyntax ma:
            {
                var name = ma.Name.Identifier.ValueText;
                if (name == "MapGroup" && inv.ArgumentList.Arguments.Count >= 1)
                {
                    var seg = ConstantStringFolder.TryFold(inv.ArgumentList.Arguments[0].Expression, constants);
                    if (seg is null)
                    {
                        return null;
                    }

                    var parentPrefix = TryResolveGroupPrefix(ma.Expression, constants, groupPrefixes) ?? string.Empty;
                    return CombineRoutes(parentPrefix, seg);
                }

                // Fluent builder chaining: .WithTags(...), .RequireAuthorization(), etc.
                return TryResolveGroupPrefix(ma.Expression, constants, groupPrefixes);
            }

            default:
                return null;
        }
    }

    private static (string HandlerMethod, string? RequestBodyType, string? ResponseDtoType) AnalyzeMinimalApiHandler(
        ExpressionSyntax handlerExpr,
        InvocationExpressionSyntax mapInvocation,
        string httpMethod,
        string fullRoute,
        Dictionary<string, string> scopeTypes,
        IReadOnlyDictionary<string, string> methodReturnTypes,
        IReadOnlyDictionary<string, MethodDeclarationSyntax> methodNodes)
    {
        string? requestBodyType = null;
        string? responseDtoType = null;
        string handlerMethod = $"{httpMethod} {fullRoute}";

        if (handlerExpr is LambdaExpressionSyntax lambda)
        {
            var localScopeTypes = new Dictionary<string, string>(scopeTypes, StringComparer.Ordinal);
            ParameterListSyntax? paramList = lambda switch
            {
                ParenthesizedLambdaExpressionSyntax p => p.ParameterList,
                SimpleLambdaExpressionSyntax s => SyntaxFactory.ParameterList(SyntaxFactory.SingletonSeparatedList(s.Parameter)),
                _ => null
            };

            if (paramList is not null)
            {
                foreach (var kv in ExtractParameterTypeMap(paramList))
                {
                    localScopeTypes[kv.Key] = kv.Value;
                }

                requestBodyType = ExtractRequestBodyType(paramList, httpMethod);
            }

            if (lambda is ParenthesizedLambdaExpressionSyntax parenLambda && parenLambda.ReturnType is not null)
            {
                responseDtoType = UnwrapDtoTypeName(parenLambda.ReturnType);
            }

            // Inspect body for delegated method call & inferred return DTO
            var delegatedTarget = FindDelegatedCallInBody(lambda.Body, localScopeTypes, methodReturnTypes);
            if (delegatedTarget is not null)
            {
                handlerMethod = delegatedTarget;
                if (responseDtoType is null && methodReturnTypes.TryGetValue(delegatedTarget, out var inferred))
                {
                    responseDtoType = inferred;
                }
            }
            else
            {
                var enclosingMethod = mapInvocation.FirstAncestorOrSelf<MethodDeclarationSyntax>();
                var enclosingType = mapInvocation.FirstAncestorOrSelf<TypeDeclarationSyntax>();
                if (enclosingMethod is not null)
                {
                    handlerMethod = enclosingType is not null
                        ? $"{enclosingType.Identifier.ValueText}.{enclosingMethod.Identifier.ValueText}"
                        : enclosingMethod.Identifier.ValueText;
                }
            }

            if (responseDtoType is null)
            {
                responseDtoType = InferReturnTypeFromBody(lambda.Body, localScopeTypes, methodReturnTypes);
            }
        }
        else if (handlerExpr is IdentifierNameSyntax or MemberAccessExpressionSyntax)
        {
            handlerMethod = handlerExpr.ToString().Trim();
            if (methodReturnTypes.TryGetValue(handlerMethod, out var rt))
            {
                responseDtoType = rt;
            }
            else if (handlerExpr is MemberAccessExpressionSyntax ma &&
                     methodReturnTypes.TryGetValue(ma.Name.Identifier.ValueText, out var shortRt))
            {
                responseDtoType = shortRt;
            }

            if (methodNodes.TryGetValue(handlerMethod, out var targetMethod) ||
                (handlerExpr is MemberAccessExpressionSyntax ma2 &&
                 methodNodes.TryGetValue(ma2.Name.Identifier.ValueText, out targetMethod)))
            {
                requestBodyType = ExtractRequestBodyType(targetMethod.ParameterList, httpMethod);
            }
        }

        // Check chained .Produces<TDto>(200) on MapGet(...).Produces<...>()
        if (responseDtoType is null)
        {
            responseDtoType = FindChainedProducesDtoType(mapInvocation);
        }

        return (handlerMethod, requestBodyType, responseDtoType);
    }

    private static string? FindDelegatedCallInBody(
        SyntaxNode body,
        IReadOnlyDictionary<string, string> localScopeTypes,
        IReadOnlyDictionary<string, string> methodReturnTypes)
    {
        var candidates = body is ExpressionSyntax
            ? body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            : body.DescendantNodes().OfType<ReturnStatementSyntax>()
                .SelectMany(r => r.DescendantNodes().OfType<InvocationExpressionSyntax>())
                .Concat(body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>());

        foreach (var inv in candidates)
        {
            var (methodName, _, receiverText) = AsyncLoopNPlusOneDetector.InspectInvocation(inv);
            if (string.IsNullOrEmpty(methodName))
            {
                continue;
            }

            // Skip Results.Ok / TypedResults.Ok / logger / validator noise calls
            if (receiverText is "Results" or "TypedResults" ||
                methodName.StartsWith("Log", StringComparison.Ordinal) ||
                methodName is "ToString" or "Validate" or "ValidateAsync")
            {
                continue;
            }

            if (!string.IsNullOrEmpty(receiverText) &&
                localScopeTypes.TryGetValue(receiverText, out var receiverType))
            {
                if (receiverType.Contains("Logger", StringComparison.OrdinalIgnoreCase) ||
                    receiverType.Contains("Validator", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var qualified = $"{receiverType}.{methodName}";
                if (methodReturnTypes.ContainsKey(qualified) || IsRepositoryOrServiceType(receiverType))
                {
                    return qualified;
                }
            }

            if (methodReturnTypes.ContainsKey(methodName))
            {
                return methodName;
            }
        }

        return null;
    }

    private static string? InferReturnTypeFromBody(
        SyntaxNode body,
        IReadOnlyDictionary<string, string> localScopeTypes,
        IReadOnlyDictionary<string, string> methodReturnTypes)
    {
        // Collect local variable types inside block body if any
        var vars = new Dictionary<string, string>(localScopeTypes, StringComparer.Ordinal);
        foreach (var local in body.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
        {
            var explicitType = local.Declaration.Type.IsVar ? null : UnwrapDtoTypeName(local.Declaration.Type);
            foreach (var v in local.Declaration.Variables)
            {
                if (!string.IsNullOrEmpty(explicitType))
                {
                    vars[v.Identifier.ValueText] = explicitType;
                }
                else if (v.Initializer is not null)
                {
                    var initType = InferExpressionType(v.Initializer.Value, vars, methodReturnTypes);
                    if (!string.IsNullOrEmpty(initType))
                    {
                        vars[v.Identifier.ValueText] = initType;
                    }
                }
            }
        }

        if (body is ExpressionSyntax exprBody)
        {
            return InferExpressionType(exprBody, vars, methodReturnTypes);
        }

        foreach (var ret in body.DescendantNodes().OfType<ReturnStatementSyntax>())
        {
            if (ret.Expression is not null)
            {
                var inferred = InferExpressionType(ret.Expression, vars, methodReturnTypes);
                if (!string.IsNullOrEmpty(inferred))
                {
                    return inferred;
                }
            }
        }

        return null;
    }

    private static string? InferExpressionType(
        ExpressionSyntax expr,
        IReadOnlyDictionary<string, string> vars,
        IReadOnlyDictionary<string, string> methodReturnTypes)
    {
        switch (expr)
        {
            case AwaitExpressionSyntax awaitExpr:
                return InferExpressionType(awaitExpr.Expression, vars, methodReturnTypes);

            case ParenthesizedExpressionSyntax paren:
                return InferExpressionType(paren.Expression, vars, methodReturnTypes);

            case IdentifierNameSyntax id:
                return vars.TryGetValue(id.Identifier.ValueText, out var varType) ? varType : null;

            case ObjectCreationExpressionSyntax objCreate:
                return UnwrapDtoTypeName(objCreate.Type);

            case InvocationExpressionSyntax inv:
            {
                var (methodName, _, receiverText) = AsyncLoopNPlusOneDetector.InspectInvocation(inv);
                if (receiverText is "Results" or "TypedResults" && inv.ArgumentList.Arguments.Count > 0)
                {
                    var argIdx = methodName.StartsWith("Created", StringComparison.Ordinal) && inv.ArgumentList.Arguments.Count >= 2
                        ? 1
                        : 0;
                    return InferExpressionType(inv.ArgumentList.Arguments[argIdx].Expression, vars, methodReturnTypes);
                }

                if (!string.IsNullOrEmpty(receiverText) && vars.TryGetValue(receiverText, out var receiverType))
                {
                    var qualified = $"{receiverType}.{methodName}";
                    if (methodReturnTypes.TryGetValue(qualified, out var qRt))
                    {
                        return qRt;
                    }
                }

                if (methodReturnTypes.TryGetValue(methodName, out var rt))
                {
                    return rt;
                }

                return null;
            }

            default:
                return null;
        }
    }

    private static string? FindChainedProducesDtoType(InvocationExpressionSyntax mapInvocation)
    {
        SyntaxNode? current = mapInvocation.Parent;
        while (current is MemberAccessExpressionSyntax ma && ma.Parent is InvocationExpressionSyntax outerInv)
        {
            if (ma.Name is GenericNameSyntax gen &&
                gen.Identifier.ValueText == "Produces" &&
                gen.TypeArgumentList.Arguments.Count >= 1)
            {
                return UnwrapDtoTypeName(gen.TypeArgumentList.Arguments[0]);
            }
            current = outerInv.Parent;
        }

        return null;
    }

    private static List<string> ExtractHttpMethodsArray(
        ExpressionSyntax expr,
        IReadOnlyDictionary<string, string> constants)
    {
        var methods = new List<string>();
        foreach (var child in expr.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
        {
            if (child is LiteralExpressionSyntax || child is IdentifierNameSyntax)
            {
                var val = ConstantStringFolder.TryFold(child, constants);
                if (!string.IsNullOrWhiteSpace(val))
                {
                    methods.Add(val.Trim().ToUpperInvariant());
                }
            }
            else if (child is MemberAccessExpressionSyntax ma)
            {
                var folded = ConstantStringFolder.TryFold(ma, constants);
                if (!string.IsNullOrWhiteSpace(folded))
                {
                    methods.Add(folded.Trim().ToUpperInvariant());
                    continue;
                }

                var resolved = TryResolveHttpMethodMember(ma);
                if (!string.IsNullOrWhiteSpace(resolved))
                {
                    methods.Add(resolved);
                }
            }
        }
        return methods.Count > 0 ? methods.Distinct(StringComparer.OrdinalIgnoreCase).ToList() : ["GET"];
    }

    private static string? TryResolveHttpMethodMember(MemberAccessExpressionSyntax ma)
    {
        var exprToCheck = ma;
        if (exprToCheck.Name.Identifier.ValueText == "Method" &&
            exprToCheck.Expression is MemberAccessExpressionSyntax innerMa)
        {
            exprToCheck = innerMa;
        }

        var owner = exprToCheck.Expression.ToString().Trim();
        if (owner.EndsWith("HttpMethods", StringComparison.Ordinal) ||
            owner.EndsWith("HttpMethod", StringComparison.Ordinal))
        {
            var verb = exprToCheck.Name.Identifier.ValueText.ToUpperInvariant();
            if (verb is "GET" or "POST" or "PUT" or "DELETE" or "PATCH" or "HEAD" or "OPTIONS" or "TRACE" or "CONNECT")
            {
                return verb;
            }
        }

        return null;
    }

    #endregion

    #region MVC Controller Extraction

    private static void ExtractMvcControllerEndpoints(
        string filePath,
        SyntaxTree tree,
        SyntaxNode root,
        IReadOnlyDictionary<string, string> constants,
        List<AspNetEndpointInfo> endpoints)
    {
        foreach (var classDecl in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            if (classDecl.Modifiers.Any(SyntaxKind.AbstractKeyword))
            {
                continue;
            }

            if (!IsMvcController(classDecl))
            {
                continue;
            }

            var className = classDecl.Identifier.ValueText;
            var controllerToken = className.EndsWith("Controller", StringComparison.Ordinal)
                ? className[..^"Controller".Length]
                : className;

            var areaToken = ExtractAreaAttributeValue(classDecl.AttributeLists, constants);
            var classRoute = ExtractRouteAttributeTemplate(classDecl.AttributeLists, constants) ?? string.Empty;

            foreach (var method in classDecl.Members.OfType<MethodDeclarationSyntax>())
            {
                if (!method.Modifiers.Any(SyntaxKind.PublicKeyword) || HasNonActionAttribute(method.AttributeLists))
                {
                    continue;
                }

                var methodName = method.Identifier.ValueText;
                var actionToken = ExtractActionNameAttributeValue(method.AttributeLists, constants) ?? methodName;
                var actionRoutes = ExtractMethodHttpRoutes(method.AttributeLists, constants);
                if (actionRoutes.Count == 0)
                {
                    continue;
                }

                var responseDtoType = UnwrapDtoTypeName(method.ReturnType)
                    ?? ExtractProducesResponseType(method.AttributeLists);
                var lineNumber = tree.GetLineSpan(method.Span).StartLinePosition.Line + 1;
                var handlerMethod = $"{className}.{methodName}";

                foreach (var (httpMethod, actionTemplate) in actionRoutes)
                {
                    string combined;
                    if (actionTemplate.StartsWith("~/", StringComparison.Ordinal))
                    {
                        combined = actionTemplate[1..];
                    }
                    else if (actionTemplate.StartsWith('/'))
                    {
                        combined = actionTemplate;
                    }
                    else
                    {
                        combined = CombineRoutes(classRoute, actionTemplate);
                    }

                    var resolvedRoute = ReplaceRouteTokens(combined, controllerToken, actionToken, areaToken);
                    var fullRoute = NormalizeRoute(resolvedRoute);
                    var requestBodyType = ExtractRequestBodyType(method.ParameterList, httpMethod);

                    endpoints.Add(new AspNetEndpointInfo(
                        HttpMethod: httpMethod,
                        RouteTemplate: fullRoute,
                        HandlerMethod: handlerMethod,
                        RequestBodyType: requestBodyType,
                        ResponseDtoType: responseDtoType,
                        FilePath: filePath,
                        LineNumber: lineNumber));
                }
            }
        }
    }

    private static bool IsMvcController(ClassDeclarationSyntax classDecl)
    {
        if (classDecl.Identifier.ValueText.EndsWith("Controller", StringComparison.Ordinal))
        {
            return true;
        }

        if (classDecl.BaseList is not null)
        {
            foreach (var baseType in classDecl.BaseList.Types)
            {
                var name = baseType.Type.ToString();
                if (name is "ControllerBase" or "Controller" or "Microsoft.AspNetCore.Mvc.ControllerBase" or "Microsoft.AspNetCore.Mvc.Controller")
                {
                    return true;
                }
            }
        }

        foreach (var attr in classDecl.AttributeLists.SelectMany(al => al.Attributes))
        {
            var attrName = GetAttributeShortName(attr);
            if (attrName is "ApiController" or "ApiControllerAttribute" or "Route" or "RouteAttribute")
            {
                return true;
            }
        }

        return false;
    }

    private static string? ExtractRouteAttributeTemplate(
        SyntaxList<AttributeListSyntax> attributeLists,
        IReadOnlyDictionary<string, string> constants)
    {
        foreach (var attr in attributeLists.SelectMany(al => al.Attributes))
        {
            var name = GetAttributeShortName(attr);
            if (name is not ("Route" or "RouteAttribute"))
            {
                continue;
            }

            if (attr.ArgumentList is not null && attr.ArgumentList.Arguments.Count > 0)
            {
                return ConstantStringFolder.TryFold(attr.ArgumentList.Arguments[0].Expression, constants);
            }
        }

        return null;
    }

    private static List<(string HttpMethod, string Template)> ExtractMethodHttpRoutes(
        SyntaxList<AttributeListSyntax> attributeLists,
        IReadOnlyDictionary<string, string> constants)
    {
        var routes = new List<(string HttpMethod, string Template)>();
        string? standaloneRoute = null;

        foreach (var attr in attributeLists.SelectMany(al => al.Attributes))
        {
            var name = GetAttributeShortName(attr);
            if (MvcHttpAttributes.TryGetValue(name, out var httpMethod))
            {
                var template = string.Empty;
                if (attr.ArgumentList is not null)
                {
                    var templateArg = attr.ArgumentList.Arguments
                        .FirstOrDefault(a => a.NameEquals is null || a.NameEquals.Name.Identifier.ValueText == "Template");
                    if (templateArg is not null)
                    {
                        template = ConstantStringFolder.TryFold(templateArg.Expression, constants) ?? string.Empty;
                    }
                }
                routes.Add((httpMethod, template));
            }
            else if (name is "AcceptVerbs" or "AcceptVerbsAttribute" && attr.ArgumentList is not null)
            {
                var template = string.Empty;
                var methods = new List<string>();
                foreach (var arg in attr.ArgumentList.Arguments)
                {
                    if (arg.NameEquals?.Name.Identifier.ValueText == "Route")
                    {
                        template = ConstantStringFolder.TryFold(arg.Expression, constants) ?? string.Empty;
                    }
                    else
                    {
                        var v = ConstantStringFolder.TryFold(arg.Expression, constants);
                        if (!string.IsNullOrWhiteSpace(v))
                        {
                            methods.Add(v.ToUpperInvariant());
                        }
                    }
                }

                foreach (var m in methods)
                {
                    routes.Add((m, template));
                }
            }
            else if (name is "Route" or "RouteAttribute" && attr.ArgumentList is not null && attr.ArgumentList.Arguments.Count > 0)
            {
                standaloneRoute = ConstantStringFolder.TryFold(attr.ArgumentList.Arguments[0].Expression, constants);
            }
        }

        if (routes.Count == 0 && standaloneRoute is not null)
        {
            routes.Add(("GET", standaloneRoute));
        }
        else if (routes.Count > 0 && standaloneRoute is not null)
        {
            for (var i = 0; i < routes.Count; i++)
            {
                if (string.IsNullOrEmpty(routes[i].Template))
                {
                    routes[i] = (routes[i].HttpMethod, standaloneRoute);
                }
            }
        }

        return routes;
    }

    private static string? ExtractProducesResponseType(SyntaxList<AttributeListSyntax> attributeLists)
    {
        string? fallback2xx = null;

        foreach (var attr in attributeLists.SelectMany(al => al.Attributes))
        {
            var shortName = GetAttributeShortName(attr);
            if (shortName is not ("ProducesResponseType" or "ProducesResponseTypeAttribute"))
            {
                continue;
            }

            TypeSyntax? dtoTypeSyntax = null;
            int? statusCode = null;

            if (attr.Name is GenericNameSyntax gen && gen.TypeArgumentList.Arguments.Count >= 1)
            {
                dtoTypeSyntax = gen.TypeArgumentList.Arguments[0];
            }

            if (attr.ArgumentList is not null)
            {
                foreach (var arg in attr.ArgumentList.Arguments)
                {
                    if (arg.Expression is TypeOfExpressionSyntax typeOfExpr)
                    {
                        dtoTypeSyntax ??= typeOfExpr.Type;
                    }
                    else if (arg.NameEquals?.Name.Identifier.ValueText == "Type" &&
                             arg.Expression is TypeOfExpressionSyntax namedTypeOf)
                    {
                        dtoTypeSyntax = namedTypeOf.Type;
                    }
                    else
                    {
                        statusCode ??= TryExtractStatusCode(arg.Expression);
                    }
                }
            }

            if (dtoTypeSyntax is null)
            {
                continue;
            }

            if (statusCode is >= 300)
            {
                continue;
            }

            var unwrapped = UnwrapDtoTypeName(dtoTypeSyntax);
            if (unwrapped is null)
            {
                continue;
            }

            if (statusCode == 200)
            {
                return unwrapped;
            }

            fallback2xx ??= unwrapped;
        }

        return fallback2xx;
    }

    private static int? TryExtractStatusCode(ExpressionSyntax expr)
    {
        if (expr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.NumericLiteralExpression) &&
            lit.Token.Value is int code)
        {
            return code;
        }

        if (expr is MemberAccessExpressionSyntax ma)
        {
            var name = ma.Name.Identifier.ValueText;
            if (name.StartsWith("Status", StringComparison.Ordinal) && name.Length >= 9 &&
                int.TryParse(name.AsSpan(6, 3), out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static bool HasNonActionAttribute(SyntaxList<AttributeListSyntax> attributeLists)
    {
        foreach (var attr in attributeLists.SelectMany(al => al.Attributes))
        {
            if (GetAttributeShortName(attr) is "NonAction" or "NonActionAttribute")
            {
                return true;
            }
        }
        return false;
    }

    private static string? ExtractActionNameAttributeValue(
        SyntaxList<AttributeListSyntax> attributeLists,
        IReadOnlyDictionary<string, string> constants)
    {
        foreach (var attr in attributeLists.SelectMany(al => al.Attributes))
        {
            if (GetAttributeShortName(attr) is "ActionName" or "ActionNameAttribute" &&
                attr.ArgumentList is { Arguments.Count: > 0 })
            {
                return ConstantStringFolder.TryFold(attr.ArgumentList.Arguments[0].Expression, constants);
            }
        }
        return null;
    }

    private static string? ExtractAreaAttributeValue(
        SyntaxList<AttributeListSyntax> attributeLists,
        IReadOnlyDictionary<string, string> constants)
    {
        foreach (var attr in attributeLists.SelectMany(al => al.Attributes))
        {
            if (GetAttributeShortName(attr) is "Area" or "AreaAttribute" &&
                attr.ArgumentList is { Arguments.Count: > 0 })
            {
                return ConstantStringFolder.TryFold(attr.ArgumentList.Arguments[0].Expression, constants);
            }
        }
        return null;
    }

    private static string GetAttributeShortName(AttributeSyntax attr) => attr.Name switch
    {
        IdentifierNameSyntax id => id.Identifier.ValueText,
        GenericNameSyntax gen => gen.Identifier.ValueText,
        QualifiedNameSyntax q => q.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax aq => aq.Name.Identifier.ValueText,
        _ => attr.Name.ToString()
    };

    private static string ReplaceRouteTokens(string template, string controllerName, string? actionName, string? areaName = null)
    {
        if (string.IsNullOrEmpty(template))
        {
            return string.Empty;
        }

        var result = template.Replace("[controller]", controllerName.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(actionName))
        {
            result = result.Replace("[action]", actionName.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase);
        }
        if (!string.IsNullOrEmpty(areaName))
        {
            result = result.Replace("[area]", areaName.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }

    #endregion

    #region Shared Type & Route Helpers

    private static Dictionary<string, string> BuildMethodReturnTypeMap(
        IReadOnlyList<(string FilePath, SyntaxTree Tree)> trees,
        IReadOnlyDictionary<string, string>? externalReturnTypes)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var ambiguousShortNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (_, tree) in trees)
        {
            var root = tree.GetRoot();
            foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var dto = UnwrapDtoTypeName(method.ReturnType);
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

                if (!ambiguousShortNames.Contains(methodName))
                {
                    if (map.TryGetValue(methodName, out var existing) && existing != dto)
                    {
                        map.Remove(methodName);
                        ambiguousShortNames.Add(methodName);
                    }
                    else
                    {
                        map[methodName] = dto;
                    }
                }
            }

            foreach (var localFn in root.DescendantNodes().OfType<LocalFunctionStatementSyntax>())
            {
                var dto = UnwrapDtoTypeName(localFn.ReturnType);
                if (dto is not null)
                {
                    map.TryAdd(localFn.Identifier.ValueText, dto);
                }
            }
        }

        if (externalReturnTypes is not null)
        {
            foreach (var kv in externalReturnTypes)
            {
                map[kv.Key] = kv.Value;
            }
        }

        return map;
    }

    private static Dictionary<string, MethodDeclarationSyntax> IndexMethodDeclarations(
        IReadOnlyList<(string FilePath, SyntaxTree Tree)> trees)
    {
        var map = new Dictionary<string, MethodDeclarationSyntax>(StringComparer.Ordinal);
        foreach (var (_, tree) in trees)
        {
            foreach (var method in tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var name = method.Identifier.ValueText;
                var owner = method.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Identifier.ValueText;
                if (!string.IsNullOrEmpty(owner))
                {
                    map.TryAdd($"{owner}.{name}", method);
                }
                map.TryAdd(name, method);
            }
        }
        return map;
    }

    private static Dictionary<string, string> ExtractParameterTypeMap(ParameterListSyntax? paramList)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (paramList is null)
        {
            return map;
        }

        foreach (var param in paramList.Parameters)
        {
            if (param.Type is not null)
            {
                map[param.Identifier.ValueText] = UnwrapRawTypeName(param.Type.ToString());
            }
        }

        return map;
    }

    private static string? ExtractRequestBodyType(ParameterListSyntax? paramList, string httpMethod)
    {
        if (paramList is null)
        {
            return null;
        }

        string? fallbackCandidate = null;
        var acceptsBodyByMethod = httpMethod is "POST" or "PUT" or "PATCH";

        foreach (var param in paramList.Parameters)
        {
            if (param.Type is null)
            {
                continue;
            }

            var attrNames = param.AttributeLists
                .SelectMany(al => al.Attributes)
                .Select(GetAttributeShortName)
                .ToList();

            if (attrNames.Any(a => a is "FromBody" or "FromBodyAttribute"))
            {
                return UnwrapDtoTypeName(param.Type);
            }

            if (!acceptsBodyByMethod)
            {
                continue;
            }

            if (attrNames.Any(a => a is "FromRoute" or "FromRouteAttribute" or
                                        "FromQuery" or "FromQueryAttribute" or
                                        "FromHeader" or "FromHeaderAttribute" or
                                        "FromServices" or "FromServicesAttribute" or
                                        "AsParameters" or "AsParametersAttribute"))
            {
                continue;
            }

            var unwrapped = UnwrapDtoTypeName(param.Type);
            if (unwrapped is null || IsScalarOrServiceType(unwrapped))
            {
                continue;
            }

            fallbackCandidate ??= unwrapped;
        }

        return fallbackCandidate;
    }

    private static bool IsScalarOrServiceType(string typeName)
    {
        if (PrimitiveOrFrameworkTypes.Contains(typeName))
        {
            return true;
        }

        // Interfaces like IDbConnection, ILogger, IMediator are DI services, not JSON body DTOs.
        if (typeName.Length >= 2 && typeName[0] == 'I' && char.IsUpper(typeName[1]))
        {
            return true;
        }

        return IsRepositoryOrServiceType(typeName);
    }

    private static bool IsRepositoryOrServiceType(string typeName)
    {
        foreach (var suffix in ServiceSuffixes)
        {
            if (typeName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static string? UnwrapDtoTypeName(TypeSyntax? typeSyntax)
    {
        if (typeSyntax is null)
        {
            return null;
        }

        while (true)
        {
            switch (typeSyntax)
            {
                case NullableTypeSyntax nullable:
                    typeSyntax = nullable.ElementType;
                    continue;

                case ArrayTypeSyntax array:
                    typeSyntax = array.ElementType;
                    continue;

                case QualifiedNameSyntax qualified:
                    typeSyntax = qualified.Right;
                    continue;

                case AliasQualifiedNameSyntax aliasQualified:
                    typeSyntax = aliasQualified.Name;
                    continue;

                case GenericNameSyntax gen:
                {
                    var name = gen.Identifier.ValueText;
                    if (name is "Task" or "ValueTask" or "ActionResult" or "Nullable" or
                        "Ok" or "Created" or "CreatedAtAction" or "CreatedAtRoute" or
                        "Accepted" or "JsonHttpResult" or
                        "List" or "IList" or "IReadOnlyList" or "IEnumerable" or "ICollection" or "IReadOnlyCollection" or "IAsyncEnumerable")
                    {
                        if (gen.TypeArgumentList.Arguments.Count >= 1)
                        {
                            typeSyntax = gen.TypeArgumentList.Arguments[0];
                            continue;
                        }
                        return null;
                    }

                    if (name == "Results")
                    {
                        foreach (var arg in gen.TypeArgumentList.Arguments)
                        {
                            var unwrapped = UnwrapDtoTypeName(arg);
                            if (unwrapped is not null &&
                                !unwrapped.EndsWith("HttpResult", StringComparison.Ordinal) &&
                                unwrapped is not ("NotFound" or "BadRequest" or "UnauthorizedHttpResult" or "NoContent" or "ProblemHttpResult"))
                            {
                                return unwrapped;
                            }
                        }
                        return null;
                    }

                    // Custom generic wrapper e.g. ApiResponse<OrderDto>
                    return gen.ToString().Trim();
                }

                default:
                {
                    var text = UnwrapRawTypeName(typeSyntax.ToString());
                    return VoidOrUntypedReturnTypes.Contains(text) || PrimitiveOrFrameworkTypes.Contains(text)
                        ? null
                        : text;
                }
            }
        }
    }

    private static string UnwrapRawTypeName(string raw)
    {
        var trimmed = raw.Trim().TrimEnd('?');
        var ltIdx = trimmed.IndexOf('<');
        if (ltIdx > 0)
        {
            trimmed = trimmed[..ltIdx];
        }
        var dotIdx = trimmed.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx < trimmed.Length - 1)
        {
            return trimmed[(dotIdx + 1)..];
        }
        return trimmed;
    }

    private static string CombineRoutes(string prefix, string route)
    {
        var p = (prefix ?? string.Empty).Trim().Trim('/');
        var r = (route ?? string.Empty).Trim().Trim('/');

        if (string.IsNullOrEmpty(p) && string.IsNullOrEmpty(r))
        {
            return "/";
        }
        if (string.IsNullOrEmpty(p))
        {
            return "/" + r;
        }
        if (string.IsNullOrEmpty(r))
        {
            return "/" + p;
        }

        return "/" + p + "/" + r;
    }

    private static string NormalizeRoute(string route)
    {
        if (string.IsNullOrWhiteSpace(route))
        {
            return "/";
        }

        var parts = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var seg = parts[i];
            if (seg.StartsWith('{') && seg.EndsWith('}'))
            {
                var colonIdx = seg.IndexOf(':');
                if (colonIdx > 1)
                {
                    var isOptional = seg.EndsWith("?}") && !seg[..colonIdx].EndsWith('?');
                    parts[i] = seg[..colonIdx] + (isOptional ? "?}" : "}");
                }
            }
        }

        return parts.Length == 0 ? "/" : "/" + string.Join('/', parts);
    }

    #endregion
}
