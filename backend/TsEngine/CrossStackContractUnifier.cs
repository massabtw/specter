using System.Text;
using Specter.Daemon.Contracts;

namespace Specter.Daemon.TsEngine;

public sealed record TsRepoAnalysis(
    List<TsInterfaceInfo> Interfaces,
    List<TsApiCallSite> ApiCalls,
    List<DiagnosticIssue> Issues);

public sealed class CrossStackContractUnifier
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

    private static readonly string[] DtoSuffixes =
    [
        "ViewModel",
        "Response",
        "Request",
        "Dto",
        "DTO",
        "Model",
        "Vm",
        "VM"
    ];

    private static readonly HashSet<string> HttpClientObjectNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "axios",
        "http",
        "httpclient",
        "api",
        "apiclient",
        "client",
        "fetcher",
        "request",
        "ky",
        "got",
        "$http"
    };

    private static readonly HashSet<string> HttpMethodVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "get",
        "post",
        "put",
        "delete",
        "patch",
        "head",
        "options",
        "request"
    };

    private static readonly HashSet<string> WrapperReturnTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Promise",
        "Observable",
        "Array",
        "ReadonlyArray",
        "Readonly",
        "Partial",
        "Required",
        "NonNullable",
        "Awaited"
    };

    private static readonly HashSet<string> PrimitiveOrIgnoredTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "void",
        "any",
        "unknown",
        "never",
        "null",
        "undefined",
        "string",
        "number",
        "boolean",
        "bigint",
        "symbol",
        "object",
        "Response",
        "Headers",
        "Blob",
        "ArrayBuffer",
        "FormData"
    };

    private static readonly HashSet<string> BaseUrlVarHints = new(StringComparer.OrdinalIgnoreCase)
    {
        "url",
        "base",
        "host",
        "origin",
        "api",
        "endpoint",
        "server",
        "backend"
    };

    public TsRepoAnalysis AnalyzeAndUnify(
        string repoPath,
        IReadOnlyList<CSharpDtoInfo> csharpDtos,
        IReadOnlyList<AspNetEndpointInfo> endpoints)
    {
        ArgumentNullException.ThrowIfNull(csharpDtos);
        ArgumentNullException.ThrowIfNull(endpoints);

        var parsedInterfaces = new List<ParsedTsInterface>();
        var allApiCalls = new List<TsApiCallSite>();
        var typeAliases = new Dictionary<string, List<TsToken>>(StringComparer.Ordinal);
        var enumKinds = new Dictionary<string, SemanticKind>(StringComparer.Ordinal);

        foreach (var filePath in EnumerateTsFiles(repoPath))
        {
            string source;
            try
            {
                source = File.ReadAllText(filePath);
            }
            catch
            {
                continue;
            }

            var isTsx = filePath.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase);
            var lexer = new TsLexer(source, isTsx);
            var tokens = lexer.Tokenize();
            var lines = SplitLines(source);

            var parser = new TsFileAnalyzer(filePath, tokens, lines);
            var fileResult = parser.Analyze();

            parsedInterfaces.AddRange(fileResult.Interfaces);
            allApiCalls.AddRange(fileResult.ApiCalls);

            foreach (var (aliasName, aliasTokens) in fileResult.TypeAliases)
            {
                typeAliases[aliasName] = aliasTokens;
            }

            foreach (var (enumName, enumKind) in fileResult.EnumKinds)
            {
                enumKinds[enumName] = enumKind;
            }
        }

        var interfaces = parsedInterfaces.Select(p => p.Interface).ToList();
        var issues = CompareCrossStackContracts(
            parsedInterfaces,
            allApiCalls,
            csharpDtos,
            endpoints,
            typeAliases,
            enumKinds);

        return new TsRepoAnalysis(interfaces, allApiCalls, issues);
    }

    private static IEnumerable<string> EnumerateTsFiles(string repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            yield break;
        }

        if (File.Exists(repoPath))
        {
            if (IsTsFile(repoPath))
            {
                yield return Path.GetFullPath(repoPath);
            }
            yield break;
        }

        if (!Directory.Exists(repoPath))
        {
            yield break;
        }

        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(repoPath));

        while (pending.Count > 0)
        {
            var currentDir = pending.Pop();
            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir);
            }
            catch
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                var dirName = Path.GetFileName(subDir);
                if (!ExcludedDirectories.Contains(dirName))
                {
                    pending.Push(subDir);
                }
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(currentDir);
            }
            catch
            {
                continue;
            }

            foreach (var file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                if (IsTsFile(file))
                {
                    yield return file;
                }
            }
        }
    }

    private static bool IsTsFile(string path) =>
        path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase);

    private static string[] SplitLines(string source) =>
        source.Replace("\r\n", "\n", StringComparison.Ordinal)
              .Replace('\r', '\n')
              .Split('\n');

    private static List<DiagnosticIssue> CompareCrossStackContracts(
        IReadOnlyList<ParsedTsInterface> parsedInterfaces,
        IReadOnlyList<TsApiCallSite> apiCalls,
        IReadOnlyList<CSharpDtoInfo> csharpDtos,
        IReadOnlyList<AspNetEndpointInfo> endpoints,
        IReadOnlyDictionary<string, List<TsToken>> typeAliases,
        IReadOnlyDictionary<string, SemanticKind> enumKinds)
    {
        var issues = new List<DiagnosticIssue>();
        if (parsedInterfaces.Count == 0 || csharpDtos.Count == 0)
        {
            return issues;
        }

        // Index C# DTOs by exact name and normalized stem
        var dtosByExactName = new Dictionary<string, List<CSharpDtoInfo>>(StringComparer.OrdinalIgnoreCase);
        var dtosByNormalizedName = new Dictionary<string, List<CSharpDtoInfo>>(StringComparer.OrdinalIgnoreCase);

        foreach (var dto in csharpDtos)
        {
            AddToMultiMap(dtosByExactName, dto.Name, dto);
            AddToMultiMap(dtosByNormalizedName, NormalizeContractName(dto.Name), dto);
        }

        // Index TS interfaces by exact name
        var tsByExactName = new Dictionary<string, List<ParsedTsInterface>>(StringComparer.OrdinalIgnoreCase);
        foreach (var tsIf in parsedInterfaces)
        {
            AddToMultiMap(tsByExactName, tsIf.Interface.Name, tsIf);
        }

        var matchedPairs = new HashSet<(string TsFile, int TsLine, string TsName, string CsName)>();
        var routeMatchedTsInterfaces = new HashSet<(string TsFile, int TsLine, string TsName)>();

        // 1. Route binding: TsApiCallSite.NormalizedRoute == AspNetEndpointInfo.RouteTemplate -> ResponseDtoType
        foreach (var call in apiCalls)
        {
            if (string.IsNullOrWhiteSpace(call.ExpectedTsInterface))
            {
                continue;
            }

            if (!tsByExactName.TryGetValue(call.ExpectedTsInterface, out var candidateTsList))
            {
                continue;
            }

            var matchingEndpoints = endpoints
                .Where(ep => RoutesMatch(call.NormalizedRoute, ep.RouteTemplate))
                .OrderByDescending(ep => string.Equals(ep.HttpMethod, call.HttpMethod, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var ep in matchingEndpoints)
            {
                var dtoName = UnwrapCSharpTypeName(ep.ResponseDtoType);
                if (string.IsNullOrWhiteSpace(dtoName))
                {
                    continue;
                }

                var matchedDto = ResolveCSharpDto(dtoName, dtosByExactName, dtosByNormalizedName);
                if (matchedDto is null)
                {
                    continue;
                }

                foreach (var tsIf in candidateTsList)
                {
                    var tsKey = (tsIf.Interface.FilePath, tsIf.Interface.LineNumber, tsIf.Interface.Name);
                    routeMatchedTsInterfaces.Add(tsKey);

                    if (matchedPairs.Add((tsKey.FilePath, tsKey.LineNumber, tsKey.Name, matchedDto.Name)))
                    {
                        ValidateInterfaceAgainstDto(
                            tsIf,
                            matchedDto,
                            dtosByNormalizedName,
                            typeAliases,
                            enumKinds,
                            issues);
                    }
                }

                break;
            }
        }

        // 2. Normalized name matching for any TS interface not already bound via route (or matching additional DTOs)
        foreach (var tsIf in parsedInterfaces)
        {
            var tsKey = (tsIf.Interface.FilePath, tsIf.Interface.LineNumber, tsIf.Interface.Name);
            if (routeMatchedTsInterfaces.Contains(tsKey))
            {
                continue;
            }

            var matchedDto = ResolveCSharpDto(tsIf.Interface.Name, dtosByExactName, dtosByNormalizedName);
            if (matchedDto is null)
            {
                continue;
            }

            if (matchedPairs.Add((tsKey.FilePath, tsKey.LineNumber, tsKey.Name, matchedDto.Name)))
            {
                ValidateInterfaceAgainstDto(
                    tsIf,
                    matchedDto,
                    dtosByNormalizedName,
                    typeAliases,
                    enumKinds,
                    issues);
            }
        }

        return issues;
    }

    private static CSharpDtoInfo? ResolveCSharpDto(
        string name,
        IReadOnlyDictionary<string, List<CSharpDtoInfo>> byExact,
        IReadOnlyDictionary<string, List<CSharpDtoInfo>> byNormalized)
    {
        if (byExact.TryGetValue(name, out var exactList) && exactList.Count > 0)
        {
            return exactList[0];
        }

        var normalized = NormalizeContractName(name);
        if (byNormalized.TryGetValue(normalized, out var normList) && normList.Count > 0)
        {
            return normList[0];
        }

        return null;
    }

    private static void ValidateInterfaceAgainstDto(
        ParsedTsInterface parsedTs,
        CSharpDtoInfo dto,
        IReadOnlyDictionary<string, List<CSharpDtoInfo>> dtosByNormalizedName,
        IReadOnlyDictionary<string, List<TsToken>> typeAliases,
        IReadOnlyDictionary<string, SemanticKind> enumKinds,
        List<DiagnosticIssue> issues)
    {
        var tsIf = parsedTs.Interface;

        foreach (var tsPropMeta in parsedTs.Properties)
        {
            var tsProp = tsPropMeta.Property;
            var csProp = FindMatchingCSharpProperty(tsProp.Name, dto.Properties);

            if (csProp is null)
            {
                issues.Add(new DiagnosticIssue(
                    RuleId: "SPC007_MISSING_FRONTEND_FIELD",
                    Title: $"TypeScript property '{tsProp.Name}' does not exist on C# DTO '{dto.Name}'",
                    Severity: IssueSeverity.Error,
                    Layer: StackLayer.TypeScript,
                    FilePath: tsIf.FilePath,
                    LineNumber: tsPropMeta.LineNumber,
                    CodeSnippet: tsPropMeta.SourceLine,
                    RootCause: $"TypeScript interface '{tsIf.Name}' declares property '{tsProp.Name}: {tsProp.TsType}', which is absent from C# DTO '{dto.Name}'. At runtime this property will be undefined.",
                    SuggestedFix: $"Add '{ToPascalCase(tsProp.Name)}' to '{dto.Name}' in '{Path.GetFileName(dto.FilePath)}' or remove '{tsProp.Name}' from '{tsIf.Name}'.",
                    RelatedSymbol: $"{tsIf.Name}.{tsProp.Name}"));
                continue;
            }

            // SPC008_NULLABILITY_DRIFT
            var tsAllowsNullOrOptional = tsProp.AllowsNull || tsProp.IsOptional;
            if (csProp.IsNullable != tsAllowsNullOrOptional)
            {
                var detail = csProp.IsNullable
                    ? $"C# property '{dto.Name}.{csProp.Name}' is nullable ('{csProp.TypeName}'), but TypeScript property '{tsIf.Name}.{tsProp.Name}' is non-nullable and required ('{tsProp.TsType}')."
                    : $"C# property '{dto.Name}.{csProp.Name}' is non-nullable ('{csProp.TypeName}'), but TypeScript property '{tsIf.Name}.{tsProp.Name}' allows null/undefined or is optional.";

                var fix = csProp.IsNullable
                    ? $"Change '{tsProp.Name}' in '{tsIf.Name}' to '{tsProp.Name}: {tsProp.TsType} | null' (or mark it optional '{tsProp.Name}?: {tsProp.TsType}'), or make '{dto.Name}.{csProp.Name}' non-nullable."
                    : $"Remove '? / | null / | undefined' from '{tsIf.Name}.{tsProp.Name}' or mark '{dto.Name}.{csProp.Name}' nullable ('{csProp.TypeName}?').";

                issues.Add(new DiagnosticIssue(
                    RuleId: "SPC008_NULLABILITY_DRIFT",
                    Title: $"Nullability drift between '{dto.Name}.{csProp.Name}' and '{tsIf.Name}.{tsProp.Name}'",
                    Severity: IssueSeverity.Warning,
                    Layer: StackLayer.TypeScript,
                    FilePath: tsIf.FilePath,
                    LineNumber: tsPropMeta.LineNumber,
                    CodeSnippet: tsPropMeta.SourceLine,
                    RootCause: detail,
                    SuggestedFix: fix,
                    RelatedSymbol: $"{tsIf.Name}.{tsProp.Name}"));
            }

            // SPC009_TYPE_MISMATCH
            var csTypeInfo = ClassifyCSharpType(csProp.TypeName, dtosByNormalizedName);
            var tsTypeInfo = ClassifyTsType(tsPropMeta.TypeTokens, typeAliases, enumKinds);

            if (!AreTypesCompatible(csTypeInfo, tsTypeInfo))
            {
                issues.Add(new DiagnosticIssue(
                    RuleId: "SPC009_TYPE_MISMATCH",
                    Title: $"Type mismatch between '{dto.Name}.{csProp.Name}' ({csProp.TypeName}) and '{tsIf.Name}.{tsProp.Name}' ({tsProp.TsType})",
                    Severity: IssueSeverity.Error,
                    Layer: StackLayer.TypeScript,
                    FilePath: tsIf.FilePath,
                    LineNumber: tsPropMeta.LineNumber,
                    CodeSnippet: tsPropMeta.SourceLine,
                    RootCause: $"C# type '{csProp.TypeName}' is incompatible with TypeScript type '{tsProp.TsType}' on property '{tsProp.Name}'.",
                    SuggestedFix: $"Align the type of '{tsIf.Name}.{tsProp.Name}' with C# '{dto.Name}.{csProp.Name}' ({csProp.TypeName}).",
                    RelatedSymbol: $"{tsIf.Name}.{tsProp.Name}"));
            }
        }
    }

    private static CSharpPropertyInfo? FindMatchingCSharpProperty(
        string tsName,
        IReadOnlyList<CSharpPropertyInfo> csProperties)
    {
        foreach (var p in csProperties)
        {
            if (string.Equals(p.Name, tsName, StringComparison.Ordinal))
            {
                return p;
            }
        }

        foreach (var p in csProperties)
        {
            if (string.Equals(p.Name, tsName, StringComparison.OrdinalIgnoreCase))
            {
                return p;
            }
        }

        var normalizedTs = NormalizeIdentifier(tsName);
        foreach (var p in csProperties)
        {
            if (string.Equals(NormalizeIdentifier(p.Name), normalizedTs, StringComparison.OrdinalIgnoreCase))
            {
                return p;
            }
        }

        return null;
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

    private static string ToPascalCase(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }

        var parts = name.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 1)
        {
            return char.ToUpperInvariant(name[0]) + name[1..];
        }

        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            sb.Append(char.ToUpperInvariant(part[0]));
            if (part.Length > 1)
            {
                sb.Append(part[1..]);
            }
        }

        return sb.ToString();
    }

    internal static string NormalizeContractName(string name)
    {
        var current = name.Trim();
        var dotIdx = current.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx < current.Length - 1)
        {
            current = current[(dotIdx + 1)..];
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var suffix in DtoSuffixes)
            {
                if (current.Length > suffix.Length &&
                    current.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    current = current[..^suffix.Length];
                    changed = true;
                    break;
                }
            }
        }

        return current;
    }

    internal static string? UnwrapCSharpTypeName(string? rawType)
    {
        if (string.IsNullOrWhiteSpace(rawType))
        {
            return null;
        }

        var current = rawType.Trim().TrimEnd('?');

        while (true)
        {
            if (current.EndsWith("[]", StringComparison.Ordinal))
            {
                current = current[..^2].Trim().TrimEnd('?');
                continue;
            }

            var ltIdx = current.IndexOf('<');
            var gtIdx = current.LastIndexOf('>');
            if (ltIdx > 0 && gtIdx > ltIdx)
            {
                var outer = current[..ltIdx].Trim();
                var outerSimple = outer.Contains('.') ? outer[(outer.LastIndexOf('.') + 1)..] : outer;
                if (outerSimple is "Task" or "ValueTask" or "ActionResult" or "List" or "IList" or
                    "IReadOnlyList" or "IEnumerable" or "ICollection" or "IReadOnlyCollection" or
                    "Collection" or "HashSet" or "Nullable")
                {
                    current = current[(ltIdx + 1)..gtIdx].Trim().TrimEnd('?');
                    continue;
                }
            }

            break;
        }

        var lastDot = current.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < current.Length - 1)
        {
            current = current[(lastDot + 1)..];
        }

        if (string.IsNullOrWhiteSpace(current) ||
            current is "IActionResult" or "IResult" or "ActionResult" or "Task" or "void" or "object")
        {
            return null;
        }

        return current;
    }

    internal static bool RoutesMatch(string routeA, string routeB)
    {
        var segsA = SplitRouteSegments(routeA);
        var segsB = SplitRouteSegments(routeB);

        if (segsA.Length != segsB.Length)
        {
            return false;
        }

        for (var i = 0; i < segsA.Length; i++)
        {
            var a = segsA[i];
            var b = segsB[i];
            var isParamA = a.StartsWith('{') && a.EndsWith('}');
            var isParamB = b.StartsWith('{') && b.EndsWith('}');

            if (isParamA && isParamB)
            {
                continue;
            }

            if (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string[] SplitRouteSegments(string route)
    {
        if (string.IsNullOrWhiteSpace(route))
        {
            return [];
        }

        var normalized = NormalizeRouteString(route);
        return normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
    }

    internal static string NormalizeRouteString(string rawUrl)
    {
        var s = rawUrl.Trim();
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var schemeEnd = s.IndexOf("://", StringComparison.Ordinal);
            var pathStart = s.IndexOf('/', schemeEnd + 3);
            s = pathStart >= 0 ? s[pathStart..] : "/";
        }

        var qIdx = s.IndexOf('?');
        if (qIdx >= 0)
        {
            s = s[..qIdx];
        }

        var hashIdx = s.IndexOf('#');
        if (hashIdx >= 0)
        {
            s = s[..hashIdx];
        }

        if (s.Length > 1)
        {
            s = s.TrimEnd('/');
        }

        if (!s.StartsWith('/') && s.Length > 0)
        {
            s = "/" + s;
        }

        return s;
    }

    private static void AddToMultiMap<T>(Dictionary<string, List<T>> map, string key, T item)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        list.Add(item);
    }

    // -------------------------------------------------------------------------
    // Type Classification & Compatibility Engine
    // -------------------------------------------------------------------------

    private enum SemanticKind
    {
        Unknown,
        Any,
        Number,
        Boolean,
        String,
        Date,
        Array,
        Dictionary,
        Object,
        Union
    }

    private sealed record ClassifiedType(
        SemanticKind Kind,
        string? Name = null,
        ClassifiedType? ElementType = null,
        List<ClassifiedType>? UnionMembers = null);

    private static ClassifiedType ClassifyCSharpType(
        string rawType,
        IReadOnlyDictionary<string, List<CSharpDtoInfo>> knownDtos)
    {
        var type = rawType.Trim();
        while (type.EndsWith('?'))
        {
            type = type[..^1].Trim();
        }

        if (type.StartsWith("global::", StringComparison.Ordinal))
        {
            type = type["global::".Length..];
        }

        if (type.EndsWith("[]", StringComparison.Ordinal))
        {
            var elem = ClassifyCSharpType(type[..^2], knownDtos);
            return new ClassifiedType(SemanticKind.Array, ElementType: elem);
        }

        var lt = type.IndexOf('<');
        var gt = type.LastIndexOf('>');
        if (lt > 0 && gt > lt)
        {
            var outer = StripNamespace(type[..lt].Trim());
            var inner = type[(lt + 1)..gt].Trim();

            if (outer is "Nullable")
            {
                return ClassifyCSharpType(inner, knownDtos);
            }

            if (outer is "List" or "IList" or "IReadOnlyList" or "IEnumerable" or
                "ICollection" or "IReadOnlyCollection" or "Collection" or "HashSet" or
                "ISet" or "IAsyncEnumerable")
            {
                var elem = ClassifyCSharpType(inner, knownDtos);
                return new ClassifiedType(SemanticKind.Array, ElementType: elem);
            }

            if (outer is "Dictionary" or "IDictionary" or "IReadOnlyDictionary" or "ConcurrentDictionary")
            {
                return new ClassifiedType(SemanticKind.Dictionary);
            }
        }

        var simple = StripNamespace(type);
        return simple switch
        {
            "byte" or "sbyte" or "short" or "ushort" or "int" or "uint" or
            "long" or "ulong" or "nint" or "nuint" or "float" or "double" or "decimal" or
            "Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32" or
            "Int64" or "UInt64" or "Single" or "Double" or "Decimal"
                => new ClassifiedType(SemanticKind.Number, simple),

            "bool" or "Boolean"
                => new ClassifiedType(SemanticKind.Boolean, simple),

            "string" or "String" or "char" or "Char" or "Guid" or "Uri" or "TimeSpan"
                => new ClassifiedType(SemanticKind.String, simple),

            "DateTime" or "DateTimeOffset" or "DateOnly" or "TimeOnly"
                => new ClassifiedType(SemanticKind.Date, simple),

            "object" or "Object" or "dynamic" or "JsonElement" or "JsonNode" or "JsonObject"
                => new ClassifiedType(SemanticKind.Any, simple),

            "Array" => new ClassifiedType(SemanticKind.Array, ElementType: new ClassifiedType(SemanticKind.Any)),

            _ => knownDtos.ContainsKey(NormalizeContractName(simple)) ||
                 simple.EndsWith("Dto", StringComparison.OrdinalIgnoreCase) ||
                 simple.EndsWith("Response", StringComparison.OrdinalIgnoreCase) ||
                 simple.EndsWith("ViewModel", StringComparison.OrdinalIgnoreCase)
                ? new ClassifiedType(SemanticKind.Object, simple)
                : new ClassifiedType(SemanticKind.Unknown, simple)
        };
    }

    private static string StripNamespace(string typeName)
    {
        var idx = typeName.LastIndexOf('.');
        return idx >= 0 && idx < typeName.Length - 1 ? typeName[(idx + 1)..] : typeName;
    }

    private static ClassifiedType ClassifyTsType(
        IReadOnlyList<TsToken> tokens,
        IReadOnlyDictionary<string, List<TsToken>> typeAliases,
        IReadOnlyDictionary<string, SemanticKind> enumKinds,
        HashSet<string>? visitedAliases = null)
    {
        if (tokens.Count == 0)
        {
            return new ClassifiedType(SemanticKind.Unknown);
        }

        visitedAliases ??= new HashSet<string>(StringComparer.Ordinal);
        var slice = UnwrapOuterParens(tokens);
        if (slice.Count == 0)
        {
            return new ClassifiedType(SemanticKind.Unknown);
        }

        // Split top-level union by '|'
        var unionParts = SplitTopLevel(slice, TsTokenKind.Pipe);
        var nonNullParts = new List<List<TsToken>>();
        foreach (var part in unionParts)
        {
            var trimmedPart = UnwrapOuterParens(part);
            if (trimmedPart.Count == 1 && trimmedPart[0].Text is "null" or "undefined" or "void")
            {
                continue;
            }
            nonNullParts.Add(trimmedPart);
        }

        if (nonNullParts.Count == 0)
        {
            return new ClassifiedType(SemanticKind.Any);
        }

        if (nonNullParts.Count > 1)
        {
            var members = nonNullParts
                .Select(p => ClassifyTsType(p, typeAliases, enumKinds, visitedAliases))
                .ToList();
            return new ClassifiedType(SemanticKind.Union, UnionMembers: members);
        }

        var single = nonNullParts[0];
        if (single.Count == 0)
        {
            return new ClassifiedType(SemanticKind.Unknown);
        }

        // Strip leading 'readonly'
        if (single.Count > 1 && single[0].Text == "readonly")
        {
            single = single.Skip(1).ToList();
        }

        // Trailing array brackets: T[]
        if (single.Count >= 3 &&
            single[^2].Kind == TsTokenKind.OpenBracket &&
            single[^1].Kind == TsTokenKind.CloseBracket)
        {
            var elem = ClassifyTsType(single.Take(single.Count - 2).ToList(), typeAliases, enumKinds, visitedAliases);
            return new ClassifiedType(SemanticKind.Array, ElementType: elem);
        }

        // Tuple: [A, B]
        if (single[0].Kind == TsTokenKind.OpenBracket && single[^1].Kind == TsTokenKind.CloseBracket)
        {
            return new ClassifiedType(SemanticKind.Array, ElementType: new ClassifiedType(SemanticKind.Any));
        }

        // Inline object type: { ... }
        if (single[0].Kind == TsTokenKind.OpenBrace && single[^1].Kind == TsTokenKind.CloseBrace)
        {
            // Check index signature { [key: string]: T }
            if (single.Count >= 4 && single[1].Kind == TsTokenKind.OpenBracket)
            {
                return new ClassifiedType(SemanticKind.Dictionary);
            }
            return new ClassifiedType(SemanticKind.Object);
        }

        // Single token primitive / literal / alias / enum / named interface
        if (single.Count == 1)
        {
            var tok = single[0];
            if (tok.Kind == TsTokenKind.StringLiteral || tok.Kind == TsTokenKind.TemplateNoSub)
            {
                return new ClassifiedType(SemanticKind.String);
            }

            if (tok.Kind == TsTokenKind.NumberLiteral)
            {
                return new ClassifiedType(SemanticKind.Number);
            }

            return tok.Text switch
            {
                "any" or "unknown" => new ClassifiedType(SemanticKind.Any),
                "string" => new ClassifiedType(SemanticKind.String),
                "number" or "bigint" => new ClassifiedType(SemanticKind.Number),
                "boolean" or "true" or "false" => new ClassifiedType(SemanticKind.Boolean),
                "Date" => new ClassifiedType(SemanticKind.Date),
                "object" => new ClassifiedType(SemanticKind.Object),
                _ => ResolveNamedTsType(tok.Text, typeAliases, enumKinds, visitedAliases)
            };
        }

        // Generic form: Array<T>, ReadonlyArray<T>, Record<K, V>, Readonly<T>, Partial<T>, etc.
        var ltIdx = -1;
        var gtIdx = single.Count - 1;
        if (single[^1].Kind == TsTokenKind.GreaterThan)
        {
            var depth = 0;
            for (var i = single.Count - 1; i >= 0; i--)
            {
                if (single[i].Kind == TsTokenKind.GreaterThan)
                {
                    depth++;
                }
                else if (single[i].Kind == TsTokenKind.LessThan)
                {
                    depth--;
                    if (depth == 0)
                    {
                        ltIdx = i;
                        break;
                    }
                }
            }
        }

        if (ltIdx == 1 && gtIdx > ltIdx + 1)
        {
            var genericName = single[0].Text;
            var innerTokens = single.Skip(ltIdx + 1).Take(gtIdx - ltIdx - 1).ToList();
            if (genericName is "Array" or "ReadonlyArray")
            {
                var elem = ClassifyTsType(innerTokens, typeAliases, enumKinds, visitedAliases);
                return new ClassifiedType(SemanticKind.Array, ElementType: elem);
            }

            if (genericName is "Record")
            {
                return new ClassifiedType(SemanticKind.Dictionary);
            }

            if (genericName is "Readonly" or "Partial" or "Required" or "NonNullable")
            {
                return ClassifyTsType(innerTokens, typeAliases, enumKinds, visitedAliases);
            }
        }

        // Intersection type: A & B
        var intersectionParts = SplitTopLevel(single, TsTokenKind.Ampersand);
        if (intersectionParts.Count > 1)
        {
            return new ClassifiedType(SemanticKind.Object);
        }

        return new ClassifiedType(SemanticKind.Unknown);
    }

    private static ClassifiedType ResolveNamedTsType(
        string name,
        IReadOnlyDictionary<string, List<TsToken>> typeAliases,
        IReadOnlyDictionary<string, SemanticKind> enumKinds,
        HashSet<string> visitedAliases)
    {
        if (enumKinds.TryGetValue(name, out var enumKind))
        {
            return new ClassifiedType(enumKind, name);
        }

        if (typeAliases.TryGetValue(name, out var aliasTokens) && visitedAliases.Add(name))
        {
            return ClassifyTsType(aliasTokens, typeAliases, enumKinds, visitedAliases);
        }

        return new ClassifiedType(SemanticKind.Object, name);
    }

    private static List<TsToken> UnwrapOuterParens(IReadOnlyList<TsToken> tokens)
    {
        var list = tokens as List<TsToken> ?? tokens.ToList();
        while (list.Count >= 2 &&
               list[0].Kind == TsTokenKind.OpenParen &&
               list[^1].Kind == TsTokenKind.CloseParen)
        {
            var depth = 0;
            var wrapsAll = true;
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].Kind == TsTokenKind.OpenParen)
                {
                    depth++;
                }
                else if (list[i].Kind == TsTokenKind.CloseParen)
                {
                    depth--;
                    if (depth == 0 && i < list.Count - 1)
                    {
                        wrapsAll = false;
                        break;
                    }
                }
            }

            if (!wrapsAll)
            {
                break;
            }

            list = list.GetRange(1, list.Count - 2);
        }

        return list;
    }

    private static List<List<TsToken>> SplitTopLevel(IReadOnlyList<TsToken> tokens, TsTokenKind separator)
    {
        var result = new List<List<TsToken>>();
        var current = new List<TsToken>();
        var paren = 0;
        var brace = 0;
        var bracket = 0;
        var angle = 0;

        foreach (var tok in tokens)
        {
            if (paren == 0 && brace == 0 && bracket == 0 && angle == 0 && tok.Kind == separator)
            {
                if (current.Count > 0)
                {
                    result.Add(current);
                    current = [];
                }
                continue;
            }

            switch (tok.Kind)
            {
                case TsTokenKind.OpenParen: paren++; break;
                case TsTokenKind.CloseParen: if (paren > 0) paren--; break;
                case TsTokenKind.OpenBrace: brace++; break;
                case TsTokenKind.CloseBrace: if (brace > 0) brace--; break;
                case TsTokenKind.OpenBracket: bracket++; break;
                case TsTokenKind.CloseBracket: if (bracket > 0) bracket--; break;
                case TsTokenKind.LessThan: angle++; break;
                case TsTokenKind.GreaterThan: if (angle > 0) angle--; break;
            }

            current.Add(tok);
        }

        if (current.Count > 0)
        {
            result.Add(current);
        }

        return result;
    }

    private static bool AreTypesCompatible(ClassifiedType cs, ClassifiedType ts)
    {
        if (cs.Kind is SemanticKind.Any or SemanticKind.Unknown ||
            ts.Kind is SemanticKind.Any or SemanticKind.Unknown)
        {
            return true;
        }

        if (ts.Kind == SemanticKind.Union && ts.UnionMembers is { Count: > 0 })
        {
            // Every non-null union branch should be compatible with C# type
            return ts.UnionMembers.All(m => AreTypesCompatible(cs, m));
        }

        if (cs.Kind == SemanticKind.Array && ts.Kind == SemanticKind.Array)
        {
            if (cs.ElementType is not null && ts.ElementType is not null)
            {
                return AreTypesCompatible(cs.ElementType, ts.ElementType);
            }
            return true;
        }

        if (cs.Kind == SemanticKind.Array || ts.Kind == SemanticKind.Array)
        {
            return false;
        }

        if (cs.Kind == SemanticKind.Date)
        {
            return ts.Kind is SemanticKind.Date or SemanticKind.String;
        }

        if (ts.Kind == SemanticKind.Date)
        {
            return cs.Kind is SemanticKind.Date or SemanticKind.String;
        }

        if (cs.Kind == SemanticKind.Dictionary)
        {
            return ts.Kind is SemanticKind.Dictionary or SemanticKind.Object;
        }

        if (ts.Kind == SemanticKind.Dictionary)
        {
            return cs.Kind is SemanticKind.Dictionary or SemanticKind.Object;
        }

        if (cs.Kind == SemanticKind.Object && ts.Kind == SemanticKind.Object)
        {
            return true;
        }

        return cs.Kind == ts.Kind;
    }

    // -------------------------------------------------------------------------
    // Token-Based TypeScript Lexical Scanner
    // -------------------------------------------------------------------------

    private enum TsTokenKind
    {
        Identifier,
        StringLiteral,
        NumberLiteral,
        TemplateNoSub,
        TemplateHead,
        TemplateMiddle,
        TemplateTail,
        OpenBrace,
        CloseBrace,
        OpenParen,
        CloseParen,
        OpenBracket,
        CloseBracket,
        LessThan,
        GreaterThan,
        LessOrEqual,
        GreaterOrEqual,
        Arrow,
        Colon,
        Semicolon,
        Comma,
        Dot,
        QuestionDot,
        Spread,
        Question,
        Pipe,
        Ampersand,
        Equals,
        StrictEquals,
        NotEquals,
        Bang,
        Plus,
        Minus,
        Star,
        Slash,
        Percent,
        RegexLiteral,
        Operator,
        EndOfFile
    }

    private sealed record TsToken(
        TsTokenKind Kind,
        string Text,
        string Value,
        int Line,
        int Column);

    private sealed class TsLexer
    {
        private readonly string _src;
        private readonly int _len;
        private readonly bool _isTsx;
        private readonly Stack<int> _templateBraceStack = new();
        private int _pos;
        private int _line = 1;
        private int _col = 1;
        private TsTokenKind? _prevKind;
        private string? _prevText;

        public TsLexer(string source, bool isTsx)
        {
            _src = source ?? string.Empty;
            _len = _src.Length;
            _isTsx = isTsx;
        }

        public List<TsToken> Tokenize()
        {
            var tokens = new List<TsToken>();

            while (!IsAtEnd)
            {
                SkipWhitespaceAndComments();
                if (IsAtEnd)
                {
                    break;
                }

                var tok = ScanToken();
                tokens.Add(tok);
                _prevKind = tok.Kind;
                _prevText = tok.Text;
            }

            tokens.Add(new TsToken(TsTokenKind.EndOfFile, string.Empty, string.Empty, _line, _col));
            return tokens;
        }

        private bool IsAtEnd => _pos >= _len;

        private char Peek(int offset = 0)
        {
            var idx = _pos + offset;
            return idx >= 0 && idx < _len ? _src[idx] : '\0';
        }

        private void Advance()
        {
            if (_pos >= _len)
            {
                return;
            }

            var ch = _src[_pos++];
            if (ch == '\r')
            {
                if (_pos < _len && _src[_pos] == '\n')
                {
                    _pos++;
                }
                _line++;
                _col = 1;
            }
            else if (ch == '\n')
            {
                _line++;
                _col = 1;
            }
            else
            {
                _col++;
            }
        }

        private void SkipWhitespaceAndComments()
        {
            while (!IsAtEnd)
            {
                var ch = Peek();
                if (char.IsWhiteSpace(ch))
                {
                    Advance();
                    continue;
                }

                if (ch == '/' && Peek(1) == '/')
                {
                    Advance();
                    Advance();
                    while (!IsAtEnd && Peek() != '\r' && Peek() != '\n')
                    {
                        Advance();
                    }
                    continue;
                }

                if (ch == '/' && Peek(1) == '*')
                {
                    Advance();
                    Advance();
                    while (!IsAtEnd)
                    {
                        if (Peek() == '*' && Peek(1) == '/')
                        {
                            Advance();
                            Advance();
                            break;
                        }
                        Advance();
                    }
                    continue;
                }

                break;
            }
        }

        private TsToken ScanToken()
        {
            var startLine = _line;
            var startCol = _col;
            var ch = Peek();

            if (ch == '\'' || ch == '"')
            {
                return ScanStringLiteral(ch, startLine, startCol);
            }

            if (ch == '`')
            {
                return ScanTemplateLiteral(isHead: true, startLine, startCol);
            }

            if (ch == '}' && _templateBraceStack.Count > 0)
            {
                var remaining = _templateBraceStack.Pop() - 1;
                if (remaining == 0)
                {
                    return ScanTemplateLiteral(isHead: false, startLine, startCol);
                }

                _templateBraceStack.Push(remaining);
                Advance();
                return new TsToken(TsTokenKind.CloseBrace, "}", "}", startLine, startCol);
            }

            if (ch == '{')
            {
                if (_templateBraceStack.Count > 0)
                {
                    _templateBraceStack.Push(_templateBraceStack.Pop() + 1);
                }
                Advance();
                return new TsToken(TsTokenKind.OpenBrace, "{", "{", startLine, startCol);
            }

            if (ch == '/' && CanStartRegex() && TryScanRegexLiteral(startLine, startCol, out var regexTok))
            {
                return regexTok;
            }

            if (char.IsAsciiDigit(ch) || (ch == '.' && char.IsAsciiDigit(Peek(1))))
            {
                return ScanNumberLiteral(startLine, startCol);
            }

            if (IsIdentifierStart(ch))
            {
                return ScanIdentifier(startLine, startCol);
            }

            return ScanPunctuationOrOperator(startLine, startCol);
        }

        private bool CanStartRegex()
        {
            if (_prevKind is null)
            {
                return true;
            }

            if (_prevKind is TsTokenKind.LessThan && _isTsx)
            {
                return false;
            }

            return _prevKind switch
            {
                TsTokenKind.OpenParen or TsTokenKind.OpenBracket or TsTokenKind.OpenBrace or
                TsTokenKind.Comma or TsTokenKind.Semicolon or TsTokenKind.Colon or
                TsTokenKind.Equals or TsTokenKind.StrictEquals or TsTokenKind.NotEquals or
                TsTokenKind.Arrow or TsTokenKind.Question or TsTokenKind.Pipe or
                TsTokenKind.Ampersand or TsTokenKind.Bang or TsTokenKind.Plus or
                TsTokenKind.Minus or TsTokenKind.Star or TsTokenKind.Slash or
                TsTokenKind.Percent or TsTokenKind.LessOrEqual or TsTokenKind.GreaterOrEqual or
                TsTokenKind.Operator => true,
                TsTokenKind.Identifier => _prevText is "return" or "typeof" or "void" or "delete" or
                    "await" or "yield" or "throw" or "case" or "in" or "of" or "else",
                _ => false
            };
        }

        private bool TryScanRegexLiteral(int startLine, int startCol, out TsToken token)
        {
            var savedPos = _pos;
            var savedLine = _line;
            var savedCol = _col;

            Advance(); // opening /
            var sb = new StringBuilder("/");
            var inClass = false;
            var closed = false;

            while (!IsAtEnd)
            {
                var c = Peek();
                if (c == '\r' || c == '\n')
                {
                    break;
                }

                if (c == '\\')
                {
                    sb.Append(c);
                    Advance();
                    if (!IsAtEnd && Peek() != '\r' && Peek() != '\n')
                    {
                        sb.Append(Peek());
                        Advance();
                    }
                    continue;
                }

                if (c == '[')
                {
                    inClass = true;
                }
                else if (c == ']')
                {
                    inClass = false;
                }
                else if (c == '/' && !inClass)
                {
                    sb.Append('/');
                    Advance();
                    while (!IsAtEnd && char.IsLetter(Peek()))
                    {
                        sb.Append(Peek());
                        Advance();
                    }
                    closed = true;
                    break;
                }

                sb.Append(c);
                Advance();
            }

            if (closed)
            {
                var raw = sb.ToString();
                token = new TsToken(TsTokenKind.RegexLiteral, raw, raw, startLine, startCol);
                return true;
            }

            _pos = savedPos;
            _line = savedLine;
            _col = savedCol;
            token = default!;
            return false;
        }

        private TsToken ScanStringLiteral(char quote, int startLine, int startCol)
        {
            var startPos = _pos;
            Advance(); // opening quote
            var sb = new StringBuilder();

            while (!IsAtEnd)
            {
                var c = Peek();
                if (c == quote)
                {
                    Advance();
                    break;
                }

                // Single/double-quoted strings in JS/TS cannot span unescaped newlines
                if (c == '\r' || c == '\n')
                {
                    break;
                }

                if (c == '\\')
                {
                    Advance();
                    if (!IsAtEnd)
                    {
                        var esc = Peek();
                        if (esc == '\r' || esc == '\n')
                        {
                            Advance();
                            continue;
                        }

                        sb.Append(esc switch
                        {
                            'n' => '\n',
                            'r' => '\r',
                            't' => '\t',
                            '\\' => '\\',
                            '\'' => '\'',
                            '"' => '"',
                            _ => esc
                        });
                        Advance();
                    }
                    continue;
                }

                sb.Append(c);
                Advance();
            }

            var raw = _src[startPos.._pos];
            return new TsToken(TsTokenKind.StringLiteral, raw, sb.ToString(), startLine, startCol);
        }

        private TsToken ScanTemplateLiteral(bool isHead, int startLine, int startCol)
        {
            var startPos = _pos;
            Advance(); // opening ` (when isHead) or closing } (when continuing)
            var sb = new StringBuilder();

            while (!IsAtEnd)
            {
                var c = Peek();
                if (c == '`')
                {
                    Advance();
                    var raw = _src[startPos.._pos];
                    return new TsToken(
                        isHead ? TsTokenKind.TemplateNoSub : TsTokenKind.TemplateTail,
                        raw,
                        sb.ToString(),
                        startLine,
                        startCol);
                }

                if (c == '$' && Peek(1) == '{')
                {
                    Advance(); // $
                    Advance(); // {
                    _templateBraceStack.Push(1);
                    var raw = _src[startPos.._pos];
                    return new TsToken(
                        isHead ? TsTokenKind.TemplateHead : TsTokenKind.TemplateMiddle,
                        raw,
                        sb.ToString(),
                        startLine,
                        startCol);
                }

                if (c == '\\')
                {
                    Advance();
                    if (!IsAtEnd)
                    {
                        var esc = Peek();
                        sb.Append(esc switch
                        {
                            'n' => '\n',
                            'r' => '\r',
                            't' => '\t',
                            _ => esc
                        });
                        Advance();
                    }
                    continue;
                }

                sb.Append(c);
                Advance();
            }

            var eofRaw = _src[startPos.._pos];
            return new TsToken(
                isHead ? TsTokenKind.TemplateNoSub : TsTokenKind.TemplateTail,
                eofRaw,
                sb.ToString(),
                startLine,
                startCol);
        }

        private TsToken ScanNumberLiteral(int startLine, int startCol)
        {
            var startPos = _pos;
            if (Peek() == '0' && Peek(1) is 'x' or 'X' or 'b' or 'B' or 'o' or 'O')
            {
                Advance();
                Advance();
                while (!IsAtEnd && (char.IsAsciiHexDigit(Peek()) || Peek() == '_'))
                {
                    Advance();
                }
            }
            else
            {
                while (!IsAtEnd && (char.IsAsciiDigit(Peek()) || Peek() == '_'))
                {
                    Advance();
                }

                if (Peek() == '.' && char.IsAsciiDigit(Peek(1)))
                {
                    Advance();
                    while (!IsAtEnd && (char.IsAsciiDigit(Peek()) || Peek() == '_'))
                    {
                        Advance();
                    }
                }

                if (Peek() is 'e' or 'E')
                {
                    Advance();
                    if (Peek() is '+' or '-')
                    {
                        Advance();
                    }
                    while (!IsAtEnd && char.IsAsciiDigit(Peek()))
                    {
                        Advance();
                    }
                }
            }

            if (Peek() == 'n')
            {
                Advance();
            }

            var raw = _src[startPos.._pos];
            return new TsToken(TsTokenKind.NumberLiteral, raw, raw, startLine, startCol);
        }

        private TsToken ScanIdentifier(int startLine, int startCol)
        {
            var startPos = _pos;
            Advance();
            while (!IsAtEnd && IsIdentifierPart(Peek()))
            {
                Advance();
            }

            var raw = _src[startPos.._pos];
            return new TsToken(TsTokenKind.Identifier, raw, raw, startLine, startCol);
        }

        private TsToken ScanPunctuationOrOperator(int startLine, int startCol)
        {
            var c = Peek();
            var next = Peek(1);
            var next2 = Peek(2);

            if (c == '.' && next == '.' && next2 == '.')
            {
                Advance(); Advance(); Advance();
                return new TsToken(TsTokenKind.Spread, "...", "...", startLine, startCol);
            }

            if (c == '=' && next == '=' && next2 == '=')
            {
                Advance(); Advance(); Advance();
                return new TsToken(TsTokenKind.StrictEquals, "===", "===", startLine, startCol);
            }

            if (c == '!' && next == '=' && next2 == '=')
            {
                Advance(); Advance(); Advance();
                return new TsToken(TsTokenKind.NotEquals, "!==", "!==", startLine, startCol);
            }

            if (c == '=' && next == '>')
            {
                Advance(); Advance();
                return new TsToken(TsTokenKind.Arrow, "=>", "=>", startLine, startCol);
            }

            if (c == '=' && next == '=')
            {
                Advance(); Advance();
                return new TsToken(TsTokenKind.StrictEquals, "==", "==", startLine, startCol);
            }

            if (c == '!' && next == '=')
            {
                Advance(); Advance();
                return new TsToken(TsTokenKind.NotEquals, "!=", "!=", startLine, startCol);
            }

            if (c == '<' && next == '=')
            {
                Advance(); Advance();
                return new TsToken(TsTokenKind.LessOrEqual, "<=", "<=", startLine, startCol);
            }

            if (c == '>' && next == '=')
            {
                Advance(); Advance();
                return new TsToken(TsTokenKind.GreaterOrEqual, ">=", ">=", startLine, startCol);
            }

            if (c == '?' && next == '.' && !char.IsAsciiDigit(next2))
            {
                Advance(); Advance();
                return new TsToken(TsTokenKind.QuestionDot, "?.", "?.", startLine, startCol);
            }

            if (c == '?' && next == '?')
            {
                Advance(); Advance();
                return new TsToken(TsTokenKind.Operator, "??", "??", startLine, startCol);
            }

            if ((c == '&' && next == '&') || (c == '|' && next == '|'))
            {
                var two = _src.Substring(_pos, 2);
                Advance(); Advance();
                return new TsToken(TsTokenKind.Operator, two, two, startLine, startCol);
            }

            Advance();
            var s = c.ToString();
            var kind = c switch
            {
                '}' => TsTokenKind.CloseBrace,
                '(' => TsTokenKind.OpenParen,
                ')' => TsTokenKind.CloseParen,
                '[' => TsTokenKind.OpenBracket,
                ']' => TsTokenKind.CloseBracket,
                '<' => TsTokenKind.LessThan,
                '>' => TsTokenKind.GreaterThan,
                ':' => TsTokenKind.Colon,
                ';' => TsTokenKind.Semicolon,
                ',' => TsTokenKind.Comma,
                '.' => TsTokenKind.Dot,
                '?' => TsTokenKind.Question,
                '|' => TsTokenKind.Pipe,
                '&' => TsTokenKind.Ampersand,
                '=' => TsTokenKind.Equals,
                '!' => TsTokenKind.Bang,
                '+' => TsTokenKind.Plus,
                '-' => TsTokenKind.Minus,
                '*' => TsTokenKind.Star,
                '/' => TsTokenKind.Slash,
                '%' => TsTokenKind.Percent,
                _ => TsTokenKind.Operator
            };

            return new TsToken(kind, s, s, startLine, startCol);
        }

        private static bool IsIdentifierStart(char c) =>
            c == '_' || c == '$' || char.IsLetter(c);

        private static bool IsIdentifierPart(char c) =>
            c == '_' || c == '$' || char.IsLetterOrDigit(c);
    }

    // -------------------------------------------------------------------------
    // Token-Based TypeScript Parser (Interfaces, Type Aliases, Enums, API Calls)
    // -------------------------------------------------------------------------

    private sealed record ParsedTsProperty(
        TsPropertyInfo Property,
        int LineNumber,
        string SourceLine,
        List<TsToken> TypeTokens);

    private sealed record ParsedTsInterface(
        TsInterfaceInfo Interface,
        List<ParsedTsProperty> Properties);

    private sealed record TsFileParseResult(
        List<ParsedTsInterface> Interfaces,
        List<TsApiCallSite> ApiCalls,
        Dictionary<string, List<TsToken>> TypeAliases,
        Dictionary<string, SemanticKind> EnumKinds);

    private sealed class TsFileAnalyzer
    {
        private readonly string _filePath;
        private readonly IReadOnlyList<TsToken> _tokens;
        private readonly string[] _lines;
        private int _pos;

        private readonly List<ParsedTsInterface> _interfaces = [];
        private readonly List<TsApiCallSite> _apiCalls = [];
        private readonly Dictionary<string, List<TsToken>> _typeAliases = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SemanticKind> _enumKinds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _knownStringVars = new(StringComparer.Ordinal);

        public TsFileAnalyzer(string filePath, IReadOnlyList<TsToken> tokens, string[] lines)
        {
            _filePath = filePath;
            _tokens = tokens;
            _lines = lines;
        }

        public TsFileParseResult Analyze()
        {
            ParseBlock(stopAtCloseBrace: false, enclosingReturnType: null);
            return new TsFileParseResult(_interfaces, _apiCalls, _typeAliases, _enumKinds);
        }

        private TsToken Current => _pos < _tokens.Count ? _tokens[_pos] : _tokens[^1];

        private TsToken Peek(int offset = 0)
        {
            var idx = _pos + offset;
            return idx >= 0 && idx < _tokens.Count ? _tokens[idx] : _tokens[^1];
        }

        private bool IsAtEnd => Current.Kind == TsTokenKind.EndOfFile;

        private string GetLineText(int lineNumber)
        {
            var idx = lineNumber - 1;
            return idx >= 0 && idx < _lines.Length ? _lines[idx].Trim() : string.Empty;
        }

        private void ParseBlock(bool stopAtCloseBrace, string? enclosingReturnType)
        {
            var braceDepth = 0;

            while (!IsAtEnd)
            {
                if (stopAtCloseBrace && Current.Kind == TsTokenKind.CloseBrace && braceDepth == 0)
                {
                    _pos++;
                    return;
                }

                // Top-level or namespace-level declarations (when braceDepth == 0)
                if (braceDepth == 0 && TryParseTypeDeclaration())
                {
                    continue;
                }

                // Function declaration: [export] [async] function name(...) [: Promise<T>] { ... }
                if (TryParseFunctionDeclaration())
                {
                    continue;
                }

                // Variable declaration: const foo = ... (track string URLs, arrow functions, typed response variables)
                if (TryParseVariableStatement(enclosingReturnType))
                {
                    continue;
                }

                // Method/Call expression: fetch(...) or client.get(...)
                if (TryParseHttpCallExpression(enclosingReturnType, expectedFromAssignment: null))
                {
                    continue;
                }

                if (Current.Kind == TsTokenKind.OpenBrace)
                {
                    braceDepth++;
                }
                else if (Current.Kind == TsTokenKind.CloseBrace && braceDepth > 0)
                {
                    braceDepth--;
                }

                _pos++;
            }
        }

        private bool TryParseTypeDeclaration()
        {
            var saved = _pos;

            while (Current.Kind == TsTokenKind.Identifier &&
                   Current.Text is "export" or "default" or "declare")
            {
                _pos++;
            }

            if (Current.Kind == TsTokenKind.Identifier && Current.Text == "interface")
            {
                _pos++;
                if (Current.Kind != TsTokenKind.Identifier)
                {
                    _pos = saved;
                    return false;
                }

                var declLine = Current.Line;
                var name = Current.Text;
                _pos++;

                SkipBalancedAngles();

                // Skip 'extends A, B<C>' until '{'
                while (!IsAtEnd && Current.Kind != TsTokenKind.OpenBrace && Current.Kind != TsTokenKind.Semicolon)
                {
                    _pos++;
                }

                if (Current.Kind == TsTokenKind.OpenBrace)
                {
                    var parsedProps = ParseObjectTypeBody();
                    var iface = new TsInterfaceInfo(
                        name,
                        _filePath,
                        declLine,
                        parsedProps.Select(p => p.Property).ToList());
                    _interfaces.Add(new ParsedTsInterface(iface, parsedProps));
                    return true;
                }

                _pos = saved;
                return false;
            }

            if (Current.Kind == TsTokenKind.Identifier && Current.Text == "type")
            {
                _pos++;
                if (Current.Kind != TsTokenKind.Identifier)
                {
                    _pos = saved;
                    return false;
                }

                var declLine = Current.Line;
                var name = Current.Text;
                _pos++;

                SkipBalancedAngles();

                if (Current.Kind != TsTokenKind.Equals)
                {
                    _pos = saved;
                    return false;
                }
                _pos++; // consume '='

                var rhsTokens = CollectStatementTypeTokens();
                _typeAliases[name] = rhsTokens;

                if (TryExtractObjectBodyTokens(rhsTokens, out var bodyTokens))
                {
                    var bodyParser = new TsFileAnalyzer(_filePath, bodyTokens, _lines);
                    var parsedProps = bodyParser.ParseObjectTypeBody();
                    var iface = new TsInterfaceInfo(
                        name,
                        _filePath,
                        declLine,
                        parsedProps.Select(p => p.Property).ToList());
                    _interfaces.Add(new ParsedTsInterface(iface, parsedProps));
                }

                return true;
            }

            if (Current.Kind == TsTokenKind.Identifier && Current.Text == "enum")
            {
                _pos++;
                if (Current.Kind == TsTokenKind.Identifier)
                {
                    var enumName = Current.Text;
                    _pos++;
                    if (Current.Kind == TsTokenKind.OpenBrace)
                    {
                        var kind = ParseEnumKind();
                        _enumKinds[enumName] = kind;
                        return true;
                    }
                }
            }

            _pos = saved;
            return false;
        }

        private SemanticKind ParseEnumKind()
        {
            _pos++; // '{'
            var hasString = false;
            var hasNumber = false;
            var depth = 1;

            while (!IsAtEnd && depth > 0)
            {
                if (Current.Kind == TsTokenKind.OpenBrace) depth++;
                else if (Current.Kind == TsTokenKind.CloseBrace) depth--;
                else if (Current.Kind == TsTokenKind.Equals)
                {
                    if (Peek(1).Kind == TsTokenKind.StringLiteral) hasString = true;
                    else if (Peek(1).Kind == TsTokenKind.NumberLiteral) hasNumber = true;
                }
                _pos++;
            }

            if (hasString && !hasNumber) return SemanticKind.String;
            if (hasNumber && !hasString) return SemanticKind.Number;
            return !hasString ? SemanticKind.Number : SemanticKind.Any;
        }

        private List<TsToken> CollectStatementTypeTokens()
        {
            var collected = new List<TsToken>();
            var paren = 0;
            var brace = 0;
            var bracket = 0;
            var angle = 0;

            while (!IsAtEnd)
            {
                var tok = Current;
                var atDepthZero = paren == 0 && brace == 0 && bracket == 0 && angle == 0;

                if (atDepthZero && tok.Kind == TsTokenKind.Semicolon)
                {
                    _pos++;
                    break;
                }

                if (atDepthZero && collected.Count > 0)
                {
                    var prev = collected[^1];
                    if (tok.Line > prev.Line &&
                        tok.Kind != TsTokenKind.Pipe &&
                        tok.Kind != TsTokenKind.Ampersand &&
                        prev.Kind != TsTokenKind.Pipe &&
                        prev.Kind != TsTokenKind.Ampersand &&
                        prev.Kind != TsTokenKind.Equals)
                    {
                        break;
                    }
                }

                switch (tok.Kind)
                {
                    case TsTokenKind.OpenParen: paren++; break;
                    case TsTokenKind.CloseParen: if (paren > 0) paren--; break;
                    case TsTokenKind.OpenBrace: brace++; break;
                    case TsTokenKind.CloseBrace: if (brace > 0) brace--; break;
                    case TsTokenKind.OpenBracket: bracket++; break;
                    case TsTokenKind.CloseBracket: if (bracket > 0) bracket--; break;
                    case TsTokenKind.LessThan: angle++; break;
                    case TsTokenKind.GreaterThan: if (angle > 0) angle--; break;
                }

                collected.Add(tok);
                _pos++;

                if (brace == 0 && paren == 0 && bracket == 0 && angle == 0 &&
                    tok.Kind == TsTokenKind.CloseBrace &&
                    Current.Kind != TsTokenKind.Pipe &&
                    Current.Kind != TsTokenKind.Ampersand &&
                    Current.Kind != TsTokenKind.OpenBracket)
                {
                    if (Current.Kind == TsTokenKind.Semicolon)
                    {
                        _pos++;
                    }
                    break;
                }
            }

            return collected;
        }

        private static bool TryExtractObjectBodyTokens(
            List<TsToken> rhsTokens,
            out List<TsToken> bodyTokens)
        {
            bodyTokens = [];
            if (rhsTokens.Count == 0)
            {
                return false;
            }

            // Look for direct `{ ... }`, parenthesized `({ ... })`, `Readonly<{ ... }>`, or intersection `Base & { ... }`
            var parts = SplitTopLevel(rhsTokens, TsTokenKind.Ampersand);
            foreach (var part in parts)
            {
                var unwrapped = UnwrapOuterParens(part);
                if (unwrapped.Count >= 2 &&
                    unwrapped[0].Kind == TsTokenKind.OpenBrace &&
                    unwrapped[^1].Kind == TsTokenKind.CloseBrace)
                {
                    bodyTokens = [.. unwrapped, new TsToken(TsTokenKind.EndOfFile, "", "", unwrapped[^1].Line, 1)];
                    return true;
                }

                if (unwrapped.Count >= 5 &&
                    unwrapped[0].Kind == TsTokenKind.Identifier &&
                    unwrapped[0].Text is "Readonly" or "Partial" or "Required" &&
                    unwrapped[1].Kind == TsTokenKind.LessThan &&
                    unwrapped[^1].Kind == TsTokenKind.GreaterThan)
                {
                    var inner = unwrapped.GetRange(2, unwrapped.Count - 3);
                    if (inner.Count >= 2 &&
                        inner[0].Kind == TsTokenKind.OpenBrace &&
                        inner[^1].Kind == TsTokenKind.CloseBrace)
                    {
                        bodyTokens = [.. inner, new TsToken(TsTokenKind.EndOfFile, "", "", inner[^1].Line, 1)];
                        return true;
                    }
                }
            }

            return false;
        }

        private List<ParsedTsProperty> ParseObjectTypeBody()
        {
            var props = new List<ParsedTsProperty>();
            if (Current.Kind != TsTokenKind.OpenBrace)
            {
                return props;
            }

            _pos++; // consume '{'

            while (!IsAtEnd && Current.Kind != TsTokenKind.CloseBrace)
            {
                if (Current.Kind is TsTokenKind.Semicolon or TsTokenKind.Comma)
                {
                    _pos++;
                    continue;
                }

                // Skip index signatures: [key: string]: T
                if (Current.Kind == TsTokenKind.OpenBracket)
                {
                    SkipMemberUntilDelimiter();
                    continue;
                }

                // Skip call/construct signatures: (...): T or <T>(...): R
                if (Current.Kind is TsTokenKind.OpenParen or TsTokenKind.LessThan)
                {
                    SkipMemberUntilDelimiter();
                    continue;
                }

                // Optional 'readonly' modifier (unless 'readonly' is itself the property name)
                if (Current.Kind == TsTokenKind.Identifier &&
                    Current.Text is "readonly" or "public" or "private" or "protected" &&
                    Peek(1).Kind is not TsTokenKind.Colon and not TsTokenKind.Question)
                {
                    _pos++;
                }

                if (Current.Kind is not TsTokenKind.Identifier and not TsTokenKind.StringLiteral)
                {
                    _pos++;
                    continue;
                }

                var propToken = Current;
                var propName = propToken.Kind == TsTokenKind.StringLiteral ? propToken.Value : propToken.Text;
                var propLine = propToken.Line;
                _pos++;

                // Method signature: foo(...) or foo<T>(...)
                if (Current.Kind is TsTokenKind.OpenParen or TsTokenKind.LessThan)
                {
                    SkipMemberUntilDelimiter();
                    continue;
                }

                var isOptional = false;
                if (Current.Kind == TsTokenKind.Question)
                {
                    isOptional = true;
                    _pos++;
                    if (Current.Kind is TsTokenKind.OpenParen or TsTokenKind.LessThan)
                    {
                        SkipMemberUntilDelimiter();
                        continue;
                    }
                }

                if (Current.Kind != TsTokenKind.Colon)
                {
                    SkipMemberUntilDelimiter();
                    continue;
                }

                _pos++; // consume ':'
                var typeTokens = CollectMemberTypeTokens();
                var allowsNull = CheckAllowsNull(typeTokens);
                var tsTypeText = FormatTypeTokens(typeTokens);

                props.Add(new ParsedTsProperty(
                    new TsPropertyInfo(propName, tsTypeText, isOptional, allowsNull),
                    propLine,
                    GetLineText(propLine),
                    typeTokens));
            }

            if (Current.Kind == TsTokenKind.CloseBrace)
            {
                _pos++;
            }

            return props;
        }

        private List<TsToken> CollectMemberTypeTokens()
        {
            var tokens = new List<TsToken>();
            var paren = 0;
            var brace = 0;
            var bracket = 0;
            var angle = 0;

            while (!IsAtEnd)
            {
                var tok = Current;
                var depthZero = paren == 0 && brace == 0 && bracket == 0 && angle == 0;

                if (depthZero)
                {
                    if (tok.Kind is TsTokenKind.Semicolon or TsTokenKind.Comma)
                    {
                        _pos++;
                        break;
                    }

                    if (tok.Kind == TsTokenKind.CloseBrace)
                    {
                        break;
                    }

                    if (tokens.Count > 0)
                    {
                        var prev = tokens[^1];
                        if (tok.Line > prev.Line &&
                            !ContinuesTypeAcrossNewline(prev.Kind, tok.Kind))
                        {
                            break;
                        }
                    }
                }

                switch (tok.Kind)
                {
                    case TsTokenKind.OpenParen: paren++; break;
                    case TsTokenKind.CloseParen: if (paren > 0) paren--; break;
                    case TsTokenKind.OpenBrace: brace++; break;
                    case TsTokenKind.CloseBrace: if (brace > 0) brace--; break;
                    case TsTokenKind.OpenBracket: bracket++; break;
                    case TsTokenKind.CloseBracket: if (bracket > 0) bracket--; break;
                    case TsTokenKind.LessThan: angle++; break;
                    case TsTokenKind.GreaterThan: if (angle > 0) angle--; break;
                }

                tokens.Add(tok);
                _pos++;
            }

            return tokens;
        }

        private static bool ContinuesTypeAcrossNewline(TsTokenKind prevKind, TsTokenKind nextKind)
        {
            if (prevKind is TsTokenKind.Pipe or TsTokenKind.Ampersand or TsTokenKind.Arrow or TsTokenKind.Colon)
            {
                return true;
            }

            return nextKind is TsTokenKind.Pipe or TsTokenKind.Ampersand or TsTokenKind.Arrow;
        }

        private void SkipMemberUntilDelimiter()
        {
            var paren = 0;
            var brace = 0;
            var bracket = 0;
            var angle = 0;

            while (!IsAtEnd)
            {
                var tok = Current;
                var depthZero = paren == 0 && brace == 0 && bracket == 0 && angle == 0;

                if (depthZero && tok.Kind is TsTokenKind.Semicolon or TsTokenKind.Comma)
                {
                    _pos++;
                    return;
                }

                if (depthZero && tok.Kind == TsTokenKind.CloseBrace)
                {
                    return;
                }

                switch (tok.Kind)
                {
                    case TsTokenKind.OpenParen: paren++; break;
                    case TsTokenKind.CloseParen: if (paren > 0) paren--; break;
                    case TsTokenKind.OpenBrace: brace++; break;
                    case TsTokenKind.CloseBrace: if (brace > 0) brace--; break;
                    case TsTokenKind.OpenBracket: bracket++; break;
                    case TsTokenKind.CloseBracket: if (bracket > 0) bracket--; break;
                    case TsTokenKind.LessThan: angle++; break;
                    case TsTokenKind.GreaterThan: if (angle > 0) angle--; break;
                }

                _pos++;
            }
        }

        private static bool CheckAllowsNull(IReadOnlyList<TsToken> tokens)
        {
            var unwrapped = UnwrapOuterParens(tokens);
            var unionParts = SplitTopLevel(unwrapped, TsTokenKind.Pipe);
            foreach (var part in unionParts)
            {
                var inner = UnwrapOuterParens(part);
                if (inner.Count == 1 && inner[0].Text is "null" or "undefined")
                {
                    return true;
                }
            }

            return false;
        }

        private static string FormatTypeTokens(IReadOnlyList<TsToken> tokens)
        {
            if (tokens.Count == 0)
            {
                return "unknown";
            }

            var sb = new StringBuilder();
            for (var i = 0; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                if (i > 0)
                {
                    var prev = tokens[i - 1];
                    var needsSpace = true;

                    if (prev.Kind is TsTokenKind.OpenParen or TsTokenKind.OpenBracket or TsTokenKind.LessThan or TsTokenKind.Dot ||
                        tok.Kind is TsTokenKind.CloseParen or TsTokenKind.CloseBracket or TsTokenKind.OpenBracket or
                            TsTokenKind.Comma or TsTokenKind.Semicolon or TsTokenKind.Dot or TsTokenKind.LessThan or
                            TsTokenKind.GreaterThan or TsTokenKind.Colon or TsTokenKind.Question)
                    {
                        needsSpace = false;
                    }
                    else if (prev.Kind == TsTokenKind.OpenBrace || tok.Kind == TsTokenKind.CloseBrace)
                    {
                        needsSpace = true;
                    }

                    if (needsSpace)
                    {
                        sb.Append(' ');
                    }
                }

                sb.Append(tok.Text);
            }

            return sb.ToString();
        }

        private bool TryParseFunctionDeclaration()
        {
            var saved = _pos;
            while (Current.Kind == TsTokenKind.Identifier &&
                   Current.Text is "export" or "default" or "async" or "declare")
            {
                _pos++;
            }

            if (Current.Kind != TsTokenKind.Identifier || Current.Text != "function")
            {
                _pos = saved;
                return false;
            }

            _pos++; // 'function'
            if (Current.Kind == TsTokenKind.Star)
            {
                _pos++;
            }

            if (Current.Kind == TsTokenKind.Identifier)
            {
                _pos++; // function name
            }

            SkipBalancedAngles();

            if (Current.Kind != TsTokenKind.OpenParen)
            {
                _pos = saved;
                return false;
            }

            SkipBalancedParens();

            string? returnInterface = null;
            if (Current.Kind == TsTokenKind.Colon)
            {
                _pos++;
                var retTokens = CollectTypeAnnotationBeforeBraceOrArrow();
                returnInterface = ExtractInterfaceNameFromTypeTokens(retTokens);
            }

            if (Current.Kind == TsTokenKind.OpenBrace)
            {
                _pos++; // enter body
                ParseBlock(stopAtCloseBrace: true, enclosingReturnType: returnInterface);
                return true;
            }

            return true;
        }

        private bool TryParseVariableStatement(string? enclosingReturnType)
        {
            if (Current.Kind != TsTokenKind.Identifier || Current.Text is not ("const" or "let" or "var"))
            {
                return false;
            }

            _pos++; // const/let/var
            if (Current.Kind != TsTokenKind.Identifier)
            {
                return true;
            }

            var varName = Current.Text;
            _pos++;

            string? varTypeName = null;
            if (Current.Kind == TsTokenKind.Colon)
            {
                _pos++;
                var typeTokens = CollectTypeBeforeEqualsOrSemicolon();
                varTypeName = ExtractInterfaceNameFromTypeTokens(typeTokens);
            }

            if (Current.Kind != TsTokenKind.Equals)
            {
                return true;
            }

            _pos++; // '='

            // Check arrow function initializer: const fetchFoo = async (...): Promise<Foo> => { ... }
            var arrowSaved = _pos;
            if (TryParseArrowFunctionInitializer(enclosingReturnType))
            {
                return true;
            }
            _pos = arrowSaved;

            // Track simple constant URL variables: const url = `/api/orders/${id}`;
            if (TryExtractStaticOrTemplateUrl(out var resolvedUrl, stopOnCall: true))
            {
                _knownStringVars[varName] = resolvedUrl;
            }

            // Also scan the initializer expression for HTTP calls with varTypeName as fallback expected type!
            var effectiveExpected = varTypeName ?? enclosingReturnType;
            var callsBefore = _apiCalls.Count;
            var initStartPos = _pos;
            ScanInitializerExpressionForCalls(effectiveExpected);

            if (!string.IsNullOrWhiteSpace(varTypeName) &&
                _apiCalls.Count == callsBefore &&
                _apiCalls.Count > 0)
            {
                var lastCall = _apiCalls[^1];
                if (lastCall.FilePath == _filePath &&
                    string.IsNullOrEmpty(lastCall.ExpectedTsInterface) &&
                    Current.Line >= lastCall.LineNumber &&
                    Current.Line - lastCall.LineNumber <= 10)
                {
                    var callsJson = false;
                    for (var k = initStartPos; k < _pos && k < _tokens.Count; k++)
                    {
                        if (_tokens[k].Kind == TsTokenKind.Identifier && _tokens[k].Text == "json")
                        {
                            callsJson = true;
                            break;
                        }
                    }

                    if (callsJson)
                    {
                        _apiCalls[^1] = lastCall with { ExpectedTsInterface = varTypeName };
                    }
                }
            }

            return true;
        }

        private bool TryParseArrowFunctionInitializer(string? outerReturnType)
        {
            var saved = _pos;
            if (Current.Kind == TsTokenKind.Identifier && Current.Text == "async")
            {
                _pos++;
            }

            SkipBalancedAngles();

            if (Current.Kind == TsTokenKind.OpenParen)
            {
                SkipBalancedParens();
            }
            else if (Current.Kind == TsTokenKind.Identifier)
            {
                _pos++;
            }
            else
            {
                _pos = saved;
                return false;
            }

            string? returnInterface = null;
            if (Current.Kind == TsTokenKind.Colon)
            {
                _pos++;
                var retTokens = CollectTypeAnnotationBeforeBraceOrArrow();
                returnInterface = ExtractInterfaceNameFromTypeTokens(retTokens);
            }

            if (Current.Kind != TsTokenKind.Arrow)
            {
                _pos = saved;
                return false;
            }

            _pos++; // '=>'
            var effectiveReturn = returnInterface ?? outerReturnType;

            if (Current.Kind == TsTokenKind.OpenBrace)
            {
                _pos++;
                ParseBlock(stopAtCloseBrace: true, enclosingReturnType: effectiveReturn);
                return true;
            }

            ScanInitializerExpressionForCalls(effectiveReturn);
            return true;
        }

        private void ScanInitializerExpressionForCalls(string? expectedReturnType)
        {
            var paren = 0;
            var brace = 0;
            var bracket = 0;

            while (!IsAtEnd)
            {
                var depthZero = paren == 0 && brace == 0 && bracket == 0;
                if (depthZero && Current.Kind is TsTokenKind.Semicolon or TsTokenKind.CloseBrace)
                {
                    if (Current.Kind == TsTokenKind.Semicolon) _pos++;
                    return;
                }

                if (TryParseHttpCallExpression(expectedReturnType, expectedFromAssignment: expectedReturnType))
                {
                    continue;
                }

                switch (Current.Kind)
                {
                    case TsTokenKind.OpenParen: paren++; break;
                    case TsTokenKind.CloseParen: if (paren > 0) paren--; break;
                    case TsTokenKind.OpenBrace: brace++; break;
                    case TsTokenKind.CloseBrace: if (brace > 0) brace--; break;
                    case TsTokenKind.OpenBracket: bracket++; break;
                    case TsTokenKind.CloseBracket: if (bracket > 0) bracket--; break;
                }

                _pos++;
            }
        }

        private bool TryParseHttpCallExpression(string? enclosingReturnType, string? expectedFromAssignment)
        {
            var saved = _pos;

            // Pattern 1: fetch(...) or window.fetch(...) or globalThis.fetch(...)
            var isWindowFetch = Current.Kind == TsTokenKind.Identifier &&
                                Current.Text is "window" or "globalThis" &&
                                Peek(1).Kind is TsTokenKind.Dot or TsTokenKind.QuestionDot &&
                                Peek(2).Kind == TsTokenKind.Identifier &&
                                Peek(2).Text == "fetch";

            var isDirectFetch = Current.Kind == TsTokenKind.Identifier && Current.Text == "fetch";

            if (isDirectFetch || isWindowFetch)
            {
                var callLine = Current.Line;
                if (isWindowFetch) _pos += 2;
                _pos++; // 'fetch'

                string? explicitGeneric = null;
                if (Current.Kind == TsTokenKind.LessThan)
                {
                    var genTokens = CollectBalancedAngles();
                    explicitGeneric = ExtractInterfaceNameFromTypeTokens(genTokens);
                }

                if (Current.Kind != TsTokenKind.OpenParen)
                {
                    _pos = saved;
                    return false;
                }

                var args = ParseCallArguments();
                if (args.Count > 0 && TryResolveUrlArgument(args[0], out var normalizedRoute))
                {
                    var method = "GET";
                    if (args.Count > 1)
                    {
                        var detectedMethod = ExtractMethodFromOptionsObject(args[1]);
                        if (detectedMethod is not null)
                        {
                            method = detectedMethod;
                        }
                    }

                    // Look ahead for `.then(... as T)` or `as T` cast on expression, or enclosing return type
                    var castType = TryPeekTrailingAsCast();
                    var expectedInterface = explicitGeneric ?? castType ?? expectedFromAssignment ?? enclosingReturnType;

                    _apiCalls.Add(new TsApiCallSite(
                        method,
                        normalizedRoute,
                        expectedInterface,
                        _filePath,
                        callLine));
                    return true;
                }

                _pos = saved;
                return false;
            }

            // Pattern 2: client.get<T>(url, ...) / axios.post<T>(url, ...) / axios<T>({ method, url })
            if (Current.Kind == TsTokenKind.Identifier &&
                Peek(1).Kind is TsTokenKind.Dot or TsTokenKind.QuestionDot &&
                Peek(2).Kind == TsTokenKind.Identifier &&
                HttpMethodVerbs.Contains(Peek(2).Text))
            {
                var receiverName = Current.Text;
                var verb = Peek(2).Text;
                var callLine = Current.Line;

                _pos += 3; // receiver . verb
                string? explicitGeneric = null;
                if (Current.Kind == TsTokenKind.LessThan)
                {
                    var genTokens = CollectBalancedAngles();
                    explicitGeneric = ExtractInterfaceNameFromTypeTokens(genTokens);
                }

                if (Current.Kind == TsTokenKind.OpenParen)
                {
                    var args = ParseCallArguments();
                    if (args.Count > 0)
                    {
                        string? normalizedRoute = null;
                        var method = verb.Equals("request", StringComparison.OrdinalIgnoreCase)
                            ? "GET"
                            : verb.ToUpperInvariant();

                        if (TryResolveUrlArgument(args[0], out var urlRoute))
                        {
                            var looksLikeHttp = HttpClientObjectNames.Contains(receiverName) ||
                                                urlRoute.StartsWith('/') ||
                                                args[0].Any(t => t.Value.Contains("http://", StringComparison.OrdinalIgnoreCase) ||
                                                                 t.Value.Contains("https://", StringComparison.OrdinalIgnoreCase) ||
                                                                 t.Value.StartsWith('/'));
                            if (looksLikeHttp)
                            {
                                normalizedRoute = urlRoute;
                            }
                        }
                        else if (HttpClientObjectNames.Contains(receiverName) && args[0].Count > 0 && args[0][0].Kind == TsTokenKind.OpenBrace)
                        {
                            normalizedRoute = ExtractUrlFromOptionsObject(args[0]);
                            method = ExtractMethodFromOptionsObject(args[0]) ?? method;
                        }

                        if (!string.IsNullOrWhiteSpace(normalizedRoute))
                        {
                            var castType = TryPeekTrailingAsCast();
                            var expectedInterface = explicitGeneric ?? castType ?? expectedFromAssignment ?? enclosingReturnType;
                            _apiCalls.Add(new TsApiCallSite(
                                method,
                                normalizedRoute,
                                expectedInterface,
                                _filePath,
                                callLine));
                            return true;
                        }
                    }
                }

                _pos = saved;
                return false;
            }

            // Pattern 3: axios({ method: 'POST', url: '/api/...' })
            if (Current.Kind == TsTokenKind.Identifier &&
                Current.Text.Equals("axios", StringComparison.OrdinalIgnoreCase))
            {
                var callLine = Current.Line;
                _pos++;
                string? explicitGeneric = null;
                if (Current.Kind == TsTokenKind.LessThan)
                {
                    explicitGeneric = ExtractInterfaceNameFromTypeTokens(CollectBalancedAngles());
                }

                if (Current.Kind == TsTokenKind.OpenParen)
                {
                    var args = ParseCallArguments();
                    if (args.Count > 0 && TryResolveUrlArgument(args[0], out var directUrl))
                    {
                        var method = args.Count > 1 ? ExtractMethodFromOptionsObject(args[1]) ?? "GET" : "GET";
                        _apiCalls.Add(new TsApiCallSite(method, directUrl, explicitGeneric ?? expectedFromAssignment ?? enclosingReturnType, _filePath, callLine));
                        return true;
                    }

                    if (args.Count > 0 && args[0].Count > 0 && args[0][0].Kind == TsTokenKind.OpenBrace)
                    {
                        var url = ExtractUrlFromOptionsObject(args[0]);
                        var method = ExtractMethodFromOptionsObject(args[0]) ?? "GET";
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            _apiCalls.Add(new TsApiCallSite(method, url, explicitGeneric ?? expectedFromAssignment ?? enclosingReturnType, _filePath, callLine));
                            return true;
                        }
                    }
                }

                _pos = saved;
                return false;
            }

            // Pattern 4: `(await response.json()) as OrderSummary` inside a function where fetch() was called earlier!
            if (Current.Kind == TsTokenKind.Identifier && Current.Text == "as" && _apiCalls.Count > 0)
            {
                var lastCall = _apiCalls[^1];
                if (lastCall.FilePath == _filePath &&
                    Current.Line >= lastCall.LineNumber &&
                    Current.Line - lastCall.LineNumber <= 10 &&
                    string.IsNullOrEmpty(lastCall.ExpectedTsInterface))
                {
                    var castSaved = _pos;
                    _pos++;
                    var castTokens = CollectSimpleTypeReference();
                    var castInterface = ExtractInterfaceNameFromTypeTokens(castTokens);
                    if (!string.IsNullOrWhiteSpace(castInterface))
                    {
                        _apiCalls[^1] = lastCall with { ExpectedTsInterface = castInterface };
                        return true;
                    }
                    _pos = castSaved;
                }
            }

            return false;
        }

        private string? TryPeekTrailingAsCast()
        {
            if (Current.Kind == TsTokenKind.Identifier && Current.Text == "as")
            {
                var saved = _pos;
                _pos++;
                var tokens = CollectSimpleTypeReference();
                var iface = ExtractInterfaceNameFromTypeTokens(tokens);
                _pos = saved;
                return iface;
            }

            return null;
        }

        private List<TsToken> CollectSimpleTypeReference()
        {
            var list = new List<TsToken>();
            var angle = 0;

            while (!IsAtEnd)
            {
                var tok = Current;
                if (angle == 0 && tok.Kind is TsTokenKind.Semicolon or TsTokenKind.Comma or
                    TsTokenKind.CloseParen or TsTokenKind.CloseBrace or TsTokenKind.Dot)
                {
                    break;
                }

                if (tok.Kind == TsTokenKind.LessThan) angle++;
                else if (tok.Kind == TsTokenKind.GreaterThan && angle > 0) angle--;

                list.Add(tok);
                _pos++;

                if (angle == 0 && tok.Kind is TsTokenKind.Identifier or TsTokenKind.GreaterThan or TsTokenKind.CloseBracket)
                {
                    if (Current.Kind is not TsTokenKind.LessThan and not TsTokenKind.OpenBracket and not TsTokenKind.Pipe)
                    {
                        break;
                    }
                }
            }

            return list;
        }

        private List<List<TsToken>> ParseCallArguments()
        {
            var args = new List<List<TsToken>>();
            if (Current.Kind != TsTokenKind.OpenParen)
            {
                return args;
            }

            _pos++; // '('
            var currentArg = new List<TsToken>();
            var paren = 0;
            var brace = 0;
            var bracket = 0;

            while (!IsAtEnd)
            {
                var tok = Current;
                if (paren == 0 && brace == 0 && bracket == 0)
                {
                    if (tok.Kind == TsTokenKind.CloseParen)
                    {
                        if (currentArg.Count > 0) args.Add(currentArg);
                        _pos++;
                        return args;
                    }

                    if (tok.Kind == TsTokenKind.Comma)
                    {
                        args.Add(currentArg);
                        currentArg = [];
                        _pos++;
                        continue;
                    }
                }

                switch (tok.Kind)
                {
                    case TsTokenKind.OpenParen: paren++; break;
                    case TsTokenKind.CloseParen: if (paren > 0) paren--; break;
                    case TsTokenKind.OpenBrace: brace++; break;
                    case TsTokenKind.CloseBrace: if (brace > 0) brace--; break;
                    case TsTokenKind.OpenBracket: bracket++; break;
                    case TsTokenKind.CloseBracket: if (bracket > 0) bracket--; break;
                }

                currentArg.Add(tok);
                _pos++;
            }

            if (currentArg.Count > 0)
            {
                args.Add(currentArg);
            }

            return args;
        }

        private bool TryResolveUrlArgument(IReadOnlyList<TsToken> tokens, out string normalizedRoute)
        {
            normalizedRoute = string.Empty;
            if (tokens.Count == 0)
            {
                return false;
            }

            // Case 1: Single variable referencing known static/template URL
            if (tokens.Count == 1 && tokens[0].Kind == TsTokenKind.Identifier)
            {
                if (_knownStringVars.TryGetValue(tokens[0].Text, out var known))
                {
                    normalizedRoute = NormalizeRouteString(known);
                    return true;
                }
                return false;
            }

            // Case 2: String literal or TemplateNoSub
            if (tokens.Count == 1 && tokens[0].Kind is TsTokenKind.StringLiteral or TsTokenKind.TemplateNoSub)
            {
                normalizedRoute = NormalizeRouteString(tokens[0].Value);
                return normalizedRoute.Length > 0;
            }

            // Case 3: Template literal with interpolations: TemplateHead ... TemplateMiddle ... TemplateTail
            if (tokens[0].Kind == TsTokenKind.TemplateHead)
            {
                var sb = new StringBuilder();
                var i = 0;
                var firstChunk = tokens[0].Value;
                sb.Append(firstChunk);
                i++;

                while (i < tokens.Count)
                {
                    var exprTokens = new List<TsToken>();
                    var braceDepth = 0;
                    while (i < tokens.Count)
                    {
                        var t = tokens[i];
                        if (braceDepth == 0 && t.Kind is TsTokenKind.TemplateMiddle or TsTokenKind.TemplateTail)
                        {
                            break;
                        }

                        if (t.Kind == TsTokenKind.OpenBrace) braceDepth++;
                        else if (t.Kind == TsTokenKind.CloseBrace && braceDepth > 0) braceDepth--;

                        exprTokens.Add(t);
                        i++;
                    }

                    var paramName = ExtractParamNameFromInterpolation(exprTokens);
                    var nextChunk = i < tokens.Count ? tokens[i].Value : string.Empty;

                    // If template starts with `${API_BASE_URL}/api/...`, omit the base URL prefix
                    var isLeadingBaseUrl = sb.Length == 0 &&
                                           nextChunk.StartsWith('/') &&
                                           BaseUrlVarHints.Any(h => paramName.Contains(h, StringComparison.OrdinalIgnoreCase));
                    if (!isLeadingBaseUrl)
                    {
                        sb.Append('{').Append(paramName).Append('}');
                    }

                    if (i < tokens.Count)
                    {
                        sb.Append(nextChunk);
                        if (tokens[i].Kind == TsTokenKind.TemplateTail)
                        {
                            break;
                        }
                        i++;
                    }
                }

                normalizedRoute = NormalizeRouteString(sb.ToString());
                return normalizedRoute.Length > 0;
            }

            // Case 4: Concatenation using '+' (e.g. '/api/orders/' + id + '/items')
            if (tokens.Any(t => t.Kind == TsTokenKind.Plus))
            {
                var parts = SplitTopLevel(tokens, TsTokenKind.Plus);
                var sb = new StringBuilder();
                foreach (var part in parts)
                {
                    if (part.Count == 1 && part[0].Kind is TsTokenKind.StringLiteral or TsTokenKind.TemplateNoSub)
                    {
                        sb.Append(part[0].Value);
                    }
                    else
                    {
                        var paramName = ExtractParamNameFromInterpolation(part);
                        if (!(sb.Length == 0 && BaseUrlVarHints.Any(h => paramName.Contains(h, StringComparison.OrdinalIgnoreCase))))
                        {
                            sb.Append('{').Append(paramName).Append('}');
                        }
                    }
                }

                var raw = sb.ToString();
                if (raw.Contains('/'))
                {
                    normalizedRoute = NormalizeRouteString(raw);
                    return normalizedRoute.Length > 0;
                }
            }

            return false;
        }

        private bool TryExtractStaticOrTemplateUrl(out string url, bool stopOnCall)
        {
            var saved = _pos;
            var collected = new List<TsToken>();
            var paren = 0;

            while (!IsAtEnd)
            {
                if (paren == 0 && Current.Kind is TsTokenKind.Semicolon or TsTokenKind.CloseBrace or TsTokenKind.Comma)
                {
                    break;
                }

                if (stopOnCall && paren == 0 && Current.Kind == TsTokenKind.OpenParen)
                {
                    _pos = saved;
                    url = string.Empty;
                    return false;
                }

                if (Current.Kind == TsTokenKind.OpenParen) paren++;
                else if (Current.Kind == TsTokenKind.CloseParen && paren > 0) paren--;

                collected.Add(Current);
                _pos++;
            }

            if (TryResolveUrlArgument(collected, out url))
            {
                return true;
            }

            _pos = saved;
            url = string.Empty;
            return false;
        }

        private static string ExtractParamNameFromInterpolation(IReadOnlyList<TsToken> exprTokens)
        {
            // Look for trailing identifier (e.g. `order.id` -> `id`, `id` -> `id`)
            for (var i = exprTokens.Count - 1; i >= 0; i--)
            {
                if (exprTokens[i].Kind == TsTokenKind.Identifier)
                {
                    return exprTokens[i].Text;
                }
            }

            return "param";
        }

        private static string? ExtractMethodFromOptionsObject(IReadOnlyList<TsToken> tokens)
        {
            for (var i = 0; i < tokens.Count - 2; i++)
            {
                if (tokens[i].Kind == TsTokenKind.Identifier &&
                    tokens[i].Text == "method" &&
                    tokens[i + 1].Kind == TsTokenKind.Colon &&
                    tokens[i + 2].Kind is TsTokenKind.StringLiteral or TsTokenKind.TemplateNoSub)
                {
                    return tokens[i + 2].Value.Trim().ToUpperInvariant();
                }
            }

            return null;
        }

        private string? ExtractUrlFromOptionsObject(IReadOnlyList<TsToken> tokens)
        {
            for (var i = 0; i < tokens.Count - 2; i++)
            {
                if (tokens[i].Kind == TsTokenKind.Identifier &&
                    tokens[i].Text == "url" &&
                    tokens[i + 1].Kind == TsTokenKind.Colon)
                {
                    var valTokens = new List<TsToken>();
                    for (var j = i + 2; j < tokens.Count; j++)
                    {
                        if (tokens[j].Kind is TsTokenKind.Comma or TsTokenKind.CloseBrace)
                        {
                            break;
                        }
                        valTokens.Add(tokens[j]);
                    }

                    if (TryResolveUrlArgument(valTokens, out var resolved))
                    {
                        return resolved;
                    }
                }
            }

            return null;
        }

        private List<TsToken> CollectTypeAnnotationBeforeBraceOrArrow()
        {
            var collected = new List<TsToken>();
            var paren = 0;
            var angle = 0;
            var bracket = 0;

            while (!IsAtEnd)
            {
                var tok = Current;
                var depthZero = paren == 0 && angle == 0 && bracket == 0;
                if (depthZero && tok.Kind is TsTokenKind.OpenBrace or TsTokenKind.Arrow or TsTokenKind.Semicolon)
                {
                    break;
                }

                switch (tok.Kind)
                {
                    case TsTokenKind.OpenParen: paren++; break;
                    case TsTokenKind.CloseParen: if (paren > 0) paren--; break;
                    case TsTokenKind.LessThan: angle++; break;
                    case TsTokenKind.GreaterThan: if (angle > 0) angle--; break;
                    case TsTokenKind.OpenBracket: bracket++; break;
                    case TsTokenKind.CloseBracket: if (bracket > 0) bracket--; break;
                }

                collected.Add(tok);
                _pos++;
            }

            return collected;
        }

        private List<TsToken> CollectTypeBeforeEqualsOrSemicolon()
        {
            var collected = new List<TsToken>();
            var paren = 0;
            var brace = 0;
            var bracket = 0;
            var angle = 0;

            while (!IsAtEnd)
            {
                var tok = Current;
                var depthZero = paren == 0 && brace == 0 && bracket == 0 && angle == 0;
                if (depthZero && tok.Kind is TsTokenKind.Equals or TsTokenKind.Semicolon)
                {
                    break;
                }

                switch (tok.Kind)
                {
                    case TsTokenKind.OpenParen: paren++; break;
                    case TsTokenKind.CloseParen: if (paren > 0) paren--; break;
                    case TsTokenKind.OpenBrace: brace++; break;
                    case TsTokenKind.CloseBrace: if (brace > 0) brace--; break;
                    case TsTokenKind.OpenBracket: bracket++; break;
                    case TsTokenKind.CloseBracket: if (bracket > 0) bracket--; break;
                    case TsTokenKind.LessThan: angle++; break;
                    case TsTokenKind.GreaterThan: if (angle > 0) angle--; break;
                }

                collected.Add(tok);
                _pos++;
            }

            return collected;
        }

        private string? ExtractInterfaceNameFromTypeTokens(IReadOnlyList<TsToken> tokens)
        {
            if (tokens.Count == 0)
            {
                return null;
            }

            var current = UnwrapOuterParens(tokens);
            while (current.Count > 0)
            {
                // Strip '| null' / '| undefined'
                var unionParts = SplitTopLevel(current, TsTokenKind.Pipe);
                if (unionParts.Count > 1)
                {
                    var nonNull = unionParts
                        .Where(p => !(p.Count == 1 && p[0].Text is "null" or "undefined" or "void"))
                        .ToList();
                    if (nonNull.Count == 1)
                    {
                        current = UnwrapOuterParens(nonNull[0]);
                        continue;
                    }
                    return null;
                }

                // Strip trailing `[]`
                if (current.Count >= 3 &&
                    current[^2].Kind == TsTokenKind.OpenBracket &&
                    current[^1].Kind == TsTokenKind.CloseBracket)
                {
                    current = current.GetRange(0, current.Count - 2);
                    continue;
                }

                // Unwrap generic wrapper like Promise<OrderSummary> / Array<OrderSummary>
                if (current.Count >= 4 &&
                    current[0].Kind == TsTokenKind.Identifier &&
                    WrapperReturnTypes.Contains(current[0].Text) &&
                    current[1].Kind == TsTokenKind.LessThan &&
                    current[^1].Kind == TsTokenKind.GreaterThan)
                {
                    current = UnwrapOuterParens(current.GetRange(2, current.Count - 3));
                    continue;
                }

                break;
            }

            if (current.Count == 1 &&
                current[0].Kind == TsTokenKind.Identifier &&
                !PrimitiveOrIgnoredTypes.Contains(current[0].Text))
            {
                return current[0].Text;
            }

            return null;
        }

        private void SkipBalancedAngles()
        {
            if (Current.Kind != TsTokenKind.LessThan)
            {
                return;
            }

            var depth = 0;
            while (!IsAtEnd)
            {
                if (Current.Kind == TsTokenKind.LessThan) depth++;
                else if (Current.Kind == TsTokenKind.GreaterThan)
                {
                    depth--;
                    _pos++;
                    if (depth == 0) return;
                    continue;
                }
                _pos++;
            }
        }

        private List<TsToken> CollectBalancedAngles()
        {
            var list = new List<TsToken>();
            if (Current.Kind != TsTokenKind.LessThan)
            {
                return list;
            }

            _pos++; // '<'
            var depth = 1;
            while (!IsAtEnd && depth > 0)
            {
                if (Current.Kind == TsTokenKind.LessThan)
                {
                    depth++;
                }
                else if (Current.Kind == TsTokenKind.GreaterThan)
                {
                    depth--;
                    if (depth == 0)
                    {
                        _pos++;
                        break;
                    }
                }

                list.Add(Current);
                _pos++;
            }

            return list;
        }

        private void SkipBalancedParens()
        {
            if (Current.Kind != TsTokenKind.OpenParen)
            {
                return;
            }

            var depth = 0;
            while (!IsAtEnd)
            {
                if (Current.Kind == TsTokenKind.OpenParen) depth++;
                else if (Current.Kind == TsTokenKind.CloseParen)
                {
                    depth--;
                    _pos++;
                    if (depth == 0) return;
                    continue;
                }
                _pos++;
            }
        }
    }
}
