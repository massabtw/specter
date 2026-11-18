Você é um Engenheiro Principal de Compiladores, Sistemas Distribuídos e Ferramentas de Desenvolvimento construindo o **Specter**: uma plataforma local (CLI + Daemon + Web Studio) de análise estática cross-stack (SQL <-> Dapper <-> C# .NET 8 <-> Next.js/TypeScript), cálculo de raio de explosão de PRs em hipergrafos e proxy reverso HTTP com replay diferencial.

## FASE 0 OBRIGATÓRIA E IMEDIATA: ISOLAMENTO DE PASTA E REPOSITÓRIO GITHUB

Antes de planejar sub-agentes ou escrever qualquer código, execute rigorosamente estes passos no terminal:

1. Crie uma pasta dedicada e isolada em `~/projects/specter` (ou `$HOME/projects/specter` conforme o SO), entre nela e capture o caminho absoluto com `pwd`.
2. REGRA INVIOLÁVEL DE WORKSPACE: Todos os sub-agentes, comandos e criações de arquivos devem operar EXCLUSIVAMENTE dentro desse caminho absoluto `~/projects/specter`. É proibido criar arquivos soltos na home do usuário.
3. Salve uma cópia integral desta especificação em `~/projects/specter/SPEC.md`.
4. Inicialize o Git com `git init -b main` e crie um `.gitignore` completo cobrindo `bin/`, `obj/`, `node_modules/`, `.next/`, `dist/`, `*.db`, `*.db-wal`, `*.db-shm` e `.env`.
5. Faça o commit inicial `chore: initialize specter workspace and specification`.
6. Verifique a autenticação do GitHub CLI rodando `gh auth status`. Se estiver autenticado, crie o repositório remoto imediatamente com `gh repo create specter --private --source=. --remote=origin --push`. Caso o `gh` não esteja autenticado no ambiente, mantenha os commits locais limpos a cada fase e informe o comando de push no relatório final.
7. Ao concluir cada uma das Fases 1 a 8 abaixo (após os testes passarem), faça um commit semântico atômico e execute `git push origin main` (se o remote existir).

## REGRAS DE QUALIDADE E AUTONOMIA

* Proibição absoluta de código falso: Zero `TODO`, zero `NotImplementedException`, zero mocks fingindo parsers com regex simplório e zero dados hardcoded no lugar de análise real.
* Autonomia total: Execute da Fase 0 à Fase 8 sem pausar para pedir confirmação. Se um build ou teste falhar, leia o erro, corrija a causa raiz e reexecute até ficar 100% verde.
* Zero dependências pagas ou servidores externos obrigatórios: Todo armazenamento local usa SQLite em modo WAL com FTS5 via `Microsoft.Data.Sqlite` + `Dapper` (zero configuração para uso diário na máquina do dev), acompanhado também de `docker-compose.yml` opcional.

## ARQUITETURA E ESTRUTURA DO MONOREPO

Construa exatamente esta estrutura dentro de `~/projects/specter`:

tessera-equivalente proibido -> use exclusivamente o namespace `Specter`:

specter/
├── SPEC.md
├── .gitignore
├── docker-compose.yml
├── Specter.sln
├── samples/
│   └── SampleCommerceRepo/
│       ├── backend/
│       │   ├── SampleCommerce.csproj
│       │   ├── Program.cs
│       │   ├── Schema.sql
│       │   ├── Models/OrderDtos.cs
│       │   └── Repositories/OrderRepository.cs
│       └── frontend/
│           ├── api/ordersClient.ts
│           └── components/OrdersTable.tsx
├── src/
│   ├── Specter.Contracts/
│   │   ├── HypergraphModels.cs
│   │   ├── DiagnosticIssue.cs
│   │   ├── CassetteModels.cs
│   │   └── DiffReportModels.cs
│   ├── Specter.SqlParser/
│   │   ├── SqlLexer.cs
│   │   ├── SqlToken.cs
│   │   ├── SqlAstNodes.cs
│   │   └── RecursiveDescentSqlParser.cs
│   ├── Specter.RoslynEngine/
│   │   ├── WorkspaceLoader.cs
│   │   ├── ConstantStringFolder.cs
│   │   ├── DapperCallExtractor.cs
│   │   ├── AsyncLoopNPlusOneDetector.cs
│   │   ├── EndpointRouteExtractor.cs
│   │   └── DapperSchemaMismatchAnalyzer.cs
│   ├── Specter.TsEngine/
│   │   ├── TsLexerAndParser.cs
│   │   ├── FetchCallExtractor.cs
│   │   └── CrossStackContractUnifier.cs
│   ├── Specter.GraphEngine/
│   │   ├── CrossStackHypergraph.cs
│   │   ├── TarjanCycleDetector.cs
│   │   ├── PageRankFragilityScorer.cs
│   │   └── GitDiffBlastRadiusAnalyzer.cs
│   ├── Specter.Wiretap/
│   │   ├── SqliteWalStore.cs
│   │   ├── ReverseProxyMiddleware.cs
│   │   ├── MerklePayloadHasher.cs
│   │   ├── StructuralJsonDiffer.cs
│   │   └── DifferentialReplayRunner.cs
│   ├── Specter.Daemon/
│   │   ├── Hubs/SpecterLiveHub.cs
│   │   ├── Endpoints/AnalysisEndpoints.cs
│   │   ├── Endpoints/WiretapEndpoints.cs
│   │   └── Program.cs
│   └── Specter.Cli/
│       ├── AnsiTableRenderer.cs
│       ├── Commands/ScanCommand.cs
│       ├── Commands/PrCheckCommand.cs
│       ├── Commands/ProxyCommand.cs
│       ├── Commands/ReplayCommand.cs
│       └── Program.cs
├── tests/
│   └── Specter.Tests/
│       ├── SqlParserTests.cs
│       ├── RoslynDapperAnalyzerTests.cs
│       ├── CrossStackUnifierTests.cs
│       ├── GraphBlastRadiusTests.cs
│       └── WiretapReplayDiffTests.cs
└── web/
    ├── Dockerfile
    ├── package.json
    ├── tsconfig.json
    └── src/
        ├── lib/
        │   ├── apiClient.ts
        │   ├── liveHubClient.ts
        │   └── forceGraphPhysics.ts
        ├── components/
        │   ├── LineageCanvasGraph.tsx
        │   ├── DiagnosticsExplorer.tsx
        │   ├── BlastRadiusPanel.tsx
        │   ├── WiretapStreamTable.tsx
        │   └── ShadowDiffViewer.tsx
        └── app/
            ├── layout.tsx
            └── page.tsx

## ESPECIFICAÇÃO TÉCNICA DOS MOTORES

### 1. Parser SQL Recursivo Descendente (`Specter.SqlParser`)
Implemente um Lexer e Parser recursivo descendente real capaz de analisar dialetos PostgreSQL, SQL Server e SQLite:
* Suporte integral a `SELECT`, `INSERT INTO`, `UPDATE`, `DELETE`, `WITH` (CTEs múltiplas), subqueries, `INNER/LEFT/RIGHT JOIN` com resolução de aliases de tabela (`FROM orders o JOIN users u ON ...`), expressões `CASE WHEN`, funções agregadas (`COUNT`, `SUM`, `COALESCE`), projeções explícitas com alias (`o.total_cents AS TotalCents`) e extração de todos os parâmetros `@ParamName` ou `:ParamName`.
* Também implemente o parser de DDL (`CREATE TABLE` e `CREATE INDEX`) para construir o catálogo estático de tabelas, tipos de coluna, nulabilidade (`NOT NULL`) e índices disponíveis a partir de arquivos `.sql` de migração do repositório analisado.

### 2. Motor Semântico C# Roslyn & Verificador Dapper (`Specter.RoslynEngine`)
Usando `Microsoft.CodeAnalysis.CSharp`, analise código C# real extraindo a árvore sintática e o `SemanticModel`:
* **Constant String Folding**: Reconstrua strings SQL dentro de chamadas Dapper (`QueryAsync<T>`, `QueryFirstOrDefaultAsync<T>`, `QuerySingleAsync<T>`, `ExecuteAsync`, `QueryMultipleAsync`) mesmo quando formadas por raw string literals (`"""..."""`), concatenações `+`, `const string` locais ou campos `private const`.
* **Auditoria Dapper <-> SQL <-> DTO**:
  1. Compare cada coluna projetada no `SELECT` com as propriedades públicas graváveis do tipo `T` no C# (suportando match case-insensitive e conversão `snake_case` -> `PascalCase` idêntica a `DefaultTypeMap.MatchNamesWithUnderscores`). Emita erro `SPC001_UNMAPPED_SQL_COLUMN` quando uma coluna do `SELECT` morrer silenciosamente sem propriedade correspondente no DTO.
  2. Emita erro `SPC002_UNFILLED_REQUIRED_PROPERTY` quando o DTO C# possuir propriedade `required` ou não-anulável sem valor padrão que não aparece na projeção SQL.
  3. Inspecione o tipo anônimo ou classe passada como segundo argumento de parâmetros ao Dapper e compare com os `@Params` extraídos pelo `SqlParser`. Emita erro crítico `SPC003_MISSING_SQL_PARAMETER` se a query exigir um `@Param` inexistente no objeto C# e aviso `SPC004_UNUSED_SQL_PARAMETER` para propriedades enviadas à toa.
  4. Verifique cláusulas `WHERE` e `JOIN ON` contra o catálogo DDL: emita `SPC005_UNINDEXED_PREDICATE` para filtros em colunas sem índice de cobertura.
* **Detector Estático de N+1 (`AsyncLoopNPlusOneDetector`)**: Percorra blocos `ForEachStatementSyntax`, `ForStatementSyntax`, `WhileStatementSyntax` e delegates iterativos identificando chamadas diretas ou transitivas (1 nível de método auxiliar na mesma classe/serviço) a métodos assíncronos de banco/HTTP dentro de laços, emitindo `SPC006_N_PLUS_ONE_QUERY_LOOP` com arquivo, linha e sugestão de batching (`WHERE id = ANY(@Ids)` / `IN @Ids`).
* **Extrator de Rotas ASP.NET Core**: Extraia todos os Controllers (`[ApiController]`, `[Route]`, `[HttpGet]`, `[HttpPost]`, `[HttpPut]`, `[HttpDelete]`) e Minimal APIs (`app.MapGet`, `MapPost`, grupos `MapGroup`), resolvendo o template da rota HTTP, método, tipo do body de entrada e tipo real de retorno desembrulhando `Task<T>`, `ActionResult<T>`, `Results<Ok<T>, ...>` e `TypedResults`.

### 3. Motor TypeScript & Unificador de Contratos (`Specter.TsEngine`)
Sem depender de processo Node externo durante o scan da CLI, implemente em C# puro um analisador sintático rápido de TypeScript/TSX:
* Extraia declarações `export interface`, `type`, chamadas `fetch(...)` e wrappers HTTP tipados (`api.get<OrderDto>('/api/orders')`), mapeando URLs estáticas e template literals (`/api/orders/${id}` -> `/api/orders/{id}`) aos endpoints extraídos do ASP.NET Core.
* **Unificação Estrutural C# <-> JSON (`camelCase`) <-> TypeScript**: Compare recursivamente cada propriedade do DTO C# serializado com a interface TypeScript consumidora:
  * `SPC007_MISSING_FRONTEND_FIELD`: O frontend lê/tipa uma propriedade que não existe mais no DTO C#.
  * `SPC008_NULLABILITY_DRIFT`: Propriedade anulável `string?` ou `int?` no C# declarada como obrigatória não-nula (`string` sem `| null | undefined`) no TypeScript, causando potenciais crashes `Cannot read properties of null` em tela.
  * `SPC009_TYPE_MISMATCH`: Divergência estrutural incompatível (ex.: objeto vs array, `number` vs `boolean`).

### 4. Hipergrafo Cross-Stack, Ciclos de Tarjan e Git Blast-Radius (`Specter.GraphEngine`)
Construa em memória o grafo direcionado completo ligando nós `SqlTable -> SqlColumn -> DapperQuery -> CSharpMethod -> CSharpDto -> AspNetEndpoint -> TsInterface -> TsFile`:
* **Algoritmo de Tarjan**: Detecte Componentes Fortemente Conexos (SCCs com tamanho > 1) denunciando dependências circulares entre namespaces/camadas (`SPC010_ARCHITECTURAL_CYCLE`).
* **PageRank de Fragilidade**: Calcule o score PageRank (fator de amortecimento $d = 0.85$, convergência $< 10^{-6}$) de cada nó somado à contagem de dependentes a jusante para classificar os pontos mais críticos do repositório.
* **Git Diff Blast-Radius (`GitDiffBlastRadiusAnalyzer`)**: Execute `git diff --unified=0 <baseRef>...HEAD` no repositório alvo, mapeie os números de linha alterados aos símbolos exatos da AST (tabela SQL, método C#, DTO ou interface TS) e calcule o fecho transitivo em largura (BFS) até o frontend, gerando nota numérica de risco do PR (0–100) e a lista exata de rotas e telas impactadas pela mudança.

### 5. Wiretap Reverse Proxy & Replay Diferencial (`Specter.Wiretap`)
No `Specter.Daemon` (porta padrão 4400 para API/Hub e porta 7700 dedicada ao proxy reverso configurável):
* **Proxy Transparente**: Encaminhe qualquer chamada HTTP recebida pelo proxy para o backend alvo configurado (`--target`, ex.: `http://localhost:5085`), medindo TTFB e duração total com `Stopwatch` de alta resolução, copiando stream de request/response sem quebrar os headers e calculando o hash estrutural Merkle da árvore JSON.
* **Persistência SQLite WAL + FTS5**: Salve os cassetes capturados em `specter_wiretap.db` com tabela virtual `FTS5` indexando path, query string e corpo JSON para busca full-text em sub-milissegundo, transmitindo cada chamada ao vivo pelo SignalR Hub `/hubs/specter`.
* **Differential Shadow Replay (`DifferentialReplayRunner`)**: Dado um cassete (ou lote de cassetes) e uma URL alvo candidata:
  1. Dispare $N$ repetições configuráveis (padrão $N = 5$) contra o endpoint atual.
  2. Execute `StructuralJsonDiffer` recursivo apontando campos adicionados, removidos, tipos alterados e valores divergentes (ignorando campos voláteis configuráveis como `timestamp`, `traceId` ou `id` gerado).
  3. Calcule média, P95 e o **Teste t de Welch** sobre os tempos de resposta antes vs. depois para sinalizar regressão estatisticamente significativa de performance ($p < 0.05$).

### 6. CLI de Produtividade Diária (`Specter.Cli`)
Configure `Specter.Cli.csproj` com `PackAsTool=true` e `ToolCommandName=specter` para que o dev possa instalar globalmente no terminal (`dotnet tool install --global --add-source ./nupkg Specter.Cli`):
* `specter scan <repo-path>`: Executa a análise completa SQL + Roslyn + TypeScript + Hipergrafo, imprime tabela ANSI colorida agrupada por severidade com arquivo:linha exatos e retorna exit code `1` se houver erros críticos (pronto para Git pre-push hook ou CI!).
* `specter pr-check <repo-path> --base <branch>`: Analisa o diff contra a branch base, imprime a árvore de Blast Radius e o PR Risk Score.
* `specter proxy --target <url> --port 7700`: Sobe o daemon + proxy reverso ao vivo no terminal.
* `specter replay <cassette-id> --target <url>`: Roda o Shadow Diff de regressão direto no terminal.

### 7. Repositório Alvo de Demonstração Realista (`samples/SampleCommerceRepo`)
Crie dentro de `samples/SampleCommerceRepo` uma mini aplicação realista (.NET 8 Minimal API + Dapper + Schema SQL + cliente Next.js/TS) contendo intencionalmente 6 armadilhas clássicas do dia a dia (uma coluna SQL com typo no alias, um `@CustomerId` esquecido num `ExecuteAsync`, um loop `foreach` buscando itens de pedido um por um no banco, uma propriedade `string? CouponCode` anulável no C# mas declarada `couponCode: string` obrigatória no TypeScript, e um filtro `WHERE status_code = @Status` sem índice) para validar 100% dos detectores em testes reais e permitir experimentar o Studio imediatamente.

### 8. Web Studio Interativo (`web/` em Next.js 14 + TypeScript)
Construa em `web/` um painel tático escuro de altíssima precisão (`#0A0D14`, bordas `#1C2333`, fonte monoespaçada para código, rotas e métricas):
* **Seletor de Repositório Local**: Input no topo permitindo digitar qualquer caminho de pasta local da máquina (já vindo pré-preenchido com o caminho de `samples/SampleCommerceRepo` para teste imediato em 1 clique) + botão `Scan Repository`.
* **Grafo Interativo de Linhagem (`LineageCanvasGraph.tsx`)**: Renderização em `<canvas>` HTML5 a 60fps com simulação física Force-Directed real (repulsão Coulomb + molas de Hooke por aresta + pan/zoom suave + hover e clique em cada nó), colorindo nós por camada (SQL = esmeralda, Dapper/C# = azul elétrico, Endpoint = roxo, TypeScript/UI = âmbar, nós com erro = vermelho pulsante). Clicar num nó destaca toda a cadeia a montante (de qual tabela SQL vem) e a jusante (qual tela TS quebra).
* **Explorador de Diagnósticos (`DiagnosticsExplorer.tsx`)**: Filtro por regra (`SPC001` a `SPC010`), severidade e camada, exibindo trecho exato do código/query, explicação cirúrgica da causa raiz e sugestão de correção.
* **Simulador e Inspetor de Blast Radius (`BlastRadiusPanel.tsx`)**: Mostra o diff Git do repositório ou permite clicar em qualquer tabela/DTO para simular "O que quebra no sistema inteiro se eu alterar este nó?".
* **Monitor Wiretap & Shadow Diff (`WiretapStreamTable.tsx` + `ShadowDiffViewer.tsx`)**: Lista de requisições interceptadas em tempo real via SignalR com busca FTS5 instantânea, visualização de headers/payload formatado e botão `Replay & Diff` que abre comparação lado a lado JSON + métricas estatísticas de latência (média, P95 e $p$-value de Welch).

## ROTEIRO DE EXECUÇÃO EM 8 FASES COM PORTÕES DE VERIFICAÇÃO

1. **Fase 1 (Fundação, Contratos e SampleCommerceRepo)**: Crie `Specter.sln`, todos os projetos .NET 8, `Specter.Contracts` e o projeto de exemplo `samples/SampleCommerceRepo`. Valide `dotnet build` limpo, faça commit e push.
2. **Fase 2 (Parser SQL Recursivo Descendente)**: Implemente `Specter.SqlParser` completo (DML + DDL) e `SqlParserTests.cs` cobrindo CTEs, múltiplos JOINs, aliases, subqueries e extração de `@Params`. Portão: `dotnet test --filter SqlParserTests` 100% verde -> commit e push.
3. **Fase 3 (Motor Roslyn C# e Auditoria Dapper/N+1)**: Implemente `Specter.RoslynEngine` completo e `RoslynDapperAnalyzerTests.cs` provando a detecção exata de `SPC001` até `SPC006` sobre `SampleCommerceRepo`. Portão: `dotnet test --filter RoslynDapperAnalyzerTests` 100% verde -> commit e push.
4. **Fase 4 (Motor TypeScript e Unificador Cross-Stack)**: Implemente `Specter.TsEngine` e `CrossStackUnifierTests.cs` validando mapeamento de rotas e detecção de `SPC007`, `SPC008` e `SPC009`. Portão: `dotnet test --filter CrossStackUnifierTests` 100% verde -> commit e push.
5. **Fase 5 (Hipergrafo, Tarjan, PageRank e Git Blast-Radius)**: Implemente `Specter.GraphEngine` e `GraphBlastRadiusTests.cs`. Portão: `dotnet test --filter GraphBlastRadiusTests` 100% verde -> commit e push.
6. **Fase 6 (Wiretap Proxy, SQLite WAL/FTS5 e Replay com Welch t-test)**: Implemente `Specter.Wiretap`, `Specter.Daemon` e `WiretapReplayDiffTests.cs` subindo servidor em memória para testar gravação de cassete, busca FTS5 e diff estrutural + estatístico. Portão: toda a suíte `dotnet test` 100% verde -> commit e push.
7. **Fase 7 (CLI Global e Empacotamento)**: Implemente `Specter.Cli`, gere o pacote em `./nupkg` com `dotnet pack src/Specter.Cli -c Release -o ./nupkg` e valide rodando `dotnet run --project src/Specter.Cli -- scan samples/SampleCommerceRepo` garantindo que a tabela ANSI exibe todas as falhas reais do projeto de exemplo. Commit e push.
8. **Fase 8 (Web Studio Next.js, Docker Compose e Smoke Test Ponta a Ponta)**: Implemente `web/` completo, valide `npm run build` com zero erros de TypeScript, configure `docker-compose.yml` (subindo `specter-daemon` na porta 4400/7700 e `specter-web` na porta 4401, além de um script `start-dev.sh` na raiz para rodar localmente sem Docker em 1 comando), execute teste real batendo em `POST /api/v1/analyze` sobre `samples/SampleCommerceRepo` e faça o commit + push final com `README.md` detalhando como instalar a CLI globalmente e usar nos repositórios reais do dia a dia.
