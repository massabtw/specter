# Specter

**Specter** is a local cross-stack semantic verification, hypergraph blast-radius analyzer, and HTTP differential replay platform spanning **SQL DDL/DML <-> Dapper <-> C# (.NET 8) <-> ASP.NET Core <-> Next.js/TypeScript**.

It ships as a unified .NET 8 CLI + ASP.NET Core Daemon (`backend/Specter.Daemon.csproj`), an xUnit test suite (`tests/Specter.Tests.csproj`), a Next.js 14 Web Studio (`web/`), and an intentionally buggy cross-stack sample target (`samples/SampleCommerceRepo`).

---

## Core Capabilities

- **Hand-Written SQL Lexer & Recursive-Descent Parser (`backend/SqlParser/`)**
  - Character-by-character scanner (`SqlLexer`) and recursive-descent parser (`RecursiveDescentSqlParser`) supporting `CREATE TABLE`, `CREATE INDEX`, `SELECT`, `INSERT INTO`, `UPDATE`, `DELETE`, `WITH` (CTEs), subqueries, `JOIN`s with table alias resolution, `AS` projections, `WHERE`/`ON` predicates, and `@Param` bindings.
- **Roslyn Static Analysis & Dapper Verification (`backend/RoslynEngine/`)**
  - Constant folding (`ConstantStringFolder`) across literals, raw string literals (`"""..."""`), `+` concatenations, `nameof(...)`, constant interpolations, and `const string` fields/locals.
  - Detects SQL-to-DTO mismatches, unfilled `required` properties, missing/unused SQL parameters, unindexed predicate columns, and `await` DB/HTTP calls inside loops (`AsyncLoopNPlusOneDetector`).
  - Extracts Minimal API (`MapGet`, `MapPost`, `MapPut`, `MapDelete`, `MapPatch`, `MapGroup`) and MVC Controller (`[Route]`, `[Http*]`) endpoints (`EndpointRouteExtractor`).
- **TypeScript Unification (`backend/TsEngine/`)**
  - Lexical TypeScript parser (`CrossStackContractUnifier`) extracting `interface`/object `type` contracts and normalized `fetch` routes (`/api/orders/${id}` -> `/api/orders/{id}`) to catch frontend/backend schema, nullability, and type drift.
- **Cross-Stack Hypergraph & Blast Radius (`backend/GraphEngine/`)**
  - Directed dependency graph (`SqlTable -> SqlColumn -> DapperQuery -> CSharpMethod -> CSharpDto -> AspNetEndpoint -> TsInterface -> TsFile`) in `HypergraphBlastRadiusEngine`.
  - Iterative **Tarjan SCC** cycle detection (`SPC010_ARCHITECTURAL_CYCLE`), **PageRank** centrality ($d = 0.85$, 40 iterations), downstream BFS dependent counting, and `git diff --name-only` blast-radius scoring (`0–100`).
- **SQLite WAL + FTS5 Wiretap & Differential Replay (`backend/Wiretap/`)**
  - `SqliteWalWiretapStore` stores HTTP cassettes in SQLite WAL mode with synchronized `FTS5` full-text search (`cassettes_fts`) and seeds 4 sample cassettes on first initialization.
  - `StructuralJsonDiffer` computes canonical SHA-256 structural Merkle hashes and recursive JSONPath diffs while ignoring volatile keys (`timestamp`, `traceId`, `requestId`).
  - `DifferentialReplayEngine` runs multi-sample HTTP replays, reporting mean/P95 latency and a two-tailed **Welch's t-test** ($t$-statistic and $p$-value) to flag performance regressions ($p < 0.05$).
- **Interactive Web Studio (`web/`)**
  - Dark-mode Next.js 14 Studio featuring a 60fps HTML5 `<canvas>` force-directed lineage graph (`LineageCanvasGraph`), filterable diagnostics explorer (`DiagnosticsExplorer`), interactive blast-radius simulator (`BlastRadiusPanel`), FTS5 wiretap & differential replay viewer (`WiretapDiffPanel`), and live SignalR updates (`/hubs/specter`).

---

## Diagnostic Rules

| Rule ID | Layer | Description |
| :--- | :--- | :--- |
| `SPC001_UNMAPPED_SQL_COLUMN` | Dapper | Projected SQL column/alias has no matching property on the target C# DTO |
| `SPC002_UNFILLED_REQUIRED_PROPERTY` | Dapper | `required` C# DTO property is missing from the SQL `SELECT` projection |
| `SPC003_MISSING_SQL_PARAMETER` | Dapper | `@Param` referenced in SQL is absent from the supplied Dapper parameter object |
| `SPC004_UNUSED_SQL_PARAMETER` | Dapper | Property passed in the Dapper parameter object is never referenced in SQL |
| `SPC005_UNINDEXED_PREDICATE` | Sql | `WHERE`/`ON` filter references a column without `PRIMARY KEY`, `UNIQUE`, or `CREATE INDEX` coverage |
| `SPC006_N_PLUS_ONE_QUERY_LOOP` | Dapper | Async DB/Dapper/HTTP call executed inside a `foreach`/`for`/`while`/`do` loop |
| `SPC007_MISSING_FRONTEND_FIELD` | TypeScript | TypeScript interface declares a property missing from the matched C# DTO |
| `SPC008_NULLABILITY_DRIFT` | TypeScript | Nullability mismatch between C# DTO (`T?`) and TypeScript contract (`T` vs `T \| null`) |
| `SPC009_TYPE_MISMATCH` | TypeScript | Incompatible cross-stack primitive or collection types between C# and TypeScript |
| `SPC010_ARCHITECTURAL_CYCLE` | Architecture | Strongly connected component cycle detected by Tarjan's algorithm |

---

## Repository Layout

```text
specter/
├── SPEC.md
├── README.md
├── Specter.sln
├── docker-compose.yml
├── start-dev.sh
├── backend/
│   ├── Specter.Daemon.csproj
│   ├── Program.cs
│   ├── Contracts/Models.cs
│   ├── SqlParser/{SqlLexer.cs,RecursiveDescentSqlParser.cs}
│   ├── RoslynEngine/{ConstantStringFolder.cs,DapperSchemaAnalyzer.cs,AsyncLoopNPlusOneDetector.cs,EndpointRouteExtractor.cs}
│   ├── TsEngine/CrossStackContractUnifier.cs
│   ├── GraphEngine/HypergraphBlastRadiusEngine.cs
│   ├── Wiretap/{SqliteWalWiretapStore.cs,StructuralJsonDiffer.cs,DifferentialReplayEngine.cs}
│   ├── Cli/AnsiCliRunner.cs
│   └── Hubs/SpecterLiveHub.cs
├── tests/
│   ├── Specter.Tests.csproj
│   └── SpecterSuiteTests.cs
├── samples/SampleCommerceRepo/
│   ├── Schema.sql
│   ├── OrderDtos.cs
│   ├── OrderRepository.cs
│   ├── Program.cs
│   └── ordersClient.ts
└── web/
    ├── package.json
    ├── Dockerfile
    └── src/
        ├── app/{globals.css,layout.tsx,page.tsx}
        ├── components/{LineageCanvasGraph.tsx,DiagnosticsExplorer.tsx,BlastRadiusPanel.tsx,WiretapDiffPanel.tsx}
        └── lib/{api.ts,types.ts}
```

---

## Quick Start

### Prerequisites

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (`8.0+`)
- [Node.js](https://nodejs.org/) (`20+`) & `npm`

### 1. Run CLI Analysis

Scan the built-in `samples/SampleCommerceRepo` (triggers `SPC001` through `SPC008`):

```bash
dotnet run --project backend/Specter.Daemon.csproj -- scan samples/SampleCommerceRepo
```

Compute downstream blast radius for a graph node (or changed files via `--git-diff`):

```bash
dotnet run --project backend/Specter.Daemon.csproj -- blast samples/SampleCommerceRepo sql:table:orders
```

Supported CLI flags: `--json`, `--fail-on-error`, `--no-color`, `--git-diff`.

### 2. Run Daemon + Web Studio

Start both the ASP.NET Core Daemon (`http://localhost:4400`) and Next.js 14 Studio (`http://localhost:3000`):

```bash
# Option A: Helper script (Linux/macOS/Git Bash)
bash start-dev.sh

# Option B: Separate terminals
dotnet run --project backend/Specter.Daemon.csproj -- --serve

cd web
npm install
npm run dev
```

Or via Docker Compose:

```bash
docker compose up --build
```

---

## Daemon HTTP & SignalR API (`:4400`)

- `GET /health` — Daemon health status
- `POST /api/v1/scan` — Body `{ "repoPath": "samples/SampleCommerceRepo" }` -> `ScanReportDto` (broadcasts `ScanCompleted`)
- `POST /api/v1/blast-radius` — Body `{ "repoPath": "...", "nodeId": "sql:table:orders" }` (or `"git-diff"`) -> `BlastRadiusReport`
- `GET /api/v1/wiretap?q=<term>&limit=50` — FTS5 search over recorded HTTP cassettes
- `POST /api/v1/wiretap/record` — Records or forwards (`targetUrl`) an HTTP call (broadcasts `WiretapCaptured`)
- `POST /api/v1/wiretap/replay` — Body `{ "cassetteId": "...", "targetUrl": "...", "samplesCount": 5 }` -> `ReplayComparisonDto` (defaults `targetUrl` to local `/api/v1/wiretap/echo/{id}`, broadcasts `ReplayCompleted`)
- `ALL /api/v1/wiretap/echo/{id}?delayMs=0&drift=false` — Built-in test echo target for latency/payload drift experiments
- `Hub /hubs/specter` — SignalR live event stream (`ScanCompleted`, `WiretapCaptured`, `ReplayCompleted`)

---

## Running Tests

```bash
dotnet test
```

`tests/SpecterSuiteTests.cs` verifies:
1. Recursive-descent SQL parsing with DDL, CTEs, `JOIN` aliases, and `@Param` bindings
2. Full repository scan detecting `SPC001`–`SPC006` in `samples/SampleCommerceRepo`
3. Cross-stack TypeScript unification detecting `SPC007` and `SPC008`
4. Tarjan SCC cycle detection (`SPC010`)
5. PageRank centrality and BFS blast-radius traversal
6. Structural JSON diffing and Welch's t-test latency regression detection
7. SQLite WAL mode and synchronized FTS5 search in `SqliteWalWiretapStore`
