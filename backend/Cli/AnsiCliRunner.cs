using System.Globalization;
using System.Text;
using System.Text.Json;
using Specter.Daemon.Contracts;
using Specter.Daemon.GraphEngine;
using Specter.Daemon.RoslynEngine;
using Specter.Daemon.SqlParser;
using Specter.Daemon.TsEngine;

namespace Specter.Daemon.Cli;

/// <summary>
/// Orchestrates end-to-end semantic repository scans and renders ANSI-colored diagnostic and blast-radius reports.
/// </summary>
public static class AnsiCliRunner
{
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        "node_modules",
        ".next",
        "dist",
        ".git"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private const string Reset = "\x1b[0m";
    private const string Bold = "\x1b[1m";
    private const string Dim = "\x1b[2m";
    private const string Red = "\x1b[31m";
    private const string Green = "\x1b[32m";
    private const string Yellow = "\x1b[33m";
    private const string Blue = "\x1b[34m";
    private const string Magenta = "\x1b[35m";
    private const string Cyan = "\x1b[36m";
    private const string BrightRed = "\x1b[91m";
    private const string BrightWhite = "\x1b[97m";

    /// <summary>
    /// Executes the full cross-stack analysis pipeline across SQL DDL, Roslyn/Dapper, TypeScript, and Hypergraph engines.
    /// </summary>
    public static ScanReportDto ExecuteFullScan(string repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            throw new ArgumentException("Repository path cannot be empty.", nameof(repoPath));
        }

        var fullRepoPath = ResolveRepoPath(repoPath);
        if (!Directory.Exists(fullRepoPath))
        {
            throw new DirectoryNotFoundException($"Repository directory not found: {fullRepoPath}");
        }

        var scannableFiles = EnumerateScannableFiles(fullRepoPath);
        var sqlSchemas = new List<SqlColumnSchema>();

        foreach (var file in scannableFiles)
        {
            if (file.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var sqlText = File.ReadAllText(file);
                    var columns = RecursiveDescentSqlParser.ParseSchemaDdl(sqlText);
                    sqlSchemas.AddRange(columns);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Skip unreadable SQL files during traversal
                }
            }
        }

        var roslynAnalyzer = new DapperSchemaAnalyzer();
        var roslynResult = roslynAnalyzer.AnalyzeRepository(fullRepoPath, sqlSchemas);

        var tsUnifier = new CrossStackContractUnifier();
        var tsResult = tsUnifier.AnalyzeAndUnify(fullRepoPath, roslynResult.Dtos, roslynResult.Endpoints);

        var allInitialIssues = new List<DiagnosticIssue>(roslynResult.Issues.Count + tsResult.Issues.Count);
        allInitialIssues.AddRange(roslynResult.Issues);
        allInitialIssues.AddRange(tsResult.Issues);

        var graphEngine = new HypergraphBlastRadiusEngine();
        return graphEngine.BuildReport(
            repoPath: fullRepoPath,
            totalFilesScanned: scannableFiles.Count,
            sqlSchemas: sqlSchemas,
            dapperCalls: roslynResult.DapperCalls,
            parsedSqls: roslynResult.ParsedSqls,
            csharpDtos: roslynResult.Dtos,
            endpoints: roslynResult.Endpoints,
            tsInterfaces: tsResult.Interfaces,
            tsApiCalls: tsResult.ApiCalls,
            initialIssues: allInitialIssues,
            extraEdges: roslynResult.MethodCallEdges);
    }

    public static int Run(string[] args) => Run(args, Console.Out, Console.Error);

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args is null || args.Length == 0)
        {
            PrintUsage(stderr);
            return 2;
        }

        var positional = new List<string>();
        var failOnError = false;
        var outputJson = false;
        var useColor = true;
        var gitDiffMode = false;

        foreach (var arg in args)
        {
            if (string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "-h", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage(stdout);
                return 0;
            }

            if (string.Equals(arg, "--fail-on-error", StringComparison.OrdinalIgnoreCase))
            {
                failOnError = true;
            }
            else if (string.Equals(arg, "--json", StringComparison.OrdinalIgnoreCase))
            {
                outputJson = true;
            }
            else if (string.Equals(arg, "--no-color", StringComparison.OrdinalIgnoreCase))
            {
                useColor = false;
            }
            else if (string.Equals(arg, "--git-diff", StringComparison.OrdinalIgnoreCase))
            {
                gitDiffMode = true;
            }
            else if (arg.StartsWith('-'))
            {
                stderr.WriteLine(Colorize($"Unknown flag: {arg}", BrightRed, useColor));
                PrintUsage(stderr);
                return 2;
            }
            else
            {
                positional.Add(arg);
            }
        }

        if (positional.Count == 0)
        {
            PrintUsage(stderr);
            return 2;
        }

        var command = positional[0].ToLowerInvariant();
        if (gitDiffMode && command != "blast")
        {
            stderr.WriteLine(Colorize($"--git-diff is only valid with the 'blast' command.", BrightRed, useColor));
            PrintUsage(stderr);
            return 2;
        }

        switch (command)
        {
            case "help":
                if (positional.Count > 1)
                {
                    stderr.WriteLine(Colorize($"Unexpected argument '{positional[1]}' for 'help' command.", BrightRed, useColor));
                    PrintUsage(stderr);
                    return 2;
                }
                PrintUsage(stdout);
                return 0;

            case "scan":
                return RunScanCommand(positional, failOnError, outputJson, useColor, stdout, stderr);

            case "blast":
                return RunBlastCommand(positional, gitDiffMode, failOnError, outputJson, useColor, stdout, stderr);

            default:
                stderr.WriteLine(Colorize($"Unknown command '{positional[0]}'.", BrightRed, useColor));
                PrintUsage(stderr);
                return 2;
        }
    }

    private static int RunScanCommand(
        List<string> positional,
        bool failOnError,
        bool outputJson,
        bool useColor,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (positional.Count < 2)
        {
            stderr.WriteLine(Colorize("Missing required <path> for 'scan' command.", BrightRed, useColor));
            PrintUsage(stderr);
            return 2;
        }

        if (positional.Count > 2)
        {
            stderr.WriteLine(Colorize($"Unexpected extra argument '{positional[2]}' for 'scan' command.", BrightRed, useColor));
            PrintUsage(stderr);
            return 2;
        }

        if (string.IsNullOrWhiteSpace(positional[1]))
        {
            stderr.WriteLine(Colorize("Repository path cannot be empty.", BrightRed, useColor));
            return 2;
        }

        string repoPath;
        ScanReportDto report;
        try
        {
            repoPath = ResolveRepoPath(positional[1]);
            if (!Directory.Exists(repoPath))
            {
                stderr.WriteLine(Colorize($"Repository path does not exist: {repoPath}", BrightRed, useColor));
                return 2;
            }

            report = ExecuteFullScan(repoPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or DirectoryNotFoundException or UnauthorizedAccessException or IOException)
        {
            stderr.WriteLine(Colorize($"Failed to scan repository: {ex.Message}", BrightRed, useColor));
            return 2;
        }

        if (outputJson)
        {
            stdout.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
        }
        else
        {
            RenderScanReport(report, useColor, stdout);
        }

        var hasErrors = report.Issues.Any(i => i.Severity is IssueSeverity.Error or IssueSeverity.Critical);
        return failOnError && hasErrors ? 1 : 0;
    }

    private static int RunBlastCommand(
        List<string> positional,
        bool gitDiffMode,
        bool failOnError,
        bool outputJson,
        bool useColor,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (positional.Count < 2 || (!gitDiffMode && positional.Count < 3))
        {
            stderr.WriteLine(Colorize("Usage: specter blast <path> <nodeId> [--fail-on-error] [--json]", BrightRed, useColor));
            return 2;
        }

        if (positional.Count > 3 ||
            (gitDiffMode && positional.Count == 3 && !string.Equals(positional[2], "git-diff", StringComparison.OrdinalIgnoreCase)))
        {
            stderr.WriteLine(Colorize($"Unexpected extra argument '{positional[^1]}' for 'blast' command.", BrightRed, useColor));
            PrintUsage(stderr);
            return 2;
        }

        if (string.IsNullOrWhiteSpace(positional[1]))
        {
            stderr.WriteLine(Colorize("Repository path cannot be empty.", BrightRed, useColor));
            return 2;
        }

        if (!gitDiffMode && string.IsNullOrWhiteSpace(positional[2]))
        {
            stderr.WriteLine(Colorize("Target nodeId cannot be empty.", BrightRed, useColor));
            return 2;
        }

        string repoPath;
        ScanReportDto report;
        try
        {
            repoPath = ResolveRepoPath(positional[1]);
            if (!Directory.Exists(repoPath))
            {
                stderr.WriteLine(Colorize($"Repository path does not exist: {repoPath}", BrightRed, useColor));
                return 2;
            }

            report = ExecuteFullScan(repoPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or DirectoryNotFoundException or UnauthorizedAccessException or IOException)
        {
            stderr.WriteLine(Colorize($"Failed to execute blast radius scan: {ex.Message}", BrightRed, useColor));
            return 2;
        }

        BlastRadiusReport blast;

        if (gitDiffMode || string.Equals(positional[2], "git-diff", StringComparison.OrdinalIgnoreCase))
        {
            blast = HypergraphBlastRadiusEngine.ComputeBlastRadiusFromGitDiff(repoPath, report);
        }
        else
        {
            var requestedId = positional[2];
            var resolvedId = ResolveNodeId(report.Nodes, requestedId);
            blast = HypergraphBlastRadiusEngine.ComputeBlastRadius(resolvedId, report.Nodes, report.Edges, report.Cycles);
        }

        if (outputJson)
        {
            stdout.WriteLine(JsonSerializer.Serialize(blast, JsonOptions));
        }
        else
        {
            RenderBlastReport(blast, report, useColor, stdout);
        }

        var hasErrors = report.Issues.Any(i => i.Severity is IssueSeverity.Error or IssueSeverity.Critical);
        return failOnError && hasErrors ? 1 : 0;
    }

    private static string ResolveRepoPath(string requestedPath)
    {
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            throw new ArgumentException("Repository path cannot be empty.", nameof(requestedPath));
        }

        if (requestedPath.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("Repository path contains invalid null character.", nameof(requestedPath));
        }

        if (Path.IsPathRooted(requestedPath))
        {
            return Path.GetFullPath(requestedPath);
        }

        var direct = Path.GetFullPath(requestedPath);
        if (Directory.Exists(direct))
        {
            return direct;
        }

        // dotnet run --project sets CWD to the .csproj directory (backend/), so walk up ancestors too.
        foreach (var startRoot in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(startRoot);
            for (var depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
            {
                var candidate = Path.GetFullPath(Path.Combine(dir.FullName, requestedPath));
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return direct;
    }

    private static string ResolveNodeId(IReadOnlyList<HypergraphNode> nodes, string requestedId)
    {
        var exact = nodes.FirstOrDefault(n => string.Equals(n.Id, requestedId, StringComparison.Ordinal));
        if (exact is not null)
        {
            return exact.Id;
        }

        var caseInsensitive = nodes.FirstOrDefault(n => string.Equals(n.Id, requestedId, StringComparison.OrdinalIgnoreCase));
        if (caseInsensitive is not null)
        {
            return caseInsensitive.Id;
        }

        var byLabel = nodes.FirstOrDefault(n => string.Equals(n.Label, requestedId, StringComparison.OrdinalIgnoreCase));
        return byLabel?.Id ?? requestedId;
    }

    private static void RenderScanReport(ScanReportDto report, bool color, TextWriter stdout)
    {
        stdout.WriteLine();
        stdout.WriteLine(Colorize("==========================================================================================", Cyan, color));
        stdout.WriteLine(Colorize("  SPECTER  //  Cross-Stack Semantic Verifier & Hypergraph Lineage Engine", $"{Bold}{BrightWhite}", color));
        stdout.WriteLine(Colorize("==========================================================================================", Cyan, color));
        stdout.WriteLine($"  Repository : {Colorize(report.RepoPath, BrightWhite, color)}");
        stdout.WriteLine($"  Scanned At : {report.ScannedAtUtc:yyyy-MM-dd HH:mm:ss} UTC   Files: {report.TotalFilesScanned}");

        var riskColor = report.PrRiskScore >= 70 ? BrightRed : report.PrRiskScore >= 35 ? Yellow : Green;
        stdout.WriteLine($"  PR Risk    : {Colorize($"{report.PrRiskScore}/100", $"{Bold}{riskColor}", color)}   " +
                         $"Nodes: {report.Nodes.Count}   Edges: {report.Edges.Count}   " +
                         $"Cycles: {report.Cycles.Count}   Issues: {report.Issues.Count}");
        stdout.WriteLine();

        // Diagnostics Table
        stdout.WriteLine(Colorize("  DIAGNOSTICS", $"{Bold}{Cyan}", color));
        stdout.WriteLine(Colorize("  --------------------------------------------------------------------------------------", Dim, color));

        if (report.Issues.Count == 0)
        {
            stdout.WriteLine(Colorize("  No cross-stack contract or schema issues detected.", Green, color));
        }
        else
        {
            stdout.WriteLine(
                $"  {Colorize(Pad("RULE", 31), Bold, color)} " +
                $"{Colorize(Pad("SEV", 9), Bold, color)} " +
                $"{Colorize(Pad("LAYER", 15), Bold, color)} " +
                $"{Colorize(Pad("LOCATION", 28), Bold, color)} " +
                $"{Colorize("TITLE", Bold, color)}");

            foreach (var issue in report.Issues)
            {
                var sevColor = issue.Severity switch
                {
                    IssueSeverity.Critical => BrightRed,
                    IssueSeverity.Error => Red,
                    IssueSeverity.Warning => Yellow,
                    _ => Cyan
                };

                var layerColor = LayerColor(issue.Layer);
                var shortLoc = $"{Path.GetFileName(issue.FilePath)}:{issue.LineNumber}";

                stdout.WriteLine(
                    $"  {Colorize(Pad(issue.RuleId, 31), BrightWhite, color)} " +
                    $"{Colorize(Pad(issue.Severity.ToString(), 9), sevColor, color)} " +
                    $"{Colorize(Pad(issue.Layer.ToString(), 15), layerColor, color)} " +
                    $"{Colorize(Pad(shortLoc, 28), Dim, color)} " +
                    $"{issue.Title}");
                stdout.WriteLine($"     {Colorize("Cause:", Dim, color)} {issue.RootCause}");
                stdout.WriteLine($"     {Colorize("Fix  :", Green, color)} {issue.SuggestedFix}");
            }
        }

        stdout.WriteLine();
        stdout.WriteLine(Colorize("  TOP FRAGILITY NODES (PageRank)", $"{Bold}{Cyan}", color));
        stdout.WriteLine(Colorize("  --------------------------------------------------------------------------------------", Dim, color));
        stdout.WriteLine(
            $"  {Colorize(Pad("NODE ID", 38), Bold, color)} " +
            $"{Colorize(Pad("LAYER", 15), Bold, color)} " +
            $"{Colorize(Pad("PAGERANK", 10), Bold, color)} " +
            $"{Colorize(Pad("DEPS", 6), Bold, color)} " +
            $"{Colorize("STATUS", Bold, color)}");

        foreach (var node in report.Nodes.OrderByDescending(n => n.FragilityPageRank).Take(12))
        {
            var status = node.HasError ? Colorize("ERR", BrightRed, color) : Colorize("OK", Green, color);
            stdout.WriteLine(
                $"  {Pad(node.Id, 38)} " +
                $"{Colorize(Pad(node.Layer.ToString(), 15), LayerColor(node.Layer), color)} " +
                $"{Pad(node.FragilityPageRank.ToString("F4", CultureInfo.InvariantCulture), 10)} " +
                $"{Pad(node.DownstreamDependents.ToString(CultureInfo.InvariantCulture), 6)} " +
                $"{status}");
        }

        if (report.Cycles.Count > 0)
        {
            stdout.WriteLine();
            stdout.WriteLine(Colorize("  DETECTED ARCHITECTURAL CYCLES (Tarjan SCC)", $"{Bold}{BrightRed}", color));
            foreach (var cycle in report.Cycles)
            {
                stdout.WriteLine($"  - {string.Join(" -> ", cycle)}");
            }
        }

        stdout.WriteLine();
    }

    private static void RenderBlastReport(BlastRadiusReport blast, ScanReportDto scan, bool color, TextWriter stdout)
    {
        stdout.WriteLine();
        stdout.WriteLine(Colorize("==========================================================================================", Magenta, color));
        stdout.WriteLine(Colorize("  SPECTER  //  Hypergraph Blast Radius Simulation", $"{Bold}{BrightWhite}", color));
        stdout.WriteLine(Colorize("==========================================================================================", Magenta, color));
        stdout.WriteLine($"  Repository  : {scan.RepoPath}");
        stdout.WriteLine($"  Target Node : {Colorize(blast.TargetNodeId, BrightWhite, color)}");

        var riskColor = blast.RiskScore0To100 >= 70 ? BrightRed : blast.RiskScore0To100 >= 35 ? Yellow : Green;
        stdout.WriteLine($"  Risk Score  : {Colorize($"{blast.RiskScore0To100}/100", $"{Bold}{riskColor}", color)}   " +
                         $"Impacted Nodes: {blast.ImpactedNodes.Count}   " +
                         $"Endpoints: {blast.ImpactedEndpoints.Count}   " +
                         $"TS Files: {blast.ImpactedTsFiles.Count}");
        stdout.WriteLine();

        stdout.WriteLine(Colorize("  IMPACTED DOWNSTREAM NODES", $"{Bold}{Cyan}", color));
        stdout.WriteLine(
            $"  {Colorize(Pad("NODE ID", 38), Bold, color)} " +
            $"{Colorize(Pad("LAYER", 15), Bold, color)} " +
            $"{Colorize(Pad("PAGERANK", 10), Bold, color)} " +
            $"{Colorize("LOCATION", Bold, color)}");

        foreach (var node in blast.ImpactedNodes)
        {
            var loc = string.IsNullOrWhiteSpace(node.FilePath) ? "-" : $"{Path.GetFileName(node.FilePath)}:{node.LineNumber}";
            stdout.WriteLine(
                $"  {Pad(node.Id, 38)} " +
                $"{Colorize(Pad(node.Layer.ToString(), 15), LayerColor(node.Layer), color)} " +
                $"{Pad(node.FragilityPageRank.ToString("F4", CultureInfo.InvariantCulture), 10)} " +
                $"{loc}");
        }

        if (blast.ImpactedEndpoints.Count > 0)
        {
            stdout.WriteLine();
            stdout.WriteLine(Colorize("  IMPACTED ENDPOINTS", $"{Bold}{Cyan}", color));
            foreach (var ep in blast.ImpactedEndpoints)
            {
                stdout.WriteLine($"  - {ep}");
            }
        }

        if (blast.ImpactedTsFiles.Count > 0)
        {
            stdout.WriteLine();
            stdout.WriteLine(Colorize("  IMPACTED TYPESCRIPT FILES", $"{Bold}{Yellow}", color));
            foreach (var ts in blast.ImpactedTsFiles)
            {
                stdout.WriteLine($"  - {ts}");
            }
        }

        if (blast.DetectedCycles.Count > 0)
        {
            stdout.WriteLine();
            stdout.WriteLine(Colorize("  CYCLES IN BLAST SUBGRAPH", $"{Bold}{BrightRed}", color));
            foreach (var cycle in blast.DetectedCycles)
            {
                stdout.WriteLine($"  - {string.Join(" -> ", cycle)}");
            }
        }

        stdout.WriteLine();
    }

    private static List<string> EnumerateScannableFiles(string rootPath)
    {
        var files = new List<string>();
        var pending = new Stack<string>();
        var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fullRoot = Path.GetFullPath(rootPath);
        visitedDirs.Add(fullRoot);
        pending.Push(fullRoot);

        while (pending.Count > 0)
        {
            var currentDir = pending.Pop();
            IEnumerable<string> enumeratedFiles;
            try
            {
                enumeratedFiles = Directory.EnumerateFiles(currentDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                continue;
            }

            foreach (var file in enumeratedFiles)
            {
                if (file.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase))
                {
                    files.Add(file);
                }
            }

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                var name = Path.GetFileName(subDir);
                if (IgnoredDirectories.Contains(name))
                {
                    continue;
                }

                try
                {
                    var attrs = File.GetAttributes(subDir);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    var fullSub = Path.GetFullPath(subDir);
                    if (visitedDirs.Add(fullSub))
                    {
                        pending.Push(fullSub);
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // Skip inaccessible directories
                }
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    private static string LayerColor(StackLayer layer) => layer switch
    {
        StackLayer.Sql => Green,
        StackLayer.Dapper => Blue,
        StackLayer.CSharp => Blue,
        StackLayer.AspNetEndpoint => Magenta,
        StackLayer.TypeScript => Yellow,
        StackLayer.Architecture => Cyan,
        _ => BrightWhite
    };

    private static string Colorize(string text, string ansiCode, bool enabled) =>
        enabled ? $"{ansiCode}{text}{Reset}" : text;

    private static string Pad(string value, int width)
    {
        if (value.Length >= width)
        {
            return value.Length > width && width > 3
                ? value[..(width - 3)] + "..."
                : value[..width];
        }

        return value.PadRight(width);
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("Specter CLI - Cross-Stack Semantic Verifier & Hypergraph Blast Radius Analyzer");
        writer.WriteLine();
        writer.WriteLine("Usage:");
        writer.WriteLine("  specter scan <path> [--fail-on-error] [--json] [--no-color]");
        writer.WriteLine("  specter blast <path> <nodeId> [--fail-on-error] [--json] [--no-color]");
        writer.WriteLine("  specter blast <path> --git-diff [--fail-on-error] [--json] [--no-color]");
        writer.WriteLine("  specter --serve");
        writer.WriteLine();
        writer.WriteLine("Exit codes:");
        writer.WriteLine("  0  Success");
        writer.WriteLine("  1  Errors detected when --fail-on-error is specified");
        writer.WriteLine("  2  Invalid arguments or missing path");
    }
}
