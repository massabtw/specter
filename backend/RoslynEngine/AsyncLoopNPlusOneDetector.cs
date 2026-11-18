using System.Collections.Frozen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Specter.Daemon.Contracts;

namespace Specter.Daemon.RoslynEngine;

/// <summary>
/// Detects database, Dapper, EF Core, and HTTP I/O calls executed inside <c>foreach</c>, <c>for</c>,
/// <c>while</c>, or <c>do</c> loops (N+1 query anti-pattern: <c>SPC006_N_PLUS_ONE_QUERY_LOOP</c>).
/// </summary>
public static class AsyncLoopNPlusOneDetector
{
    private static readonly FrozenSet<string> AsyncDbMethods = new[]
    {
        "QueryAsync", "QueryFirstAsync", "QueryFirstOrDefaultAsync",
        "QuerySingleAsync", "QuerySingleOrDefaultAsync", "QueryMultipleAsync",
        "QueryUnbufferedAsync",
        "ExecuteAsync", "ExecuteScalarAsync", "ExecuteReaderAsync", "ExecuteNonQueryAsync",
        "OpenAsync", "SaveChangesAsync", "FindAsync",
        "ToListAsync", "FirstOrDefaultAsync", "FirstAsync",
        "SingleOrDefaultAsync", "SingleAsync", "AnyAsync", "AllAsync",
        "CountAsync", "LongCountAsync",
        "ExecuteSqlRawAsync", "ExecuteSqlInterpolatedAsync", "ExecuteSqlAsync"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> SyncDapperMethods = new[]
    {
        "Query", "QueryFirst", "QueryFirstOrDefault",
        "QuerySingle", "QuerySingleOrDefault", "QueryMultiple",
        "Execute", "ExecuteScalar", "ExecuteReader"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> AsyncHttpMethods = new[]
    {
        "GetAsync", "PostAsync", "PutAsync", "DeleteAsync", "PatchAsync", "SendAsync",
        "GetStringAsync", "GetByteArrayAsync", "GetStreamAsync",
        "GetFromJsonAsync", "PostAsJsonAsync", "PutAsJsonAsync", "PatchAsJsonAsync", "DeleteFromJsonAsync"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> UnambiguousHttpMethods = new[]
    {
        "GetStringAsync", "GetByteArrayAsync", "GetStreamAsync",
        "GetFromJsonAsync", "PostAsJsonAsync", "PutAsJsonAsync", "PatchAsJsonAsync", "DeleteFromJsonAsync"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> AmbiguousHttpMethods = new[]
    {
        "GetAsync", "PostAsync", "PutAsync", "DeleteAsync", "PatchAsync", "SendAsync"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> IterativeCallbackMethods = new[]
    {
        "Select", "SelectMany", "ForEach", "ForEachAsync", "For", "ForAll"
    }.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsInsideLoop(SyntaxNode? node)
    {
        if (node is null)
        {
            return false;
        }

        var current = node;
        while (current.Parent is not null)
        {
            var parent = current.Parent;

            switch (parent)
            {
                case ForEachStatementSyntax fe:
                    if (fe.Statement == current || fe.Statement.Span.Contains(node.Span))
                    {
                        return true;
                    }
                    break;

                case ForEachVariableStatementSyntax fev:
                    if (fev.Statement == current || fev.Statement.Span.Contains(node.Span))
                    {
                        return true;
                    }
                    break;

                case ForStatementSyntax fs:
                    if (fs.Statement == current || fs.Statement.Span.Contains(node.Span) ||
                        (fs.Condition is not null && fs.Condition.Span.Contains(node.Span)) ||
                        fs.Incrementors.Any(inc => inc.Span.Contains(node.Span)))
                    {
                        return true;
                    }
                    break;

                case WhileStatementSyntax:
                case DoStatementSyntax:
                    return true;

                case AnonymousFunctionExpressionSyntax anon when
                    anon.Body == current || anon.Body.Span.Contains(node.Span):
                    if (anon.Parent is ArgumentSyntax arg &&
                        arg.Parent is ArgumentListSyntax argList &&
                        argList.Parent is InvocationExpressionSyntax outerInv)
                    {
                        var (outerName, _, _) = InspectInvocation(outerInv);
                        if (IterativeCallbackMethods.Contains(outerName))
                        {
                            return true;
                        }
                    }
                    break;

                case LocalFunctionStatementSyntax:
                case MemberDeclarationSyntax:
                    return false;
            }

            current = parent;
        }

        return false;
    }

    public static List<DiagnosticIssue> Detect(string filePath, SyntaxTree tree)
    {
        var issues = new List<DiagnosticIssue>();
        var root = tree.GetRoot();
        var seenLines = new HashSet<(int Line, string Method)>();
        var fileConstants = ConstantStringFolder.ExtractConstants(root, seed: null, includeMethodLocals: false);

        var methodBodies = new Dictionary<string, SyntaxNode>(StringComparer.Ordinal);
        foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            SyntaxNode? body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
            if (body is not null)
            {
                var ownerType = method.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Identifier.ValueText;
                if (!string.IsNullOrEmpty(ownerType))
                {
                    methodBodies.TryAdd($"{ownerType}.{method.Identifier.ValueText}", body);
                }
                methodBodies.TryAdd(method.Identifier.ValueText, body);
            }
        }

        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (!IsInsideLoop(invocation))
            {
                continue;
            }

            var (methodName, hasTypeArgs, receiverText) = InspectInvocation(invocation);
            if (string.IsNullOrEmpty(methodName))
            {
                continue;
            }

            var ioKind = ClassifyIoCall(invocation, methodName, hasTypeArgs, receiverText, fileConstants);
            var helperCallee = false;

            if (ioKind == IoCallKind.None &&
                (string.IsNullOrEmpty(receiverText) || receiverText == "this"))
            {
                var ownerType = invocation.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Identifier.ValueText;
                var helperBody = string.IsNullOrEmpty(receiverText)
                    ? FindEnclosingLocalFunctionBody(invocation, methodName)
                    : null;

                if (helperBody is null &&
                    (string.IsNullOrEmpty(ownerType) ||
                     !methodBodies.TryGetValue($"{ownerType}.{methodName}", out helperBody)))
                {
                    methodBodies.TryGetValue(methodName, out helperBody);
                }

                if (helperBody is not null)
                {
                    ioKind = FindIoKindInHelper(helperBody, fileConstants);
                    helperCallee = ioKind != IoCallKind.None;
                }
            }

            if (ioKind == IoCallKind.None)
            {
                continue;
            }

            var lineSpan = tree.GetLineSpan(invocation.Span);
            var lineNumber = lineSpan.StartLinePosition.Line + 1;
            if (!seenLines.Add((lineNumber, methodName)))
            {
                continue;
            }

            var enclosingMethod = GetEnclosingMethodName(invocation);
            var snippet = invocation.ToString().Trim();
            if (snippet.Length > 200)
            {
                snippet = snippet[..197] + "...";
            }

            var isHttpAsync = ioKind == IoCallKind.Http;
            var kindLabel = isHttpAsync ? "HTTP" : "database/Dapper";
            var layer = isHttpAsync ? StackLayer.CSharp : StackLayer.Dapper;
            var title = helperCallee
                ? $"Potential N+1 {kindLabel} call via helper '{methodName}' inside loop"
                : $"Potential N+1 {kindLabel} call '{methodName}' inside loop";

            issues.Add(new DiagnosticIssue(
                RuleId: "SPC006_N_PLUS_ONE_QUERY_LOOP",
                Title: title,
                Severity: IssueSeverity.Warning,
                Layer: layer,
                FilePath: filePath,
                LineNumber: lineNumber,
                CodeSnippet: snippet,
                RootCause: $"Invocation of '{methodName}' inside a loop in '{enclosingMethod}' executes one I/O round-trip per iteration, causing N+1 latency amplification.",
                SuggestedFix: isHttpAsync
                    ? "Batch requests into a bulk endpoint or bound concurrency with Task.WhenAll outside sequential iteration."
                    : "Replace per-iteration queries with a single batched SQL query (e.g., WHERE id = ANY(@Ids) or IN @Ids) outside the loop.",
                RelatedSymbol: enclosingMethod));
        }

        return issues;
    }

    private enum IoCallKind
    {
        None = 0,
        Database = 1,
        Http = 2
    }

    private static SyntaxNode? FindEnclosingLocalFunctionBody(InvocationExpressionSyntax invocation, string methodName)
    {
        foreach (var ancestor in invocation.Ancestors())
        {
            switch (ancestor)
            {
                case BlockSyntax block:
                    foreach (var localFn in block.Statements.OfType<LocalFunctionStatementSyntax>())
                    {
                        if (localFn.Identifier.ValueText == methodName)
                        {
                            return (SyntaxNode?)localFn.Body ?? localFn.ExpressionBody;
                        }
                    }
                    break;

                case LocalFunctionStatementSyntax selfFn when selfFn.Identifier.ValueText == methodName:
                    return (SyntaxNode?)selfFn.Body ?? selfFn.ExpressionBody;

                case BaseMethodDeclarationSyntax:
                case AccessorDeclarationSyntax:
                    return null;

                case CompilationUnitSyntax unit:
                    foreach (var globalStmt in unit.Members.OfType<GlobalStatementSyntax>())
                    {
                        if (globalStmt.Statement is LocalFunctionStatementSyntax topFn &&
                            topFn.Identifier.ValueText == methodName)
                        {
                            return (SyntaxNode?)topFn.Body ?? topFn.ExpressionBody;
                        }
                    }
                    return null;
            }
        }

        return null;
    }

    private static IoCallKind FindIoKindInHelper(SyntaxNode helperBody, IReadOnlyDictionary<string, string> fileConstants)
    {
        foreach (var innerInv in helperBody.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var (mName, hasTypeArgs, recv) = InspectInvocation(innerInv);
            if (string.IsNullOrEmpty(mName))
            {
                continue;
            }

            var kind = ClassifyIoCall(innerInv, mName, hasTypeArgs, recv, fileConstants);
            if (kind != IoCallKind.None)
            {
                return kind;
            }
        }

        return IoCallKind.None;
    }

    private static IoCallKind ClassifyIoCall(
        InvocationExpressionSyntax invocation,
        string methodName,
        bool hasTypeArgs,
        string receiverText,
        IReadOnlyDictionary<string, string> fileConstants)
    {
        if (AsyncDbMethods.Contains(methodName))
        {
            if (methodName is "OpenAsync" or "FindAsync" && LooksNonDbNonHttpReceiver(receiverText))
            {
                return IoCallKind.None;
            }

            if (methodName == "OpenAsync" &&
                (receiverText.Contains("file", StringComparison.OrdinalIgnoreCase) ||
                 receiverText.Contains("stream", StringComparison.OrdinalIgnoreCase) ||
                 receiverText.Contains("archive", StringComparison.OrdinalIgnoreCase) ||
                 receiverText.Contains("socket", StringComparison.OrdinalIgnoreCase)))
            {
                return IoCallKind.None;
            }

            return IoCallKind.Database;
        }

        if (AsyncHttpMethods.Contains(methodName) && LooksLikeHttpCall(invocation, methodName, receiverText, fileConstants))
        {
            return IoCallKind.Http;
        }

        if (SyncDapperMethods.Contains(methodName) && LooksLikeDbCall(invocation, hasTypeArgs, receiverText, fileConstants))
        {
            return IoCallKind.Database;
        }

        return IoCallKind.None;
    }

    private static bool LooksNonDbNonHttpReceiver(string receiverText) =>
        receiverText.Contains("cache", StringComparison.OrdinalIgnoreCase) ||
        receiverText.Contains("redis", StringComparison.OrdinalIgnoreCase) ||
        receiverText.Contains("hub", StringComparison.OrdinalIgnoreCase) ||
        receiverText.Contains("clients", StringComparison.OrdinalIgnoreCase) ||
        receiverText.Contains("signalr", StringComparison.OrdinalIgnoreCase) ||
        receiverText.Contains("channel", StringComparison.OrdinalIgnoreCase) ||
        receiverText.Contains("queue", StringComparison.OrdinalIgnoreCase) ||
        receiverText.Contains("bus", StringComparison.OrdinalIgnoreCase) ||
        receiverText.Contains("mediator", StringComparison.OrdinalIgnoreCase) ||
        receiverText.Contains("smtp", StringComparison.OrdinalIgnoreCase) ||
        receiverText.Contains("mail", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeHttpCall(
        InvocationExpressionSyntax invocation,
        string methodName,
        string receiverText,
        IReadOnlyDictionary<string, string> constants)
    {
        if (UnambiguousHttpMethods.Contains(methodName))
        {
            return true;
        }

        if (!AmbiguousHttpMethods.Contains(methodName))
        {
            return false;
        }

        if (LooksNonDbNonHttpReceiver(receiverText) ||
            receiverText.Contains("blob", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("storage", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("file", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("stream", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (receiverText.Contains("http", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("client", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("api", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("rest", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("web", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var declaredType = ResolveReceiverTypeName(invocation, receiverText);
        if (!string.IsNullOrEmpty(declaredType) &&
            (declaredType.Contains("HttpClient", StringComparison.OrdinalIgnoreCase) ||
             declaredType.Contains("RestClient", StringComparison.OrdinalIgnoreCase) ||
             declaredType.Contains("Flurl", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (invocation.ArgumentList.Arguments.Count > 0)
        {
            var firstArg = invocation.ArgumentList.Arguments[0].Expression;
            var folded = ConstantStringFolder.TryFold(firstArg, constants);
            var raw = folded ?? firstArg.ToString();
            if (raw.Contains("http://", StringComparison.OrdinalIgnoreCase) ||
                raw.Contains("https://", StringComparison.OrdinalIgnoreCase) ||
                (folded is not null && folded.StartsWith('/')) ||
                raw.TrimStart().StartsWith("\"/", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ResolveReceiverTypeName(SyntaxNode node, string receiverText)
    {
        if (string.IsNullOrWhiteSpace(receiverText))
        {
            return null;
        }

        var key = receiverText.StartsWith("this.", StringComparison.Ordinal)
            ? receiverText["this.".Length..]
            : receiverText;

        var method = node.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>();
        if (method is not null)
        {
            foreach (var p in method.ParameterList.Parameters)
            {
                if (p.Identifier.ValueText == key)
                {
                    return p.Type?.ToString();
                }
            }

            foreach (var local in method.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
            {
                if (!local.Declaration.Type.IsVar &&
                    local.Declaration.Variables.Any(v => v.Identifier.ValueText == key))
                {
                    return local.Declaration.Type.ToString();
                }
            }
        }

        var typeDecl = node.FirstAncestorOrSelf<TypeDeclarationSyntax>();
        if (typeDecl is not null)
        {
            foreach (var field in typeDecl.Members.OfType<FieldDeclarationSyntax>())
            {
                if (field.Declaration.Variables.Any(v => v.Identifier.ValueText == key))
                {
                    return field.Declaration.Type.ToString();
                }
            }

            foreach (var prop in typeDecl.Members.OfType<PropertyDeclarationSyntax>())
            {
                if (prop.Identifier.ValueText == key)
                {
                    return prop.Type.ToString();
                }
            }
        }

        return null;
    }

    internal static (string MethodName, bool HasTypeArgs, string ReceiverText) InspectInvocation(
        InvocationExpressionSyntax invocation)
    {
        switch (invocation.Expression)
        {
            case MemberAccessExpressionSyntax ma:
                return (
                    ExtractSimpleName(ma.Name),
                    ma.Name is GenericNameSyntax,
                    ma.Expression.ToString());

            case MemberBindingExpressionSyntax mb:
            {
                var condReceiver = string.Empty;
                for (var cur = invocation.Parent; cur is not null; cur = cur.Parent)
                {
                    if (cur is ConditionalAccessExpressionSyntax ca)
                    {
                        condReceiver = ca.Expression.ToString();
                        break;
                    }
                    if (cur is StatementSyntax or LambdaExpressionSyntax)
                    {
                        break;
                    }
                }
                return (
                    ExtractSimpleName(mb.Name),
                    mb.Name is GenericNameSyntax,
                    condReceiver);
            }

            case IdentifierNameSyntax id:
                return (id.Identifier.ValueText, false, string.Empty);

            case GenericNameSyntax gen:
                return (gen.Identifier.ValueText, true, string.Empty);

            default:
                return (string.Empty, false, string.Empty);
        }
    }

    private static string ExtractSimpleName(SimpleNameSyntax name) => name switch
    {
        GenericNameSyntax gen => gen.Identifier.ValueText,
        IdentifierNameSyntax id => id.Identifier.ValueText,
        _ => name.Identifier.ValueText
    };

    private static bool LooksLikeDbCall(
        InvocationExpressionSyntax invocation,
        bool hasTypeArgs,
        string receiverText,
        IReadOnlyDictionary<string, string>? constants = null)
    {
        if (hasTypeArgs)
        {
            return true;
        }

        if (receiverText.Contains("conn", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("db", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("sql", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("session", StringComparison.OrdinalIgnoreCase) ||
            receiverText.Contains("tx", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Check if first argument looks like a SQL literal or folded constant
        if (invocation.ArgumentList.Arguments.Count > 0)
        {
            var folded = ConstantStringFolder.TryFold(invocation.ArgumentList.Arguments[0].Expression, constants);
            if (!string.IsNullOrWhiteSpace(folded) &&
                (folded.Contains("SELECT", StringComparison.OrdinalIgnoreCase) ||
                 folded.Contains("INSERT", StringComparison.OrdinalIgnoreCase) ||
                 folded.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) ||
                 folded.Contains("DELETE", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    internal static string GetEnclosingMethodName(SyntaxNode node)
    {
        var method = node.FirstAncestorOrSelf<MethodDeclarationSyntax>();
        var type = node.FirstAncestorOrSelf<TypeDeclarationSyntax>();

        if (method is not null && type is not null)
        {
            return $"{type.Identifier.ValueText}.{method.Identifier.ValueText}";
        }

        if (method is not null)
        {
            return method.Identifier.ValueText;
        }

        var localFn = node.FirstAncestorOrSelf<LocalFunctionStatementSyntax>();
        if (localFn is not null)
        {
            return localFn.Identifier.ValueText;
        }

        return "<Main>";
    }
}
