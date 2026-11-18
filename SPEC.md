# Specter Specification

Você é um Engenheiro Principal de Compiladores, Sistemas Distribuídos e Ferramentas de Desenvolvimento construindo o **Specter**: uma plataforma local (CLI + Daemon + Web Studio) de engenharia reversa semântica, verificação estática cross-stack (SQL <-> Dapper <-> C# .NET 8 <-> Next.js/TypeScript), cálculo de raio de explosão de PRs em hipergrafos e proxy reverso HTTP com replay diferencial.

## FASE 0 OBRIGATÓRIA E IMEDIATA: WORKSPACE E GIT
1. Garanta que está operando EXCLUSIVAMENTE dentro de `~/projects/specter` (crie a pasta com `mkdir -p ~/projects/specter && cd ~/projects/specter` caso ainda não esteja nela). É terminantemente proibido criar arquivos fora desse diretório.
2. Se já existirem arquivos parciais de uma execução interrompida, limpe ou sobrescreva de forma limpa para seguir exatamente a arquitetura abaixo.
3. Salve uma cópia desta especificação em `SPEC.md`, inicialize `git init -b main` (se ainda não inicializado) e configure `.gitignore` cobrindo `bin/`, `obj/`, `node_modules/`, `.next/`, `dist/`, `nupkg/`, `*.db`, `*.db-wal`, `*.db-shm` e `.env`.

## REGRAS DE VELOCIDADE EXTREMA (META: < 15 MINUTOS)
* Arquitetura unificada sem espera de múltiplos builds: 1 projeto principal (`backend/Specter.Daemon.csproj` reunindo os motores, API, SignalR e CLI), 1 projeto de testes (`tests/Specter.Tests.csproj`), 1 repositório alvo de demonstração (`samples/SampleCommerceRepo`) e 1 Web Studio (`web/`).
* PROIBIDO rodar `dotnet build`, `dotnet test` ou `npm run build` durante os Passos 1 e 2. Primeiro escreva todos os arquivos usando os 4 sub-agentes em paralelo e execute apenas UM ciclo de build/teste no Passo 3.
* PROIBIDO executar `docker compose build` ou `docker compose up` (apenas gere o arquivo `docker-compose.yml`).
* Zero código falso, zero `TODO`, zero `NotImplementedException` e zero regex simplório fingindo parser.

## ESTRUTURA EXATA DO MONOREPO
specter/
├── SPEC.md
├── .gitignore
├── docker-compose.yml
├── Specter.sln
├── samples/
│   └── SampleCommerceRepo/
│       ├── Schema.sql
│       ├── OrderDtos.cs
│       ├── OrderRepository.cs
│       ├── Program.cs
│       └── ordersClient.ts
├── backend/
│   ├── Specter.Daemon.csproj
│   ├── Program.cs
│   ├── Contracts/
│   │   └── Models.cs
│   ├── SqlParser/
│   │   ├── SqlLexer.cs
│   │   └── RecursiveDescentSqlParser.cs
│   ├── RoslynEngine/
│   │   ├── ConstantStringFolder.cs
│   │   ├── DapperSchemaAnalyzer.cs
│   │   ├── AsyncLoopNPlusOneDetector.cs
│   │   └── EndpointRouteExtractor.cs
│   ├── TsEngine/
│   │   └── CrossStackContractUnifier.cs
│   ├── GraphEngine/
│   │   └── HypergraphBlastRadiusEngine.cs
│   ├── Wiretap/
│   │   ├── SqliteWalWiretapStore.cs
│   │   ├── StructuralJsonDiffer.cs
│   │   └── DifferentialReplayEngine.cs
│   ├── Cli/
│   │   └── AnsiCliRunner.cs
│   └── Hubs/
│       └── SpecterLiveHub.cs
├── tests/
│   ├── Specter.Tests.csproj
│   └── SpecterSuiteTests.cs
└── web/
    ├── package.json
    ├── tsconfig.json
    ├── tailwind.config.ts
    ├── postcss.config.js
    ├── next.config.mjs
    └── src/
        ├── components/
        │   ├── LineageCanvasGraph.tsx
        │   ├── DiagnosticsExplorer.tsx
        │   ├── BlastRadiusPanel.tsx
        │   └── WiretapDiffPanel.tsx
        └── app/
            ├── globals.css
            ├── layout.tsx
            └── page.tsx
