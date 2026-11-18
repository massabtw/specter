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

            var isDbAsync = AsyncDbMethods.Contains(methodName);
            var isHttpAsync = !isDbAsync && AsyncHttpMethods.Contains(methodName);
            var isSyncDapper = !isDbAsync && !isHttpAsync &&
                               SyncDapperMethods.Contains(methodName) &&
                               LooksLikeDbCall(invocation, hasTypeArgs, receiverText);

            if (!isDbAsync && !isHttpAsync && !isSyncDapper)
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

            var kindLabel = isHttpAsync ? "HTTP" : "database/Dapper";
            var layer = isHttpAsync ? StackLayer.CSharp : StackLayer.Dapper;

            issues.Add(new DiagnosticIssue(
                RuleId: "SPC006_N_PLUS_ONE_QUERY_LOOP",
                Title: $"Potential N+1 {kindLabel} call '{methodName}' inside loop",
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
                return (
                    ExtractSimpleName(mb.Name),
                    mb.Name is GenericNameSyntax,
                    string.Empty);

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
        string receiverText)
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

        // Check if first argument looks like a SQL literal
        if (invocation.ArgumentList.Arguments.Count > 0)
        {
            var folded = ConstantStringFolder.TryFold(invocation.ArgumentList.Arguments[0].Expression);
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
