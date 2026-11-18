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

    private static readonly HashSet<string> NonHttpObjectNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "map",
        "set",
        "weakmap",
        "weakset",
        "headers",
        "searchparams",
        "urlsearchparams",
        "params",
        "queryparams",
        "formdata",
        "cache",
        "caches",
        "storage",
        "localstorage",
        "sessionstorage",
        "reflect",
        "cookies",
        "store",
        "dict",
        "dictionary"
    };

    private static readonly string[] NonHttpReceiverSuffixes =
    [
        "Map",
        "Cache",
        "Set",
        "Store",
        "Storage",
        "Headers",
        "Params",
        "Dict",
        "Dictionary",
        "Registry",
        "Lookup",
        "Config",
        "Options",
        "Settings",
        "Cookies",
        "Bucket",
        "Queue",
        "Stack",
        "Pool",
        "Bag"
    ];

    private static readonly HashSet<string> NonHttpTypeNames = new(StringComparer.Ordinal)
    {
        "Map",
        "WeakMap",
        "ReadonlyMap",
        "Set",
        "WeakSet",
        "ReadonlySet",
        "Headers",
        "URLSearchParams",
        "FormData",
        "Storage",
        "Cache",
        "CacheStorage"
    };

    private static bool IsLikelyNonHttpReceiverName(string receiverName)
    {
        if (NonHttpObjectNames.Contains(receiverName))
        {
            return true;
        }

        foreach (var suffix in NonHttpReceiverSuffixes)
        {
            if (receiverName.Length > suffix.Length &&
                receiverName.EndsWith(suffix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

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
        "AxiosResponse",
        "HttpResponse",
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
        "backend",
        "prefix",
        "root",
        "gateway",
        "basepath"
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
        var typeAliases = new Dictionary<string, TsTypeAliasDef>(StringComparer.Ordinal);
        var enumKinds = new Dictionary<string, SemanticKind>(StringComparer.Ordinal);
        var csharpEnums = RoslynEngine.DapperSchemaAnalyzer.ExtractEnumNames(repoPath);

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

        parsedInterfaces = ExpandTsInheritance(parsedInterfaces);

        var interfaces = parsedInterfaces.Select(p => p.Interface).ToList();
        var issues = CompareCrossStackContracts(
            parsedInterfaces,
            allApiCalls,
            csharpDtos,
            endpoints,
            typeAliases,
            enumKinds,
            csharpEnums);

        return new TsRepoAnalysis(interfaces, allApiCalls, issues);
    }

    private static List<ParsedTsInterface> ExpandTsInheritance(List<ParsedTsInterface> parsedInterfaces)
    {
        var byName = new Dictionary<string, List<ParsedTsInterface>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in parsedInterfaces)
        {
            AddToMultiMap(byName, p.Interface.Name, p);
        }

        List<ParsedTsProperty> ResolveProps(ParsedTsInterface item, HashSet<string> visiting)
        {
            if (item.BaseNames.Count == 0 || !visiting.Add(item.Interface.Name))
            {
                return item.Properties;
            }

            try
            {
                var merged = new List<ParsedTsProperty>(item.Properties);
                var seen = new HashSet<string>(item.Properties.Select(p => p.Property.Name), StringComparer.OrdinalIgnoreCase);

                foreach (var baseName in item.BaseNames)
                {
                    if (!byName.TryGetValue(baseName, out var baseList) || baseList.Count == 0)
                    {
                        continue;
                    }

                    var preferredBase = baseList.FirstOrDefault(b =>
                        string.Equals(b.Interface.FilePath, item.Interface.FilePath, StringComparison.OrdinalIgnoreCase)) ?? baseList[0];

                    foreach (var inherited in ResolveProps(preferredBase, visiting))
                    {
                        if (seen.Add(inherited.Property.Name))
                        {
                            merged.Add(inherited);
                        }
                    }
                }

                return merged;
            }
            finally
            {
                visiting.Remove(item.Interface.Name);
            }
        }

        var expanded = new List<ParsedTsInterface>(parsedInterfaces.Count);
        foreach (var item in parsedInterfaces)
        {
            if (item.BaseNames.Count == 0)
            {
                expanded.Add(item);
                continue;
            }

            var mergedProps = ResolveProps(item, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            var updatedIface = item.Interface with
            {
                Properties = mergedProps.Select(p => p.Property).ToList()
            };
            expanded.Add(item with { Interface = updatedIface, Properties = mergedProps });
        }

        return expanded;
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
        IReadOnlyDictionary<string, TsTypeAliasDef> typeAliases,
        IReadOnlyDictionary<string, SemanticKind> enumKinds,
        IReadOnlySet<string> csharpEnums)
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

        // 1. Route binding: TsApiCallSite.NormalizedRoute == AspNetEndpointInfo.RouteTemplate (and matching HttpMethod) -> ResponseDtoType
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

            var sameFileTs = candidateTsList
                .Where(t => string.Equals(t.Interface.FilePath, call.FilePath, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var targetTsList = sameFileTs.Count > 0 ? sameFileTs : candidateTsList;

            var matchingEndpoints = endpoints
                .Where(ep => RoutesMatch(call.NormalizedRoute, ep.RouteTemplate) &&
                             (string.IsNullOrWhiteSpace(call.HttpMethod) ||
                              string.IsNullOrWhiteSpace(ep.HttpMethod) ||
                              string.Equals(ep.HttpMethod, call.HttpMethod, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(ep => RouteSpecificityScore(call.NormalizedRoute, ep.RouteTemplate))
                .ToList();

            foreach (var ep in matchingEndpoints)
            {
                var dtoName = UnwrapCSharpTypeName(ep.ResponseDtoType);
                if (string.IsNullOrWhiteSpace(dtoName))
                {
                    continue;
                }

                var matchedDto = ResolveCSharpDto(
                    dtoName,
                    dtosByExactName,
                    dtosByNormalizedName,
                    targetTsList[0]);
                if (matchedDto is null)
                {
                    continue;
                }

                foreach (var tsIf in targetTsList)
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
                            csharpEnums,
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
                    csharpEnums,
                    issues);
            }
        }

        return issues;
    }

    private static CSharpDtoInfo? ResolveCSharpDto(
        string name,
        IReadOnlyDictionary<string, List<CSharpDtoInfo>> byExact,
        IReadOnlyDictionary<string, List<CSharpDtoInfo>> byNormalized,
        ParsedTsInterface? targetTs = null)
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

        var ltIdx = name.IndexOf('<');
        var gtIdx = name.LastIndexOf('>');
        if (ltIdx > 0 && gtIdx > ltIdx)
        {
            var outerName = name[..ltIdx].Trim();
            var outerDto = ResolveCSharpDto(outerName, byExact, byNormalized);

            var innerRaw = name[(ltIdx + 1)..gtIdx].Trim();
            var unwrappedInner = UnwrapCSharpTypeName(innerRaw);
            CSharpDtoInfo? innerDto = null;
            if (!string.IsNullOrWhiteSpace(unwrappedInner) &&
                !string.Equals(unwrappedInner, name, StringComparison.Ordinal))
            {
                innerDto = ResolveCSharpDto(unwrappedInner, byExact, byNormalized, targetTs);
            }

            if (outerDto is not null && innerDto is not null && targetTs is not null)
            {
                var tsNorm = NormalizeContractName(targetTs.Interface.Name);
                if (string.Equals(tsNorm, NormalizeContractName(innerDto.Name), StringComparison.OrdinalIgnoreCase))
                {
                    return innerDto;
                }
                if (string.Equals(tsNorm, NormalizeContractName(outerDto.Name), StringComparison.OrdinalIgnoreCase))
                {
                    return outerDto;
                }

                var outerOverlap = targetTs.Properties.Count(p => FindMatchingCSharpProperty(p.Property.Name, outerDto.Properties) is not null);
                var innerOverlap = targetTs.Properties.Count(p => FindMatchingCSharpProperty(p.Property.Name, innerDto.Properties) is not null);
                return innerOverlap > outerOverlap ? innerDto : outerDto;
            }

            return outerDto ?? innerDto;
        }

        return null;
    }

    private static void ValidateInterfaceAgainstDto(
        ParsedTsInterface parsedTs,
        CSharpDtoInfo dto,
        IReadOnlyDictionary<string, List<CSharpDtoInfo>> dtosByNormalizedName,
        IReadOnlyDictionary<string, TsTypeAliasDef> typeAliases,
        IReadOnlyDictionary<string, SemanticKind> enumKinds,
        IReadOnlySet<string> csharpEnums,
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
            var allowsNull = tsProp.AllowsNull ||
                             TsFileAnalyzer.CheckAllowsNullWithAliases(
                                 tsPropMeta.TypeTokens,
                                 typeAliases,
                                 new HashSet<string>(StringComparer.Ordinal));
            var tsAllowsNullOrOptional = allowsNull || tsProp.IsOptional;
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
            var csTypeInfo = ClassifyCSharpType(csProp.TypeName, dtosByNormalizedName, csharpEnums);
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
        // Exclude [JsonIgnore] properties since they are never serialized to JSON.
        var serializable = csProperties.Where(p => !p.IsJsonIgnored).ToList();

        // 1. Exact Ordinal match on serialized JSON name ([JsonPropertyName] or C# Name)
        foreach (var p in serializable)
        {
            var effectiveName = p.JsonName ?? p.Name;
            if (string.Equals(effectiveName, tsName, StringComparison.Ordinal))
            {
                return p;
            }
        }

        // 2. Case-insensitive match on effective JSON name
        foreach (var p in serializable)
        {
            var effectiveName = p.JsonName ?? p.Name;
            if (string.Equals(effectiveName, tsName, StringComparison.OrdinalIgnoreCase))
            {
                return p;
            }
        }

        // 3. Normalized underscore-insensitive match on effective JSON name (only when JsonName wasn't explicitly pinned, or on JsonName too)
        var normalizedTs = NormalizeIdentifier(tsName);
        foreach (var p in serializable)
        {
            var effectiveName = p.JsonName ?? p.Name;
            if (string.Equals(NormalizeIdentifier(effectiveName), normalizedTs, StringComparison.OrdinalIgnoreCase))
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
        var ltIdx = current.IndexOf('<');
        var dotScope = ltIdx >= 0 ? current[..ltIdx] : current;
        var dotIdx = dotScope.LastIndexOf('.');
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
                    "Collection" or "HashSet" or "Nullable" or
                    "ImmutableArray" or "ImmutableList" or "ImmutableHashSet" or "ImmutableSortedSet" or
                    "IReadOnlySet" or "ReadOnlyCollection" or "ConcurrentBag" or "SortedSet" or
                    "LinkedList" or "Queue" or "Stack")
                {
                    current = current[(ltIdx + 1)..gtIdx].Trim().TrimEnd('?');
                    continue;
                }
            }

            break;
        }

        var finalLtIdx = current.IndexOf('<');
        var dotScope = finalLtIdx >= 0 ? current[..finalLtIdx] : current;
        var lastDot = dotScope.LastIndexOf('.');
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

        var m = segsA.Length;
        var n = segsB.Length;
        var dp = new bool[m + 1, n + 1];
        dp[m, n] = true;

        static bool IsParam(string seg) => seg.StartsWith('{') && seg.EndsWith('}');
        static bool IsCatchAll(string seg) => IsParam(seg) && seg.StartsWith("{*", StringComparison.Ordinal);
        static bool IsOptional(string seg) => IsParam(seg) && !IsCatchAll(seg) && seg.EndsWith("?}", StringComparison.Ordinal);

        for (var i = m; i >= 0; i--)
        {
            for (var j = n; j >= 0; j--)
            {
                if (i == m && j == n)
                {
                    continue;
                }

                var match = false;
                if (i < m && IsCatchAll(segsA[i]))
                {
                    match |= dp[i + 1, j];
                    if (j < n)
                    {
                        match |= dp[i, j + 1];
                    }
                }
                if (j < n && IsCatchAll(segsB[j]))
                {
                    match |= dp[i, j + 1];
                    if (i < m)
                    {
                        match |= dp[i + 1, j];
                    }
                }
                if (i < m && IsOptional(segsA[i]))
                {
                    match |= dp[i + 1, j];
                }
                if (j < n && IsOptional(segsB[j]))
                {
                    match |= dp[i, j + 1];
                }

                if (i < m && j < n)
                {
                    var a = segsA[i];
                    var b = segsB[j];
                    if (IsParam(a) || IsParam(b) ||
                        string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                    {
                        match |= dp[i + 1, j + 1];
                    }
                }

                dp[i, j] = match;
            }
        }

        return dp[0, 0];
    }

    private static int RouteSpecificityScore(string callRoute, string epRoute)
    {
        var a = SplitRouteSegments(callRoute);
        var b = SplitRouteSegments(epRoute);
        var score = 0;
        for (var k = 0; k < Math.Min(a.Length, b.Length); k++)
        {
            if (string.Equals(a[k], b[k], StringComparison.OrdinalIgnoreCase))
            {
                score += 2;
            }
            else if (b[k].StartsWith('{') && b[k].EndsWith('}'))
            {
                score += 1;
            }
        }
        return score;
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

        var braceDepth = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '{')
            {
                braceDepth++;
            }
            else if (c == '}' && braceDepth > 0)
            {
                braceDepth--;
            }
            else if ((c == '?' || c == '#') && braceDepth == 0)
            {
                s = s[..i];
                break;
            }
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
        Enum,
        Union
    }

    private sealed record ClassifiedType(
        SemanticKind Kind,
        string? Name = null,
        ClassifiedType? ElementType = null,
        List<ClassifiedType>? UnionMembers = null);

    private static ClassifiedType ClassifyCSharpType(
        string rawType,
        IReadOnlyDictionary<string, List<CSharpDtoInfo>> knownDtos,
        IReadOnlySet<string>? knownEnums = null)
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

        if (StripNamespace(type) is "byte[]" or "Byte[]")
        {
            return new ClassifiedType(SemanticKind.String, "byte[]");
        }

        if (type.EndsWith("[]", StringComparison.Ordinal))
        {
            var elem = ClassifyCSharpType(type[..^2], knownDtos, knownEnums);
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
                return ClassifyCSharpType(inner, knownDtos, knownEnums);
            }

            if (outer is "ReadOnlyMemory" or "Memory" && StripNamespace(inner) is "byte" or "Byte")
            {
                return new ClassifiedType(SemanticKind.String, type);
            }

            if (outer is "List" or "IList" or "IReadOnlyList" or "IEnumerable" or
                "ICollection" or "IReadOnlyCollection" or "Collection" or "HashSet" or
                "ISet" or "IAsyncEnumerable" or
                "ImmutableArray" or "ImmutableList" or "ImmutableHashSet" or "ImmutableSortedSet" or
                "IReadOnlySet" or "ReadOnlyCollection" or "ConcurrentBag" or "SortedSet" or
                "LinkedList" or "Queue" or "Stack")
            {
                var elem = ClassifyCSharpType(inner, knownDtos, knownEnums);
                return new ClassifiedType(SemanticKind.Array, ElementType: elem);
            }

            if (outer is "Dictionary" or "IDictionary" or "IReadOnlyDictionary" or "ConcurrentDictionary")
            {
                var dictArgs = SplitCSharpGenericArgs(inner);
                var valType = dictArgs.Count >= 2 ? ClassifyCSharpType(dictArgs[1], knownDtos, knownEnums) : null;
                return new ClassifiedType(SemanticKind.Dictionary, ElementType: valType);
            }
        }

        var simple = StripNamespace(type);
        if (knownEnums is not null && knownEnums.Contains(simple))
        {
            return new ClassifiedType(SemanticKind.Enum, simple);
        }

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

    private static List<string> SplitCSharpGenericArgs(string inner)
    {
        var result = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < inner.Length; i++)
        {
            switch (inner[i])
            {
                case '<' or '(' or '[' or '{':
                    depth++;
                    break;
                case '>' or ')' or ']' or '}':
                    if (depth > 0) depth--;
                    break;
                case ',' when depth == 0:
                    result.Add(inner[start..i].Trim());
                    start = i + 1;
                    break;
            }
        }
        if (start < inner.Length)
        {
            result.Add(inner[start..].Trim());
        }
        return result;
    }

    private static string StripNamespace(string typeName)
    {
        var ltIdx = typeName.IndexOf('<');
        var searchScope = ltIdx >= 0 ? typeName[..ltIdx] : typeName;
        var idx = searchScope.LastIndexOf('.');
        return idx >= 0 && idx < typeName.Length - 1 ? typeName[(idx + 1)..] : typeName;
    }

    private static ClassifiedType ClassifyTsType(
        IReadOnlyList<TsToken> tokens,
        IReadOnlyDictionary<string, TsTypeAliasDef> typeAliases,
        IReadOnlyDictionary<string, SemanticKind> enumKinds,
        HashSet<string>? visitedAliases = null,
        int depth = 0)
    {
        if (tokens.Count == 0 || depth > 16)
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
                .Select(p => ClassifyTsType(p, typeAliases, enumKinds, visitedAliases, depth + 1))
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
            var elem = ClassifyTsType(single.Take(single.Count - 2).ToList(), typeAliases, enumKinds, visitedAliases, depth + 1);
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
            // Check top-level index signature { ... [key: string]: T ... }
            if (TryExtractIndexSignatureValueTokens(single, out var idxValTokens))
            {
                var valType = ClassifyTsType(idxValTokens, typeAliases, enumKinds, visitedAliases, depth + 1);
                return new ClassifiedType(SemanticKind.Dictionary, ElementType: valType);
            }
            return new ClassifiedType(SemanticKind.Object);
        }

        // Negative numeric literal: -1
        if (single.Count == 2 && single[0].Kind == TsTokenKind.Minus && single[1].Kind == TsTokenKind.NumberLiteral)
        {
            return new ClassifiedType(SemanticKind.Number);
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
                _ => ResolveNamedTsType(tok.Text, typeAliases, enumKinds, visitedAliases, depth)
            };
        }

        // Generic form: Array<T>, ReadonlyArray<T>, Record<K, V>, Ns.Array<T>, Maybe<T>, etc.
        var ltIdx = -1;
        var gtIdx = single.Count - 1;
        if (single[^1].Kind == TsTokenKind.GreaterThan)
        {
            var angleDepth = 0;
            for (var i = single.Count - 1; i >= 0; i--)
            {
                if (single[i].Kind == TsTokenKind.GreaterThan)
                {
                    angleDepth++;
                }
                else if (single[i].Kind == TsTokenKind.LessThan)
                {
                    angleDepth--;
                    if (angleDepth == 0)
                    {
                        ltIdx = i;
                        break;
                    }
                }
            }
        }

        if (ltIdx >= 1 && gtIdx > ltIdx + 1 && IsDottedIdentifierPrefix(single, ltIdx))
        {
            var genericName = single[ltIdx - 1].Text;
            var innerTokens = single.Skip(ltIdx + 1).Take(gtIdx - ltIdx - 1).ToList();
            if (genericName is "Array" or "ReadonlyArray")
            {
                var elem = ClassifyTsType(innerTokens, typeAliases, enumKinds, visitedAliases, depth + 1);
                return new ClassifiedType(SemanticKind.Array, ElementType: elem);
            }

            if (genericName is "Record")
            {
                var recordArgs = SplitTopLevel(innerTokens, TsTokenKind.Comma);
                var valType = recordArgs.Count >= 2
                    ? ClassifyTsType(recordArgs[1], typeAliases, enumKinds, visitedAliases, depth + 1)
                    : null;
                return new ClassifiedType(SemanticKind.Dictionary, ElementType: valType);
            }

            if (genericName is "Readonly" or "Partial" or "Required" or "NonNullable")
            {
                return ClassifyTsType(innerTokens, typeAliases, enumKinds, visitedAliases, depth + 1);
            }

            if (typeAliases.TryGetValue(genericName, out var aliasDef))
            {
                var typeArgs = SplitTopLevel(innerTokens, TsTokenKind.Comma);
                var cycleKey = $"{genericName}<{string.Join(",", typeArgs.Select(TsFileAnalyzer.FormatTypeTokensPublic))}>";
                if (visitedAliases.Add(cycleKey))
                {
                    try
                    {
                        var expanded = ExpandGenericTypeAlias(aliasDef, typeArgs);
                        return ClassifyTsType(expanded, typeAliases, enumKinds, visitedAliases, depth + 1);
                    }
                    finally
                    {
                        visitedAliases.Remove(cycleKey);
                    }
                }
            }
        }

        // Qualified named type e.g. Models.OrderStatus
        if (IsDottedIdentifierPrefix(single, single.Count))
        {
            return ResolveNamedTsType(single[^1].Text, typeAliases, enumKinds, visitedAliases, depth);
        }

        // Intersection type: A & B
        var intersectionParts = SplitTopLevel(single, TsTokenKind.Ampersand);
        if (intersectionParts.Count > 1)
        {
            return new ClassifiedType(SemanticKind.Object);
        }

        return new ClassifiedType(SemanticKind.Unknown);
    }

    private static bool IsDottedIdentifierPrefix(IReadOnlyList<TsToken> tokens, int endExclusive)
    {
        if (endExclusive <= 0 || endExclusive % 2 == 0)
        {
            return false;
        }

        for (var i = 0; i < endExclusive; i++)
        {
            if (i % 2 == 0 && tokens[i].Kind != TsTokenKind.Identifier)
            {
                return false;
            }
            if (i % 2 == 1 && tokens[i].Kind != TsTokenKind.Dot)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryExtractIndexSignatureValueTokens(
        IReadOnlyList<TsToken> braceTokens,
        out List<TsToken> valueTokens)
    {
        valueTokens = [];
        var brace = 0;
        var bracket = 0;
        var paren = 0;
        var angle = 0;

        for (var i = 0; i < braceTokens.Count; i++)
        {
            var tok = braceTokens[i];
            if (brace == 1 && paren == 0 && angle == 0 && bracket == 0 &&
                tok.Kind == TsTokenKind.OpenBracket)
            {
                // Scan until matching ']'
                var bDepth = 1;
                var j = i + 1;
                while (j < braceTokens.Count && bDepth > 0)
                {
                    if (braceTokens[j].Kind == TsTokenKind.OpenBracket) bDepth++;
                    else if (braceTokens[j].Kind == TsTokenKind.CloseBracket) bDepth--;
                    j++;
                }

                if (j < braceTokens.Count && braceTokens[j].Kind == TsTokenKind.Colon)
                {
                    j++; // skip ':'
                    var vParen = 0;
                    var vBrace = 0;
                    var vBracket = 0;
                    var vAngle = 0;
                    while (j < braceTokens.Count - 1)
                    {
                        var vt = braceTokens[j];
                        if (vParen == 0 && vBrace == 0 && vBracket == 0 && vAngle == 0 &&
                            vt.Kind is TsTokenKind.Semicolon or TsTokenKind.Comma)
                        {
                            break;
                        }

                        switch (vt.Kind)
                        {
                            case TsTokenKind.OpenParen: vParen++; break;
                            case TsTokenKind.CloseParen: if (vParen > 0) vParen--; break;
                            case TsTokenKind.OpenBrace: vBrace++; break;
                            case TsTokenKind.CloseBrace: if (vBrace > 0) vBrace--; break;
                            case TsTokenKind.OpenBracket: vBracket++; break;
                            case TsTokenKind.CloseBracket: if (vBracket > 0) vBracket--; break;
                            case TsTokenKind.LessThan: vAngle++; break;
                            case TsTokenKind.GreaterThan: if (vAngle > 0) vAngle--; break;
                        }

                        valueTokens.Add(vt);
                        j++;
                    }

                    return valueTokens.Count > 0;
                }
            }

            switch (tok.Kind)
            {
                case TsTokenKind.OpenBrace: brace++; break;
                case TsTokenKind.CloseBrace: if (brace > 0) brace--; break;
                case TsTokenKind.OpenBracket: bracket++; break;
                case TsTokenKind.CloseBracket: if (bracket > 0) bracket--; break;
                case TsTokenKind.OpenParen: paren++; break;
                case TsTokenKind.CloseParen: if (paren > 0) paren--; break;
                case TsTokenKind.LessThan: angle++; break;
                case TsTokenKind.GreaterThan: if (angle > 0) angle--; break;
            }
        }

        return false;
    }

    private static List<TsToken> ExpandGenericTypeAlias(
        TsTypeAliasDef aliasDef,
        IReadOnlyList<List<TsToken>> typeArgs)
    {
        if (aliasDef.TypeParams.Count == 0)
        {
            return aliasDef.Tokens;
        }

        var subst = new Dictionary<string, IReadOnlyList<TsToken>>(StringComparer.Ordinal);
        for (var i = 0; i < aliasDef.TypeParams.Count; i++)
        {
            if (i < typeArgs.Count && typeArgs[i].Count > 0)
            {
                subst[aliasDef.TypeParams[i]] = typeArgs[i];
            }
        }

        var result = new List<TsToken>(aliasDef.Tokens.Count);
        for (var i = 0; i < aliasDef.Tokens.Count; i++)
        {
            var tok = aliasDef.Tokens[i];
            var prevIsDot = i > 0 && aliasDef.Tokens[i - 1].Kind == TsTokenKind.Dot;
            if (!prevIsDot &&
                tok.Kind == TsTokenKind.Identifier &&
                subst.TryGetValue(tok.Text, out var replacement))
            {
                if (replacement.Count > 1)
                {
                    result.Add(new TsToken(TsTokenKind.OpenParen, "(", "(", tok.Line, tok.Column));
                    result.AddRange(replacement);
                    result.Add(new TsToken(TsTokenKind.CloseParen, ")", ")", tok.Line, tok.Column));
                }
                else
                {
                    result.AddRange(replacement);
                }
            }
            else
            {
                result.Add(tok);
            }
        }

        return result;
    }

    private static ClassifiedType ResolveNamedTsType(
        string name,
        IReadOnlyDictionary<string, TsTypeAliasDef> typeAliases,
        IReadOnlyDictionary<string, SemanticKind> enumKinds,
        HashSet<string> visitedAliases,
        int depth)
    {
        if (enumKinds.TryGetValue(name, out var enumKind))
        {
            return new ClassifiedType(enumKind, name);
        }

        if (typeAliases.TryGetValue(name, out var aliasDef) && visitedAliases.Add(name))
        {
            try
            {
                return ClassifyTsType(aliasDef.Tokens, typeAliases, enumKinds, visitedAliases, depth + 1);
            }
            finally
            {
                visitedAliases.Remove(name);
            }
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
        if (cs.Kind == SemanticKind.Any || ts.Kind == SemanticKind.Any)
        {
            return true;
        }

        if (ts.Kind == SemanticKind.Union && ts.UnionMembers is { Count: > 0 })
        {
            // Every non-null union branch should be compatible with C# type
            return ts.UnionMembers.All(m => AreTypesCompatible(cs, m));
        }

        if (cs.Kind == SemanticKind.Unknown)
        {
            return ts.Kind is SemanticKind.Unknown or SemanticKind.Object;
        }

        if (ts.Kind == SemanticKind.Unknown)
        {
            return cs.Kind is SemanticKind.Unknown or SemanticKind.Object;
        }

        if (cs.Kind == SemanticKind.Enum)
        {
            return ts.Kind is SemanticKind.Enum or SemanticKind.Number or SemanticKind.String;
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

        if (cs.Kind == SemanticKind.Dictionary && ts.Kind == SemanticKind.Dictionary)
        {
            if (cs.ElementType is not null && ts.ElementType is not null)
            {
                return AreTypesCompatible(cs.ElementType, ts.ElementType);
            }
            return true;
        }

        if (cs.Kind == SemanticKind.Dictionary)
        {
            return ts.Kind == SemanticKind.Object && ts.Name is null;
        }

        if (ts.Kind == SemanticKind.Dictionary)
        {
            return cs.Kind == SemanticKind.Object && cs.Name is null;
        }

        if (cs.Kind == SemanticKind.Object && ts.Kind == SemanticKind.Object)
        {
            if (!string.IsNullOrWhiteSpace(cs.Name) && !string.IsNullOrWhiteSpace(ts.Name))
            {
                return string.Equals(
                    NormalizeContractName(cs.Name),
                    NormalizeContractName(ts.Name),
                    StringComparison.OrdinalIgnoreCase);
            }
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
        IncrementDecrement,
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
        private enum JsxMode
        {
            TagAttrs,
            Children,
            ExprBrace
        }

        private sealed class JsxFrame
        {
            public JsxMode Mode;
            public int BraceDepth;
            public int GenericAngleDepth;
        }

        private readonly string _src;
        private readonly int _len;
        private readonly bool _isTsx;
        private readonly Stack<int> _templateBraceStack = new();
        private readonly Stack<JsxFrame> _jsxStack = new();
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
                if (_isTsx && _jsxStack.Count > 0 && _jsxStack.Peek().Mode == JsxMode.Children)
                {
                    if (!TryAdvanceJsxChild(tokens))
                    {
                        break;
                    }
                    continue;
                }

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

        private bool TryAdvanceJsxChild(List<TsToken> tokens)
        {
            while (!IsAtEnd && Peek() != '<' && Peek() != '{')
            {
                Advance();
            }

            if (IsAtEnd)
            {
                return false;
            }

            if (Peek() == '{')
            {
                var startLine = _line;
                var startCol = _col;
                Advance();
                _jsxStack.Push(new JsxFrame { Mode = JsxMode.ExprBrace, BraceDepth = 1 });
                var openBrace = new TsToken(TsTokenKind.OpenBrace, "{", "{", startLine, startCol);
                tokens.Add(openBrace);
                _prevKind = openBrace.Kind;
                _prevText = openBrace.Text;
                return true;
            }

            // Peek() == '<'
            if (Peek(1) == '/')
            {
                Advance(); // <
                Advance(); // /
                while (!IsAtEnd && Peek() != '>')
                {
                    Advance();
                }
                if (Peek() == '>')
                {
                    Advance();
                }
                if (_jsxStack.Count > 0 && _jsxStack.Peek().Mode == JsxMode.Children)
                {
                    _jsxStack.Pop();
                }
                _prevKind = TsTokenKind.GreaterThan;
                _prevText = ">";
                return true;
            }

            if (IsIdentifierStart(Peek(1)) || Peek(1) == '>')
            {
                var startLine = _line;
                var startCol = _col;
                Advance(); // <
                _jsxStack.Push(new JsxFrame { Mode = JsxMode.TagAttrs });
                var ltTok = new TsToken(TsTokenKind.LessThan, "<", "<", startLine, startCol);
                tokens.Add(ltTok);
                _prevKind = ltTok.Kind;
                _prevText = ltTok.Text;
                return true;
            }

            Advance();
            return true;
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
                else if (_isTsx && _jsxStack.Count > 0)
                {
                    var top = _jsxStack.Peek();
                    if (top.Mode == JsxMode.TagAttrs)
                    {
                        _jsxStack.Push(new JsxFrame { Mode = JsxMode.ExprBrace, BraceDepth = 1 });
                    }
                    else if (top.Mode == JsxMode.ExprBrace)
                    {
                        top.BraceDepth++;
                    }
                }
                Advance();
                return new TsToken(TsTokenKind.OpenBrace, "{", "{", startLine, startCol);
            }

            if (ch == '}' && _isTsx && _jsxStack.Count > 0 && _jsxStack.Peek().Mode == JsxMode.ExprBrace)
            {
                var top = _jsxStack.Peek();
                top.BraceDepth--;
                if (top.BraceDepth == 0)
                {
                    _jsxStack.Pop();
                }
                Advance();
                return new TsToken(TsTokenKind.CloseBrace, "}", "}", startLine, startCol);
            }

            if (_isTsx && _jsxStack.Count > 0 && _jsxStack.Peek().Mode == JsxMode.TagAttrs)
            {
                var topFrame = _jsxStack.Peek();
                if (ch == '<')
                {
                    topFrame.GenericAngleDepth++;
                    Advance();
                    return new TsToken(TsTokenKind.LessThan, "<", "<", startLine, startCol);
                }

                if (ch == '/' && Peek(1) == '>' && topFrame.GenericAngleDepth == 0)
                {
                    Advance();
                    Advance();
                    _jsxStack.Pop();
                    return new TsToken(TsTokenKind.GreaterThan, "/>", "/>", startLine, startCol);
                }

                if (ch == '>')
                {
                    Advance();
                    if (topFrame.GenericAngleDepth > 0)
                    {
                        topFrame.GenericAngleDepth--;
                    }
                    else
                    {
                        topFrame.Mode = JsxMode.Children;
                    }
                    return new TsToken(TsTokenKind.GreaterThan, ">", ">", startLine, startCol);
                }
            }

            if (_isTsx && ch == '<' && (_jsxStack.Count == 0 || _jsxStack.Peek().Mode == JsxMode.ExprBrace) &&
                CanStartJsxElement() && (IsIdentifierStart(Peek(1)) || Peek(1) == '>') &&
                !LooksLikeTsGenericParameterList())
            {
                Advance();
                _jsxStack.Push(new JsxFrame { Mode = JsxMode.TagAttrs });
                return new TsToken(TsTokenKind.LessThan, "<", "<", startLine, startCol);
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

        private bool CanStartJsxElement()
        {
            if (_prevKind is null)
            {
                return true;
            }

            return _prevKind switch
            {
                TsTokenKind.OpenParen or TsTokenKind.OpenBrace or TsTokenKind.OpenBracket or
                TsTokenKind.Comma or TsTokenKind.Semicolon or TsTokenKind.Colon or
                TsTokenKind.Equals or TsTokenKind.Arrow or TsTokenKind.Question or
                TsTokenKind.Pipe or TsTokenKind.Ampersand or TsTokenKind.Bang or
                TsTokenKind.Operator => true,
                TsTokenKind.Identifier => _prevText is "return" or "await" or "yield" or "case" or "else" or "typeof",
                _ => false
            };
        }

        private bool LooksLikeTsGenericParameterList()
        {
            var i = _pos + 1;
            while (i < _len && char.IsWhiteSpace(_src[i])) i++;
            if (i >= _len || !IsIdentifierStart(_src[i]))
            {
                return false;
            }

            while (i < _len && IsIdentifierPart(_src[i])) i++;
            while (i < _len && char.IsWhiteSpace(_src[i])) i++;
            if (i >= _len)
            {
                return false;
            }

            if (_src[i] == ',')
            {
                return true;
            }

            if (i + 7 < _len &&
                _src.AsSpan(i, 7).SequenceEqual("extends") &&
                !IsIdentifierPart(_src[i + 7]) &&
                _src[i + 7] != '=' &&
                _src[i + 7] != '>' &&
                _src[i + 7] != '/')
            {
                return true;
            }

            if (_src[i] == '=')
            {
                var j = i + 1;
                while (j < _len && char.IsWhiteSpace(_src[j])) j++;
                if (j < _len && _src[j] is not ('"' or '\'' or '{'))
                {
                    return true;
                }
            }

            if (_src[i] == '>')
            {
                var j = i + 1;
                while (j < _len && char.IsWhiteSpace(_src[j])) j++;
                if (j < _len && _src[j] == '(')
                {
                    var depth = 1;
                    var k = j + 1;
                    while (k < _len && depth > 0)
                    {
                        var c = _src[k];
                        if (c is '\'' or '"' or '`')
                        {
                            var quote = c;
                            k++;
                            while (k < _len)
                            {
                                if (_src[k] == '\\')
                                {
                                    k += 2;
                                    continue;
                                }
                                if (_src[k] == quote)
                                {
                                    k++;
                                    break;
                                }
                                k++;
                            }
                            continue;
                        }
                        if (c == '/' && k + 1 < _len && _src[k + 1] == '/')
                        {
                            k += 2;
                            while (k < _len && _src[k] != '\n') k++;
                            continue;
                        }
                        if (c == '/' && k + 1 < _len && _src[k + 1] == '*')
                        {
                            k += 2;
                            while (k + 1 < _len && !(_src[k] == '*' && _src[k + 1] == '/')) k++;
                            k += 2;
                            continue;
                        }
                        if (c == '(') depth++;
                        else if (c == ')') depth--;
                        k++;
                    }

                    if (depth == 0)
                    {
                        while (k < _len && char.IsWhiteSpace(_src[k])) k++;
                        if (k < _len && (_src[k] == ':' || (k + 1 < _len && _src[k] == '=' && _src[k + 1] == '>')))
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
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

            if ((c == '+' && next == '+') || (c == '-' && next == '-'))
            {
                var two = _src.Substring(_pos, 2);
                Advance(); Advance();
                return new TsToken(TsTokenKind.IncrementDecrement, two, two, startLine, startCol);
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
        List<ParsedTsProperty> Properties,
        List<string> BaseNames);

    private sealed record TsTypeAliasDef(
        List<string> TypeParams,
        List<TsToken> Tokens);

    private sealed record TsFileParseResult(
        List<ParsedTsInterface> Interfaces,
        List<TsApiCallSite> ApiCalls,
        Dictionary<string, TsTypeAliasDef> TypeAliases,
        Dictionary<string, SemanticKind> EnumKinds);

    private sealed class TsFileAnalyzer
    {
        private readonly string _filePath;
        private readonly IReadOnlyList<TsToken> _tokens;
        private readonly string[] _lines;
        private int _pos;

        private readonly List<ParsedTsInterface> _interfaces = [];
        private readonly List<TsApiCallSite> _apiCalls = [];
        private readonly Dictionary<string, TsTypeAliasDef> _typeAliases = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SemanticKind> _enumKinds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _knownStringVars = new(StringComparer.Ordinal);
        private readonly HashSet<string> _nonHttpVars = new(StringComparer.Ordinal);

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
            var savedVars = new Dictionary<string, string>(_knownStringVars, StringComparer.Ordinal);
            var savedNonHttp = new HashSet<string>(_nonHttpVars, StringComparer.Ordinal);
            var braceDepth = 0;

            try
            {
                while (!IsAtEnd)
                {
                    if (stopAtCloseBrace && Current.Kind == TsTokenKind.CloseBrace && braceDepth == 0)
                    {
                        _pos++;
                        return;
                    }

                    // Defense-in-depth recovery if an earlier malformed/JSX snippet left braceDepth > 0
                    if (!stopAtCloseBrace && braceDepth > 0 &&
                        Current.Kind == TsTokenKind.Identifier && Current.Text == "export" &&
                        Peek(1).Kind == TsTokenKind.Identifier &&
                        Peek(1).Text is "interface" or "type" or "enum" or "namespace" or "declare")
                    {
                        braceDepth = 0;
                    }

                    // Top-level or namespace-level declarations (when braceDepth == 0)
                    if (braceDepth == 0 && TryParseNamespaceOrModuleDeclaration(enclosingReturnType))
                    {
                        continue;
                    }

                    if (braceDepth == 0 && TryParseTypeDeclaration())
                    {
                        continue;
                    }

                    // Function declaration: [export] [async] function name(...) [: Promise<T>] { ... }
                    if (TryParseFunctionDeclaration())
                    {
                        continue;
                    }

                    // Class/object-literal method declaration: [async] name(...) [: Promise<T>] { ... }
                    if (TryParseMethodDeclaration(enclosingReturnType))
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
            finally
            {
                _knownStringVars.Clear();
                foreach (var kv in savedVars)
                {
                    _knownStringVars[kv.Key] = kv.Value;
                }
                _nonHttpVars.Clear();
                foreach (var name in savedNonHttp)
                {
                    _nonHttpVars.Add(name);
                }
            }
        }

        private bool TryParseNamespaceOrModuleDeclaration(string? enclosingReturnType)
        {
            var saved = _pos;
            while (Current.Kind == TsTokenKind.Identifier &&
                   Current.Text is "export" or "declare")
            {
                _pos++;
            }

            if (Current.Kind != TsTokenKind.Identifier || Current.Text is not ("namespace" or "module"))
            {
                _pos = saved;
                return false;
            }

            _pos++; // namespace / module
            while (!IsAtEnd && Current.Kind != TsTokenKind.OpenBrace && Current.Kind != TsTokenKind.Semicolon)
            {
                _pos++;
            }

            if (Current.Kind == TsTokenKind.OpenBrace)
            {
                _pos++; // '{'
                ParseBlock(stopAtCloseBrace: true, enclosingReturnType: enclosingReturnType);
                return true;
            }

            _pos = saved;
            return false;
        }

        private bool TryParseMethodDeclaration(string? outerReturnType)
        {
            var saved = _pos;
            while (Current.Kind == TsTokenKind.Identifier &&
                   Current.Text is "public" or "private" or "protected" or "static" or "readonly" or "override" or "async")
            {
                _pos++;
            }

            if (Current.Kind != TsTokenKind.Identifier ||
                Current.Text is "if" or "for" or "while" or "switch" or "catch" or "with" or "return" or
                    "throw" or "new" or "typeof" or "delete" or "await" or "import" or "export" or
                    "function" or "class" or "interface" or "type" or "enum" or "namespace" or "declare" or
                    "const" or "let" or "var" or "else" or "try" or "finally")
            {
                _pos = saved;
                return false;
            }

            _pos++; // method name
            SkipBalancedAngles();

            if (Current.Kind != TsTokenKind.OpenParen)
            {
                _pos = saved;
                return false;
            }

            var paramNames = ExtractParenParamNames();
            SkipBalancedParens();

            string? returnInterface = null;
            if (Current.Kind == TsTokenKind.Colon)
            {
                _pos++;
                var retTokens = CollectTypeAnnotationBeforeBraceOrArrow();
                returnInterface = ExtractInterfaceNameFromTypeTokens(retTokens);
            }

            // Must be followed directly by '{' to distinguish method declarations from function calls
            if (Current.Kind != TsTokenKind.OpenBrace)
            {
                _pos = saved;
                return false;
            }

            _pos++; // '{'
            var savedParams = RemoveShadowedParams(paramNames);
            try
            {
                ParseBlock(stopAtCloseBrace: true, enclosingReturnType: returnInterface ?? outerReturnType);
            }
            finally
            {
                RestoreShadowedParams(savedParams);
            }
            return true;
        }

        private List<string> ExtractParenParamNames()
        {
            var names = new List<string>();
            if (Current.Kind != TsTokenKind.OpenParen)
            {
                return names;
            }

            var idx = _pos + 1;
            var paren = 1;
            var angle = 0;
            var brace = 0;
            var bracket = 0;
            var expectParam = true;

            while (idx < _tokens.Count && paren > 0)
            {
                var t = _tokens[idx];
                if (t.Kind == TsTokenKind.OpenParen) paren++;
                else if (t.Kind == TsTokenKind.CloseParen) paren--;
                else if (paren == 1 && angle == 0 && brace == 0 && bracket == 0)
                {
                    if (t.Kind == TsTokenKind.Comma)
                    {
                        expectParam = true;
                    }
                    else if (expectParam && t.Kind == TsTokenKind.Identifier &&
                             t.Text is not ("public" or "private" or "protected" or "readonly"))
                    {
                        names.Add(t.Text);
                        expectParam = false;
                    }
                    else if (t.Kind == TsTokenKind.Colon)
                    {
                        expectParam = false;
                    }
                }

                switch (t.Kind)
                {
                    case TsTokenKind.LessThan: angle++; break;
                    case TsTokenKind.GreaterThan: if (angle > 0) angle--; break;
                    case TsTokenKind.OpenBrace: brace++; break;
                    case TsTokenKind.CloseBrace: if (brace > 0) brace--; break;
                    case TsTokenKind.OpenBracket: bracket++; break;
                    case TsTokenKind.CloseBracket: if (bracket > 0) bracket--; break;
                }

                idx++;
            }

            return names;
        }

        private Dictionary<string, string?> RemoveShadowedParams(List<string> paramNames)
        {
            var saved = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var name in paramNames)
            {
                saved[name] = _knownStringVars.TryGetValue(name, out var val) ? val : null;
                _knownStringVars.Remove(name);
            }
            return saved;
        }

        private void RestoreShadowedParams(Dictionary<string, string?> saved)
        {
            foreach (var (name, val) in saved)
            {
                if (val is not null)
                {
                    _knownStringVars[name] = val;
                }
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

                var baseNames = new List<string>();
                if (Current.Kind == TsTokenKind.Identifier && Current.Text == "extends")
                {
                    _pos++; // 'extends'
                    var currentChain = new List<TsToken>();
                    while (!IsAtEnd && Current.Kind != TsTokenKind.OpenBrace && Current.Kind != TsTokenKind.Semicolon)
                    {
                        if (Current.Kind == TsTokenKind.LessThan)
                        {
                            SkipBalancedAngles();
                            continue;
                        }

                        if (Current.Kind == TsTokenKind.Comma)
                        {
                            if (currentChain.Count > 0)
                            {
                                baseNames.Add(currentChain[^1].Text);
                                currentChain.Clear();
                            }
                            _pos++;
                            continue;
                        }

                        if (Current.Kind == TsTokenKind.Identifier)
                        {
                            currentChain.Add(Current);
                        }
                        _pos++;
                    }
                    if (currentChain.Count > 0)
                    {
                        baseNames.Add(currentChain[^1].Text);
                    }
                }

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
                    _interfaces.Add(new ParsedTsInterface(iface, parsedProps, baseNames));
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

                var typeParams = ExtractTypeParamNames();

                if (Current.Kind != TsTokenKind.Equals)
                {
                    _pos = saved;
                    return false;
                }
                _pos++; // consume '='

                var rhsTokens = CollectStatementTypeTokens();
                _typeAliases[name] = new TsTypeAliasDef(typeParams, rhsTokens);

                if (TryExtractObjectBodyParts(rhsTokens, out var bodyTokenLists, out var baseNames))
                {
                    var parsedProps = new List<ParsedTsProperty>();
                    var seenProps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var bodyTokens in bodyTokenLists)
                    {
                        var bodyParser = new TsFileAnalyzer(_filePath, bodyTokens, _lines);
                        foreach (var p in bodyParser.ParseObjectTypeBody())
                        {
                            if (seenProps.Add(p.Property.Name))
                            {
                                parsedProps.Add(p);
                            }
                        }
                    }

                    if (parsedProps.Count > 0 || baseNames.Count > 0)
                    {
                        var iface = new TsInterfaceInfo(
                            name,
                            _filePath,
                            declLine,
                            parsedProps.Select(p => p.Property).ToList());
                        _interfaces.Add(new ParsedTsInterface(iface, parsedProps, baseNames));
                    }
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

        private static bool TryExtractObjectBodyParts(
            List<TsToken> rhsTokens,
            out List<List<TsToken>> bodyTokenLists,
            out List<string> baseNames)
        {
            bodyTokenLists = [];
            baseNames = [];
            if (rhsTokens.Count == 0)
            {
                return false;
            }

            // First handle union aliases like `{ id: number } | null`
            var unionParts = SplitTopLevel(rhsTokens, TsTokenKind.Pipe);
            var nonNullBranches = unionParts
                .Where(p =>
                {
                    var u = UnwrapOuterParens(p);
                    return !(u.Count == 1 && u[0].Text is "null" or "undefined" or "void");
                })
                .ToList();

            var candidateTokens = nonNullBranches.Count == 1 ? nonNullBranches[0] : rhsTokens;

            // Look for `{ ... }`, `({ ... })`, `Readonly<{ ... }>`, and named bases in `Base & { ... }`
            var parts = SplitTopLevel(candidateTokens, TsTokenKind.Ampersand);
            foreach (var part in parts)
            {
                var unwrapped = UnwrapOuterParens(part);
                if (unwrapped.Count >= 2 &&
                    unwrapped[0].Kind == TsTokenKind.OpenBrace &&
                    unwrapped[^1].Kind == TsTokenKind.CloseBrace)
                {
                    bodyTokenLists.Add([.. unwrapped, new TsToken(TsTokenKind.EndOfFile, "", "", unwrapped[^1].Line, 1)]);
                    continue;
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
                        bodyTokenLists.Add([.. inner, new TsToken(TsTokenKind.EndOfFile, "", "", inner[^1].Line, 1)]);
                        continue;
                    }
                }

                if (unwrapped.Count >= 1 && IsDottedIdentifierPrefix(unwrapped, unwrapped.Count))
                {
                    baseNames.Add(unwrapped[^1].Text);
                }
            }

            return bodyTokenLists.Count > 0 || (parts.Count > 1 && baseNames.Count > 0);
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

        public static bool CheckAllowsNullWithAliases(
            IReadOnlyList<TsToken> tokens,
            IReadOnlyDictionary<string, TsTypeAliasDef> typeAliases,
            HashSet<string> visited,
            int depth = 0)
        {
            if (depth > 16)
            {
                return false;
            }

            var unwrapped = UnwrapOuterParens(tokens);
            var unionParts = SplitTopLevel(unwrapped, TsTokenKind.Pipe);
            foreach (var part in unionParts)
            {
                var inner = UnwrapOuterParens(part);
                if (inner.Count == 1)
                {
                    var txt = inner[0].Text;
                    if (txt is "null" or "undefined")
                    {
                        return true;
                    }

                    if (typeAliases.TryGetValue(txt, out var aliasDef) && visited.Add(txt))
                    {
                        try
                        {
                            if (CheckAllowsNullWithAliases(aliasDef.Tokens, typeAliases, visited, depth + 1))
                            {
                                return true;
                            }
                        }
                        finally
                        {
                            visited.Remove(txt);
                        }
                    }
                    continue;
                }

                // Generic type alias: e.g. Maybe<number>, Ns.Maybe<number>, Readonly<Maybe<number>>
                if (inner.Count >= 4 && inner[^1].Kind == TsTokenKind.GreaterThan)
                {
                    var ltIdx = -1;
                    var angleDepth = 0;
                    for (var i = inner.Count - 1; i >= 0; i--)
                    {
                        if (inner[i].Kind == TsTokenKind.GreaterThan) angleDepth++;
                        else if (inner[i].Kind == TsTokenKind.LessThan)
                        {
                            angleDepth--;
                            if (angleDepth == 0)
                            {
                                ltIdx = i;
                                break;
                            }
                        }
                    }

                    if (ltIdx >= 1 && inner.Count - 1 > ltIdx + 1 && IsDottedIdentifierPrefix(inner, ltIdx))
                    {
                        var aliasName = inner[ltIdx - 1].Text;
                        var argSlice = inner.GetRange(ltIdx + 1, inner.Count - 1 - (ltIdx + 1));
                        if (aliasName is "Readonly" or "Partial" or "Required")
                        {
                            if (CheckAllowsNullWithAliases(argSlice, typeAliases, visited, depth + 1))
                            {
                                return true;
                            }
                        }
                        else if (typeAliases.TryGetValue(aliasName, out var aliasDef))
                        {
                            var typeArgs = SplitTopLevel(argSlice, TsTokenKind.Comma);
                            var cycleKey = $"{aliasName}<{string.Join(",", typeArgs.Select(FormatTypeTokensPublic))}>";
                            if (visited.Add(cycleKey))
                            {
                                try
                                {
                                    var expanded = ExpandGenericTypeAlias(aliasDef, typeArgs);
                                    if (CheckAllowsNullWithAliases(expanded, typeAliases, visited, depth + 1))
                                    {
                                        return true;
                                    }
                                }
                                finally
                                {
                                    visited.Remove(cycleKey);
                                }
                            }
                        }
                    }
                }
            }

            return false;
        }

        public static string FormatTypeTokensPublic(IReadOnlyList<TsToken> tokens) => FormatTypeTokens(tokens);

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

            var paramNames = ExtractParenParamNames();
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
                var savedParams = RemoveShadowedParams(paramNames);
                try
                {
                    ParseBlock(stopAtCloseBrace: true, enclosingReturnType: returnInterface);
                }
                finally
                {
                    RestoreShadowedParams(savedParams);
                }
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
                if (typeTokens.Count > 0 && NonHttpTypeNames.Contains(typeTokens[0].Text))
                {
                    _nonHttpVars.Add(varName);
                }
            }

            if (Current.Kind != TsTokenKind.Equals)
            {
                return true;
            }

            _pos++; // '='

            if (Current.Kind == TsTokenKind.Identifier && Current.Text == "new" &&
                Peek(1).Kind == TsTokenKind.Identifier && NonHttpTypeNames.Contains(Peek(1).Text))
            {
                _nonHttpVars.Add(varName);
            }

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
                if (Current.Kind == TsTokenKind.Semicolon)
                {
                    _pos++;
                    return true;
                }
                if (Current.Kind != TsTokenKind.Comma)
                {
                    return true;
                }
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

            var paramNames = new List<string>();
            if (Current.Kind == TsTokenKind.OpenParen)
            {
                paramNames = ExtractParenParamNames();
                SkipBalancedParens();
            }
            else if (Current.Kind == TsTokenKind.Identifier)
            {
                paramNames.Add(Current.Text);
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
            var savedParams = RemoveShadowedParams(paramNames);
            try
            {
                if (Current.Kind == TsTokenKind.OpenBrace)
                {
                    _pos++;
                    ParseBlock(stopAtCloseBrace: true, enclosingReturnType: effectiveReturn);
                    return true;
                }

                ScanInitializerExpressionForCalls(effectiveReturn, stopOnComma: true);
                return true;
            }
            finally
            {
                RestoreShadowedParams(savedParams);
            }
        }

        private bool TryParseObjectPropertyArrow(string? outerReturnType)
        {
            var saved = _pos;
            if (Current.Kind is not (TsTokenKind.Identifier or TsTokenKind.StringLiteral) ||
                Peek(1).Kind != TsTokenKind.Colon)
            {
                return false;
            }

            _pos += 2; // propName :
            if (TryParseArrowFunctionInitializer(outerReturnType))
            {
                return true;
            }

            _pos = saved;
            return false;
        }

        private void ScanInitializerExpressionForCalls(string? expectedReturnType, bool stopOnComma = false)
        {
            var paren = 0;
            var brace = 0;
            var bracket = 0;
            TsToken? prevTok = null;

            while (!IsAtEnd)
            {
                var depthZero = paren == 0 && brace == 0 && bracket == 0;
                if (depthZero && Current.Kind is TsTokenKind.Semicolon or TsTokenKind.CloseBrace)
                {
                    if (Current.Kind == TsTokenKind.Semicolon) _pos++;
                    return;
                }

                if (depthZero && stopOnComma && Current.Kind == TsTokenKind.Comma)
                {
                    return;
                }

                if (depthZero && prevTok is not null && IsAsiBoundary(prevTok, Current))
                {
                    return;
                }

                if (brace > 0 && (TryParseObjectPropertyArrow(expectedReturnType) || TryParseMethodDeclaration(expectedReturnType)))
                {
                    prevTok = _pos > 0 ? _tokens[_pos - 1] : null;
                    continue;
                }

                if (TryParseHttpCallExpression(expectedReturnType, expectedFromAssignment: expectedReturnType))
                {
                    prevTok = _pos > 0 ? _tokens[_pos - 1] : null;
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

                prevTok = Current;
                _pos++;
            }
        }

        private static bool IsAsiBoundary(TsToken prev, TsToken next)
        {
            if (next.Line <= prev.Line)
            {
                return false;
            }

            if (next.Kind == TsTokenKind.Identifier &&
                next.Text is "const" or "let" or "var" or "function" or "class" or
                    "interface" or "type" or "enum" or "export" or "import" or
                    "return" or "throw" or "if" or "else" or "for" or "while" or
                    "do" or "switch" or "try" or "catch" or "finally" or "break" or
                    "continue" or "namespace" or "declare")
            {
                return true;
            }

            var prevEndedExpr = prev.Kind is TsTokenKind.Identifier or TsTokenKind.StringLiteral or
                TsTokenKind.NumberLiteral or TsTokenKind.TemplateNoSub or TsTokenKind.TemplateTail or
                TsTokenKind.CloseParen or TsTokenKind.CloseBracket or TsTokenKind.IncrementDecrement;
            if (!prevEndedExpr)
            {
                return false;
            }

            if (next.Kind is TsTokenKind.Dot or TsTokenKind.QuestionDot or TsTokenKind.Plus or
                TsTokenKind.Minus or TsTokenKind.Star or TsTokenKind.Slash or TsTokenKind.Percent or
                TsTokenKind.Comma or TsTokenKind.Colon or TsTokenKind.Pipe or TsTokenKind.Ampersand or
                TsTokenKind.Operator or TsTokenKind.Arrow or TsTokenKind.OpenParen or TsTokenKind.OpenBracket or
                TsTokenKind.Question ||
                (next.Kind == TsTokenKind.Identifier && next.Text == "as"))
            {
                return false;
            }

            return true;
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
                            var singleVarIsUrl = args[0].Count == 1 && args[0][0].Kind == TsTokenKind.Identifier &&
                                                 _knownStringVars.TryGetValue(args[0][0].Text, out var knownUrl) &&
                                                 (knownUrl.StartsWith('/') ||
                                                  knownUrl.Contains("http://", StringComparison.OrdinalIgnoreCase) ||
                                                  knownUrl.Contains("https://", StringComparison.OrdinalIgnoreCase));
                            var isNonHttpReceiver = IsLikelyNonHttpReceiverName(receiverName) ||
                                                    _nonHttpVars.Contains(receiverName);
                            var looksLikeHttp = !isNonHttpReceiver &&
                                                (HttpClientObjectNames.Contains(receiverName) ||
                                                 singleVarIsUrl ||
                                                 args[0].Any(t => t.Value.Contains("http://", StringComparison.OrdinalIgnoreCase) ||
                                                                  t.Value.Contains("https://", StringComparison.OrdinalIgnoreCase) ||
                                                                  t.Value.StartsWith('/')));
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
                        var castType = TryPeekTrailingAsCast();
                        _apiCalls.Add(new TsApiCallSite(method, directUrl, explicitGeneric ?? castType ?? expectedFromAssignment ?? enclosingReturnType, _filePath, callLine));
                        return true;
                    }

                    if (args.Count > 0 && args[0].Count > 0 && args[0][0].Kind == TsTokenKind.OpenBrace)
                    {
                        var url = ExtractUrlFromOptionsObject(args[0]);
                        var method = ExtractMethodFromOptionsObject(args[0]) ?? "GET";
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            var castType = TryPeekTrailingAsCast();
                            _apiCalls.Add(new TsApiCallSite(method, url, explicitGeneric ?? castType ?? expectedFromAssignment ?? enclosingReturnType, _filePath, callLine));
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
                    // If template has trailing `${qs}` directly attached without '/'
                    var isQueryVar = sb.Length > 0 && sb[^1] != '/' &&
                                     (nextChunk.Length == 0 || nextChunk.StartsWith('?') || nextChunk.StartsWith('&')) &&
                                     (paramName.Contains("qs", StringComparison.OrdinalIgnoreCase) ||
                                      paramName.Contains("query", StringComparison.OrdinalIgnoreCase) ||
                                      paramName.Contains("search", StringComparison.OrdinalIgnoreCase) ||
                                      paramName.Contains("params", StringComparison.OrdinalIgnoreCase));
                    if (!isLeadingBaseUrl && !isQueryVar)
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
                    else if (part.Count == 1 && part[0].Kind == TsTokenKind.Identifier &&
                             _knownStringVars.TryGetValue(part[0].Text, out var knownPart))
                    {
                        sb.Append(knownPart);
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

                if (paren == 0 && collected.Count > 0 && IsAsiBoundary(collected[^1], Current))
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
            var brace = 0;
            var paren = 0;
            var bracket = 0;

            for (var i = 0; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                if (brace == 1 && paren == 0 && bracket == 0 &&
                    i < tokens.Count - 2 &&
                    tok.Kind == TsTokenKind.Identifier &&
                    tok.Text == "method" &&
                    tokens[i + 1].Kind == TsTokenKind.Colon &&
                    tokens[i + 2].Kind is TsTokenKind.StringLiteral or TsTokenKind.TemplateNoSub)
                {
                    return tokens[i + 2].Value.Trim().ToUpperInvariant();
                }

                switch (tok.Kind)
                {
                    case TsTokenKind.OpenBrace: brace++; break;
                    case TsTokenKind.CloseBrace: if (brace > 0) brace--; break;
                    case TsTokenKind.OpenParen: paren++; break;
                    case TsTokenKind.CloseParen: if (paren > 0) paren--; break;
                    case TsTokenKind.OpenBracket: bracket++; break;
                    case TsTokenKind.CloseBracket: if (bracket > 0) bracket--; break;
                }
            }

            return null;
        }

        private string? ExtractUrlFromOptionsObject(IReadOnlyList<TsToken> tokens)
        {
            var brace = 0;
            var paren = 0;
            var bracket = 0;

            for (var i = 0; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                if (brace == 1 && paren == 0 && bracket == 0 &&
                    i < tokens.Count - 2 &&
                    tok.Kind == TsTokenKind.Identifier &&
                    tok.Text == "url" &&
                    tokens[i + 1].Kind == TsTokenKind.Colon)
                {
                    var valTokens = new List<TsToken>();
                    var vBrace = 0;
                    var vParen = 0;
                    var vBracket = 0;
                    for (var j = i + 2; j < tokens.Count; j++)
                    {
                        var vt = tokens[j];
                        if (vBrace == 0 && vParen == 0 && vBracket == 0 &&
                            vt.Kind is TsTokenKind.Comma or TsTokenKind.CloseBrace)
                        {
                            break;
                        }

                        switch (vt.Kind)
                        {
                            case TsTokenKind.OpenBrace: vBrace++; break;
                            case TsTokenKind.CloseBrace: if (vBrace > 0) vBrace--; break;
                            case TsTokenKind.OpenParen: vParen++; break;
                            case TsTokenKind.CloseParen: if (vParen > 0) vParen--; break;
                            case TsTokenKind.OpenBracket: vBracket++; break;
                            case TsTokenKind.CloseBracket: if (vBracket > 0) vBracket--; break;
                        }

                        valTokens.Add(vt);
                    }

                    if (TryResolveUrlArgument(valTokens, out var resolved))
                    {
                        return resolved;
                    }
                }

                switch (tok.Kind)
                {
                    case TsTokenKind.OpenBrace: brace++; break;
                    case TsTokenKind.CloseBrace: if (brace > 0) brace--; break;
                    case TsTokenKind.OpenParen: paren++; break;
                    case TsTokenKind.CloseParen: if (paren > 0) paren--; break;
                    case TsTokenKind.OpenBracket: bracket++; break;
                    case TsTokenKind.CloseBracket: if (bracket > 0) bracket--; break;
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

                // Unwrap generic wrapper like Promise<OrderSummary> / Array<OrderSummary> / AxiosResponse<OrderSummary>
                if (current.Count >= 4 &&
                    current[0].Kind == TsTokenKind.Identifier &&
                    WrapperReturnTypes.Contains(current[0].Text) &&
                    current[1].Kind == TsTokenKind.LessThan &&
                    current[^1].Kind == TsTokenKind.GreaterThan &&
                    AnglesSpanToEnd(current, 1))
                {
                    current = UnwrapOuterParens(current.GetRange(2, current.Count - 3));
                    continue;
                }

                break;
            }

            if (IsDottedIdentifierPrefix(current, current.Count) &&
                !PrimitiveOrIgnoredTypes.Contains(current[^1].Text))
            {
                return current[^1].Text;
            }

            return null;
        }

        private static bool AnglesSpanToEnd(IReadOnlyList<TsToken> tokens, int openIdx)
        {
            var depth = 0;
            for (var i = openIdx; i < tokens.Count; i++)
            {
                if (tokens[i].Kind == TsTokenKind.LessThan) depth++;
                else if (tokens[i].Kind == TsTokenKind.GreaterThan)
                {
                    depth--;
                    if (depth == 0)
                    {
                        return i == tokens.Count - 1;
                    }
                }
            }
            return false;
        }

        private List<string> ExtractTypeParamNames()
        {
            var names = new List<string>();
            if (Current.Kind != TsTokenKind.LessThan)
            {
                return names;
            }

            _pos++; // '<'
            var depth = 1;
            var expectName = true;
            while (!IsAtEnd && depth > 0)
            {
                if (Current.Kind == TsTokenKind.LessThan)
                {
                    depth++;
                    expectName = false;
                }
                else if (Current.Kind == TsTokenKind.GreaterThan)
                {
                    depth--;
                }
                else if (depth == 1)
                {
                    if (Current.Kind == TsTokenKind.Comma)
                    {
                        expectName = true;
                    }
                    else if (expectName && Current.Kind == TsTokenKind.Identifier)
                    {
                        names.Add(Current.Text);
                        expectName = false;
                    }
                    else if (Current.Kind == TsTokenKind.Equals ||
                             (Current.Kind == TsTokenKind.Identifier && Current.Text == "extends"))
                    {
                        expectName = false;
                    }
                }
                _pos++;
            }

            return names;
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
