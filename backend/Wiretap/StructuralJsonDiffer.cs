using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Specter.Daemon.Contracts;

namespace Specter.Daemon.Wiretap;

/// <summary>
/// Provides iterative structural SHA-256 Merkle hashing and JSONPath-based structural diffing over JSON payloads.
/// </summary>
public static class StructuralJsonDiffer
{
    private const int MaxJsonDepth = 1024;

    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        MaxDepth = MaxJsonDepth
    };

    private static readonly HashSet<string> DefaultIgnoredVolatileKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "timestamp",
        "traceId",
        "requestId"
    };

    /// <summary>
    /// Computes a deterministic structural SHA-256 Merkle hash over a JSON payload (key-order invariant for objects).
    /// Falls back cleanly to raw content hashing if the input is empty or not valid JSON.
    /// </summary>
    public static string ComputeMerkleHash(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Sha256Hex("EMPTY");
        }

        try
        {
            using var doc = JsonDocument.Parse(json, ParseOptions);
            return HashElement(doc.RootElement);
        }
        catch (JsonException)
        {
            return Sha256Hex($"RAW:{json}");
        }
    }

    /// <summary>
    /// Computes structural differences between two JSON payloads, ignoring volatile keys case-insensitively.
    /// </summary>
    public static List<JsonFieldDiff> DiffJson(
        string baselineJson,
        string candidateJson,
        IReadOnlySet<string>? ignoredVolatileKeys = null)
    {
        var diffs = new List<JsonFieldDiff>();
        var ignored = ignoredVolatileKeys is null
            ? DefaultIgnoredVolatileKeys
            : new HashSet<string>(ignoredVolatileKeys, StringComparer.OrdinalIgnoreCase);

        var baselineBlank = string.IsNullOrWhiteSpace(baselineJson);
        var candidateBlank = string.IsNullOrWhiteSpace(candidateJson);

        if (baselineBlank && candidateBlank)
        {
            return diffs;
        }

        if (baselineBlank)
        {
            diffs.Add(new JsonFieldDiff("$", "Added", null, candidateJson));
            return diffs;
        }

        if (candidateBlank)
        {
            diffs.Add(new JsonFieldDiff("$", "Removed", baselineJson, null));
            return diffs;
        }

        var baselineParsed = TryParseJson(baselineJson, out var baselineDoc);
        var candidateParsed = TryParseJson(candidateJson, out var candidateDoc);

        using (baselineDoc)
        using (candidateDoc)
        {
            if (!baselineParsed && !candidateParsed)
            {
                if (!string.Equals(baselineJson.Trim(), candidateJson.Trim(), StringComparison.Ordinal))
                {
                    diffs.Add(new JsonFieldDiff("$", "ValueChanged", baselineJson, candidateJson));
                }

                return diffs;
            }

            if (baselineParsed != candidateParsed)
            {
                diffs.Add(new JsonFieldDiff("$", "TypeChanged", baselineJson, candidateJson));
                return diffs;
            }

            DiffElement(baselineDoc!.RootElement, candidateDoc!.RootElement, "$", ignored, diffs);
            return diffs;
        }
    }

    private sealed class HashFrame
    {
        public JsonElement Element { get; }
        public HashFrame? Parent { get; }
        public int ParentSlot { get; }
        public List<string>? PropertyNames { get; set; }
        public List<JsonElement>? Children { get; set; }
        public string[]? ChildHashes { get; set; }
        public int NextChild { get; set; }

        public HashFrame(JsonElement element, HashFrame? parent, int parentSlot)
        {
            Element = element;
            Parent = parent;
            ParentSlot = parentSlot;
        }
    }

    private static string HashElement(JsonElement rootElement)
    {
        var rootHash = string.Empty;
        var stack = new Stack<HashFrame>();
        stack.Push(new HashFrame(rootElement, null, -1));

        while (stack.Count > 0)
        {
            var frame = stack.Peek();
            var element = frame.Element;

            if (element.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                if (frame.Children is null)
                {
                    if (element.ValueKind == JsonValueKind.Object)
                    {
                        var propList = new List<(string Name, JsonElement Value)>();
                        foreach (var prop in element.EnumerateObject())
                        {
                            propList.Add((prop.Name, prop.Value));
                        }

                        var names = new List<string>(propList.Count);
                        var children = new List<JsonElement>(propList.Count);
                        foreach (var (name, val) in propList)
                        {
                            names.Add(name);
                            children.Add(val);
                        }

                        frame.PropertyNames = names;
                        frame.Children = children;
                        frame.ChildHashes = new string[children.Count];
                    }
                    else
                    {
                        var len = element.GetArrayLength();
                        var children = new List<JsonElement>(len);
                        foreach (var item in element.EnumerateArray())
                        {
                            children.Add(item);
                        }

                        frame.Children = children;
                        frame.ChildHashes = new string[children.Count];
                    }
                }

                if (frame.NextChild < frame.Children.Count)
                {
                    var slot = frame.NextChild++;
                    stack.Push(new HashFrame(frame.Children[slot], frame, slot));
                    continue;
                }

                string containerHash;
                if (element.ValueKind == JsonValueKind.Object)
                {
                    // Last-write-wins for duplicate keys while sorting deterministically by key.
                    var props = new SortedDictionary<string, string>(StringComparer.Ordinal);
                    for (var i = 0; i < frame.PropertyNames!.Count; i++)
                    {
                        props[frame.PropertyNames[i]] = frame.ChildHashes![i];
                    }

                    var sb = new StringBuilder("O{");
                    foreach (var (name, childHash) in props)
                    {
                        sb.Append(name.Length)
                          .Append(':')
                          .Append(name)
                          .Append('=')
                          .Append(childHash)
                          .Append(';');
                    }
                    sb.Append('}');
                    containerHash = Sha256Hex(sb.ToString());
                }
                else
                {
                    var sb = new StringBuilder("A[");
                    for (var i = 0; i < frame.ChildHashes!.Length; i++)
                    {
                        sb.Append(i)
                          .Append(':')
                          .Append(frame.ChildHashes[i])
                          .Append(';');
                    }
                    sb.Append(']');
                    containerHash = Sha256Hex(sb.ToString());
                }

                stack.Pop();
                if (frame.Parent is null)
                {
                    rootHash = containerHash;
                }
                else
                {
                    frame.Parent.ChildHashes![frame.ParentSlot] = containerHash;
                }
                continue;
            }

            var leafHash = element.ValueKind switch
            {
                JsonValueKind.String => Sha256Hex($"S:{element.GetString()}"),
                JsonValueKind.Number => Sha256Hex($"N:{CanonicalizeNumber(element)}"),
                JsonValueKind.True => Sha256Hex("B:true"),
                JsonValueKind.False => Sha256Hex("B:false"),
                JsonValueKind.Null or JsonValueKind.Undefined => Sha256Hex("NULL"),
                _ => Sha256Hex($"U:{element.GetRawText()}")
            };

            stack.Pop();
            if (frame.Parent is null)
            {
                rootHash = leafHash;
            }
            else
            {
                frame.Parent.ChildHashes![frame.ParentSlot] = leafHash;
            }
        }

        return rootHash;
    }

    private readonly struct DiffWorkItem
    {
        public bool IsEmit { get; }
        public JsonFieldDiff? Diff { get; }
        public JsonElement Baseline { get; }
        public JsonElement Candidate { get; }
        public string Path { get; }

        private DiffWorkItem(bool isEmit, JsonFieldDiff? diff, JsonElement baseline, JsonElement candidate, string path)
        {
            IsEmit = isEmit;
            Diff = diff;
            Baseline = baseline;
            Candidate = candidate;
            Path = path;
        }

        public static DiffWorkItem Emit(JsonFieldDiff diff) => new(true, diff, default, default, string.Empty);
        public static DiffWorkItem Compare(JsonElement baseline, JsonElement candidate, string path) => new(false, null, baseline, candidate, path);
    }

    private static void DiffElement(
        JsonElement rootBaseline,
        JsonElement rootCandidate,
        string rootPath,
        HashSet<string> ignored,
        List<JsonFieldDiff> diffs)
    {
        var stack = new Stack<DiffWorkItem>();
        stack.Push(DiffWorkItem.Compare(rootBaseline, rootCandidate, rootPath));
        var pending = new List<DiffWorkItem>();

        while (stack.Count > 0)
        {
            var item = stack.Pop();
            if (item.IsEmit)
            {
                diffs.Add(item.Diff!);
                continue;
            }

            var baseline = item.Baseline;
            var candidate = item.Candidate;
            var path = item.Path;

            if (IsBoolean(baseline.ValueKind) && IsBoolean(candidate.ValueKind))
            {
                if (baseline.ValueKind != candidate.ValueKind)
                {
                    diffs.Add(new JsonFieldDiff(path, "ValueChanged", FormatElement(baseline), FormatElement(candidate)));
                }
                continue;
            }

            if (baseline.ValueKind != candidate.ValueKind)
            {
                diffs.Add(new JsonFieldDiff(path, "TypeChanged", FormatElement(baseline), FormatElement(candidate)));
                continue;
            }

            switch (baseline.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    var bProps = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    foreach (var prop in baseline.EnumerateObject())
                    {
                        bProps[prop.Name] = prop.Value;
                    }

                    var cProps = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    foreach (var prop in candidate.EnumerateObject())
                    {
                        cProps[prop.Name] = prop.Value;
                    }

                    var allKeys = new SortedSet<string>(bProps.Keys, StringComparer.Ordinal);
                    foreach (var key in cProps.Keys)
                    {
                        allKeys.Add(key);
                    }

                    pending.Clear();
                    foreach (var key in allKeys)
                    {
                        if (ignored.Contains(key))
                        {
                            continue;
                        }

                        var childPath = BuildPropertyPath(path, key);
                        var inBaseline = bProps.TryGetValue(key, out var bVal);
                        var inCandidate = cProps.TryGetValue(key, out var cVal);

                        if (inBaseline && !inCandidate)
                        {
                            pending.Add(DiffWorkItem.Emit(new JsonFieldDiff(childPath, "Removed", FormatElement(bVal), null)));
                        }
                        else if (!inBaseline && inCandidate)
                        {
                            pending.Add(DiffWorkItem.Emit(new JsonFieldDiff(childPath, "Added", null, FormatElement(cVal))));
                        }
                        else if (inBaseline && inCandidate)
                        {
                            pending.Add(DiffWorkItem.Compare(bVal, cVal, childPath));
                        }
                    }

                    for (var i = pending.Count - 1; i >= 0; i--)
                    {
                        stack.Push(pending[i]);
                    }
                    break;
                }

                case JsonValueKind.Array:
                {
                    var bLen = baseline.GetArrayLength();
                    var cLen = candidate.GetArrayLength();
                    var maxLen = Math.Max(bLen, cLen);

                    pending.Clear();
                    for (var i = 0; i < maxLen; i++)
                    {
                        var childPath = $"{path}[{i}]";
                        if (i >= bLen)
                        {
                            pending.Add(DiffWorkItem.Emit(new JsonFieldDiff(childPath, "Added", null, FormatElement(candidate[i]))));
                        }
                        else if (i >= cLen)
                        {
                            pending.Add(DiffWorkItem.Emit(new JsonFieldDiff(childPath, "Removed", FormatElement(baseline[i]), null)));
                        }
                        else
                        {
                            pending.Add(DiffWorkItem.Compare(baseline[i], candidate[i], childPath));
                        }
                    }

                    for (var i = pending.Count - 1; i >= 0; i--)
                    {
                        stack.Push(pending[i]);
                    }
                    break;
                }

                case JsonValueKind.String:
                {
                    var bStr = baseline.GetString();
                    var cStr = candidate.GetString();
                    if (!string.Equals(bStr, cStr, StringComparison.Ordinal))
                    {
                        diffs.Add(new JsonFieldDiff(path, "ValueChanged", FormatElement(baseline), FormatElement(candidate)));
                    }
                    break;
                }

                case JsonValueKind.Number:
                {
                    if (!NumbersEqual(baseline, candidate))
                    {
                        diffs.Add(new JsonFieldDiff(path, "ValueChanged", baseline.GetRawText(), candidate.GetRawText()));
                    }
                    break;
                }

                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    break;
            }
        }
    }

    private static bool TryParseJson(string json, out JsonDocument? document)
    {
        try
        {
            document = JsonDocument.Parse(json, ParseOptions);
            return true;
        }
        catch (JsonException)
        {
            document = null;
            return false;
        }
    }

    private static bool IsBoolean(JsonValueKind kind) =>
        kind is JsonValueKind.True or JsonValueKind.False;

    private static bool IsValidDotIdentifier(string key)
    {
        if (key.Length == 0)
        {
            return false;
        }

        var first = key[0];
        if (!((first >= 'A' && first <= 'Z') || (first >= 'a' && first <= 'z') || first == '_'))
        {
            return false;
        }

        for (var i = 1; i < key.Length; i++)
        {
            var ch = key[i];
            var ok = (ch >= 'A' && ch <= 'Z') ||
                     (ch >= 'a' && ch <= 'z') ||
                     (ch >= '0' && ch <= '9') ||
                     ch == '_';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static string BuildPropertyPath(string parentPath, string key)
    {
        if (IsValidDotIdentifier(key))
        {
            return $"{parentPath}.{key}";
        }

        var escaped = key
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);

        return $"{parentPath}['{escaped}']";
    }

    private static string FormatElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => JsonSerializer.Serialize(element.GetString() ?? string.Empty),
        JsonValueKind.Null => "null",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => element.GetRawText()
    };

    private static (bool IsDecimal, decimal DecVal, string Canonical) InspectNumber(JsonElement element)
    {
        if (element.TryGetDecimal(out var decVal))
        {
            if (decVal == 0m)
            {
                return (true, 0m, "0");
            }

            return (true, decVal, decVal.ToString("0.############################", CultureInfo.InvariantCulture));
        }

        if (element.TryGetDouble(out var dblVal) && double.IsFinite(dblVal))
        {
            if (dblVal == 0.0)
            {
                dblVal = 0.0;
            }

            return (false, 0m, dblVal.ToString("G17", CultureInfo.InvariantCulture));
        }

        return (false, 0m, element.GetRawText());
    }

    private static string CanonicalizeNumber(JsonElement element) => InspectNumber(element).Canonical;

    private static bool NumbersEqual(JsonElement a, JsonElement b)
    {
        var na = InspectNumber(a);
        var nb = InspectNumber(b);
        if (na.IsDecimal && nb.IsDecimal)
        {
            return na.DecVal == nb.DecVal;
        }

        return string.Equals(na.Canonical, nb.Canonical, StringComparison.Ordinal);
    }

    private static string Sha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
