← [Documentation home](../README.md)

# Examples

The samples in `Lari/` demonstrate library composition without requiring a product API or administration frontend.

For examples of agent setup, RAG, managed tools, placeholders, delegation,
and persistence, see the [framework examples](framework-features.md).
Most example projects below run offline and are covered by smoke tests; each has a guide in this folder and a README in its project folder. To add one, start from the [sample template](sample-template.md), which also explains the shared `Lari.Samples.Common` project.

The **Mode** column says how a sample runs: **offline** needs no key, no network and no container; **needs services** needs something running or an account. New example projects are offline by default and switch to real providers only with `LARI_SAMPLE_MODE=real` (see the template).

| Sample | Mode | What it demonstrates | External services |
| --- | --- | --- | --- |
| `Lari.Samples.ConsoleAgent` | needs services | Registers an in-memory agent, a local math tool and the OpenRouter provider. | OpenRouter API key and network access. |
| `Lari.Samples.ControlPlaneHost` | offline | Hosts the distribution control plane with in-memory catalogs and optional MongoDB/Qdrant adapters. | None for an isolated host; shared Qdrant for the multi-process Retrieval sample. |
| `Lari.Samples.MultiTenantHost` and `Lari.Samples.MultiTenantHost.Client` | offline | An ASP.NET Core host with two tenants and a client that drives it: bootstrap, module enablement, encrypted secrets, storage preferences, tenant-scoped agents and runs, run ownership, budgets and rate limiting. See the [guide](multi-tenant-host.md). | None. |
| `Lari.Samples.RetrievalModuleWorker` | offline | Serves remote RAG work with deterministic embeddings; uses a shared Qdrant vector index in the distributed sample. | None for isolated tests; shared Qdrant for multi-process execution. |
| `Lari.Samples.MemoryModuleWorker` | offline | Serves remote memory ranking with the Runtime fusion ranker. | None. |
| `Lari.Samples.CostGovernance` | offline | Pricing, the usage ledger, the analytics report, attribution, budgets that alert and refuse, and a price what-if, over a scripted ten-day workload and a table of fictional prices. See the [guide](cost-governance.md). | None; real mode needs a provider key and your own price table. |
| `Lari.Samples.DistributedConsoleClient` | needs services | Drives overview, ingest, search and ranking endpoints against both Retrieval targets. | A running sample control plane and workers with shared Qdrant. |
| `Lari.Samples.SocialPublisher` | offline | A publishing pipeline over the Facebook, X, LinkedIn, YouTube and TikTok adapters: planner agent, approval, idempotency keys, retries, reconciliation, scheduling and status polling, against an https loopback fake of the five networks. See the [guide](social-publisher.md). | None; real mode needs a developer account per network and never publishes publicly by default. |
| `Lari.Samples.CodeExecution` | offline | An agent whose code calls a read-only tool from the provider's container, with the container cost counted. The API is a scripted copy. [Code execution](../runtime/code-execution.md). | None (no real mode). |
| `Lari.Samples.LongTask` | offline | A goal planned into tasks, approved, interrupted by a process restart and finished from the stored plan, plus the eight-case benchmark of a plan against a single agent. [Work plans](../runtime/plans.md). | Only the `bench` command: `LARI_SAMPLE_MODE=real`, `ANTHROPIC_API_KEY` and a required spend cap. |
| `Lari.Samples.OutcomeReview` | offline | A writer whose post is reviewed against a rubric, fails once and passes on the second try. [Outcomes](../runtime/outcomes.md). | None (no real mode). |
| `Lari.Samples.SafetyGates` | offline | Guardrails on every stage with a fake decision model and judge, an eval run that catches a worse prompt, and the permission ceiling of a personal access token. [Guide](safety-gates.md). | None (no real mode). |
| `Lari.Samples.ThreadsPublishing` | offline | The Threads adapter against an in-process fake: container, status and publish, retry with the same key, and refusals. [Guide](threads-publishing.md). | None (no real mode). |
| `Lari.Samples.WhatsAppBot` | offline | A support bot on the WhatsApp adapter with a human handoff: signed webhooks, debounce, outbox, 24-hour window, delivery statuses and fallbacks, against a loopback fake of the Graph API. See the [guide](whatsapp-bot.md). | None; real mode needs a Meta app and an OpenRouter key. |
| `Lari.Samples.EventStreaming` | offline | Routes run events to a console sink, the durable history and the real Kafka sink (fake producer); replays and follows a run over the SignalR hub; consumes the Kafka-shaped file. [Guide](event-streaming.md). | None (real mode: a Kafka broker you name). |
| `Lari.Samples.GovernedTools` | offline | Tool risk, approvals (requester versus approver), access profiles (custom and built-in), hooks, placeholder trust, a token budget, a managed API tool and an MCP stdio server on one scripted run. [Guide](governed-tools.md). | None (no real mode). |
| `Lari.Samples.AgentTeam` | offline | The built-in orchestrator, three specialists, the delegation tree, refusals (target, self, cycle), depth and child limits, access filtering, skills and the prompt catalog. [Guide](agent-team.md). | None (real mode: an OpenRouter key and model). |
| `Lari.Samples.AvatarStudio` | offline | Voice design, a consent gate for voice cloning, speech, a restartable talking-avatar job with a poll loop and `--resume`, local storage and generation cost. [Guide](avatar-studio.md). | None (real mode: ElevenLabs, HeyGen or operator-hosted VoiceStudio and MuseTalk). |
| `Lari.Samples.SupportAgent` | offline | A support agent that answers from help articles (`search_knowledge_base`, `search_document`) and remembers a user's preference (`save_memory`, `search_memory`); `--memory-ranking` compares the five memory ranking strategies, tier weights and the auto-inject budget. [Guide](support-agent.md). | None; real mode needs an OpenRouter key. |
| `Lari.Samples.DocumentQa` | offline | Answers questions over a Word file, a PDF, a workbook and an image of a table (OCR only when the tenant enabled it), with two-stage retrieval and citations that a checker verifies, and a relevance floor on the collection. [Guide](document-qa.md). | None; real mode needs a chat and embedding provider key (and optionally the Tesseract runtime). |
| `Lari.Samples.RetrievalLab` | offline | Compares vector, keyword, weighted, `GraphVector` and slow-graph retrieval on one collection with recall, MRR and nDCG against graded relevance, then a heuristic reranker, a relevance floor and the citation data of a result; real mode runs the same harness on your data with Qdrant and Neo4j. [Guide](retrieval-lab.md). | None; real mode needs a provider key and, optionally, Qdrant and Neo4j. |
| `Lari.Samples.LgpdScan` | offline | Screens documents (`.txt`, `.md`, `.docx`, `.pdf`, `.xlsx`, OCR text) for personal data under the LGPD with a deterministic detector and an agent that reports findings through a typed tool; writes a JSON and Markdown report. [Guide](lgpd-scan.md). | None; real mode needs a chat provider key and an acknowledgement that text leaves the machine. |
| `Lari.Samples.CliWorkspace` | offline | A CLI agent against a fake CLI executable (`Lari.Samples.CliWorkspace.FakeCli`): typed workspace tools, durable approvals with pause and resume, rejection and expiry, the metering gateway cap and `RequireContainment`. See the [guide](cli-workspace.md). | None offline; an installed CLI and a provider key for real mode. |
| `Lari.Samples.ResilientRuns` | offline | Two in-process nodes over shared stores: the exclusive run lease, cancellation across nodes, approval pause and resume on another node, abandoned-run recovery and fault injection. See the [guide](resilient-runs.md); the multi-process control-plane routing is in the [distributed guide](distributed.md). | None offline; Redis and MongoDB you provide for real mode. |
| `Lari.Samples.ObservabilityShowcase` | offline | A scripted workload observed as spans, metrics and redacted logs through `ConfigureLariObservability`; opt-in scrape endpoint; real mode sends OTLP to your collector. See the [guide](observability-showcase.md). | None offline; an OTLP collector you run for real mode. |
| `Lari.AI.Benchmarks` | needs services | BenchmarkDotNet measurements for Runtime, storage and persistence paths. | Docker for MongoDB, Redis and Qdrant benchmark cases. |

Not samples:

| Project | Purpose |
| --- | --- |
| `Lari.Samples.Common` | Shared offline doubles and host composition used by the example projects (a scripted chat client, a deterministic embedding generator, fake generation clients, a fake social upstream, an in-memory lock, `AddLariSampleHost`). It is not a sample, is not packed and no library project references it. See its [README](../../Lari/Lari.Samples.Common/README.md) and [how to use it](sample-template.md#how-to-use-the-common-project). |
| `Lari.Samples.Common.Tests` | Unit tests of the common project. |
| `Lari.Samples.DocumentQa.Tests` | Smoke tests of the document Q&A example (extraction and OCR toggle, ingestion, scripted answers and the citation checker, failure cases, chunking comparison, relevance floor, real-mode refusals). |
| `Lari.Samples.RetrievalLab.Tests` | Smoke tests of the retrieval lab (five configurations, `GraphVector` weights and bonus, slow-graph fallback, reranker and relevance floor, citation data, collection isolation, metrics on a hand-computed fixture, real-mode refusals). |
| `Lari.Samples.LgpdScan.Tests` | Smoke tests of the LGPD scan (detector tiers, typed tool validation, masking and the no-leak search, evaluation, limits, real-mode refusals). |
| `Lari.Samples.SupportAgent.Tests` | Smoke tests of the support agent (ingest, tool chain, memory scoping, not found, untrusted passages, retrieval configurations, memory ranking and auto-inject). |
| `Lari.Samples.ControlPlaneHost.Tests` | Test project of the control-plane sample (bootstrap, admin controller, and Retrieval and Memory end-to-end tests). |
| `Lari.Samples.MultiTenantHost.Tests` | Smoke tests of the multi-tenant host example. |
| `Lari.Samples.CostGovernance.Tests` | Smoke tests of the cost governance example. |
| `Lari.Samples.SocialPublisher.Tests` | Smoke tests of the social publishing example. |
| `Lari.Samples.WhatsAppBot.Tests` | Smoke tests of the WhatsApp support bot example. |
| `Lari.Samples.SafetyGates.Tests` | Smoke tests of the safety gates example. |
| `Lari.Samples.ThreadsPublishing.Tests` | Smoke tests of the Threads publishing example. |
| `Lari.Samples.EventStreaming.Consumer` | The consumer half of the event streaming example (a small SignalR hub client and a Kafka-shaped file reader). |
| `Lari.Samples.EventStreaming.Tests` | Smoke tests of the event streaming example. |
| `Lari.Samples.GovernedTools.McpServer` | The tiny MCP stdio server the governed tools example starts as a child process. |
| `Lari.Samples.GovernedTools.Tests` | Smoke tests of the governed tools example. |
| `Lari.Samples.AgentTeam.Tests` | Smoke tests of the agent team example. |
| `Lari.Samples.AvatarStudio.Tests` | Smoke tests of the avatar studio example. |
| `Lari.Samples.CliWorkspace.FakeCli` | The fake coding CLI executable of the CLI workspace example (not a sample on its own). |
| `Lari.Samples.CliWorkspace.Tests` | Smoke tests of the CLI workspace example (approvals, pause and resume, gateway cap, refusals). |
| `Lari.Samples.ResilientRuns.Tests` | Smoke tests of the resilient runs example (lease, cancellation, approval resume, recovery, faults). |
| `Lari.Samples.ObservabilityShowcase.Tests` | Smoke tests of the observability showcase (spans, metrics, redaction, scrape endpoint, compose file). |

Every `Lari.Samples.*.Tests` project is run on its own by the CI step "Run sample smoke tests" (`scripts/run-sample-tests.sh`, see [scripts](../../scripts/README.md#sample-smoke-tests)); a project over 30 seconds fails it.

## Features without an example yet

No sample project exercises this feature; its guide is the starting point:

- [Questions to the user](../runtime/user-questions.md), including over WhatsApp (the WhatsApp bot example does not use them)

## Run commands

All commands run from the repository root. Every example built on `Lari.Samples.Common` also accepts `--json`, which prints its output as one JSON object instead of tables. The two original console samples, the control-plane host, the module workers, the code execution and the outcome review samples do not. The distributed samples are meant to be started together; use the [distributed sample guide](distributed.md), which also gives the one-command smoke script and the Docker Compose topology.

| Sample | Command | Notes |
| --- | --- | --- |
| `Lari.Samples.ConsoleAgent` | `OPENROUTER_API_KEY=<key> dotnet run --project Lari/Lari.Samples.ConsoleAgent -- "How much is 258 plus 852?"` | Reads `OPENROUTER_API_KEY` (required) and `OPENROUTER_MODEL` (default `openai/gpt-4o`). Arguments are joined into the prompt; with none it asks a Portuguese addition question. PowerShell: `$env:OPENROUTER_API_KEY = "<key>"` first. |
| `Lari.Samples.ControlPlaneHost` | `dotnet run --project Lari/Lari.Samples.ControlPlaneHost` | REST on `15080` and h2c gRPC on `15000` (`Lari:HttpPort`, `Lari:GrpcHttp2Port`). Set `ConnectionStrings__Qdrant` for a shared vector index and `ConnectionStrings__Mongo` for MongoDB; both are empty by default and the host then uses in-memory stores. Seeds `tenant-a` and `tenant-b`. |
| `Lari.Samples.MultiTenantHost.Client` | `dotnet run --project Lari/Lari.Samples.MultiTenantHost.Client` | Starts `Lari.Samples.MultiTenantHost` in the same process on a loopback port and drives it; `--base-url <url>` drives a host you started yourself (set `LARI_ENCRYPTION_KEY` for it, 32 characters or more). No real mode. Guide: [multi-tenant-host.md](multi-tenant-host.md). |
| `Lari.Samples.RetrievalModuleWorker` | `dotnet run --project Lari/Lari.Samples.RetrievalModuleWorker` | REST on `15445`, gRPC on `15443`, capability `retrieval`, target `cluster-a`. Set `ConnectionStrings__Qdrant` to the same Qdrant as the control plane; without it the worker uses a process-local vector store and ingested documents are not shared. |
| `Lari.Samples.MemoryModuleWorker` | `dotnet run --project Lari/Lari.Samples.MemoryModuleWorker` | REST on `15446`, gRPC on `15444`, capability `memory`, target `cluster-a`. Its default `ServiceToken` is `sample-memory-cluster-a-token-local-demo-only`, which matches the control plane's memory target, so it starts without any override. |
| `Lari.Samples.CostGovernance` | `dotnet run --project Lari/Lari.Samples.CostGovernance` | Offline by default. Real mode (`LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1`) also needs `OPENROUTER_API_KEY`, `OPENROUTER_MODEL` and `LARI_SAMPLE_PRICING_FILE`; guide: [cost-governance.md](cost-governance.md). |
| `Lari.Samples.DistributedConsoleClient` | `dotnet run --project Lari/Lari.Samples.DistributedConsoleClient -- --base-url http://localhost:15080 --tenant tenant-a` | Options `--base-url` (or `LARI_CONTROL_PLANE_URL`), `--tenant` (or `LARI_TENANT_ID`), `--collection` (or `LARI_COLLECTION`) and `--allow-insecure`. |
| `Lari.Samples.SocialPublisher` | `dotnet run --project Lari/Lari.Samples.SocialPublisher` | Offline by default; `--approve-each` asks before each post. Real mode (`LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1`) reads each network's own token variables, is a dry run without `--publish` and never posts publicly unless `--allow-public-posts` is given; guide: [social-publisher.md](social-publisher.md). |
| `Lari.Samples.WhatsAppBot` | `dotnet run --project Lari/Lari.Samples.WhatsAppBot` | Offline by default. Real mode (`LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1`) also needs `WHATSAPP_VERIFY_TOKEN`, `WHATSAPP_APP_SECRET`, `WHATSAPP_ACCESS_TOKEN`, `WHATSAPP_PHONE_NUMBER_ID`, `OPENROUTER_API_KEY`, `OPENROUTER_MODEL` and `LARI_SAMPLE_WHATSAPP_LISTEN`; guide: [whatsapp-bot.md](whatsapp-bot.md). |
| `Lari.Samples.EventStreaming` | `dotnet run --project Lari/Lari.Samples.EventStreaming` | Offline. Real mode: `LARI_SAMPLE_MODE=real` and `LARI_SAMPLE_KAFKA_BOOTSTRAP` (no default). See the [guide](event-streaming.md). |
| `Lari.Samples.GovernedTools` | `dotnet run --project Lari/Lari.Samples.GovernedTools` | Offline; `-- --approver reject` changes the second person's decision. No real mode. See the [guide](governed-tools.md). |
| `Lari.Samples.AgentTeam` | `dotnet run --project Lari/Lari.Samples.AgentTeam` | Offline. Real mode: `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1`, `LARI_SAMPLE_MODEL` and `OPENROUTER_API_KEY` (entered with the secure prompt). See the [guide](agent-team.md). |
| `Lari.Samples.AvatarStudio` | `dotnet run --project Lari/Lari.Samples.AvatarStudio -- --out <dir>` | Offline; `--resume` finishes a stopped job (`--max-polls 2` stops one). Real mode: `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1` and the provider variables in the [guide](avatar-studio.md). |
| `Lari.Samples.SupportAgent` | `dotnet run --project Lari/Lari.Samples.SupportAgent` | Offline. Options `--policy`, `--interactive`, `--json`. Real mode: `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1`, `OPENROUTER_API_KEY` (see the [guide](support-agent.md#real-mode)). |
| `Lari.Samples.DocumentQa` | `dotnet run --project Lari/Lari.Samples.DocumentQa` | Offline. Options `--strategy markdown\|semantic`, `--documents`, `--no-ocr`. Real mode: `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1`, `OPENROUTER_API_KEY`, optional `LARI_SAMPLE_TESSDATA` (see the [guide](document-qa.md#real-mode)). |
| `Lari.Samples.RetrievalLab` | `dotnet run --project Lari/Lari.Samples.RetrievalLab` | Offline. Options `--documents`, `--queries`, `--entities`. Real mode: `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1`, `OPENROUTER_API_KEY`, optional `LARI_SAMPLE_QDRANT_URL` and `LARI_SAMPLE_NEO4J_URI` with its user and password variables (see the [guide](retrieval-lab.md#real-mode)). |
| `Lari.Samples.LgpdScan` | `dotnet run --project Lari/Lari.Samples.LgpdScan` | Offline. Writes `out/lgpd-report.json` and `out/lgpd-report.md`. Options `--documents`, `--out`, `--max-chunks`, `--max-cost`, `--inline --allow-raw-to-model`, `--no-ocr`. Real mode: `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1`, `LARI_SAMPLE_ACK_PERSONAL_DATA_TO_PROVIDER=1`, `OPENROUTER_API_KEY` and the price variables (see the [guide](lgpd-scan.md#real-mode)). |
| `Lari.Samples.CliWorkspace` | `dotnet run --project Lari/Lari.Samples.CliWorkspace` | Offline. Option `--json`. Real mode: `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CLI_KIND`, `LARI_SAMPLE_CLI_PATH`, `LARI_SAMPLE_CLI_API_KEY`, `LARI_SAMPLE_CLI_MODEL` (no defaults) and `LARI_SAMPLE_CONFIRM_COST=1`. Guide: [CLI workspace](cli-workspace.md). |
| `Lari.Samples.ResilientRuns` | `dotnet run --project Lari/Lari.Samples.ResilientRuns` | Offline. Option `--json`. Real mode: `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_REDIS`, `LARI_SAMPLE_MONGO` (no defaults) and `LARI_SAMPLE_CONFIRM_COST=1`. Guide: [resilient runs](resilient-runs.md). |
| `Lari.Samples.ObservabilityShowcase` | `dotnet run --project Lari/Lari.Samples.ObservabilityShowcase` | Offline. Options `--scrape`, `--json`, `--hold`. Real mode: `LARI_SAMPLE_MODE=real` and `LARI_SAMPLE_OTLP_ENDPOINT` (no default). Guide: [observability showcase](observability-showcase.md). |
| `Lari.Samples.CodeExecution` | `dotnet run --project Lari/Lari.Samples.CodeExecution` | Offline, scripted API. No real mode. |
| `Lari.Samples.LongTask` | `dotnet run --project Lari/Lari.Samples.LongTask` | Offline. Option `--json`. No real mode. |
| `Lari.Samples.OutcomeReview` | `dotnet run --project Lari/Lari.Samples.OutcomeReview` | Offline. No real mode. |
| `Lari.Samples.SafetyGates` | `dotnet run --project Lari/Lari.Samples.SafetyGates` | Offline. Option `--json`. No real mode. Guide: [safety gates](safety-gates.md). |
| `Lari.Samples.ThreadsPublishing` | `dotnet run --project Lari/Lari.Samples.ThreadsPublishing` | Offline. Option `--json`. No real mode. Guide: [Threads publishing](threads-publishing.md). |
| `Lari.AI.Benchmarks` | `dotnet run -c Release --project Lari/Lari.AI.Benchmarks -- --filter "*"` | BenchmarkDotNet switcher; use `--list flat` to see the cases. Docker must be available for the MongoDB, Redis and Qdrant cases. |

Each new example project adds one row to this table with its offline command (`dotnet run --project Lari/Lari.Samples.<Name>`), the extra variables of its real mode and its guide, as the [template](sample-template.md#checklist-for-a-new-sample) requires.

Each project folder also has a `README.md` with its layout, options and expected output: [ConsoleAgent](../../Lari/Lari.Samples.ConsoleAgent/README.md), [SupportAgent](../../Lari/Lari.Samples.SupportAgent/README.md), [DocumentQa](../../Lari/Lari.Samples.DocumentQa/README.md), [RetrievalLab](../../Lari/Lari.Samples.RetrievalLab/README.md), [LgpdScan](../../Lari/Lari.Samples.LgpdScan/README.md), [AgentTeam](../../Lari/Lari.Samples.AgentTeam/README.md), [GovernedTools](../../Lari/Lari.Samples.GovernedTools/README.md) with its [MCP server](../../Lari/Lari.Samples.GovernedTools.McpServer/README.md), and [AvatarStudio](../../Lari/Lari.Samples.AvatarStudio/README.md).

The checked-in service tokens are public placeholders for local use only.
