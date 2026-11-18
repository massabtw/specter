# Specter

O **Specter** é uma plataforma local de engenharia reversa semântica, verificação estática cross-stack (**SQL DDL/DML <-> Dapper <-> C# (.NET 8) <-> ASP.NET Core <-> Next.js/TypeScript**), cálculo de raio de explosão de PRs em hipergrafos e proxy/replay diferencial HTTP.

O monorepo reúne um CLI + Daemon ASP.NET Core unificado em .NET 8 (`backend/Specter.Daemon.csproj`), uma suíte de testes xUnit (`tests/Specter.Tests.csproj`), um Web Studio interativo em Next.js 14 (`web/`) e um repositório alvo de demonstração com bugs cross-stack intencionais (`samples/SampleCommerceRepo`).

---

## Principais Capacidades

- **Lexer SQL e Parser Recursivo Descendente (`backend/SqlParser/`)**
  - Scanner lexical caractere a caractere (`SqlLexer`) e parser recursivo descendente (`RecursiveDescentSqlParser`) com suporte a `CREATE TABLE`, `CREATE INDEX`, `SELECT`, `INSERT INTO`, `UPDATE`, `DELETE`, `WITH` (CTEs), subqueries, `JOIN`s com resolução de aliases, projeções `AS`, predicados `WHERE`/`ON` e parâmetros `@Param`.
- **Análise Estática Roslyn e Verificação Dapper (`backend/RoslynEngine/`)**
  - Constant folding (`ConstantStringFolder`) para literais simples, raw strings (`"""..."""`), concatenações `+`, `nameof(...)`, strings interpoladas constantes e referências a `const string`.
  - Detecção de divergências entre SQL e DTOs C#, propriedades `required` não preenchidas, parâmetros SQL ausentes ou não utilizados, filtros em colunas sem índice e chamadas assíncronas de banco/HTTP dentro de laços (`AsyncLoopNPlusOneDetector`).
  - Extração de rotas Minimal API (`MapGet`, `MapPost`, `MapPut`, `MapDelete`, `MapPatch`, `MapGroup`) e Controllers MVC (`[Route]`, `[Http*]`) via `EndpointRouteExtractor`.
- **Unificação de Contratos TypeScript (`backend/TsEngine/`)**
  - Parser lexical de TypeScript (`CrossStackContractUnifier`) para extrair `interface`/objetos `type` e chamadas `fetch` com normalização de rotas (`/api/orders/${id}` -> `/api/orders/{id}`), detectando divergências de campos, nulabilidade e tipos entre backend C# e frontend TS.
- **Hipergrafo Cross-Stack e Raio de Explosão (`backend/GraphEngine/`)**
  - Grafo direcionado completo (`SqlTable -> SqlColumn -> DapperQuery -> CSharpMethod -> CSharpDto -> AspNetEndpoint -> TsInterface -> TsFile`) construído pelo `HypergraphBlastRadiusEngine`.
  - Algoritmo iterativo de **Tarjan (SCC)** para detectar ciclos arquiteturais (`SPC010_ARCHITECTURAL_CYCLE`), **PageRank** ($d = 0{,}85$, 40 iterações) para medir fragilidade, contagem de dependentes a jusante via BFS e cálculo de risco (`0–100`) por nó ou via `git diff --name-only`.
- **Wiretap em SQLite WAL + FTS5 e Replay Diferencial (`backend/Wiretap/`)**
  - `SqliteWalWiretapStore` persiste cassetes HTTP em SQLite no modo WAL com busca full-text sincronizada em `FTS5` (`cassettes_fts`) e seed inicial de 4 cassetes realistas.
  - `StructuralJsonDiffer` calcula hash estrutural Merkle (SHA-256) e diff recursivo por JSONPath ignorando chaves voláteis (`timestamp`, `traceId`, `requestId`).
  - `DifferentialReplayEngine` executa múltiplas repetições HTTP, calcula média/P95 e aplica o **Teste $t$ de Welch** bilateral para acusar regressões estatísticas de latência ($p < 0{,}05$).
- **Web Studio Interativo (`web/`)**
  - Interface escura em Next.js 14 com grafo force-directed em `<canvas>` HTML5 a 60fps (`LineageCanvasGraph`), explorador filtrável de diagnósticos (`DiagnosticsExplorer`), simulador de raio de explosão (`BlastRadiusPanel`), inspetor Wiretap com replay diferencial (`WiretapDiffPanel`) e atualizações em tempo real via SignalR (`/hubs/specter`).

---

## Regras de Diagnóstico

| Código da Regra | Camada | Descrição |
| :--- | :--- | :--- |
| `SPC001_UNMAPPED_SQL_COLUMN` | Dapper | Coluna ou alias projetado no SQL não corresponde a nenhuma propriedade do DTO C# |
| `SPC002_UNFILLED_REQUIRED_PROPERTY` | Dapper | Propriedade `required` do DTO C# não é retornada pela projeção `SELECT` |
| `SPC003_MISSING_SQL_PARAMETER` | Dapper | Parâmetro `@Param` usado no SQL não foi fornecido no objeto de parâmetros Dapper |
| `SPC004_UNUSED_SQL_PARAMETER` | Dapper | Propriedade enviada no objeto Dapper nunca é referenciada no comando SQL |
| `SPC005_UNINDEXED_PREDICATE` | Sql | Cláusula `WHERE`/`ON` filtra por coluna sem `PRIMARY KEY`, `UNIQUE` ou `CREATE INDEX` no DDL |
| `SPC006_N_PLUS_ONE_QUERY_LOOP` | Dapper | Chamada assíncrona de banco/Dapper/HTTP executada dentro de `foreach`/`for`/`while`/`do` |
| `SPC007_MISSING_FRONTEND_FIELD` | TypeScript | Interface TypeScript declara propriedade inexistente no DTO C# correspondente |
| `SPC008_NULLABILITY_DRIFT` | TypeScript | Divergência de nulabilidade entre DTO C# (`T?`) e contrato TypeScript (`T` vs `T \| null`) |
| `SPC009_TYPE_MISMATCH` | TypeScript | Incompatibilidade de tipos primitivos ou coleções entre C# e TypeScript |
| `SPC010_ARCHITECTURAL_CYCLE` | Architecture | Ciclo de dependência fortemente conexo detectado pelo algoritmo de Tarjan |

---

## Estrutura do Repositório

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

## Como Executar

### Pré-requisitos

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (`8.0+`)
- [Node.js](https://nodejs.org/) (`20+`) e `npm`

### 1. Executar Análise via CLI

Analisar o repositório de demonstração `samples/SampleCommerceRepo` (dispara `SPC001` até `SPC008`):

```bash
dotnet run --project backend/Specter.Daemon.csproj -- scan samples/SampleCommerceRepo
```

Calcular o raio de explosão a jusante de um nó do hipergrafo (ou das alterações via `--git-diff`):

```bash
dotnet run --project backend/Specter.Daemon.csproj -- blast samples/SampleCommerceRepo sql:table:orders
```

Flags suportadas pela CLI: `--json`, `--fail-on-error`, `--no-color`, `--git-diff`.

### 2. Executar Daemon + Web Studio

Subir o Daemon ASP.NET Core (`http://localhost:4400`) e o Studio Next.js 14 (`http://localhost:3000`):

```bash
# Opção A: script auxiliar (Linux/macOS/Git Bash)
bash start-dev.sh

# Opção B: terminais separados
dotnet run --project backend/Specter.Daemon.csproj -- --serve

cd web
npm install
npm run dev
```

Ou via Docker Compose:

```bash
docker compose up --build
```

---

## API HTTP & SignalR do Daemon (`:4400`)

- `GET /health` — Status de saúde do daemon
- `POST /api/v1/scan` — Corpo `{ "repoPath": "samples/SampleCommerceRepo" }` -> `ScanReportDto` (emite `ScanCompleted`)
- `POST /api/v1/blast-radius` — Corpo `{ "repoPath": "...", "nodeId": "sql:table:orders" }` (ou `"git-diff"`) -> `BlastRadiusReport`
- `GET /api/v1/wiretap?q=<termo>&limit=50` — Busca full-text via SQLite FTS5 nos cassetes capturados
- `POST /api/v1/wiretap/record` — Grava um cassete ou encaminha a chamada HTTP para `targetUrl` (emite `WiretapCaptured`)
- `POST /api/v1/wiretap/replay` — Corpo `{ "cassetteId": "...", "targetUrl": "...", "samplesCount": 5 }` -> `ReplayComparisonDto` (usa `/api/v1/wiretap/echo/{id}` por padrão se `targetUrl` for omitido; emite `ReplayCompleted`)
- `ALL /api/v1/wiretap/echo/{id}?delayMs=0&drift=false` — Endpoint local de eco para simular latência ou drift de payload durante testes de replay
- `Hub /hubs/specter` — Hub SignalR com eventos em tempo real (`ScanCompleted`, `WiretapCaptured`, `ReplayCompleted`)

---

## Executando os Testes

```bash
dotnet test
```

A suíte em `tests/SpecterSuiteTests.cs` valida:
1. Parser SQL recursivo descendente com DDL, CTEs, aliases de `JOIN` e parâmetros `@Param`
2. Scan completo no `samples/SampleCommerceRepo` detectando `SPC001`–`SPC006`
3. Unificação cross-stack C# <-> TypeScript detectando `SPC007` e `SPC008`
4. Detecção de ciclos arquiteturais via algoritmo de Tarjan (`SPC010`)
5. Cálculo de PageRank e travessia BFS de raio de explosão
6. Diff estrutural JSON e regressão de latência via Teste $t$ de Welch
7. Modo WAL e busca sincronizada em FTS5 no `SqliteWalWiretapStore`
