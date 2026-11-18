using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Specter.Daemon.Contracts;

namespace Specter.Daemon.Wiretap;

/// <summary>
/// Executes differential HTTP replays of captured wiretap cassettes, computing structural JSON diffs
/// and Welch's unequal-variances t-test latency regression statistics.
/// </summary>
public sealed class DifferentialReplayEngine
{
    private static readonly HttpClient SharedHttpClient = new(TargetUriValidator.CreateSafeSocketsHandler(allowLoopback: false))
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private static readonly double[] LanczosCoefficients =
    [
        0.99999999999980993,
        676.5203681218851,
        -1259.1392167224028,
        771.32342877765313,
        -176.61502916214059,
        12.507343278686905,
        -0.13857109526572012,
        9.9843695780195716e-6,
        1.5056327351493116e-7
    ];

    /// <summary>
    /// Computes two-tailed Welch's t-test with Welch-Satterthwaite degrees of freedom.
    /// Positive TStatistic indicates candidateMean &gt; baselineMean (slower candidate latency).
    /// </summary>
    public static (double TStatistic, double PValue, bool IsRegression) ComputeWelchTTest(
        IReadOnlyList<double> baselineSamples,
        IReadOnlyList<double> candidateSamples,
        double alpha = 0.05)
    {
        if (baselineSamples is null || candidateSamples is null ||
            baselineSamples.Count < 2 || candidateSamples.Count < 2 ||
            !double.IsFinite(alpha) || alpha <= 0.0 || alpha >= 1.0)
        {
            return (0.0, 1.0, false);
        }

        for (var i = 0; i < baselineSamples.Count; i++)
        {
            if (!double.IsFinite(baselineSamples[i]))
            {
                return (0.0, 1.0, false);
            }
        }

        for (var i = 0; i < candidateSamples.Count; i++)
        {
            if (!double.IsFinite(candidateSamples[i]))
            {
                return (0.0, 1.0, false);
            }
        }

        var n1 = baselineSamples.Count;
        var n2 = candidateSamples.Count;

        var mean1 = ComputeMean(baselineSamples);
        var mean2 = ComputeMean(candidateSamples);

        var var1 = Math.Max(0.0, ComputeSampleVariance(baselineSamples, mean1));
        var var2 = Math.Max(0.0, ComputeSampleVariance(candidateSamples, mean2));

        var se1 = var1 / n1;
        var se2 = var2 / n2;
        var seSum = se1 + se2;

        if (seSum <= 0.0 || !double.IsFinite(seSum))
        {
            if (mean2 == mean1)
            {
                return (0.0, 1.0, false);
            }

            var direction = mean2 > mean1 ? 1.0 : -1.0;
            return (direction * 1e6, 0.0, mean2 > mean1 && alpha > 0.0);
        }

        var se = Math.Sqrt(seSum);
        var tStat = (mean2 - mean1) / se;
        if (!double.IsFinite(tStat))
        {
            return (0.0, 1.0, false);
        }

        var denom = ((se1 * se1) / (n1 - 1)) + ((se2 * se2) / (n2 - 1));
        var df = denom > 0.0 && double.IsFinite(denom) ? (seSum * seSum) / denom : (n1 + n2 - 2);
        if (!double.IsFinite(df) || df < 1.0)
        {
            df = Math.Max(1.0, n1 + n2 - 2);
        }

        var pValue = TwoTailedStudentTPValue(Math.Abs(tStat), df);
        if (!double.IsFinite(pValue))
        {
            pValue = 1.0;
        }

        var isRegression = mean2 > mean1 && pValue < alpha;

        return (tStat, pValue, isRegression);
    }

    /// <summary>
    /// Replays a cassette <paramref name="samplesCount"/> times against <paramref name="targetUrl"/>
    /// (or self-simulates for mock:// or relative /api/v1/wiretap/echo targets) and computes
    /// structural payload diffs and Welch latency regression metrics.
    /// </summary>
    public Task<ReplayComparisonDto> ReplayAsync(
        WiretapCassetteDto cassette,
        string targetUrl,
        int samplesCount = 5,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
        => ReplayAsync(cassette, targetUrl, samplesCount, httpClient, new ReplayOptions(AllowLoopbackTarget: false), ct);

    /// <summary>
    /// Replays a cassette with explicit <see cref="ReplayOptions"/> controlling loopback target eligibility.
    /// </summary>
    public async Task<ReplayComparisonDto> ReplayAsync(
        WiretapCassetteDto cassette,
        string targetUrl,
        int samplesCount,
        HttpClient? httpClient,
        ReplayOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cassette);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(targetUrl))
        {
            throw new ArgumentException("Target URL cannot be empty.", nameof(targetUrl));
        }

        var safeBaselineMs = double.IsFinite(cassette.DurationMs) ? Math.Max(0.0, cassette.DurationMs) : 0.0;
        var count = Math.Clamp(samplesCount, 1, 100);
        var latenciesMs = new List<double>(count);
        var lastResponseBody = string.Empty;

        var isSelfSimulated = IsSelfSimulatedTarget(targetUrl, httpClient);

        if (isSelfSimulated)
        {
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (elapsedMs, body) = await SimulateReplayAsync(cassette, safeBaselineMs, targetUrl, i, ct).ConfigureAwait(false);
                latenciesMs.Add(elapsedMs);
                lastResponseBody = body;
            }
        }
        else
        {
            var client = httpClient ?? SharedHttpClient;
            var requestUri = BuildTargetUri(targetUrl, cassette.PathAndQuery, client.BaseAddress, options.AllowLoopbackTarget);

            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                using var request = BuildHttpRequest(cassette, requestUri);
                var sw = Stopwatch.StartNew();
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                if ((int)response.StatusCode is >= 300 and <= 399 && response.Headers.Location is not null)
                {
                    throw new InvalidOperationException("HTTP redirects are disallowed during differential replay.");
                }
                lastResponseBody = await TargetUriValidator.ReadBoundedStringAsync(
                    response.Content,
                    TargetUriValidator.DefaultMaxResponseBytes,
                    ct).ConfigureAwait(false);
                sw.Stop();

                latenciesMs.Add(sw.Elapsed.TotalMilliseconds);
            }
        }

        var candidateMeanMs = ComputeMean(latenciesMs);
        var candidateP95Ms = ComputePercentile(latenciesMs, 0.95);
        var baselineSamples = SynthesizeBaselineSamples(safeBaselineMs);
        var (tStat, pValue, isRegression) = ComputeWelchTTest(baselineSamples, latenciesMs);

        var diffs = StructuralJsonDiffer.DiffJson(cassette.ResponseBody, lastResponseBody);

        return new ReplayComparisonDto(
            CassetteId: cassette.Id,
            TargetUrl: targetUrl,
            SamplesCount: count,
            BaselineMs: Math.Round(safeBaselineMs, 3),
            CandidateMeanMs: Math.Round(candidateMeanMs, 3),
            CandidateP95Ms: Math.Round(candidateP95Ms, 3),
            WelchTStatistic: Math.Round(tStat, 4),
            WelchPValue: Math.Round(pValue, 6),
            IsPerformanceRegression: isRegression,
            IsPayloadIdentical: diffs.Count == 0,
            PayloadDiffs: diffs);
    }

    private static bool IsSelfSimulatedTarget(string targetUrl, HttpClient? httpClient)
    {
        if (targetUrl.StartsWith("mock://", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var isEchoRelative = targetUrl.StartsWith("/api/v1/wiretap/echo", StringComparison.OrdinalIgnoreCase);
        return isEchoRelative && httpClient?.BaseAddress is null;
    }

    private static async Task<(double ElapsedMs, string Body)> SimulateReplayAsync(
        WiretapCassetteDto cassette,
        double safeBaselineMs,
        string targetUrl,
        int sampleIndex,
        CancellationToken ct)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();

        var lower = targetUrl.ToLowerInvariant();
        var isSlow = lower.Contains("slow", StringComparison.Ordinal) ||
                     lower.Contains("regression", StringComparison.Ordinal);
        var isDrift = lower.Contains("drift", StringComparison.Ordinal) ||
                      lower.Contains("diff", StringComparison.Ordinal);

        double[] jitterFactors = [-0.035, -0.015, 0.0, 0.018, 0.032];
        var jitter = jitterFactors[sampleIndex % jitterFactors.Length];

        var baseLatency = Math.Max(1.0, safeBaselineMs);
        var simulatedLatency = isSlow
            ? Math.Max(40.0, baseLatency * 3.0 + 18.0) * (1.0 + jitter)
            : baseLatency * (1.0 + jitter);

        var body = isDrift
            ? InjectDeterministicDrift(cassette.ResponseBody)
            : cassette.ResponseBody;

        return (simulatedLatency, body);
    }

    private static string InjectDeterministicDrift(string baselineBody)
    {
        if (string.IsNullOrWhiteSpace(baselineBody))
        {
            return "{\"replayDrift\":true}";
        }

        try
        {
            var node = JsonNode.Parse(baselineBody);
            if (node is JsonObject obj)
            {
                obj["replayDriftDetected"] = true;
                if (obj.ContainsKey("totalCents") && obj["totalCents"] is JsonValue val && val.TryGetValue<long>(out var cents))
                {
                    obj["totalCents"] = cents + 500;
                }
                return obj.ToJsonString();
            }

            if (node is JsonArray arr)
            {
                arr.Add(JsonValue.Create("drift-marker"));
                return arr.ToJsonString();
            }
        }
        catch (JsonException)
        {
            // Fall back to string suffix if payload isn't JSON.
        }

        return baselineBody + " [drift]";
    }

    private static Uri BuildTargetUri(string targetUrl, string cassettePathAndQuery, Uri? clientBaseAddress, bool allowLoopback)
    {
        if (TargetUriValidator.ContainsControlChars(targetUrl))
        {
            throw new ArgumentException("Target URL contains invalid control characters.", nameof(targetUrl));
        }

        if (Uri.TryCreate(targetUrl, UriKind.Absolute, out var absolute))
        {
            return TargetUriValidator.CombineTargetUri(absolute, cassettePathAndQuery, allowLoopback);
        }

        if (clientBaseAddress is not null)
        {
            var rel = "/" + targetUrl.Trim().TrimStart('/');
            var combined = new Uri(clientBaseAddress, rel);
            if (Uri.Compare(combined, clientBaseAddress, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) != 0)
            {
                throw new ArgumentException("Relative targetUrl attempted to alter base address.", nameof(targetUrl));
            }
            return TargetUriValidator.ValidateParsedHttpUri(combined, allowLoopback: true);
        }

        throw new ArgumentException($"Target URL '{targetUrl}' must be an absolute HTTP(S) URI, mock://, or relative echo path.", nameof(targetUrl));
    }

    private static HttpRequestMessage BuildHttpRequest(WiretapCassetteDto cassette, Uri targetUri)
    {
        var method = TargetUriValidator.ValidateAndParseHttpMethod(cassette.HttpMethod);
        var request = new HttpRequestMessage(method, targetUri);

        string? contentType = null;

        if (!string.IsNullOrWhiteSpace(cassette.RequestHeadersJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(cassette.RequestHeadersJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        var val = prop.Value.ValueKind == JsonValueKind.String
                            ? prop.Value.GetString() ?? string.Empty
                            : prop.Value.GetRawText();

                        if (TargetUriValidator.IsHopByHopOrManagedHeader(prop.Name) ||
                            !TargetUriValidator.IsValidRfc9110Token(prop.Name) ||
                            !TargetUriValidator.IsValidHeaderValue(val))
                        {
                            continue;
                        }

                        if (string.Equals(prop.Name, "Content-Type", StringComparison.OrdinalIgnoreCase))
                        {
                            contentType = val;
                            continue;
                        }

                        request.Headers.TryAddWithoutValidation(prop.Name, val);
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed stored header JSON.
            }
        }

        var allowsBody = method != HttpMethod.Get && method != HttpMethod.Head;
        if (allowsBody || !string.IsNullOrEmpty(cassette.RequestBody))
        {
            var mediaType = "application/json";
            if (!string.IsNullOrWhiteSpace(contentType) && MediaTypeHeaderValue.TryParse(contentType, out var parsedCt) && parsedCt.MediaType is not null)
            {
                mediaType = parsedCt.MediaType;
            }

            request.Content = new StringContent(cassette.RequestBody ?? string.Empty, Encoding.UTF8, mediaType);
        }

        return request;
    }

    private static double[] SynthesizeBaselineSamples(double baselineDurationMs)
    {
        var center = Math.Max(0.05, baselineDurationMs);
        return
        [
            center * 0.96,
            center * 0.98,
            center,
            center * 1.02,
            center * 1.04
        ];
    }

    private static double ComputeMean(IReadOnlyList<double> values)
    {
        double sum = 0;
        for (var i = 0; i < values.Count; i++)
        {
            sum += values[i];
        }
        return sum / values.Count;
    }

    private static double ComputeSampleVariance(IReadOnlyList<double> values, double mean)
    {
        double sumSq = 0;
        for (var i = 0; i < values.Count; i++)
        {
            var diff = values[i] - mean;
            sumSq += diff * diff;
        }
        return sumSq / (values.Count - 1);
    }

    private static double ComputePercentile(IReadOnlyList<double> values, double percentile)
    {
        if (values.Count == 0)
        {
            return 0.0;
        }

        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        var pos = percentile * (sorted.Length - 1);
        var lower = (int)Math.Floor(pos);
        var upper = (int)Math.Ceiling(pos);
        if (lower == upper)
        {
            return sorted[lower];
        }

        var fraction = pos - lower;
        return sorted[lower] + fraction * (sorted[upper] - sorted[lower]);
    }

    private static double TwoTailedStudentTPValue(double absT, double df)
    {
        if (double.IsNaN(absT) || double.IsNaN(df) || df <= 0.0)
        {
            return 1.0;
        }

        if (absT == 0.0)
        {
            return 1.0;
        }

        if (double.IsInfinity(absT))
        {
            return 0.0;
        }

        if (df > 1e8)
        {
            return Math.Clamp(Erfc(absT / Math.Sqrt(2.0)), 0.0, 1.0);
        }

        var x = df / (df + absT * absT);
        return Math.Clamp(RegularizedIncompleteBeta(df * 0.5, 0.5, x), 0.0, 1.0);
    }

    private static double Erfc(double x)
    {
        if (x < 0.0)
        {
            return 2.0 - Erfc(-x);
        }

        if (x == 0.0)
        {
            return 1.0;
        }

        if (x > 27.0)
        {
            return 0.0;
        }

        var x2 = x * x;
        if (x < 1.5)
        {
            // Power series for erf(x): 2/sqrt(pi) * sum_{n=0} (-1)^n x^(2n+1) / (n! (2n+1))
            var term = x;
            var sum = term;
            for (var n = 1; n <= 40; n++)
            {
                term *= -x2 / n;
                var delta = term / (2 * n + 1);
                sum += delta;
                if (Math.Abs(delta) < 1e-16 * Math.Abs(sum))
                {
                    break;
                }
            }
            var erf = (2.0 / Math.Sqrt(Math.PI)) * sum;
            return Math.Clamp(1.0 - erf, 0.0, 1.0);
        }

        // Continued fraction for Q(0.5, x^2) = erfc(x)
        const double a = 0.5;
        const double fpMin = 1.0e-300;
        var b = x2 + 1.0 - a;
        var c = 1.0 / fpMin;
        var d = 1.0 / b;
        var h = d;
        for (var i = 1; i <= 200; i++)
        {
            var an = -i * (i - a);
            b += 2.0;
            d = an * d + b;
            if (Math.Abs(d) < fpMin) d = fpMin;
            c = b + an / c;
            if (Math.Abs(c) < fpMin) c = fpMin;
            d = 1.0 / d;
            var del = d * c;
            h *= del;
            if (Math.Abs(del - 1.0) < 3.0e-15)
            {
                break;
            }
        }

        var logPrefactor = -x2 + a * Math.Log(x2) - LogGamma(a);
        return Math.Clamp(Math.Exp(logPrefactor) * h, 0.0, 1.0);
    }

    private static double RegularizedIncompleteBeta(double a, double b, double x)
    {
        if (x <= 0.0)
        {
            return 0.0;
        }

        if (x >= 1.0)
        {
            return 1.0;
        }

        var logBeta = LogGamma(a + b) - LogGamma(a) - LogGamma(b);
        var bt = Math.Exp(logBeta + a * Math.Log(x) + b * Math.Log(1.0 - x));

        if (x < (a + 1.0) / (a + b + 2.0))
        {
            return Math.Clamp(bt * BetaContinuedFraction(a, b, x) / a, 0.0, 1.0);
        }

        return Math.Clamp(1.0 - bt * BetaContinuedFraction(b, a, 1.0 - x) / b, 0.0, 1.0);
    }

    private static double BetaContinuedFraction(double a, double b, double x)
    {
        const int maxIterations = 500;
        const double eps = 3.0e-14;
        const double fpMin = 1.0e-300;

        var qab = a + b;
        var qap = a + 1.0;
        var qam = a - 1.0;
        var c = 1.0;
        var d = 1.0 - qab * x / qap;
        if (Math.Abs(d) < fpMin) d = fpMin;
        d = 1.0 / d;
        var h = d;

        for (var m = 1; m <= maxIterations; m++)
        {
            var m2 = 2 * m;
            var aa = m * (b - m) * x / ((qam + m2) * (a + m2));
            d = 1.0 + aa * d;
            if (Math.Abs(d) < fpMin) d = fpMin;
            c = 1.0 + aa / c;
            if (Math.Abs(c) < fpMin) c = fpMin;
            d = 1.0 / d;
            h *= d * c;

            aa = -(a + m) * (qab + m) * x / ((a + m2) * (qap + m2));
            d = 1.0 + aa * d;
            if (Math.Abs(d) < fpMin) d = fpMin;
            c = 1.0 + aa / c;
            if (Math.Abs(c) < fpMin) c = fpMin;
            d = 1.0 / d;
            var del = d * c;
            h *= del;
            if (Math.Abs(del - 1.0) < eps)
            {
                break;
            }
        }

        return h;
    }

    private static double LogGamma(double z)
    {
        if (z < 0.5)
        {
            return Math.Log(Math.PI / Math.Sin(Math.PI * z)) - LogGamma(1.0 - z);
        }

        z -= 1.0;
        var x = LanczosCoefficients[0];
        for (var i = 1; i < LanczosCoefficients.Length; i++)
        {
            x += LanczosCoefficients[i] / (z + i);
        }

        var t = z + 7.5;
        return 0.5 * Math.Log(2.0 * Math.PI) + (z + 0.5) * Math.Log(t) - t + Math.Log(x);
    }
}
