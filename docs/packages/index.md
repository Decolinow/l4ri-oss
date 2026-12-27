← [Documentation home](../README.md)

# Library project inventory

This page inventories the 68 NuGet library projects under `Lari/`. `scripts/pack-framework.ps1` packs exactly these 68 projects. The target framework is .NET 10 (`global.json` pins SDK 10.0.400). It is a source map and package scope reference. The .NET projects inherit version `0.1.0-beta-03` from `Directory.Build.props`; this is candidate metadata and no package has been published. Every package declares the license expression `AGPL-3.0-or-later` and ships the repository `LICENSE` file (see [Licensing](../licensing.md)). Packages are built from source or from a [local feed](../local-package-feed.md) for now.

## Core and hosting

| Project source | Responsibility | Guide |
| --- | --- | --- |
| [Lari.AI.Core](../../Lari/Lari.AI.Core/Lari.AI.Core.csproj) | Provider-neutral domain contracts, identifiers, run models, policies, tool metadata, generation usage (`GenerationUsage`) and the safe media downloader (`Lari.AI.Core.Generation.Download`). References only `Microsoft.Extensions.AI.Abstractions` as an external package. | [Core](../core/index.md) |
| [Lari.AI.Runtime](../../Lari/Lari.AI.Runtime/Lari.AI.Runtime.csproj) | Agent execution, tool orchestration, retrieval, memory, placeholders, and security services. | [Runtime](../runtime/index.md) |
| [Lari.AI.Extensions.Web](../../Lari/Lari.AI.Extensions.Web/Lari.AI.Extensions.Web.csproj) | Opt-in ASP.NET Core controllers (51), the SignalR run hub, the bearer authentication handler, health probes and rate-limit policies. | [ASP.NET host](../web/host-api.md) |
| [Lari.AI.Hosting](../../Lari/Lari.AI.Hosting/Lari.AI.Hosting.csproj) | Host composition that any Lari.AI web host can reuse, selected by configuration: run infrastructure (`Lari:Runs:*`), budget holds, chat input quota, Redis-first failed-login counter, Redis rate-limit store (`Lari:RateLimiting:Store=redis`), the replicated-mode and local-disk start-up validators, data protection, model-call content scrubbing, default module seeding, the access cache (`Lari:Access:Cache:*`) and the enablement of the configured Qdrant and Neo4j modules. The persistence selection (`CoreApiPersistenceSelection`), the replicated-mode switch (`ReplicatedModeOptions`) and the failed-login counter selection (`LoginAttemptStoreSelection`) are public. References no MongoDB, PostgreSQL, Qdrant or Neo4j client. | [ASP.NET host](../web/host-api.md#host-composition-packages) |
| [Lari.AI.Hosting.Status](../../Lari/Lari.AI.Hosting.Status/Lari.AI.Hosting.Status.csproj) | Status and readiness probes: Redis, Qdrant, Neo4j, object storage, Loki and Prometheus probes of the System status screen, the Redis storage statistics source, the MongoDB, PostgreSQL and Redis readiness and memory health checks, and the selection of the core persistence stores of a host (`AddLariApiCorePersistenceStores`: MongoDB, PostgreSQL or in-memory, with Redis locks and caches). The only host package that pulls the Qdrant, Neo4j, MongoDB, Npgsql and Redis client libraries and the persistence adapters. | [ASP.NET host](../web/host-api.md#host-composition-packages) |

## Providers

| Project source | Responsibility | Guide |
| --- | --- | --- |
| [Lari.AI.Providers.Amazon](../../Lari/Lari.AI.Providers.Amazon/Lari.AI.Providers.Amazon.csproj) | AWS Bedrock chat and embedding adapters. | [Provider reference](../providers/index.md), [configuration reference](../providers/configuration-reference.md) |
| [Lari.AI.Providers.Google](../../Lari/Lari.AI.Providers.Google/Lari.AI.Providers.Google.csproj) | Google Vertex AI chat and embedding adapters, plus Imagen image generation and editing and Veo video (module `google-media`). | [Provider reference](../providers/index.md), [configuration reference](../providers/configuration-reference.md) |
| [Lari.AI.Providers.GoogleGemini](../../Lari/Lari.AI.Providers.GoogleGemini/Lari.AI.Providers.GoogleGemini.csproj) | Google Gemini API chat, embeddings, image (Nano Banana) and Gemini Omni video adapter by API key (module `google-gemini-media`). | [Google Gemini](../providers/gemini.md) |
| [Lari.AI.Providers.OpenAI](../../Lari/Lari.AI.Providers.OpenAI/Lari.AI.Providers.OpenAI.csproj) | OpenAI image generation, OpenAI-compatible text-to-speech and transcription adapters (modules `openai-media`, `openai-speech` and `openai-transcription`); no chat or embedding client. | [Provider reference](../providers/index.md), [configuration reference](../providers/configuration-reference.md) |
| [Lari.AI.Providers.OpenRouter](../../Lari/Lari.AI.Providers.OpenRouter/Lari.AI.Providers.OpenRouter.csproj) | OpenRouter chat and embedding adapters. | [Provider reference](../providers/index.md), [configuration reference](../providers/configuration-reference.md) |
| [Lari.AI.Providers.LocalEcho](../../Lari/Lari.AI.Providers.LocalEcho/Lari.AI.Providers.LocalEcho.csproj) | Offline, deterministic chat and embedding provider (`local-echo`) for trials, demos and tests; keyless, no network call. | [Provider reference](../providers/index.md) |
| [Lari.AI.Providers.Pollinations](../../Lari/Lari.AI.Providers.Pollinations/Lari.AI.Providers.Pollinations.csproj) | Pollinations chat, embedding, image, video, and speech adapters. | [Provider reference](../providers/index.md), [configuration reference](../providers/configuration-reference.md) |
| [Lari.AI.Providers.ElevenLabs](../../Lari/Lari.AI.Providers.ElevenLabs/Lari.AI.Providers.ElevenLabs.csproj) | ElevenLabs speech-synthesis and voice-design adapter (module `elevenlabs-media`). | [ElevenLabs](../providers/elevenlabs.md) |
| [Lari.AI.Providers.ComfyUi](../../Lari/Lari.AI.Providers.ComfyUi/Lari.AI.Providers.ComfyUi.csproj) | ComfyUI local image generation adapter (module `comfyui-media`). | [ComfyUI](../providers/comfyui.md) |
| [Lari.AI.Providers.Fal](../../Lari/Lari.AI.Providers.Fal/Lari.AI.Providers.Fal.csproj) | fal image-to-video queue adapter (module `fal-media`). | [fal](../providers/fal.md) |
| [Lari.AI.Providers.TypeSafe](../../Lari/Lari.AI.Providers.TypeSafe/Lari.AI.Providers.TypeSafe.csproj) | TypeSafe (Jev) decision model for the guardrails. | [Guardrails](../security/guardrails.md#jev-typesafe) |
| [Lari.AI.Providers.LocalGuard](../../Lari/Lari.AI.Providers.LocalGuard/Lari.AI.Providers.LocalGuard.csproj) | Local prompt-injection classifier for the guardrails. | [Guardrails](../security/guardrails.md#local-injection-classifier) |
| [Lari.AI.Providers.HeyGen](../../Lari/Lari.AI.Providers.HeyGen/Lari.AI.Providers.HeyGen.csproj) | HeyGen talking-avatar video adapter (module `heygen-media`). | [HeyGen](../providers/heygen.md) |
| [Lari.AI.Providers.MuseTalk](../../Lari/Lari.AI.Providers.MuseTalk/Lari.AI.Providers.MuseTalk.csproj) | Local MuseTalk 1.5 talking-avatar adapter for an operator-hosted FastAPI service (module `musetalk-media`); the model runtime and GPU service are not included in this package. | [MuseTalk](../providers/musetalk.md) |
| [Lari.AI.Providers.VoiceStudio](../../Lari/Lari.AI.Providers.VoiceStudio/Lari.AI.Providers.VoiceStudio.csproj) | Local VoiceStudio speech synthesis and voice cloning adapter (module `voicestudio-media`); connects to the operator-hosted VoiceStudio service and does not install model weights. | [VoiceStudio](../providers/voicestudio.md) |
| [Lari.AI.Providers.LocalSpeech](../../Lari/Lari.AI.Providers.LocalSpeech/Lari.AI.Providers.LocalSpeech.csproj) | Speech-to-text, streaming transcription and text-to-speech against the Lari.AI voice-realtime service on the internal network. | [Provider reference](../providers/index.md) |
| [Lari.AI.Providers.Runway](../../Lari/Lari.AI.Providers.Runway/Lari.AI.Providers.Runway.csproj) | Runway video-generation adapter. | [Provider reference](../providers/index.md), [configuration reference](../providers/configuration-reference.md) |
| [Lari.AI.Providers.Anthropic](../../Lari/Lari.AI.Providers.Anthropic/Lari.AI.Providers.Anthropic.csproj) | Anthropic Messages API chat adapter (streaming, tools). | [Provider reference](../providers/index.md), [configuration reference](../providers/configuration-reference.md) |
| [Lari.AI.Providers.ZAI](../../Lari/Lari.AI.Providers.ZAI/Lari.AI.Providers.ZAI.csproj) | Z.AI chat and embedding adapters. | [Provider reference](../providers/index.md), [configuration reference](../providers/configuration-reference.md) |
| [Lari.AI.Integrations.HomeAssistant](../../Lari/Lari.AI.Integrations.HomeAssistant/Lari.AI.Integrations.HomeAssistant.csproj) | Home Assistant adapter for the Lari.AI home automation ports: REST and WebSocket, in-memory state and health; off unless configured. | [Modules](../modules/index.md) |

## Persistence, vectors, and graph

| Project source | Responsibility | Guide |
| --- | --- | --- |
| [Lari.AI.Persistence.MongoDB](../../Lari/Lari.AI.Persistence.MongoDB/Lari.AI.Persistence.MongoDB.csproj) | MongoDB persistence for runs, sessions, policies, memory, and related stores, including the opt-in tenant storage preference store (Core only; no reference to `Lari.AI.Storage`). | [Persistence and vector storage](../persistence/index.md) |
| [Lari.AI.Persistence.MongoDB.Integrations](../../Lari/Lari.AI.Persistence.MongoDB.Integrations/Lari.AI.Persistence.MongoDB.Integrations.csproj) | Optional managed-integration, memory-governance and memory policy-template and ranking-policy persistence adapters. | [Persistence and vector storage](../persistence/index.md) |
| [Lari.AI.Persistence.MongoDB.Rag](../../Lari/Lari.AI.Persistence.MongoDB.Rag/Lari.AI.Persistence.MongoDB.Rag.csproj) | Optional MongoDB RAG collection, document-catalog and RAG policy adapters. | [Persistence and vector storage](../persistence/index.md) |
| [Lari.AI.Persistence.PostgreSql](../../Lari/Lari.AI.Persistence.PostgreSql/Lari.AI.Persistence.PostgreSql.csproj) | PostgreSQL adapter for the full Core store contract set, plus opt-in memory policy-template, ranking-policy, RAG policy and storage preference stores plus the RAG catalog and cleanup tasks, the managed integration catalog, memory governance and the failed-login counters. | [Persistence and vector storage](../persistence/index.md) |
| [Lari.AI.Distribution.Redis](../../Lari/Lari.AI.Distribution.Redis/Lari.AI.Distribution.Redis.csproj) | Redis coordination, not persistence: distributed locks with fencing, run cancellation flags, the run event bus, run step idempotency, claim replay, skill activation and the failed-login counter. Renamed from `Lari.AI.Persistence.Redis`; the Redis persistence stores it carried are deleted. | [Persistence and vector storage](../persistence/index.md) |
| [Lari.AI.VectorStorage.InMemory](../../Lari/Lari.AI.VectorStorage.InMemory/Lari.AI.VectorStorage.InMemory.csproj) | In-memory vector storage for local development and deterministic use. | [Vector and graph storage](../persistence/vector-and-graph-storage.md) |
| [Lari.AI.VectorStorage.Qdrant](../../Lari/Lari.AI.VectorStorage.Qdrant/Lari.AI.VectorStorage.Qdrant.csproj) | Qdrant vector storage for retrieval and durable memory collections. | [Vector and graph storage](../persistence/vector-and-graph-storage.md) |
| [Lari.AI.Graph.Neo4j](../../Lari/Lari.AI.Graph.Neo4j/Lari.AI.Graph.Neo4j.csproj) | Optional graph-backed memory and session graph. | [Vector and graph storage](../persistence/vector-and-graph-storage.md) |

## Documents, streaming, and distribution

| Project source | Responsibility | Guide |
| --- | --- | --- |
| [Lari.AI.Documents](../../Lari/Lari.AI.Documents/Lari.AI.Documents.csproj) | PDF, Office, and text parsers; raw CSV/JSON/HTML extraction for uploads; Markdown-aware and semantic chunking. | [Documents and OCR](../documents/index.md) |
| [Lari.AI.Imaging.Magick](../../Lari/Lari.AI.Imaging.Magick/Lari.AI.Imaging.Magick.csproj) | Optional Magick.NET image sanitizer that turns on chat image attachments (re-encodes a PNG, JPEG or WebP without metadata). | [Chat image attachments](../runtime/chat-image-attachments.md) |
| [Lari.AI.Ocr.Tesseract](../../Lari/Lari.AI.Ocr.Tesseract/Lari.AI.Ocr.Tesseract.csproj) | Optional Tesseract OCR for images discovered during document parsing. | [Documents and OCR](../documents/index.md) |
| [Lari.AI.Data.Streaming](../../Lari/Lari.AI.Data.Streaming/Lari.AI.Data.Streaming.csproj) | Event-pipeline and transport-neutral streaming contracts. | [Event streaming](../streaming/index.md) |
| [Lari.AI.Data.Streaming.Kafka](../../Lari/Lari.AI.Data.Streaming.Kafka/Lari.AI.Data.Streaming.Kafka.csproj) | Kafka implementation for Lari.AI streaming and event distribution. | [Event streaming](../streaming/index.md) |
| [Lari.AI.Distribution](../../Lari/Lari.AI.Distribution/Lari.AI.Distribution.csproj) | Control-plane and module-worker contracts and in-memory catalogs. | [Distribution](../distribution/index.md) |
| [Lari.AI.Distribution.Grpc](../../Lari/Lari.AI.Distribution.Grpc/Lari.AI.Distribution.Grpc.csproj) | gRPC transport, security, retries, and diagnostics. | [Distribution](../distribution/index.md) |
| [Lari.AI.Distribution.Memory](../../Lari/Lari.AI.Distribution.Memory/Lari.AI.Distribution.Memory.csproj) | Remote memory-ranking handlers. | [Distribution](../distribution/index.md) |
| [Lari.AI.Distribution.Retrieval](../../Lari/Lari.AI.Distribution.Retrieval/Lari.AI.Distribution.Retrieval.csproj) | Remote retrieval and RAG handlers. | [Distribution](../distribution/index.md) |

## Analytics export

| Project source | Responsibility | Guide |
| --- | --- | --- |
| [Lari.AI.Analytics.Parquet](../../Lari/Lari.AI.Analytics.Parquet/Lari.AI.Analytics.Parquet.csproj) | Parquet export of the usage ledger, the generation rows and the daily rollups to the storage provider of the `usage-export` usage: schema v1, per-day state and manifest, HMAC user keys, scheduled job (references Core and Storage only; the writer is Parquet.Net). | [Parquet export](../operations/usage-export.md) |

## Channels

| Project source | Responsibility | Guide |
| --- | --- | --- |
| [Lari.AI.Channels](../../Lari/Lari.AI.Channels/Lari.AI.Channels.csproj) | Provider-neutral channel, message, conversation, and handoff contracts. | [Channels](../channels/index.md) |
| [Lari.AI.Channels.Alexa](../../Lari/Lari.AI.Channels.Alexa/Lari.AI.Channels.Alexa.csproj) | Alexa custom skill channel with full request verification, off by default. | [Alexa](../channels/alexa.md) |
| [Lari.AI.Channels.Email](../../Lari/Lari.AI.Channels.Email/Lari.AI.Channels.Email.csproj) | SendGrid outbound email adapter. | [Email](../channels/email.md) |
| [Lari.AI.Channels.Grpc](../../Lari/Lari.AI.Channels.Grpc/Lari.AI.Channels.Grpc.csproj) | gRPC channel adapter with unary and streaming execution. | [gRPC](../channels/grpc.md) |
| [Lari.AI.Channels.Telegram](../../Lari/Lari.AI.Channels.Telegram/Lari.AI.Channels.Telegram.csproj) | Telegram Bot API adapter, off by default. | [Telegram](../channels/telegram.md) |
| [Lari.AI.Channels.WhatsApp.Simulator](../../Lari/Lari.AI.Channels.WhatsApp.Simulator/Lari.AI.Channels.WhatsApp.Simulator.csproj) | WhatsApp without a Meta account: signed webhooks and a simulated Graph API. | [Channels](../channels/index.md) |
| [Lari.AI.Channels.WhatsApp](../../Lari/Lari.AI.Channels.WhatsApp/Lari.AI.Channels.WhatsApp.csproj) | WhatsApp Cloud API, webhook, inbox/worker/outbox, and Graph API client. | [WhatsApp](../channels/whatsapp.md) |

## Social

| Project source | Responsibility | Guide |
| --- | --- | --- |
| [Lari.AI.Social](../../Lari/Lari.AI.Social/Lari.AI.Social.csproj) | Provider-neutral publishing contracts: publishable content, publishing adapters and status, social account references, platform metadata, composite publisher. | [Social](../social/index.md) |
| [Lari.AI.Social.LinkedIn](../../Lari/Lari.AI.Social.LinkedIn/Lari.AI.Social.LinkedIn.csproj) | LinkedIn publishing and status adapter. | [LinkedIn](../social/linkedin.md) |
| [Lari.AI.Social.Meta](../../Lari/Lari.AI.Social.Meta/Lari.AI.Social.Meta.csproj) | Facebook Page and Instagram publishing adapters. | [Meta](../social/meta.md) |
| [Lari.AI.Social.TikTok](../../Lari/Lari.AI.Social.TikTok/Lari.AI.Social.TikTok.csproj) | TikTok video-publishing adapter (inbox mode by default, stable error codes with `Retryable`). | [TikTok](../social/tiktok.md) |
| [Lari.AI.Social.Threads](../../Lari/Lari.AI.Social.Threads/Lari.AI.Social.Threads.csproj) | Threads publishing and status adapter. | [Threads](../social/threads.md) |
| [Lari.AI.Social.X](../../Lari/Lari.AI.Social.X/Lari.AI.Social.X.csproj) | X publishing and status adapter. | [X](../social/x.md) |
| [Lari.AI.Social.YouTube](../../Lari/Lari.AI.Social.YouTube/Lari.AI.Social.YouTube.csproj) | YouTube video-upload adapter. | [YouTube](../social/youtube.md) |

## Storage and observability

| Project source | Responsibility | Guide |
| --- | --- | --- |
| [Lari.AI.Storage](../../Lari/Lari.AI.Storage/Lari.AI.Storage.csproj) | Provider-neutral object-storage file contracts and provider resolution (the preference port is in Core; references Core only). | [Object storage](../storage/index.md) |
| [Lari.AI.Storage.Aws.S3](../../Lari/Lari.AI.Storage.Aws.S3/Lari.AI.Storage.Aws.S3.csproj) | AWS S3-compatible object-storage provider. | [Object storage](../storage/index.md) |
| [Lari.AI.Storage.Azure.Blob](../../Lari/Lari.AI.Storage.Azure.Blob/Lari.AI.Storage.Azure.Blob.csproj) | Azure Blob Storage provider. | [Object storage](../storage/index.md) |
| [Lari.AI.Storage.Google.Gcs](../../Lari/Lari.AI.Storage.Google.Gcs/Lari.AI.Storage.Google.Gcs.csproj) | Google Cloud Storage provider. | [Object storage](../storage/index.md) |
| [Lari.AI.Storage.Local](../../Lari/Lari.AI.Storage.Local/Lari.AI.Storage.Local.csproj) | Local-disk object-storage provider. | [Object storage](../storage/index.md) |
| [Lari.AI.Observability.Logging](../../Lari/Lari.AI.Observability.Logging/Lari.AI.Observability.Logging.csproj) | Serilog logging integration and defaults. | [Observability](../observability/index.md) |
| [Lari.AI.Observability.Logging.Sinks.ElasticSearch](../../Lari/Lari.AI.Observability.Logging.Sinks.ElasticSearch/Lari.AI.Observability.Logging.Sinks.ElasticSearch.csproj) | Opt-in Serilog sink for Elasticsearch (not part of the default stack; needs `Logging:ElasticSearch:Enabled=true`). | [Observability](../observability/index.md) |
| [Lari.AI.Observability.Logging.Sinks.Loki](../../Lari/Lari.AI.Observability.Logging.Sinks.Loki/Lari.AI.Observability.Logging.Sinks.Loki.csproj) | Bounded, non-blocking Loki push sink (fallback log path). | [Observability](../observability/index.md) |
| [Lari.AI.Observability.Logging.Sinks.Otlp](../../Lari/Lari.AI.Observability.Logging.Sinks.Otlp/Lari.AI.Observability.Logging.Sinks.Otlp.csproj) | OTLP log sink (primary log path through Alloy). | [Observability](../observability/index.md) |
| [Lari.AI.Observability.Hosting](../../Lari/Lari.AI.Observability.Hosting/Lari.AI.Observability.Hosting.csproj) | One-call default observability registration for web hosts (`ConfigureLariObservability`): redacted console logs, OTLP or Loki log path, traces and metrics, and the opt-in anonymous Prometheus scrape endpoint (`ApiScrapeEndpointOptions`, `AddLariApiPrometheusScrapeEndpoint`, `MapLariApiScrapeEndpoint`). | [Observability](../observability/index.md) |
| [Lari.AI.Observability.OpenTelemetry](../../Lari/Lari.AI.Observability.OpenTelemetry/Lari.AI.Observability.OpenTelemetry.csproj) | OpenTelemetry tracing and metrics helpers. | [Observability](../observability/index.md) |

## Registration reference

Each package is composed explicitly from the host. This table lists the public registration entry points and the module id (`ModuleDescriptor`) a package contributes. Module ids are what tenant administration, `Modules:{id}:*` configuration and module enablement refer to; see [Modules](../modules/index.md).

| Package | Entry points | Module id(s) |
| --- | --- | --- |
| Core | none (contracts only) | none |
| Runtime | `AddLariAgentExecutionRuntime`, `AddLariAgentOrchestration`, `AddLariCoreToolingServices`, `AddLariCoreMemoryRetrievalServices`, `AddLariRetrievalRuntimeServices`, `AddLariTenantAwareProviderServices`, `AddLariInMemoryCorePersistenceStores`, `AddLariCliAgentExecution(configuration)` (see [CLI agents](../runtime/cli-agents.md)), [`AddSkills`](../skills/index.md), [`AddPrompts`](../prompts/index.md) and further `AddLariCore*` / `AddLariInMemory*` helpers | `prompts`, `skills`, `usage-analytics`, `in-memory-eventbus` |
| Extensions.Web | `AddLariWeb`, `AddLariWebApi`, `AddLariApiControllers`, `AddLariRunHub`, `AddLariHealthChecks`, `AddLariExternalProviders`, `UseLariWebApi`, `MapLariRunHub`, `MapLariHealthChecks`, `MapLariStatus` (see [Host API](../web/host-api.md)) | none |
| Hosting | `AddLariApiBudgetHolds`, `AddLariApiRunInfrastructure`, `AddLariApiRateLimitStore`, `AddLariApiLargeInputQuota`, `UseRedisFirstLoginAttemptStore` (`LoginAttemptStoreSelection`), `AddLariApiAccessCache`, `EnableLariApiConfiguredRagBackendsAsync`, `ReplicatedModeOptions`, `ApiDataProtection.AddLariApiDataProtection`, `ApiModelCallContentScrubber.AddLariApiModelCallContentScrubber`, `ReplicatedModeValidator.Validate`, `LocalDiskLayoutValidator.Validate`, `DefaultModuleSeeding` (`ApplyExplicitDisablesAsync`, `SeedDefaultModulesAsync`), `CoreApiPersistenceSelection.ResolveProvider`, `CoreApiPersistence` | none |
| Hosting.Status | `AddLariStatusHealthChecks`, `AddLariMongoReadinessHealthCheck`, `AddLariPostgresReadinessHealthCheck`, `AddLariRedisMemoryHealthCheck`, `AddLariApiCorePersistenceStores` | none |
| Providers.LocalEcho | `AddLocalEchoChat` (check `LocalEchoServiceExtensions.IsSelected` first) | `local-echo` |
| Data.Streaming / .Kafka | `AddLariEventStreaming`, `AddLariPersistentRunEventHistoryStreaming` / `AddLariKafkaEventSink` | `kafka` |
| Documents / Ocr.Tesseract | `AddLariDocumentServices` / `AddLariTesseractOcr` | `documents` / `tesseract` |
| Providers | `AddOpenRouter`, `AddZAI`, `AddAnthropic`, `AddVertexAIChatClient`, `AddGoogleMediaGeneration`, `AddGoogleGeminiChat`, `AddGoogleGeminiMedia`, `AddBedrockChatClient`, `AddOpenAIMediaGeneration`, `AddOpenAISpeech`, `AddOpenAITranscription`, `AddPollinations`, `AddRunwayMediaGeneration`, `AddElevenLabs`, `AddFal`, `AddHeyGen`, `AddMuseTalk`, `AddVoiceStudio`, `AddComfyUi`, `AddTypeSafeGuardrails`, `AddLariLocalInjectionClassifier` | `openrouter`, `zai`, `anthropic`, `google`, `google-media`, `google-gemini`, `google-gemini-media`, `amazon`, `openai-media`, `openai-speech`, `openai-transcription`, `pollinations`, `runway-media`, `elevenlabs-media`, `fal-media`, `heygen-media`, `musetalk-media`, `voicestudio-media`, `comfyui-media` |
| Persistence | `AddLariMongoPersistence`, `AddLariMongoRagCatalogStore`, `AddLariMongoRagPolicyStore`, `AddLariMongoIntegrationCatalogStore`, `AddLariMongoMemoryGovernanceStores`, `AddLariMongoMemoryPolicyStores`, `AddLariMongoStoragePreferenceStore`, `RunLariApiMongoMigrationsAsync`, `AddLariPostgresPersistence`, `AddLariPostgresMemoryPolicyStores`, `AddLariPostgresRagPolicyStore`, `AddLariPostgresStoragePreferenceStore`, `AddLariRedis*` coordination (event bus, lock, cancellation, step idempotency, claim replay) | `mongodb`, `mongodb-rag`, `postgresql`, `redis-eventbus`, `redis-lock` |
| Vector and graph | `AddLariInMemoryVectorStore`, `AddLariQdrantVectorStore`, `AddLariApiQdrantVectorStorage(configuration)`, `AddLariNeo4jMemory`, `AddLariApiNeo4jGraphStorage(configuration)` | `in-memory-vector`, `qdrant`, `neo4j` |
| Storage | `AddLariStorage`, `AddLariStorageLocal`, `AddLariStorageAwsS3`, `AddLariStorageAzureBlob`, `AddLariStorageGcpGcs` | `storage-local`, `aws-s3`, `azure-blob`, `gcp-gcs` |
| User media | `AddLariUserMedia(configuration)` (after `AddLariStorage` or a storage provider; the durable index is `AddLariMongoUserMediaRecordStore`; `AddLariWeb` supplies the token protector) | none |
| Analytics export | `AddLariUsageExport` (after the persistence and storage registrations; the MongoDB and PostgreSQL stores supply `IUsageExportStateStore`) | `usage-export-parquet` |
| Channels | `AddEmail`, `AddGrpcChannel` + `MapGrpcChannel`, `AddWhatsApp` + `MapWhatsAppWebhooks`, `AddTelegram` + `MapTelegramWebhook` | `email`, `grpc`, `whatsapp`, `telegram` |
| Social | `AddLinkedIn`, `AddMeta`, `AddInstagram`, `AddThreads`, `AddTikTok`, `AddX`, `AddYouTube` | `linkedin`, `meta`, `instagram`, `threads`, `tiktok`, `x`, `youtube` |
| Distribution | `AddDistributionControlPlane`, `AddDistributionModuleWorker`, `AddDistributionCore`, `AddDistributionGrpcTransport` (in `Distribution.Grpc`), `MapDistributionControlPlane`, `MapDistributionModuleWorker` | `distribution-control-plane`, `distribution-grpc` |
| Observability | `ConfigureLariObservability` (Hosting), `ConfigureLariLogging` and `AddLariCorrelationId` (Logging), `AddOtlpLogSink`, `AddLokiSink`, `AddElasticSearchSink`, `AddLariOpenTelemetry` | none |

The entry-point names come from the source; parameters and behavior are in each capability guide.

## Projects that are not library packages

The source tree also contains `Lari.AI.Api` (the community HTTP host), the `Lari.Samples.*` applications, workers and offline example projects of the [example index](../examples/index.md), `Lari.Samples.Common` (the shared offline doubles and host composition of the example projects, not a sample and not packed), `Lari.AI.Persistence.Integration.ProcessHost`, `Lari.AI.Testing.Http`, `Lari.AI.Testing.FakeOAuth`, `Lari.AI.Testing.AlexaSimulator` and `Lari.AI.Testing.FakeHomeAssistant` (shared fakes for tests, not packed), test projects including `Lari.AI.ContractTests`, `Lari.AI.Architecture.Tests` and `Lari.AI.Observability.Contract.Tests`, and `Lari.AI.Benchmarks`. They are build, sample, or validation projects and are excluded from the 68-package inventory above. Product modules and product-specific screens are outside the community package set.

## Release boundary

Local artifacts built for consumer validation (see [local package feed](../local-package-feed.md)) are not releases. Registry selection, publication, signing and support policy are not defined yet; releases are prepared by the maintainers.
