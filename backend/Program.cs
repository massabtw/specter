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

var isServeFlag = args.Any(a => string.Equals(a, "--serve", StringComparison.OrdinalIgnoreCase));
var isCliCommand = args.Length > 0 && !isServeFlag &&
    (string.Equals(args[0], "scan", StringComparison.OrdinalIgnoreCase) ||
     string.Equals(args[0], "blast", StringComparison.OrdinalIgnoreCase) ||
     string.Equals(args[0], "--help", StringComparison.OrdinalIgnoreCase) ||
     string.Equals(args[0], "-h", StringComparison.OrdinalIgnoreCase));

if (isCliCommand)
{
    return AnsiCliRunner.Run(args);
}

var webArgs = args.Where(a => !string.Equals(a, "--serve", StringComparison.OrdinalIgnoreCase)).ToArray();
var builder = WebApplication.CreateBuilder(webArgs);

var configuredUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
var hasUrlsArg = webArgs.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase));
if (string.IsNullOrWhiteSpace(configuredUrls) && !hasUrlsArg)
{
    builder.WebHost.UseUrls("http://0.0.0.0:4400");
}

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.PropertyNameCaseInsensitive = true;
});

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.SetIsOriginAllowed(_ => true)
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
builder.Services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromSeconds(15) });

var app = builder.Build();
app.UseCors();

var jsonOptions = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true
};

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
    var (parsedOk, body) = await TryReadOptionalJsonAsync<ScanRequest>(httpRequest, jsonOptions, ct);
    if (!parsedOk)
    {
        return Results.BadRequest(new { error = "Invalid JSON payload for scan request." });
    }

    var resolvedRepo = ResolveRepoPath(body?.RepoPath);
    if (!Directory.Exists(resolvedRepo))
    {
        return Results.NotFound(new { error = $"Repository path not found: {resolvedRepo}" });
    }

    var report = AnsiCliRunner.ExecuteFullScan(resolvedRepo);
    await hubContext.Clients.All.SendAsync("ScanCompleted", report, ct);
    return Results.Ok(report);
});

app.MapPost("/api/v1/blast-radius", async (
    HttpRequest httpRequest,
    CancellationToken ct) =>
{
    var (parsedOk, body) = await TryReadOptionalJsonAsync<BlastRadiusRequest>(httpRequest, jsonOptions, ct);
    if (!parsedOk || body is null || string.IsNullOrWhiteSpace(body.NodeId))
    {
        return Results.BadRequest(new { error = "Request body must include non-empty 'nodeId'." });
    }

    var resolvedRepo = ResolveRepoPath(body.RepoPath);
    if (!Directory.Exists(resolvedRepo))
    {
        return Results.NotFound(new { error = $"Repository path not found: {resolvedRepo}" });
    }

    var scan = AnsiCliRunner.ExecuteFullScan(resolvedRepo);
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
    var (parsedOk, req) = await TryReadOptionalJsonAsync<RecordWiretapRequest>(httpRequest, jsonOptions, ct);
    if (!parsedOk)
    {
        return Results.BadRequest(new { error = "Invalid JSON payload for wiretap record request." });
    }

    req ??= new RecordWiretapRequest();

    var id = string.IsNullOrWhiteSpace(req.Id) ? $"cassette-{Guid.NewGuid():N}"[..20] : req.Id.Trim();
    var method = string.IsNullOrWhiteSpace(req.HttpMethod) ? "GET" : req.HttpMethod.Trim().ToUpperInvariant();
    var pathAndQuery = string.IsNullOrWhiteSpace(req.PathAndQuery) ? "/api/orders/42" : req.PathAndQuery.Trim();
    var headersJson = string.IsNullOrWhiteSpace(req.RequestHeadersJson) ? "{}" : req.RequestHeadersJson;
    var reqBody = req.RequestBody ?? string.Empty;

    int statusCode;
    double durationMs;
    string respBody;

    if (!string.IsNullOrWhiteSpace(req.TargetUrl))
    {
        if (req.TargetUrl.StartsWith("mock://", StringComparison.OrdinalIgnoreCase))
        {
            statusCode = req.StatusCode ?? 200;
            durationMs = req.DurationMs ?? 14.5;
            respBody = string.IsNullOrWhiteSpace(req.ResponseBody)
                ? JsonSerializer.Serialize(new { proxiedTarget = req.TargetUrl, method, pathAndQuery, status = "ok" }, jsonOptions)
                : req.ResponseBody;
        }
        else
        {
            if (!Uri.TryCreate(req.TargetUrl, UriKind.Absolute, out var baseUri))
            {
                return Results.BadRequest(new { error = $"Invalid targetUrl '{req.TargetUrl}'." });
            }

            var targetUri = string.IsNullOrEmpty(baseUri.AbsolutePath) || baseUri.AbsolutePath == "/"
                ? new Uri(baseUri, pathAndQuery.StartsWith('/') ? pathAndQuery : "/" + pathAndQuery)
                : baseUri;

            using var proxyMsg = new HttpRequestMessage(new HttpMethod(method), targetUri);
            string? contentType = null;
            try
            {
                using var headerDoc = JsonDocument.Parse(headersJson);
                if (headerDoc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in headerDoc.RootElement.EnumerateObject())
                    {
                        var val = prop.Value.ValueKind == JsonValueKind.String
                            ? prop.Value.GetString() ?? string.Empty
                            : prop.Value.GetRawText();

                        if (string.Equals(prop.Name, "Host", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(prop.Name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (string.Equals(prop.Name, "Content-Type", StringComparison.OrdinalIgnoreCase))
                        {
                            contentType = val;
                            continue;
                        }

                        proxyMsg.Headers.TryAddWithoutValidation(prop.Name, val);
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed headers JSON.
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

            var sw = Stopwatch.StartNew();
            using var proxyResp = await httpClient.SendAsync(proxyMsg, ct);
            respBody = await proxyResp.Content.ReadAsStringAsync(ct);
            sw.Stop();

            statusCode = (int)proxyResp.StatusCode;
            durationMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3);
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
    await hubContext.Clients.All.SendAsync("WiretapCaptured", stored, ct);
    return Results.Ok(stored);
});

app.MapPost("/api/v1/wiretap/replay", async (
    HttpContext httpContext,
    SqliteWalWiretapStore store,
    DifferentialReplayEngine replayEngine,
    HttpClient httpClient,
    IHubContext<SpecterLiveHub> hubContext,
    CancellationToken ct) =>
{
    var (parsedOk, req) = await TryReadOptionalJsonAsync<ReplayRequest>(httpContext.Request, jsonOptions, ct);
    if (!parsedOk || req is null || string.IsNullOrWhiteSpace(req.CassetteId))
    {
        return Results.BadRequest(new { error = "Request body must include non-empty 'cassetteId'." });
    }

    var cassette = await store.GetByIdAsync(req.CassetteId.Trim(), ct);
    if (cassette is null)
    {
        return Results.NotFound(new { error = $"Wiretap cassette '{req.CassetteId}' not found." });
    }

    var targetUrl = string.IsNullOrWhiteSpace(req.TargetUrl)
        ? BuildLocalEchoUrl(httpContext, cassette.Id)
        : req.TargetUrl.Trim();

    var samplesCount = Math.Clamp(req.SamplesCount ?? 5, 1, 50);
    var comparison = await replayEngine.ReplayAsync(cassette, targetUrl, samplesCount, httpClient, ct);

    await hubContext.Clients.All.SendAsync("ReplayCompleted", comparison, ct);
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

static async Task<(bool Ok, T? Value)> TryReadOptionalJsonAsync<T>(
    HttpRequest request,
    JsonSerializerOptions options,
    CancellationToken ct) where T : class
{
    request.EnableBuffering();
    using var reader = new StreamReader(request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
    var raw = await reader.ReadToEndAsync(ct);

    if (string.IsNullOrWhiteSpace(raw))
    {
        return (true, null);
    }

    try
    {
        var value = JsonSerializer.Deserialize<T>(raw, options);
        return (true, value);
    }
    catch (JsonException)
    {
        return (false, null);
    }
}

static string ResolveRepoPath(string? requestedPath)
{
    var relativeOrTarget = string.IsNullOrWhiteSpace(requestedPath)
        ? Path.Combine("samples", "SampleCommerceRepo")
        : requestedPath;

    if (Path.IsPathRooted(relativeOrTarget))
    {
        return Path.GetFullPath(relativeOrTarget);
    }

    var direct = Path.GetFullPath(relativeOrTarget);
    if (Directory.Exists(direct))
    {
        return direct;
    }

    foreach (var startRoot in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        var dir = new DirectoryInfo(startRoot);
        for (var depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
        {
            var candidate = Path.GetFullPath(Path.Combine(dir.FullName, relativeOrTarget));
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    return direct;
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

    if (httpContext.Request.Host.HasValue)
    {
        return $"{httpContext.Request.Scheme}://{httpContext.Request.Host}/api/v1/wiretap/echo/{escapedId}";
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
    }
    catch (JsonException)
    {
        // Ignore non-JSON body.
    }

    return body;
}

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
