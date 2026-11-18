using Microsoft.Data.Sqlite;
using Specter.Daemon.Cli;
using Specter.Daemon.Contracts;
using Specter.Daemon.GraphEngine;
using Specter.Daemon.SqlParser;
using Specter.Daemon.TsEngine;
using Specter.Daemon.Wiretap;
using Xunit;

namespace Specter.Tests;

public sealed class SpecterSuiteTests
{
    private static string FindSampleCommerceRepoPath()
    {
        var candidates = new[]
        {
            Directory.GetCurrentDirectory(),
            AppContext.BaseDirectory
        };

        foreach (var start in candidates)
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var samplePath = Path.Combine(dir.FullName, "samples", "SampleCommerceRepo");
                if (File.Exists(Path.Combine(samplePath, "Schema.sql")))
                {
                    return samplePath;
                }
                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException("Could not locate samples/SampleCommerceRepo from test execution directory.");
    }

    [Fact]
    public void Test1_SqlParser_ParsesDdlCteJoinAliasesAndParameters()
    {
        const string ddl = """
            CREATE TABLE orders (
                id INT PRIMARY KEY,
                customer_id INT NOT NULL,
                total_cents BIGINT NOT NULL,
                status_code VARCHAR(20) NOT NULL
            );
            CREATE TABLE customers (
                id INT PRIMARY KEY,
                email VARCHAR(255) UNIQUE NOT NULL
            );
            CREATE INDEX idx_orders_customer ON orders(customer_id);
            """;

        var schema = RecursiveDescentSqlParser.ParseSchemaDdl(ddl);

        Assert.Contains(schema, c =>
            c.TableName.Equals("orders", StringComparison.OrdinalIgnoreCase) &&
            c.ColumnName.Equals("id", StringComparison.OrdinalIgnoreCase) &&
            c.IsIndexed);
        Assert.Contains(schema, c =>
            c.TableName.Equals("orders", StringComparison.OrdinalIgnoreCase) &&
            c.ColumnName.Equals("customer_id", StringComparison.OrdinalIgnoreCase) &&
            c.IsIndexed);
        Assert.Contains(schema, c =>
            c.TableName.Equals("orders", StringComparison.OrdinalIgnoreCase) &&
            c.ColumnName.Equals("status_code", StringComparison.OrdinalIgnoreCase) &&
            !c.IsIndexed);
        Assert.Contains(schema, c =>
            c.TableName.Equals("customers", StringComparison.OrdinalIgnoreCase) &&
            c.ColumnName.Equals("email", StringComparison.OrdinalIgnoreCase) &&
            c.IsIndexed);

        const string query = """
            WITH active_orders AS (
                SELECT id, customer_id, total_cents
                FROM orders
                WHERE total_cents > 0
            )
            SELECT ao.id, ao.total_cents AS OrderTotal, c.email AS CustomerEmail
            FROM active_orders ao
            INNER JOIN customers c ON ao.customer_id = c.id
            WHERE c.email = @Email AND ao.id = @OrderId
            """;

        var parsed = RecursiveDescentSqlParser.ParseStatement(query);

        Assert.Equal("SELECT", parsed.StatementType, ignoreCase: true);
        Assert.Contains(parsed.ReferencedTables, t => t.Equals("orders", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(parsed.ReferencedTables, t => t.Equals("customers", StringComparison.OrdinalIgnoreCase));
        Assert.True(parsed.TableAliases.ContainsKey("ao"));
        Assert.True(parsed.TableAliases.ContainsKey("c"));
        Assert.Contains(parsed.Projections, p => p.ExposedAlias.Equals("OrderTotal", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(parsed.Projections, p => p.ExposedAlias.Equals("CustomerEmail", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(parsed.WhereColumns, w =>
            w.Equals("email", StringComparison.OrdinalIgnoreCase) ||
            w.EndsWith(".email", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(parsed.Parameters, p => p.TrimStart('@').Equals("Email", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(parsed.Parameters, p => p.TrimStart('@').Equals("OrderId", StringComparison.OrdinalIgnoreCase));

        var multi = RecursiveDescentSqlParser.ParseStatements("SELECT id FROM orders; DELETE FROM orders WHERE id = @DeleteId;");
        Assert.Equal(2, multi.Count);
    }

    [Fact]
    public void Test2_FullScan_DetectsSpc001ThroughSpc006InSampleCommerceRepo()
    {
        var sampleRepo = FindSampleCommerceRepoPath();
        var report = AnsiCliRunner.ExecuteFullScan(sampleRepo);

        Assert.True(report.TotalFilesScanned >= 5);
        Assert.NotEmpty(report.Nodes);
        Assert.NotEmpty(report.Edges);
        Assert.True(report.PrRiskScore > 0);

        Assert.Contains(report.Issues, i => i.RuleId.StartsWith("SPC001", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Issues, i => i.RuleId.StartsWith("SPC002", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Issues, i => i.RuleId.StartsWith("SPC003", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Issues, i => i.RuleId.StartsWith("SPC004", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Issues, i => i.RuleId.StartsWith("SPC005", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Issues, i => i.RuleId.StartsWith("SPC006", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Test3_CrossStackContractUnifier_DetectsSpc007AndSpc008BetweenCSharpAndTypeScript()
    {
        var sampleRepo = FindSampleCommerceRepoPath();

        var csharpDtos = new List<CSharpDtoInfo>
        {
            new(
                Name: "OrderSummaryDto",
                FilePath: Path.Combine(sampleRepo, "OrderDtos.cs"),
                LineNumber: 3,
                Properties:
                [
                    new("Id", "int", IsNullable: false, IsRequired: false),
                    new("TotalCents", "long", IsNullable: false, IsRequired: false),
                    new("CouponCode", "string?", IsNullable: true, IsRequired: false),
                    new("CustomerEmail", "string", IsNullable: false, IsRequired: true)
                ])
        };

        var endpoints = new List<AspNetEndpointInfo>
        {
            new(
                HttpMethod: "GET",
                RouteTemplate: "/api/orders/{id}",
                HandlerMethod: "GetOrderSummaryAsync",
                RequestBodyType: null,
                ResponseDtoType: "OrderSummaryDto",
                FilePath: Path.Combine(sampleRepo, "Program.cs"),
                LineNumber: 6)
        };

        var unifier = new CrossStackContractUnifier();
        var tsAnalysis = unifier.AnalyzeAndUnify(sampleRepo, csharpDtos, endpoints);

        Assert.NotEmpty(tsAnalysis.Interfaces);
        Assert.NotEmpty(tsAnalysis.ApiCalls);
        Assert.Contains(tsAnalysis.Issues, i => i.RuleId.StartsWith("SPC007", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(tsAnalysis.Issues, i => i.RuleId.StartsWith("SPC008", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Test4_TarjanCycleDetection_IdentifiesArchitecturalCyclesAndEmitsSpc010()
    {
        var nodes = new List<HypergraphNode>
        {
            new("svc:OrderService", "OrderService", StackLayer.CSharp, "OrderService.cs", 10, 0, 0, false),
            new("svc:PaymentService", "PaymentService", StackLayer.CSharp, "PaymentService.cs", 15, 0, 0, false),
            new("svc:InventoryService", "InventoryService", StackLayer.CSharp, "InventoryService.cs", 20, 0, 0, false),
            new("svc:AuditLogger", "AuditLogger", StackLayer.CSharp, "AuditLogger.cs", 5, 0, 0, false)
        };

        var edges = new List<HypergraphEdge>
        {
            new("svc:OrderService", "svc:PaymentService", "Calls"),
            new("svc:PaymentService", "svc:InventoryService", "Calls"),
            new("svc:InventoryService", "svc:OrderService", "Calls"),
            new("svc:InventoryService", "svc:AuditLogger", "LogsTo")
        };

        var cycles = HypergraphBlastRadiusEngine.DetectCyclesTarjan(nodes, edges);

        Assert.Single(cycles);
        var scc = cycles[0];
        Assert.Contains("svc:OrderService", scc);
        Assert.Contains("svc:PaymentService", scc);
        Assert.Contains("svc:InventoryService", scc);
        Assert.DoesNotContain("svc:AuditLogger", scc);

        // Also verify BuildReport emits SPC010 when cycles exist in the hypergraph.
        var tempRepo = Path.Combine(Path.GetTempPath(), $"specter_cycle_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRepo);
        try
        {
            var dtos = new List<CSharpDtoInfo>
            {
                new("CycleAlphaDto", "Alpha.cs", 1, [new("Id", "int", false, false)]),
                new("CycleBetaDto", "Beta.cs", 1, [new("Id", "int", false, false)])
            };
            var endpoints = new List<AspNetEndpointInfo>
            {
                new("GET", "/api/alpha", "GetAlpha", null, "CycleAlphaDto", "Alpha.cs", 10),
                new("GET", "/api/beta", "GetBeta", null, "CycleBetaDto", "Beta.cs", 10)
            };

            var engine = new HypergraphBlastRadiusEngine();
            var baselineReport = engine.BuildReport(
                tempRepo,
                totalFilesScanned: 2,
                sqlSchemas: [],
                dapperCalls: [],
                parsedSqls: [],
                csharpDtos: dtos,
                endpoints: endpoints,
                tsInterfaces: [],
                tsApiCalls: [],
                initialIssues: [],
                extraEdges: null);

            // Wire two real nodes from the generated hypergraph into a cycle.
            Assert.True(baselineReport.Nodes.Count >= 2);
            var n0 = baselineReport.Nodes[0].Id;
            var n1 = baselineReport.Nodes[1].Id;

            var cyclicReport = engine.BuildReport(
                tempRepo,
                totalFilesScanned: 2,
                sqlSchemas: [],
                dapperCalls: [],
                parsedSqls: [],
                csharpDtos: dtos,
                endpoints: endpoints,
                tsInterfaces: [],
                tsApiCalls: [],
                initialIssues: [],
                extraEdges:
                [
                    new HypergraphEdge(n0, n1, "DependsOn"),
                    new HypergraphEdge(n1, n0, "DependsOn")
                ]);

            Assert.NotEmpty(cyclicReport.Cycles);
            Assert.Contains(cyclicReport.Issues, i => i.RuleId.StartsWith("SPC010", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRepo))
            {
                Directory.Delete(tempRepo, recursive: true);
            }
        }
    }

    [Fact]
    public void Test5_PageRankAndBlastRadius_ComputesCentralityAndBfsImpact()
    {
        var nodes = new List<HypergraphNode>
        {
            new("sql:orders", "orders", StackLayer.Sql, "Schema.sql", 1, 0, 0, false),
            new("repo:OrderRepo", "OrderRepository", StackLayer.Dapper, "OrderRepository.cs", 15, 0, 0, false),
            new("dto:OrderSummary", "OrderSummaryDto", StackLayer.CSharp, "OrderDtos.cs", 3, 0, 0, false),
            new("ep:GET:/api/orders/{id}", "GET /api/orders/{id}", StackLayer.AspNetEndpoint, "Program.cs", 6, 0, 0, false),
            new("ts:ordersClient.ts", "ordersClient.ts", StackLayer.TypeScript, "ordersClient.ts", 1, 0, 0, false),
            new("ts:unrelated.ts", "unrelated.ts", StackLayer.TypeScript, "unrelated.ts", 1, 0, 0, false)
        };

        var edges = new List<HypergraphEdge>
        {
            new("sql:orders", "repo:OrderRepo", "QueriedBy"),
            new("repo:OrderRepo", "dto:OrderSummary", "Hydrates"),
            new("dto:OrderSummary", "ep:GET:/api/orders/{id}", "ReturnedBy"),
            new("ep:GET:/api/orders/{id}", "ts:ordersClient.ts", "ConsumedBy")
        };

        var ranks = HypergraphBlastRadiusEngine.ComputePageRank(nodes, edges, damping: 0.85, iterations: 40);

        Assert.Equal(nodes.Count, ranks.Count);
        Assert.True(ranks["ts:ordersClient.ts"] > ranks["ts:unrelated.ts"]);
        Assert.True(ranks["ep:GET:/api/orders/{id}"] > ranks["sql:orders"]);

        var blast = HypergraphBlastRadiusEngine.ComputeBlastRadius("sql:orders", nodes, edges, []);

        Assert.Equal("sql:orders", blast.TargetNodeId);
        Assert.True(blast.RiskScore0To100 > 0);
        Assert.Contains(blast.ImpactedNodes, n => n.Id == "ts:ordersClient.ts");
        Assert.DoesNotContain(blast.ImpactedNodes, n => n.Id == "ts:unrelated.ts");
        Assert.NotEmpty(blast.ImpactedEndpoints);
        Assert.Contains(blast.ImpactedTsFiles, f => f.Contains("ordersClient.ts", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Test6_StructuralJsonDiffAndWelchTTest_DetectsDriftsAndLatencyRegressions()
    {
        const string baselineJson = """
            {
              "id": 42,
              "status": "PENDING",
              "timestamp": "2026-01-01T00:00:00Z",
              "traceId": "trace-old",
              "legacyTag": "v1",
              "items": [
                { "sku": "SKU-1", "price": 100 }
              ]
            }
            """;

        const string reorderedBaseline = """
            {
              "items": [
                { "price": 100, "sku": "SKU-1" }
              ],
              "legacyTag": "v1",
              "traceId": "trace-old",
              "timestamp": "2026-01-01T00:00:00Z",
              "status": "PENDING",
              "id": 42
            }
            """;

        var h1 = StructuralJsonDiffer.ComputeMerkleHash(baselineJson);
        var h2 = StructuralJsonDiffer.ComputeMerkleHash(reorderedBaseline);
        Assert.Equal(h1, h2);

        const string candidateJson = """
            {
              "id": 42,
              "status": "PAID",
              "TIMESTAMP": "2026-11-18T12:00:00Z",
              "TraceId": "trace-new",
              "requestId": "req-new",
              "discountApplied": true,
              "items": [
                { "sku": "SKU-1", "price": "100.00" }
              ]
            }
            """;

        var diffs = StructuralJsonDiffer.DiffJson(baselineJson, candidateJson);

        Assert.DoesNotContain(diffs, d => d.JsonPath.Contains("timestamp", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(diffs, d => d.JsonPath.Contains("traceId", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(diffs, d => d.JsonPath.Contains("requestId", StringComparison.OrdinalIgnoreCase));

        Assert.Contains(diffs, d => d.JsonPath == "$.status" && d.DiffType == "ValueChanged");
        Assert.Contains(diffs, d => d.JsonPath == "$.legacyTag" && d.DiffType == "Removed");
        Assert.Contains(diffs, d => d.JsonPath == "$.discountApplied" && d.DiffType == "Added");
        Assert.Contains(diffs, d => d.JsonPath == "$.items[0].price" && d.DiffType == "TypeChanged");

        double[] baselineSamples = [10.0, 10.4, 9.7, 10.2, 9.9];
        double[] stableCandidate = [10.1, 9.8, 10.3, 10.0, 10.2];
        double[] slowCandidate = [42.0, 45.5, 41.2, 44.8, 43.1];

        var stableWelch = DifferentialReplayEngine.ComputeWelchTTest(baselineSamples, stableCandidate);
        Assert.False(stableWelch.IsRegression);
        Assert.True(stableWelch.PValue > 0.05);

        var slowWelch = DifferentialReplayEngine.ComputeWelchTTest(baselineSamples, slowCandidate);
        Assert.True(slowWelch.IsRegression);
        Assert.True(slowWelch.TStatistic > 10.0);
        Assert.True(slowWelch.PValue < 0.001);

        var cassette = new WiretapCassetteDto(
            Id: "test-cassette-1",
            CapturedAtUtc: DateTime.UtcNow,
            HttpMethod: "GET",
            PathAndQuery: "/api/orders/42",
            StatusCode: 200,
            DurationMs: 12.0,
            RequestHeadersJson: "{}",
            RequestBody: "",
            ResponseBody: "{\"id\":42,\"totalCents\":1000}",
            MerkleHash: StructuralJsonDiffer.ComputeMerkleHash("{\"id\":42,\"totalCents\":1000}"));

        var replayEngine = new DifferentialReplayEngine();
        var driftResult = await replayEngine.ReplayAsync(cassette, "mock://slow-drift", samplesCount: 5);
        Assert.False(driftResult.IsPayloadIdentical);
        Assert.NotEmpty(driftResult.PayloadDiffs);
        Assert.True(driftResult.IsPerformanceRegression);
    }

    [Fact]
    public async Task Test7_SqliteWalWiretapStore_SupportsWalModeSeedingAndSynchronizedFts5Search()
    {
        var tempDbPath = Path.Combine(Path.GetTempPath(), $"specter_wiretap_test_{Guid.NewGuid():N}.db");

        try
        {
            using (var store = new SqliteWalWiretapStore(tempDbPath))
            {
                // Verify WAL mode is active
                using (var conn = new SqliteConnection($"Data Source={tempDbPath}"))
                {
                    await conn.OpenAsync();
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = "PRAGMA journal_mode;";
                    var mode = Convert.ToString(await cmd.ExecuteScalarAsync());
                    Assert.Equal("wal", mode, ignoreCase: true);
                }

                // Verify 4 seeded cassettes exist
                var allSeeded = await store.SearchAsync(null);
                Assert.Equal(4, allSeeded.Count);

                // Verify FTS5 search finds seeded cassette by payload keyword
                var springMatches = await store.SearchAsync("SPRING15");
                Assert.Contains(springMatches, c => c.Id == "cassette-order-get-42");

                // Insert new cassette and search via FTS5
                var customId = "cassette-custom-fts";
                var initialBody = "{\"coupon\":\"QuantumFluxCoupon99\",\"amount\":5500}";
                await store.RecordAsync(new WiretapCassetteDto(
                    Id: customId,
                    CapturedAtUtc: DateTime.UtcNow,
                    HttpMethod: "POST",
                    PathAndQuery: "/api/coupons/validate",
                    StatusCode: 200,
                    DurationMs: 15.5,
                    RequestHeadersJson: "{\"Content-Type\":\"application/json\"}",
                    RequestBody: "{\"code\":\"QuantumFluxCoupon99\"}",
                    ResponseBody: initialBody,
                    MerkleHash: StructuralJsonDiffer.ComputeMerkleHash(initialBody)));

                var insertedLookup = await store.SearchAsync("QuantumFluxCoupon99");
                Assert.Single(insertedLookup);
                Assert.Equal(customId, insertedLookup[0].Id);

                // Overwrite same ID and verify FTS5 removes stale tokens and indexes new tokens
                var updatedBody = "{\"coupon\":\"NebulaDiscount88\",\"amount\":7500}";
                await store.RecordAsync(new WiretapCassetteDto(
                    Id: customId,
                    CapturedAtUtc: DateTime.UtcNow,
                    HttpMethod: "POST",
                    PathAndQuery: "/api/coupons/validate",
                    StatusCode: 200,
                    DurationMs: 16.0,
                    RequestHeadersJson: "{\"Content-Type\":\"application/json\"}",
                    RequestBody: "{\"code\":\"NebulaDiscount88\"}",
                    ResponseBody: updatedBody,
                    MerkleHash: StructuralJsonDiffer.ComputeMerkleHash(updatedBody)));

                var staleSearch = await store.SearchAsync("QuantumFluxCoupon99");
                Assert.DoesNotContain(staleSearch, c => c.Id == customId);

                var freshSearch = await store.SearchAsync("NebulaDiscount88");
                Assert.Single(freshSearch);
                Assert.Equal(customId, freshSearch[0].Id);

                var byId = await store.GetByIdAsync(customId);
                Assert.NotNull(byId);
                Assert.Equal(StructuralJsonDiffer.ComputeMerkleHash(updatedBody), byId!.MerkleHash);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var file = tempDbPath + suffix;
                if (File.Exists(file))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch (IOException)
                    {
                        // Ignore transient handle release delay on Windows temp cleanup.
                    }
                }
            }
        }
    }
}
