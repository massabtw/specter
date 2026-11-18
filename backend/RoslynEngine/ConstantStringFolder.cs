using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Specter.Daemon.RoslynEngine;

/// <summary>
/// Evaluates compile-time constant C# string expressions from Roslyn syntax trees,
/// supporting regular/verbatim/raw string literals (<c>"""..."""</c>), <c>+</c> concatenation,
/// constant interpolated strings, <c>nameof(...)</c>, and <c>const string</c> references.
/// </summary>
public static class ConstantStringFolder
{
    public static string? TryFold(
        ExpressionSyntax? expression,
        IReadOnlyDictionary<string, string>? constants = null)
    {
        if (expression is null)
        {
            return null;
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        return TryFoldInternal(expression, constants, visited);
    }

    /// <summary>
    /// Collects all <c>const string</c> field and local declarations within <paramref name="scopeRoot"/>
    /// (plus type-qualified <c>TypeName.ConstName</c> entries) using fixed-point folding.
    /// </summary>
    public static Dictionary<string, string> ExtractConstants(
        SyntaxNode scopeRoot,
        IReadOnlyDictionary<string, string>? seed = null)
    {
        var map = seed is not null
            ? new Dictionary<string, string>(seed, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        var pending = new List<(string Key, string? QualifiedKey, ExpressionSyntax Init)>();

        foreach (var field in scopeRoot.DescendantNodesAndSelf().OfType<FieldDeclarationSyntax>())
        {
            if (!field.Modifiers.Any(SyntaxKind.ConstKeyword))
            {
                continue;
            }

            var ownerType = field.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Identifier.ValueText;
            foreach (var variable in field.Declaration.Variables)
            {
                if (variable.Initializer is null)
                {
                    continue;
                }

                var name = variable.Identifier.ValueText;
                var qualified = string.IsNullOrEmpty(ownerType) ? null : $"{ownerType}.{name}";
                pending.Add((name, qualified, variable.Initializer.Value));
            }
        }

        foreach (var local in scopeRoot.DescendantNodesAndSelf().OfType<LocalDeclarationStatementSyntax>())
        {
            if (!local.IsConst)
            {
                continue;
            }

            foreach (var variable in local.Declaration.Variables)
            {
                if (variable.Initializer is null)
                {
                    continue;
                }

                pending.Add((variable.Identifier.ValueText, null, variable.Initializer.Value));
            }
        }

        // Fixed-point evaluation to resolve constants declared out-of-order (e.g. class fields).
        for (var pass = 0; pass < pending.Count + 1; pass++)
        {
            var progressed = false;
            foreach (var (key, qualifiedKey, init) in pending)
            {
                if (map.ContainsKey(key) && (qualifiedKey is null || map.ContainsKey(qualifiedKey)))
                {
                    continue;
                }

                var folded = TryFold(init, map);
                if (folded is not null)
                {
                    map[key] = folded;
                    if (qualifiedKey is not null)
                    {
                        map[qualifiedKey] = folded;
                    }
                    progressed = true;
                }
            }

            if (!progressed)
            {
                break;
            }
        }

        return map;
    }

    private static string? TryFoldInternal(
        ExpressionSyntax expression,
        IReadOnlyDictionary<string, string>? constants,
        HashSet<string> visitedSymbols)
    {
        switch (expression)
        {
            case ParenthesizedExpressionSyntax paren:
                return TryFoldInternal(paren.Expression, constants, visitedSymbols);

            case CastExpressionSyntax cast:
            {
                var targetType = cast.Type.ToString().Trim().TrimEnd('?');
                if (targetType is "string" or "String" or "System.String")
                {
                    return TryFoldInternal(cast.Expression, constants, visitedSymbols);
                }
                return null;
            }

            case LiteralExpressionSyntax literal:
                if (literal.IsKind(SyntaxKind.StringLiteralExpression))
                {
                    return literal.Token.Value as string ?? literal.Token.ValueText;
                }
                return null;

            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression):
            {
                var left = TryFoldPartForConcat(binary.Left, constants, visitedSymbols);
                if (left is null)
                {
                    return null;
                }

                var right = TryFoldPartForConcat(binary.Right, constants, visitedSymbols);
                if (right is null)
                {
                    return null;
                }

                // At least one side must actually represent a string value (not int + int).
                if (!IsStringTypedConstant(binary.Left, constants) &&
                    !IsStringTypedConstant(binary.Right, constants))
                {
                    return null;
                }

                return left + right;
            }

            case InterpolatedStringExpressionSyntax interpolated:
            {
                var sb = new StringBuilder();
                foreach (var content in interpolated.Contents)
                {
                    switch (content)
                    {
                        case InterpolatedStringTextSyntax text:
                            sb.Append(text.TextToken.ValueText);
                            break;

                        case InterpolationSyntax interp:
                            if (interp.AlignmentClause is not null || interp.FormatClause is not null)
                            {
                                var formattedArg = TryFoldInternal(interp.Expression, constants, visitedSymbols);
                                if (formattedArg is null || interp.AlignmentClause is not null)
                                {
                                    return null;
                                }
                                sb.Append(formattedArg);
                                break;
                            }

                            var value = TryFoldPartForConcat(interp.Expression, constants, visitedSymbols);
                            if (value is null)
                            {
                                return null;
                            }

                            sb.Append(value);
                            break;
                    }
                }
                return sb.ToString();
            }

            case IdentifierNameSyntax identifier:
            {
                var name = identifier.Identifier.ValueText;
                if (constants is not null && constants.TryGetValue(name, out var found))
                {
                    return found;
                }

                return TryResolveAncestorConst(identifier, name, constants, visitedSymbols);
            }

            case MemberAccessExpressionSyntax memberAccess:
            {
                var fullKey = memberAccess.ToString().Trim();
                if (constants is not null && constants.TryGetValue(fullKey, out var exact))
                {
                    return exact;
                }

                var memberName = memberAccess.Name.Identifier.ValueText;
                if (memberAccess.Expression is IdentifierNameSyntax ownerId)
                {
                    var shortQualified = $"{ownerId.Identifier.ValueText}.{memberName}";
                    if (constants is not null && constants.TryGetValue(shortQualified, out var qVal))
                    {
                        return qVal;
                    }

                    return TryResolveTypeMemberConst(
                        memberAccess,
                        ownerId.Identifier.ValueText,
                        memberName,
                        constants,
                        visitedSymbols);
                }

                return null;
            }

            case InvocationExpressionSyntax inv when inv.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" }:
            {
                if (inv.ArgumentList.Arguments.Count == 1)
                {
                    return ExtractNameofTarget(inv.ArgumentList.Arguments[0].Expression);
                }
                return null;
            }

            default:
                return null;
        }
    }

    private static string? TryFoldPartForConcat(
        ExpressionSyntax expression,
        IReadOnlyDictionary<string, string>? constants,
        HashSet<string> visitedSymbols)
    {
        var str = TryFoldInternal(expression, constants, visitedSymbols);
        if (str is not null)
        {
            return str;
        }

        if (expression is LiteralExpressionSyntax lit)
        {
            return lit.Kind() switch
            {
                SyntaxKind.CharacterLiteralExpression => lit.Token.ValueText,
                SyntaxKind.NumericLiteralExpression => lit.Token.Value?.ToString() ?? lit.Token.ValueText,
                SyntaxKind.TrueLiteralExpression => bool.TrueString,
                SyntaxKind.FalseLiteralExpression => bool.FalseString,
                _ => null
            };
        }

        return null;
    }

    private static bool IsStringTypedConstant(
        ExpressionSyntax expr,
        IReadOnlyDictionary<string, string>? constants) => expr switch
        {
            ParenthesizedExpressionSyntax p => IsStringTypedConstant(p.Expression, constants),
            LiteralExpressionSyntax l => l.IsKind(SyntaxKind.StringLiteralExpression),
            InterpolatedStringExpressionSyntax => true,
            BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AddExpression) =>
                IsStringTypedConstant(b.Left, constants) || IsStringTypedConstant(b.Right, constants),
            IdentifierNameSyntax id => constants?.ContainsKey(id.Identifier.ValueText) == true ||
                                       HasAncestorStringConst(id, id.Identifier.ValueText),
            MemberAccessExpressionSyntax ma => constants?.ContainsKey(ma.ToString().Trim()) == true ||
                                               HasTypeMemberStringConst(ma),
            InvocationExpressionSyntax inv when inv.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" } => true,
            CastExpressionSyntax c => c.Type.ToString().Trim().TrimEnd('?') is "string" or "String" or "System.String",
            _ => false
        };

    private static bool HasAncestorStringConst(SyntaxNode node, string name)
    {
        foreach (var ancestor in node.Ancestors())
        {
            if (ancestor is BlockSyntax block)
            {
                foreach (var stmt in block.Statements.OfType<LocalDeclarationStatementSyntax>())
                {
                    if (stmt.IsConst && stmt.SpanStart < node.SpanStart &&
                        stmt.Declaration.Variables.Any(v => v.Identifier.ValueText == name))
                    {
                        return true;
                    }
                }
            }
            else if (ancestor is TypeDeclarationSyntax typeDecl)
            {
                foreach (var field in typeDecl.Members.OfType<FieldDeclarationSyntax>())
                {
                    if (field.Modifiers.Any(SyntaxKind.ConstKeyword) &&
                        field.Declaration.Variables.Any(v => v.Identifier.ValueText == name))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool HasTypeMemberStringConst(MemberAccessExpressionSyntax memberAccess)
    {
        if (memberAccess.Expression is not IdentifierNameSyntax ownerId)
        {
            return false;
        }

        var root = memberAccess.SyntaxTree?.GetRoot();
        if (root is null)
        {
            return false;
        }

        foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (typeDecl.Identifier.ValueText != ownerId.Identifier.ValueText)
            {
                continue;
            }

            foreach (var field in typeDecl.Members.OfType<FieldDeclarationSyntax>())
            {
                if (field.Modifiers.Any(SyntaxKind.ConstKeyword) &&
                    field.Declaration.Variables.Any(v => v.Identifier.ValueText == memberAccess.Name.Identifier.ValueText))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? TryResolveAncestorConst(
        SyntaxNode referenceNode,
        string name,
        IReadOnlyDictionary<string, string>? constants,
        HashSet<string> visitedSymbols)
    {
        var visitKey = $"local:{referenceNode.SpanStart}:{name}";
        if (!visitedSymbols.Add(visitKey))
        {
            return null;
        }

        try
        {
            foreach (var ancestor in referenceNode.Ancestors())
            {
                if (ancestor is BlockSyntax block)
                {
                    foreach (var local in block.Statements.OfType<LocalDeclarationStatementSyntax>())
                    {
                        if (!local.IsConst || local.SpanStart >= referenceNode.SpanStart)
                        {
                            continue;
                        }

                        foreach (var variable in local.Declaration.Variables)
                        {
                            if (variable.Identifier.ValueText == name && variable.Initializer is not null)
                            {
                                return TryFoldInternal(variable.Initializer.Value, constants, visitedSymbols);
                            }
                        }
                    }
                }
                else if (ancestor is CompilationUnitSyntax unit)
                {
                    foreach (var global in unit.Members.OfType<GlobalStatementSyntax>())
                    {
                        if (global.Statement is LocalDeclarationStatementSyntax local &&
                            local.IsConst && local.SpanStart < referenceNode.SpanStart)
                        {
                            foreach (var variable in local.Declaration.Variables)
                            {
                                if (variable.Identifier.ValueText == name && variable.Initializer is not null)
                                {
                                    return TryFoldInternal(variable.Initializer.Value, constants, visitedSymbols);
                                }
                            }
                        }
                    }
                }
                else if (ancestor is TypeDeclarationSyntax typeDecl)
                {
                    foreach (var field in typeDecl.Members.OfType<FieldDeclarationSyntax>())
                    {
                        if (!field.Modifiers.Any(SyntaxKind.ConstKeyword))
                        {
                            continue;
                        }

                        foreach (var variable in field.Declaration.Variables)
                        {
                            if (variable.Identifier.ValueText == name && variable.Initializer is not null)
                            {
                                return TryFoldInternal(variable.Initializer.Value, constants, visitedSymbols);
                            }
                        }
                    }
                }
            }

            return null;
        }
        finally
        {
            visitedSymbols.Remove(visitKey);
        }
    }

    private static string? TryResolveTypeMemberConst(
        SyntaxNode referenceNode,
        string typeName,
        string memberName,
        IReadOnlyDictionary<string, string>? constants,
        HashSet<string> visitedSymbols)
    {
        var visitKey = $"member:{typeName}.{memberName}";
        if (!visitedSymbols.Add(visitKey))
        {
            return null;
        }

        try
        {
            var root = referenceNode.SyntaxTree?.GetRoot();
            if (root is null)
            {
                return null;
            }

            foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (typeDecl.Identifier.ValueText != typeName)
                {
                    continue;
                }

                foreach (var field in typeDecl.Members.OfType<FieldDeclarationSyntax>())
                {
                    if (!field.Modifiers.Any(SyntaxKind.ConstKeyword))
                    {
                        continue;
                    }

                    foreach (var variable in field.Declaration.Variables)
                    {
                        if (variable.Identifier.ValueText == memberName && variable.Initializer is not null)
                        {
                            return TryFoldInternal(variable.Initializer.Value, constants, visitedSymbols);
                        }
                    }
                }
            }

            return null;
        }
        finally
        {
            visitedSymbols.Remove(visitKey);
        }
    }

    private static string? ExtractNameofTarget(ExpressionSyntax expr) => expr switch
    {
        IdentifierNameSyntax id => id.Identifier.ValueText,
        GenericNameSyntax gen => gen.Identifier.ValueText,
        MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
        AliasQualifiedNameSyntax aq => aq.Name.Identifier.ValueText,
        _ => null
    };
}
