using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Specter.Daemon.Contracts;

namespace Specter.Daemon.Wiretap;

/// <summary>
/// Provides recursive structural SHA-256 Merkle hashing and JSONPath-based structural diffing over JSON payloads.
/// </summary>
public static class StructuralJsonDiffer
{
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
            using var doc = JsonDocument.Parse(json);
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

    private static string HashElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var props = new SortedDictionary<string, string>(StringComparer.Ordinal);
                foreach (var prop in element.EnumerateObject())
                {
                    props[prop.Name] = HashElement(prop.Value);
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
                return Sha256Hex(sb.ToString());
            }

            case JsonValueKind.Array:
            {
                var sb = new StringBuilder("A[");
                var idx = 0;
                foreach (var item in element.EnumerateArray())
                {
                    sb.Append(idx++)
                      .Append(':')
                      .Append(HashElement(item))
                      .Append(';');
                }
                sb.Append(']');
                return Sha256Hex(sb.ToString());
            }

            case JsonValueKind.String:
                return Sha256Hex($"S:{element.GetString()}");

            case JsonValueKind.Number:
                return Sha256Hex($"N:{CanonicalizeNumber(element)}");

            case JsonValueKind.True:
                return Sha256Hex("B:true");

            case JsonValueKind.False:
                return Sha256Hex("B:false");

            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return Sha256Hex("NULL");

            default:
                return Sha256Hex($"U:{element.GetRawText()}");
        }
    }

    private static void DiffElement(
        JsonElement baseline,
        JsonElement candidate,
        string path,
        HashSet<string> ignored,
        List<JsonFieldDiff> diffs)
    {
        if (IsBoolean(baseline.ValueKind) && IsBoolean(candidate.ValueKind))
        {
            if (baseline.ValueKind != candidate.ValueKind)
            {
                diffs.Add(new JsonFieldDiff(path, "ValueChanged", FormatElement(baseline), FormatElement(candidate)));
            }
            return;
        }

        if (baseline.ValueKind != candidate.ValueKind)
        {
            diffs.Add(new JsonFieldDiff(path, "TypeChanged", FormatElement(baseline), FormatElement(candidate)));
            return;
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
                        diffs.Add(new JsonFieldDiff(childPath, "Removed", FormatElement(bVal), null));
                    }
                    else if (!inBaseline && inCandidate)
                    {
                        diffs.Add(new JsonFieldDiff(childPath, "Added", null, FormatElement(cVal)));
                    }
                    else if (inBaseline && inCandidate)
                    {
                        DiffElement(bVal, cVal, childPath, ignored, diffs);
                    }
                }
                break;
            }

            case JsonValueKind.Array:
            {
                var bLen = baseline.GetArrayLength();
                var cLen = candidate.GetArrayLength();
                var maxLen = Math.Max(bLen, cLen);

                for (var i = 0; i < maxLen; i++)
                {
                    var childPath = $"{path}[{i}]";
                    if (i >= bLen)
                    {
                        diffs.Add(new JsonFieldDiff(childPath, "Added", null, FormatElement(candidate[i])));
                    }
                    else if (i >= cLen)
                    {
                        diffs.Add(new JsonFieldDiff(childPath, "Removed", FormatElement(baseline[i]), null));
                    }
                    else
                    {
                        DiffElement(baseline[i], candidate[i], childPath, ignored, diffs);
                    }
                }
                break;
            }

            case JsonValueKind.String:
            {
                var bStr = baseline.GetString();
                var cStr = candidate.GetString();
                if (!string.Equals(bStr, cStr, StringComparison.Ordinal))
                {
                    diffs.Add(new JsonFieldDiff(path, "ValueChanged", bStr, cStr));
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

    private static bool TryParseJson(string json, out JsonDocument? document)
    {
        try
        {
            document = JsonDocument.Parse(json);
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

    private static string BuildPropertyPath(string parentPath, string key)
    {
        var needsBracket = key.Length == 0 || key.Any(ch => ch is '.' or '[' or ']' || char.IsWhiteSpace(ch));
        if (needsBracket)
        {
            var escaped = key.Replace("'", "\\'", StringComparison.Ordinal);
            return $"{parentPath}['{escaped}']";
        }

        return $"{parentPath}.{key}";
    }

    private static string FormatElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() ?? string.Empty,
        JsonValueKind.Null => "null",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => element.GetRawText()
    };

    private static string CanonicalizeNumber(JsonElement element)
    {
        if (element.TryGetInt64(out var intVal))
        {
            return intVal.ToString(CultureInfo.InvariantCulture);
        }

        if (element.TryGetDouble(out var dblVal) && !double.IsNaN(dblVal) && !double.IsInfinity(dblVal))
        {
            return dblVal.ToString("G15", CultureInfo.InvariantCulture);
        }

        return element.GetRawText();
    }

    private static bool NumbersEqual(JsonElement a, JsonElement b)
    {
        if (a.TryGetInt64(out var aLong) && b.TryGetInt64(out var bLong))
        {
            return aLong == bLong;
        }

        if (a.TryGetDecimal(out var aDec) && b.TryGetDecimal(out var bDec))
        {
            return aDec == bDec;
        }

        if (a.TryGetDouble(out var aDbl) && b.TryGetDouble(out var bDbl))
        {
            return Math.Abs(aDbl - bDbl) <= 1e-12 * Math.Max(1.0, Math.Max(Math.Abs(aDbl), Math.Abs(bDbl)));
        }

        return string.Equals(a.GetRawText(), b.GetRawText(), StringComparison.Ordinal);
    }

    private static string Sha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
