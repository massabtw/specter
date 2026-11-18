using System.Globalization;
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
    /// Collects all <c>const string</c> (and non-reassigned <c>static readonly string</c>) field and
    /// scope-appropriate local declarations within <paramref name="scopeRoot"/>
    /// (plus type-qualified <c>TypeName.ConstName</c> entries) using fixed-point folding.
    /// </summary>
    public static Dictionary<string, string> ExtractConstants(
        SyntaxNode scopeRoot,
        IReadOnlyDictionary<string, string>? seed = null) =>
        ExtractConstants(
            scopeRoot,
            seed,
            includeMethodLocals: scopeRoot is not (CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax));

    internal static Dictionary<string, string> ExtractConstants(
        SyntaxNode scopeRoot,
        IReadOnlyDictionary<string, string>? seed,
        bool includeMethodLocals)
    {
        var map = seed is not null
            ? new Dictionary<string, string>(seed, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        var reassignedStaticFields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var assign in scopeRoot.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>())
        {
            if (assign.Left is IdentifierNameSyntax id)
            {
                reassignedStaticFields.Add(id.Identifier.ValueText);
            }
            else if (assign.Left is MemberAccessExpressionSyntax ma)
            {
                reassignedStaticFields.Add(ma.Name.Identifier.ValueText);
            }
        }

        var pending = new List<(string Key, string? QualifiedKey, ExpressionSyntax Init)>();

        foreach (var field in scopeRoot.DescendantNodesAndSelf().OfType<FieldDeclarationSyntax>())
        {
            var isConst = field.Modifiers.Any(SyntaxKind.ConstKeyword);
            var isStaticReadonlyString = !isConst &&
                                         field.Modifiers.Any(SyntaxKind.StaticKeyword) &&
                                         field.Modifiers.Any(SyntaxKind.ReadOnlyKeyword) &&
                                         IsStringTypeSyntax(field.Declaration.Type);
            if (!isConst && !isStaticReadonlyString)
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
                if (isStaticReadonlyString && reassignedStaticFields.Contains(name))
                {
                    continue;
                }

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

            // When extracting file/namespace/type-level constants, include top-level GlobalStatement
            // constants but do NOT leak method/constructor/accessor local constants across methods.
            if (!includeMethodLocals && !IsTopLevelGlobalLocal(local, scopeRoot))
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

        var resolvedInScope = new HashSet<string>(StringComparer.Ordinal);

        // Fixed-point evaluation to resolve constants declared out-of-order (e.g. class fields),
        // allowing declarations in scopeRoot to shadow entries inherited from seed.
        for (var pass = 0; pass < pending.Count + 1; pass++)
        {
            var progressed = false;
            foreach (var (key, qualifiedKey, init) in pending)
            {
                if (resolvedInScope.Contains(key) && (qualifiedKey is null || resolvedInScope.Contains(qualifiedKey)))
                {
                    continue;
                }

                var folded = TryFold(init, map);
                if (folded is not null)
                {
                    map[key] = folded;
                    resolvedInScope.Add(key);
                    if (qualifiedKey is not null)
                    {
                        map[qualifiedKey] = folded;
                        resolvedInScope.Add(qualifiedKey);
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

    private static bool IsTopLevelGlobalLocal(LocalDeclarationStatementSyntax local, SyntaxNode scopeRoot)
    {
        if (local.Parent is GlobalStatementSyntax)
        {
            return true;
        }

        for (var cur = local.Parent; cur is not null && cur != scopeRoot; cur = cur.Parent)
        {
            if (cur is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax or AnonymousFunctionExpressionSyntax)
            {
                return false;
            }
        }

        return local.Ancestors().Any(a => a is GlobalStatementSyntax);
    }

    private static bool IsStringTypeSyntax(TypeSyntax? typeSyntax)
    {
        if (typeSyntax is null)
        {
            return false;
        }

        var text = typeSyntax.ToString().Trim().TrimEnd('?');
        return text is "string" or "String" or "System.String";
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
                if (IsShadowedByRuntimeParameter(identifier, name))
                {
                    return null;
                }

                var (hasLocalConst, localConstVal) = TryResolveNearestLocalConst(identifier, name, constants, visitedSymbols);
                if (hasLocalConst)
                {
                    return localConstVal;
                }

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
                var ownerTypeName = memberAccess.Expression switch
                {
                    IdentifierNameSyntax ownerId => ownerId.Identifier.ValueText,
                    MemberAccessExpressionSyntax nestedMa => nestedMa.Name.Identifier.ValueText,
                    _ => null
                };

                if (!string.IsNullOrEmpty(ownerTypeName))
                {
                    var shortQualified = $"{ownerTypeName}.{memberName}";
                    if (constants is not null && constants.TryGetValue(shortQualified, out var qVal))
                    {
                        return qVal;
                    }

                    return TryResolveTypeMemberConst(
                        memberAccess,
                        ownerTypeName,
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

            case InvocationExpressionSyntax inv when IsStringStaticCall(inv, "Concat"):
            {
                var parts = new List<string>();
                if (inv.ArgumentList.Arguments.Count == 1 &&
                    TryExtractStringArrayOrCollectionElements(inv.ArgumentList.Arguments[0].Expression, out var arrExprs))
                {
                    foreach (var el in arrExprs)
                    {
                        var part = TryFoldPartForConcat(el, constants, visitedSymbols);
                        if (part is null)
                        {
                            return null;
                        }
                        parts.Add(part);
                    }
                    return string.Concat(parts);
                }

                foreach (var arg in inv.ArgumentList.Arguments)
                {
                    var part = TryFoldPartForConcat(arg.Expression, constants, visitedSymbols);
                    if (part is null)
                    {
                        return null;
                    }
                    parts.Add(part);
                }

                return parts.Count > 0 ? string.Concat(parts) : null;
            }

            case InvocationExpressionSyntax inv when IsStringStaticCall(inv, "Join") && inv.ArgumentList.Arguments.Count >= 2:
            {
                var sep = TryFoldPartForConcat(inv.ArgumentList.Arguments[0].Expression, constants, visitedSymbols);
                if (sep is null)
                {
                    return null;
                }

                var items = new List<string>();
                if (inv.ArgumentList.Arguments.Count == 2 &&
                    TryExtractStringArrayOrCollectionElements(inv.ArgumentList.Arguments[1].Expression, out var arrExprs))
                {
                    foreach (var el in arrExprs)
                    {
                        var part = TryFoldPartForConcat(el, constants, visitedSymbols);
                        if (part is null)
                        {
                            return null;
                        }
                        items.Add(part);
                    }
                    return string.Join(sep, items);
                }

                for (var i = 1; i < inv.ArgumentList.Arguments.Count; i++)
                {
                    var part = TryFoldPartForConcat(inv.ArgumentList.Arguments[i].Expression, constants, visitedSymbols);
                    if (part is null)
                    {
                        return null;
                    }
                    items.Add(part);
                }

                return string.Join(sep, items);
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
                SyntaxKind.NumericLiteralExpression => Convert.ToString(lit.Token.Value, CultureInfo.InvariantCulture) ?? lit.Token.ValueText,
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
            IdentifierNameSyntax id => (!IsShadowedByRuntimeParameter(id, id.Identifier.ValueText) &&
                                        constants?.ContainsKey(id.Identifier.ValueText) == true) ||
                                       HasAncestorStringConst(id, id.Identifier.ValueText),
            MemberAccessExpressionSyntax ma => constants?.ContainsKey(ma.ToString().Trim()) == true ||
                                               HasTypeMemberStringConst(ma),
            InvocationExpressionSyntax inv when inv.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" } => true,
            InvocationExpressionSyntax inv when IsStringStaticCall(inv, "Concat") || IsStringStaticCall(inv, "Join") => true,
            CastExpressionSyntax c => c.Type.ToString().Trim().TrimEnd('?') is "string" or "String" or "System.String",
            _ => false
        };

    private static bool IsShadowedByRuntimeParameter(SyntaxNode referenceNode, string name)
    {
        foreach (var ancestor in referenceNode.Ancestors())
        {
            switch (ancestor)
            {
                case BaseMethodDeclarationSyntax method when method.ParameterList.Parameters.Any(p => p.Identifier.ValueText == name):
                case LocalFunctionStatementSyntax localFn when localFn.ParameterList.Parameters.Any(p => p.Identifier.ValueText == name):
                case ParenthesizedLambdaExpressionSyntax parenLambda when parenLambda.ParameterList.Parameters.Any(p => p.Identifier.ValueText == name):
                case SimpleLambdaExpressionSyntax simpleLambda when simpleLambda.Parameter.Identifier.ValueText == name:
                case AnonymousMethodExpressionSyntax anonMethod when anonMethod.ParameterList?.Parameters.Any(p => p.Identifier.ValueText == name) == true:
                    return true;
                case TypeDeclarationSyntax typeDecl when typeDecl.ParameterList?.Parameters.Any(p => p.Identifier.ValueText == name) == true:
                    return true;
            }
        }

        return false;
    }

    private static (bool Found, string? Value) TryResolveNearestLocalConst(
        SyntaxNode referenceNode,
        string name,
        IReadOnlyDictionary<string, string>? constants,
        HashSet<string> visitedSymbols)
    {
        foreach (var ancestor in referenceNode.Ancestors())
        {
            if (ancestor is BlockSyntax block)
            {
                LocalDeclarationStatementSyntax? matchingLocal = null;
                VariableDeclaratorSyntax? matchingVar = null;

                foreach (var local in block.Statements.OfType<LocalDeclarationStatementSyntax>())
                {
                    if (local.SpanStart >= referenceNode.SpanStart)
                    {
                        continue;
                    }

                    foreach (var variable in local.Declaration.Variables)
                    {
                        if (variable.Identifier.ValueText == name)
                        {
                            matchingLocal = local;
                            matchingVar = variable;
                        }
                    }
                }

                if (matchingLocal is not null && matchingVar is not null)
                {
                    if (matchingLocal.IsConst && matchingVar.Initializer is not null)
                    {
                        var visitKey = $"local:{matchingVar.SpanStart}:{name}";
                        if (!visitedSymbols.Add(visitKey))
                        {
                            return (true, null);
                        }

                        try
                        {
                            return (true, TryFoldInternal(matchingVar.Initializer.Value, constants, visitedSymbols));
                        }
                        finally
                        {
                            visitedSymbols.Remove(visitKey);
                        }
                    }

                    // Non-const local shadows any outer class/file const.
                    if (constants is not null &&
                        constants.TryGetValue($"__local:{matchingLocal.SpanStart}:{name}", out var effVal))
                    {
                        return (true, effVal);
                    }

                    return (true, null);
                }
            }
            else if (ancestor is TypeDeclarationSyntax)
            {
                break;
            }
        }

        return (false, null);
    }

    private static bool IsStringStaticCall(InvocationExpressionSyntax inv, string methodName)
    {
        if (inv.Expression is MemberAccessExpressionSyntax ma &&
            ma.Name.Identifier.ValueText == methodName)
        {
            var receiver = ma.Expression.ToString().Trim();
            return receiver is "string" or "String" or "System.String";
        }

        return false;
    }

    private static bool TryExtractStringArrayOrCollectionElements(
        ExpressionSyntax expr,
        out IReadOnlyList<ExpressionSyntax> elements)
    {
        switch (expr)
        {
            case ArrayCreationExpressionSyntax arr when arr.Initializer is not null:
                elements = arr.Initializer.Expressions.ToList();
                return true;

            case ImplicitArrayCreationExpressionSyntax implArr:
                elements = implArr.Initializer.Expressions.ToList();
                return true;

            case CollectionExpressionSyntax colExpr:
            {
                var list = new List<ExpressionSyntax>();
                foreach (var el in colExpr.Elements)
                {
                    if (el is ExpressionElementSyntax exprEl)
                    {
                        list.Add(exprEl.Expression);
                    }
                    else
                    {
                        elements = [];
                        return false;
                    }
                }
                elements = list;
                return true;
            }

            default:
                elements = [];
                return false;
        }
    }

    private static bool HasAncestorStringConst(SyntaxNode node, string name)
    {
        foreach (var ancestor in node.Ancestors())
        {
            if (ancestor is BlockSyntax block)
            {
                foreach (var stmt in block.Statements.OfType<LocalDeclarationStatementSyntax>())
                {
                    if (stmt.IsConst && stmt.SpanStart < node.SpanStart &&
                        IsStringTypeSyntax(stmt.Declaration.Type) &&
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
                    var isStringConstOrStaticReadonly =
                        (field.Modifiers.Any(SyntaxKind.ConstKeyword) ||
                         (field.Modifiers.Any(SyntaxKind.StaticKeyword) && field.Modifiers.Any(SyntaxKind.ReadOnlyKeyword))) &&
                        IsStringTypeSyntax(field.Declaration.Type);

                    if (isStringConstOrStaticReadonly &&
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
        var ownerTypeName = memberAccess.Expression switch
        {
            IdentifierNameSyntax ownerId => ownerId.Identifier.ValueText,
            MemberAccessExpressionSyntax nestedMa => nestedMa.Name.Identifier.ValueText,
            _ => null
        };
        if (string.IsNullOrEmpty(ownerTypeName))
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
            if (typeDecl.Identifier.ValueText != ownerTypeName)
            {
                continue;
            }

            foreach (var field in typeDecl.Members.OfType<FieldDeclarationSyntax>())
            {
                var isStringConstOrStaticReadonly =
                    (field.Modifiers.Any(SyntaxKind.ConstKeyword) ||
                     (field.Modifiers.Any(SyntaxKind.StaticKeyword) && field.Modifiers.Any(SyntaxKind.ReadOnlyKeyword))) &&
                    IsStringTypeSyntax(field.Declaration.Type);

                if (isStringConstOrStaticReadonly &&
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
                        var isConstOrStaticReadonly = field.Modifiers.Any(SyntaxKind.ConstKeyword) ||
                            (field.Modifiers.Any(SyntaxKind.StaticKeyword) && field.Modifiers.Any(SyntaxKind.ReadOnlyKeyword) && IsStringTypeSyntax(field.Declaration.Type));
                        if (!isConstOrStaticReadonly)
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
                    var isConstOrStaticReadonly = field.Modifiers.Any(SyntaxKind.ConstKeyword) ||
                        (field.Modifiers.Any(SyntaxKind.StaticKeyword) && field.Modifiers.Any(SyntaxKind.ReadOnlyKeyword) && IsStringTypeSyntax(field.Declaration.Type));
                    if (!isConstOrStaticReadonly)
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
