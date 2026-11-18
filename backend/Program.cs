using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Specter.Daemon.Cli;
using Specter.Daemon.Contracts;
using Specter.Daemon.GraphEngine;
using Specter.Daemon.Hubs;
using Specter.Daemon.Wiretap;

if (!ParseDaemonLaunchArgs(args, out var parsedPort, out var webArgs, out var launchError))
{
    return AnsiCliRunner.Run(args);
}

if (launchError is not null)
{
    Console.Error.WriteLine(launchError);
    return 2;
}

var builder = WebApplication.CreateBuilder(webArgs);

var configuredUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
var hasUrlsArg = webArgs.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase));
if (parsedPort.HasValue && !hasUrlsArg)
{
    builder.WebHost.UseUrls($"http://127.0.0.1:{parsedPort.Value}");
}
else if (string.IsNullOrWhiteSpace(configuredUrls) && !hasUrlsArg)
{
    builder.WebHost.UseUrls("http://127.0.0.1:4400");
}

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.PropertyNameCaseInsensitive = true;
});

var allowedCorsOrigins = (Environment.GetEnvironmentVariable("SPECTER_CORS_ORIGINS") ?? string.Empty)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .ToHashSet(StringComparer.OrdinalIgnoreCase);

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.SetIsOriginAllowed(origin => IsAllowedCorsOrigin(origin, allowedCorsOrigins))
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

builder.Services.AddSignalR().AddJsonProtocol(options =>
{
    options.PayloadSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
});

var wiretapDbPath = Environment.GetEnvironmentVariable("SPECTER_WIRETAP_DB");
if (string.IsNullOrWhiteSpace(wiretapDbPath))
{
    wiretapDbPath = "specter_wiretap.db";
}

builder.Services.AddSingleton(_ => new SqliteWalWiretapStore(wiretapDbPath));
builder.Services.AddSingleton<DifferentialReplayEngine>();
builder.Services.AddSingleton(_ => new HttpClient(TargetUriValidator.CreateSafeSocketsHandler(allowLoopback: false))
{
    Timeout = TimeSpan.FromSeconds(15)
});
builder.Services.AddSingleton(_ => new LoopbackEchoHttpClient(
    new HttpClient(TargetUriValidator.CreateSafeSocketsHandler(allowLoopback: true))
    {
        Timeout = TimeSpan.FromSeconds(15)
    }));

var app = builder.Build();
app.UseCors();

var jsonOptions = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true
};

const int DefaultJsonBodyLimitBytes = 1024 * 1024;     // 1 MB
const int RecordJsonBodyLimitBytes = 8 * 1024 * 1024;  // 8 MB

app.MapGet("/health", () => Results.Ok(new
{
    status = "healthy",
    service = "specter-daemon",
    timestampUtc = DateTime.UtcNow
}));

app.MapPost("/api/v1/scan", async (
    HttpRequest httpRequest,
    IHubContext<SpecterLiveHub> hubContext,
    CancellationToken ct) =>
{
    var (readStatus, body) = await TryReadOptionalJsonAsync<ScanRequest>(httpRequest, jsonOptions, DefaultJsonBodyLimitBytes, ct);
    if (readStatus == ReadJsonStatus.PayloadTooLarge)
    {
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }
    if (readStatus != ReadJsonStatus.Ok)
    {
        return Results.BadRequest(new { error = "Invalid JSON payload for scan request." });
    }

    if (!TryResolveRepoPath(body?.RepoPath, out var resolvedRepo, out var pathError))
    {
        return Results.BadRequest(new { error = pathError });
    }

    if (!Directory.Exists(resolvedRepo))
    {
        return Results.NotFound(new { error = "Repository path not found." });
    }

    ScanReportDto report;
    try
    {
        report = AnsiCliRunner.ExecuteFullScan(resolvedRepo);
    }
    catch (DirectoryNotFoundException)
    {
        return Results.NotFound(new { error = "Repository path not found." });
    }
    catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException or IOException)
    {
        return Results.BadRequest(new { error = "Unable to scan the specified repository path." });
    }

    await hubContext.Clients.All.SendAsync("ScanCompleted", report, CancellationToken.None);
    return Results.Ok(report);
});

app.MapPost("/api/v1/blast-radius", async (
    HttpRequest httpRequest,
    CancellationToken ct) =>
{
    var (readStatus, body) = await TryReadOptionalJsonAsync<BlastRadiusRequest>(httpRequest, jsonOptions, DefaultJsonBodyLimitBytes, ct);
    if (readStatus == ReadJsonStatus.PayloadTooLarge)
    {
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }
    if (readStatus != ReadJsonStatus.Ok || body is null || string.IsNullOrWhiteSpace(body.NodeId))
    {
        return Results.BadRequest(new { error = "Request body must include non-empty 'nodeId'." });
    }

    if (!TryResolveRepoPath(body.RepoPath, out var resolvedRepo, out var pathError))
    {
        return Results.BadRequest(new { error = pathError });
    }

    if (!Directory.Exists(resolvedRepo))
    {
        return Results.NotFound(new { error = "Repository path not found." });
    }

    ScanReportDto scan;
    try
    {
        scan = AnsiCliRunner.ExecuteFullScan(resolvedRepo);
    }
    catch (DirectoryNotFoundException)
    {
        return Results.NotFound(new { error = "Repository path not found." });
    }
    catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException or IOException)
    {
        return Results.BadRequest(new { error = "Unable to scan the specified repository path." });
    }

    BlastRadiusReport blastReport;
    if (string.Equals(body.NodeId.Trim(), "git-diff", StringComparison.OrdinalIgnoreCase))
    {
        blastReport = HypergraphBlastRadiusEngine.ComputeBlastRadiusFromGitDiff(resolvedRepo, scan);
    }
    else
    {
        var targetId = ResolveNodeId(scan.Nodes, body.NodeId.Trim());
        blastReport = HypergraphBlastRadiusEngine.ComputeBlastRadius(
            targetId,
            scan.Nodes,
            scan.Edges,
            scan.Cycles);
    }

    return Results.Ok(blastReport);
});

app.MapGet("/api/v1/wiretap", async (
    [FromQuery] string? q,
    [FromQuery] int? limit,
    SqliteWalWiretapStore store,
    CancellationToken ct) =>
{
    var items = await store.SearchAsync(q, limit ?? 50, ct);
    return Results.Ok(items);
});

app.MapPost("/api/v1/wiretap/record", async (
    HttpRequest httpRequest,
    SqliteWalWiretapStore store,
    HttpClient httpClient,
    IHubContext<SpecterLiveHub> hubContext,
    CancellationToken ct) =>
{
    var (readStatus, req) = await TryReadOptionalJsonAsync<RecordWiretapRequest>(httpRequest, jsonOptions, RecordJsonBodyLimitBytes, ct);
    if (readStatus == ReadJsonStatus.PayloadTooLarge)
    {
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }
    if (readStatus != ReadJsonStatus.Ok)
    {
        return Results.BadRequest(new { error = "Invalid JSON payload for wiretap record request." });
    }

    req ??= new RecordWiretapRequest();

    HttpMethod parsedMethod;
    try
    {
        parsedMethod = TargetUriValidator.ValidateAndParseHttpMethod(req.HttpMethod);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }

    var method = parsedMethod.Method;
    var rawPathAndQuery = string.IsNullOrWhiteSpace(req.PathAndQuery) ? "/api/orders/42" : req.PathAndQuery.Trim();
    if (TargetUriValidator.ContainsControlChars(rawPathAndQuery))
    {
        return Results.BadRequest(new { error = "pathAndQuery contains invalid control characters." });
    }
    var pathAndQuery = "/" + rawPathAndQuery.TrimStart('/');

    if (req.StatusCode is < 100 or > 599)
    {
        return Results.BadRequest(new { error = "statusCode must be between 100 and 599." });
    }

    if (req.DurationMs is { } reqDur && (!double.IsFinite(reqDur) || reqDur < 0.0))
    {
        return Results.BadRequest(new { error = "durationMs must be a finite non-negative number." });
    }

    var headersJson = string.IsNullOrWhiteSpace(req.RequestHeadersJson) ? "{}" : req.RequestHeadersJson;
    if (!TryParseAndValidateHeaders(headersJson, out var validatedHeaders, out var contentType, out var headerError))
    {
        return Results.BadRequest(new { error = headerError });
    }

    var id = string.IsNullOrWhiteSpace(req.Id) ? $"cassette-{Guid.NewGuid():N}" : req.Id.Trim();
    var reqBody = req.RequestBody ?? string.Empty;

    int statusCode;
    double durationMs;
    string respBody;

    if (!string.IsNullOrWhiteSpace(req.TargetUrl))
    {
        var trimmedTarget = req.TargetUrl.Trim();
        if (trimmedTarget.StartsWith("mock://", StringComparison.OrdinalIgnoreCase))
        {
            statusCode = req.StatusCode ?? 200;
            durationMs = req.DurationMs ?? 14.5;
            respBody = string.IsNullOrWhiteSpace(req.ResponseBody)
                ? JsonSerializer.Serialize(new { proxiedTarget = trimmedTarget, method, pathAndQuery, status = "ok" }, jsonOptions)
                : req.ResponseBody;
        }
        else
        {
            Uri targetUri;
            try
            {
                var baseUri = TargetUriValidator.ValidateHttpTargetUri(trimmedTarget, allowLoopback: false);
                targetUri = TargetUriValidator.CombineTargetUri(baseUri, pathAndQuery, allowLoopback: false);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            using var proxyMsg = new HttpRequestMessage(parsedMethod, targetUri);
            foreach (var (hName, hVal) in validatedHeaders)
            {
                proxyMsg.Headers.TryAddWithoutValidation(hName, hVal);
            }

            if (!string.IsNullOrEmpty(reqBody) && method != "GET" && method != "HEAD")
            {
                var mediaType = "application/json";
                if (!string.IsNullOrWhiteSpace(contentType) &&
                    MediaTypeHeaderValue.TryParse(contentType, out var parsedCt) &&
                    parsedCt.MediaType is not null)
                {
                    mediaType = parsedCt.MediaType;
                }
                proxyMsg.Content = new StringContent(reqBody, Encoding.UTF8, mediaType);
            }

            try
            {
                var sw = Stopwatch.StartNew();
                using var proxyResp = await httpClient.SendAsync(proxyMsg, HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)proxyResp.StatusCode is >= 300 and <= 399 && proxyResp.Headers.Location is not null)
                {
                    return Results.StatusCode(StatusCodes.Status502BadGateway);
                }

                respBody = await TargetUriValidator.ReadBoundedStringAsync(
                    proxyResp.Content,
                    TargetUriValidator.DefaultMaxResponseBytes,
                    ct);
                sw.Stop();

                statusCode = (int)proxyResp.StatusCode;
                durationMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return Results.Json(new { error = "Upstream target request timed out." }, statusCode: StatusCodes.Status504GatewayTimeout);
            }
            catch (HttpRequestException)
            {
                return Results.Json(new { error = "Upstream target request failed." }, statusCode: StatusCodes.Status502BadGateway);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        }
    }
    else
    {
        statusCode = req.StatusCode ?? 200;
        durationMs = req.DurationMs ?? 15.0;
        respBody = string.IsNullOrWhiteSpace(req.ResponseBody) ? "{}" : req.ResponseBody;
    }

    var cassette = new WiretapCassetteDto(
        Id: id,
        CapturedAtUtc: DateTime.UtcNow,
        HttpMethod: method,
        PathAndQuery: pathAndQuery,
        StatusCode: statusCode,
        DurationMs: durationMs,
        RequestHeadersJson: headersJson,
        RequestBody: reqBody,
        ResponseBody: respBody,
        MerkleHash: StructuralJsonDiffer.ComputeMerkleHash(respBody));

    var stored = await store.RecordAsync(cassette, ct);
    await hubContext.Clients.All.SendAsync("WiretapCaptured", stored, CancellationToken.None);
    return Results.Ok(stored);
});

app.MapPost("/api/v1/wiretap/replay", async (
    HttpContext httpContext,
    SqliteWalWiretapStore store,
    DifferentialReplayEngine replayEngine,
    HttpClient httpClient,
    LoopbackEchoHttpClient loopbackClient,
    IHubContext<SpecterLiveHub> hubContext,
    CancellationToken ct) =>
{
    var (readStatus, req) = await TryReadOptionalJsonAsync<ReplayRequest>(httpContext.Request, jsonOptions, DefaultJsonBodyLimitBytes, ct);
    if (readStatus == ReadJsonStatus.PayloadTooLarge)
    {
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }
    if (readStatus != ReadJsonStatus.Ok || req is null || string.IsNullOrWhiteSpace(req.CassetteId))
    {
        return Results.BadRequest(new { error = "Request body must include non-empty 'cassetteId'." });
    }

    var cassette = await store.GetByIdAsync(req.CassetteId.Trim(), ct);
    if (cassette is null)
    {
        return Results.NotFound(new { error = $"Wiretap cassette '{req.CassetteId}' not found." });
    }

    var hasExplicitTarget = !string.IsNullOrWhiteSpace(req.TargetUrl);
    string targetUrl;
    HttpClient activeClient;
    ReplayOptions replayOptions;

    if (hasExplicitTarget)
    {
        targetUrl = req.TargetUrl!.Trim();
        var isMockOrEcho = targetUrl.StartsWith("mock://", StringComparison.OrdinalIgnoreCase) ||
                           targetUrl.StartsWith("/api/v1/wiretap/echo", StringComparison.OrdinalIgnoreCase);

        if (!isMockOrEcho)
        {
            try
            {
                TargetUriValidator.ValidateHttpTargetUri(targetUrl, allowLoopback: false);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }

        activeClient = httpClient;
        replayOptions = new ReplayOptions(AllowLoopbackTarget: false);
    }
    else
    {
        targetUrl = BuildLocalEchoUrl(httpContext, cassette.Id);
        activeClient = loopbackClient.Client;
        replayOptions = new ReplayOptions(AllowLoopbackTarget: true);
    }

    var samplesCount = Math.Clamp(req.SamplesCount ?? 5, 1, 100);
    ReplayComparisonDto comparison;
    try
    {
        comparison = await replayEngine.ReplayAsync(cassette, targetUrl, samplesCount, activeClient, replayOptions, ct);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (TaskCanceledException) when (!ct.IsCancellationRequested)
    {
        return Results.Json(new { error = "Target replay timed out." }, statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch (HttpRequestException)
    {
        return Results.Json(new { error = "Target replay request failed." }, statusCode: StatusCodes.Status502BadGateway);
    }
    catch (InvalidOperationException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
    }

    await hubContext.Clients.All.SendAsync("ReplayCompleted", comparison, CancellationToken.None);
    return Results.Ok(comparison);
});

app.MapMethods(
    "/api/v1/wiretap/echo/{id}",
    ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"],
    async (
        string id,
        [FromQuery] int? delayMs,
        [FromQuery] bool? drift,
        HttpContext httpContext,
        SqliteWalWiretapStore store,
        CancellationToken ct) =>
    {
        if (delayMs is > 0)
        {
            await Task.Delay(Math.Clamp(delayMs.Value, 0, 2000), ct);
        }

        var cassette = await store.GetByIdAsync(id, ct);
        var statusCode = cassette?.StatusCode ?? 200;
        if (statusCode < 100 || statusCode > 599)
        {
            statusCode = 200;
        }

        if (statusCode is 204 or 205 or 304)
        {
            return Results.StatusCode(statusCode);
        }

        var body = cassette?.ResponseBody ?? JsonSerializer.Serialize(new
        {
            echoId = id,
            method = httpContext.Request.Method,
            status = "ok"
        }, jsonOptions);

        if (drift == true)
        {
            body = ApplyEchoDrift(body);
        }

        return Results.Content(body, "application/json", Encoding.UTF8, statusCode);
    });

app.MapHub<SpecterLiveHub>("/hubs/specter");

app.Run();
return 0;

static bool ParseDaemonLaunchArgs(
    string[] args,
    out int? port,
    out string[] webArgs,
    out string? errorMessage)
{
    port = null;
    errorMessage = null;

    if (args.Length == 0)
    {
        webArgs = [];
        return true;
    }

    var hasServeFlag = args.Any(a => string.Equals(a, "--serve", StringComparison.OrdinalIgnoreCase));
    var hasNonWebHostArg = false;

    for (var i = 0; i < args.Length; i++)
    {
        var arg = args[i];
        if (string.Equals(arg, "--serve", StringComparison.OrdinalIgnoreCase))
        {
            continue;
        }

        if (IsWebHostValueFlag(arg, out var inlineValue))
        {
            if (inlineValue is null)
            {
                if (i + 1 >= args.Length)
                {
                    if (!hasServeFlag)
                    {
                        hasNonWebHostArg = true;
                        break;
                    }
                    errorMessage = $"Missing value for '{arg}'.";
                    webArgs = [];
                    return true;
                }
                i++;
            }
            continue;
        }

        hasNonWebHostArg = true;
        break;
    }

    if (!hasServeFlag && hasNonWebHostArg)
    {
        webArgs = [];
        return false;
    }

    var remaining = new List<string>(args.Length);
    for (var i = 0; i < args.Length; i++)
    {
        var arg = args[i];
        if (string.Equals(arg, "--serve", StringComparison.OrdinalIgnoreCase))
        {
            continue;
        }

        if (string.Equals(arg, "--port", StringComparison.OrdinalIgnoreCase))
        {
            if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out var p) || p < 1 || p > 65535)
            {
                errorMessage = "Invalid --port value. Expected an integer between 1 and 65535.";
                webArgs = [];
                return true;
            }
            port = p;
            i++;
            continue;
        }

        if (arg.StartsWith("--port=", StringComparison.OrdinalIgnoreCase))
        {
            var rawPort = arg["--port=".Length..];
            if (!int.TryParse(rawPort, out var p) || p < 1 || p > 65535)
            {
                errorMessage = "Invalid --port value. Expected an integer between 1 and 65535.";
                webArgs = [];
                return true;
            }
            port = p;
            continue;
        }

        remaining.Add(arg);
    }

    webArgs = remaining.ToArray();
    return true;
}

static bool IsWebHostValueFlag(string arg, out string? inlineValue)
{
    inlineValue = null;
    foreach (var flag in new[] { "--port", "--urls", "--environment", "--contentRoot", "--applicationName" })
    {
        if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (arg.StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase))
        {
            inlineValue = arg[(flag.Length + 1)..];
            return true;
        }
    }
    return false;
}

static bool IsAllowedCorsOrigin(string origin, HashSet<string> extraAllowedOrigins)
{
    if (string.IsNullOrWhiteSpace(origin))
    {
        return false;
    }

    if (extraAllowedOrigins.Contains(origin.Trim()))
    {
        return true;
    }

    if (Uri.TryCreate(origin, UriKind.Absolute, out var uri))
    {
        var isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        return isHttp && uri.IsLoopback;
    }

    return false;
}

static async Task<(ReadJsonStatus Status, T? Value)> TryReadOptionalJsonAsync<T>(
    HttpRequest request,
    JsonSerializerOptions options,
    int maxBytes,
    CancellationToken ct) where T : class
{
    if (request.ContentLength is { } contentLength && contentLength > maxBytes)
    {
        return (ReadJsonStatus.PayloadTooLarge, null);
    }

    using var ms = new MemoryStream();
    var buffer = new byte[16384];
    var totalRead = 0;

    while (true)
    {
        var read = await request.Body.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
        if (read == 0)
        {
            break;
        }

        totalRead += read;
        if (totalRead > maxBytes)
        {
            return (ReadJsonStatus.PayloadTooLarge, null);
        }

        ms.Write(buffer, 0, read);
    }

    if (ms.Length == 0)
    {
        return (ReadJsonStatus.Ok, null);
    }

    var raw = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    if (string.IsNullOrWhiteSpace(raw))
    {
        return (ReadJsonStatus.Ok, null);
    }

    try
    {
        var value = JsonSerializer.Deserialize<T>(raw, options);
        return (ReadJsonStatus.Ok, value);
    }
    catch (JsonException)
    {
        return (ReadJsonStatus.InvalidJson, null);
    }
}

static bool TryResolveRepoPath(string? requestedPath, out string resolvedPath, out string? errorMessage)
{
    resolvedPath = string.Empty;
    errorMessage = null;

    var relativeOrTarget = string.IsNullOrWhiteSpace(requestedPath)
        ? Path.Combine("samples", "SampleCommerceRepo")
        : requestedPath.Trim();

    if (relativeOrTarget.IndexOf('\0') >= 0)
    {
        errorMessage = "Repository path contains invalid null characters.";
        return false;
    }

    if (relativeOrTarget.StartsWith(@"\\", StringComparison.Ordinal) ||
        relativeOrTarget.StartsWith("//", StringComparison.Ordinal))
    {
        errorMessage = "UNC and device repository paths are not allowed.";
        return false;
    }

    var segments = relativeOrTarget.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
    if (segments.Any(seg => seg == ".."))
    {
        errorMessage = "Path traversal segments ('..') are not allowed in repository path.";
        return false;
    }

    var allowedRoot = Environment.GetEnvironmentVariable("SPECTER_ALLOWED_ROOT");
    string candidateFull;

    try
    {
        if (Path.IsPathRooted(relativeOrTarget))
        {
            candidateFull = Path.GetFullPath(relativeOrTarget);
        }
        else
        {
            var direct = Path.GetFullPath(relativeOrTarget);
            if (Directory.Exists(direct))
            {
                candidateFull = direct;
            }
            else
            {
                candidateFull = direct;
                foreach (var startRoot in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
                {
                    var dir = new DirectoryInfo(startRoot);
                    for (var depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
                    {
                        var probe = Path.GetFullPath(Path.Combine(dir.FullName, relativeOrTarget));
                        if (Directory.Exists(probe))
                        {
                            candidateFull = probe;
                            goto ResolvedCandidate;
                        }
                    }
                }
            }
        }
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
    {
        errorMessage = "Invalid repository path.";
        return false;
    }

ResolvedCandidate:
    if (!string.IsNullOrWhiteSpace(allowedRoot))
    {
        var fullAllowed = Path.GetFullPath(allowedRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var prefix = fullAllowed + Path.DirectorySeparatorChar;
        var normCandidate = candidateFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (!string.Equals(normCandidate, fullAllowed, StringComparison.OrdinalIgnoreCase) &&
            !candidateFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = "Repository path is outside the allowed workspace root.";
            return false;
        }
    }

    resolvedPath = candidateFull;
    return true;
}

static bool TryParseAndValidateHeaders(
    string headersJson,
    out List<(string Name, string Value)> headers,
    out string? contentType,
    out string? error)
{
    headers = [];
    contentType = null;
    error = null;

    try
    {
        using var headerDoc = JsonDocument.Parse(headersJson);
        if (headerDoc.RootElement.ValueKind != JsonValueKind.Object)
        {
            error = "requestHeadersJson must be a JSON object.";
            return false;
        }

        foreach (var prop in headerDoc.RootElement.EnumerateObject())
        {
            if (!TargetUriValidator.IsValidRfc9110Token(prop.Name))
            {
                error = $"Invalid header name '{prop.Name}'.";
                return false;
            }

            var val = prop.Value.ValueKind == JsonValueKind.String
                ? prop.Value.GetString() ?? string.Empty
                : prop.Value.GetRawText();

            if (!TargetUriValidator.IsValidHeaderValue(val))
            {
                error = $"Header '{prop.Name}' contains invalid control characters.";
                return false;
            }

            if (TargetUriValidator.IsHopByHopOrManagedHeader(prop.Name))
            {
                continue;
            }

            if (string.Equals(prop.Name, "Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                contentType = val;
                continue;
            }

            headers.Add((prop.Name, val));
        }

        return true;
    }
    catch (JsonException)
    {
        error = "requestHeadersJson must be valid JSON.";
        return false;
    }
}

static string ResolveNodeId(IReadOnlyList<HypergraphNode> nodes, string requestedId)
{
    var exact = nodes.FirstOrDefault(n => string.Equals(n.Id, requestedId, StringComparison.Ordinal));
    if (exact is not null)
    {
        return exact.Id;
    }

    var ci = nodes.FirstOrDefault(n => string.Equals(n.Id, requestedId, StringComparison.OrdinalIgnoreCase));
    if (ci is not null)
    {
        return ci.Id;
    }

    var byLabel = nodes.FirstOrDefault(n => string.Equals(n.Label, requestedId, StringComparison.OrdinalIgnoreCase));
    return byLabel?.Id ?? requestedId;
}

static string BuildLocalEchoUrl(HttpContext httpContext, string cassetteId)
{
    var escapedId = Uri.EscapeDataString(cassetteId);
    if (httpContext.Connection.LocalPort > 0 &&
        string.Equals(httpContext.Request.Scheme, "http", StringComparison.OrdinalIgnoreCase))
    {
        return $"http://127.0.0.1:{httpContext.Connection.LocalPort}/api/v1/wiretap/echo/{escapedId}";
    }

    return $"/api/v1/wiretap/echo/{escapedId}";
}

static string ApplyEchoDrift(string body)
{
    try
    {
        var node = JsonNode.Parse(body);
        if (node is JsonObject obj)
        {
            obj["echoDrift"] = true;
            return obj.ToJsonString();
        }

        if (node is JsonArray arr)
        {
            arr.Add(JsonValue.Create("echo-drift-marker"));
            return arr.ToJsonString();
        }
    }
    catch (JsonException)
    {
        // Ignore non-JSON body.
    }

    return body;
}

internal enum ReadJsonStatus
{
    Ok,
    InvalidJson,
    PayloadTooLarge
}

internal sealed record LoopbackEchoHttpClient(HttpClient Client);

internal sealed record ScanRequest(string? RepoPath = null);

internal sealed record BlastRadiusRequest(string? RepoPath = null, string? NodeId = null);

internal sealed record RecordWiretapRequest(
    string? Id = null,
    string? HttpMethod = null,
    string? PathAndQuery = null,
    int? StatusCode = null,
    double? DurationMs = null,
    string? RequestHeadersJson = null,
    string? RequestBody = null,
    string? ResponseBody = null,
    string? TargetUrl = null);

internal sealed record ReplayRequest(
    string? CassetteId = null,
    string? TargetUrl = null,
    int? SamplesCount = null);

public partial class Program { }
