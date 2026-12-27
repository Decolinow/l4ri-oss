← [Documentation home](../README.md)

# Modules and optional packages

Lari.AI separates reusable contracts from optional integrations. `Lari.AI.Core`
defines shared domain types and ports; focused packages implement provider,
storage, persistence, channel, streaming, and hosting capabilities. A host
chooses which packages to reference and calls their dependency-injection
extensions.

## Package families

| Capability | Packages and guide |
| --- | --- |
| Model providers | Anthropic, OpenRouter, Z.AI, Google (Vertex, Imagen, Veo), Google Gemini (chat, embeddings, image, video and speech by API key), Amazon Bedrock, OpenAI (media and speech), Pollinations, Runway, ElevenLabs, fal, HeyGen, MuseTalk, VoiceStudio and ComfyUI, plus the guardrail models TypeSafe and LocalGuard (no module id); see [Providers](../providers/index.md). |
| Persistence, vector and graph search | MongoDB, PostgreSQL, Qdrant, Neo4j and in-memory vector storage, plus Redis for locks and coordination; see [Persistence](../persistence/index.md). |
| Documents and OCR | Parsing, chunking, and optional Tesseract OCR; see [Documents](../documents/index.md). |
| Object storage | Local disk, S3-compatible, Google Cloud Storage, and Azure Blob; see [Storage](../storage/index.md). |
| Channels | Email, WhatsApp and gRPC adapters; see [Channels](../channels/index.md) and the per-adapter guides listed there. |
| Social | Meta (Facebook Page and Instagram), Threads, TikTok, LinkedIn, X and YouTube publishing adapters; see [Social](../social/index.md) and [Channels versus Social](../social/channels-versus-social.md). |
| Export | The Parquet export of the usage data; see [Parquet export](../operations/usage-export.md). |
| Distributed execution | Control-plane contracts, gRPC transport, and retrieval/memory workers; see [Distribution](../distribution/index.md). |
| Event streaming | Run-event routing and the optional Kafka sink; see [Event streaming](../streaming/index.md). |
| Logging and telemetry | Serilog with redaction, a Grafana LGTM reference signal path (Loki logs, Tempo traces, Prometheus metrics), optional Elasticsearch, and the one-call hosting registration; see [Observability](../observability/index.md). |
| Web host integration | Opt-in ASP.NET Core endpoints and SignalR composition; see [Host API](../web/host-api.md). |

## Module id inventory

Module ids are the keys under `Modules:{id}:*` in host configuration and the
ids used by module enablement and tenant configuration. The package that
registers each id is listed in the [registration reference](../packages/index.md#registration-reference).

| Category | Module ids |
| --- | --- |
| Model providers | `openrouter`, `zai`, `anthropic`, `google` (Vertex chat and embeddings), `amazon`, `pollinations`, `google-media`, `google-gemini`, `google-gemini-media`, `openai-media`, `openai-speech`, `openai-transcription`, `runway-media`, `elevenlabs-media`, `fal-media`, `heygen-media`, `musetalk-media`, [`voicestudio-media`](../providers/voicestudio.md), `comfyui-media`, `local-echo` |
| Persistence | `mongodb` (core), `mongodb-rag`, `postgresql` |
| Cache, locking and events | `redis`, `redis-eventbus`, `redis-lock`, `in-memory-eventbus` |
| Vector and graph storage | `qdrant`, `in-memory-vector`, `neo4j` (named instances add further ids) |
| Object storage | `storage-local`, `aws-s3`, `azure-blob`, `gcp-gcs` |
| Channels | `email`, `grpc`, `whatsapp` |
| Social | `instagram`, `linkedin`, `meta`, `threads`, `tiktok`, `x`, `youtube` |
| Export | `usage-export-parquet` (informational parameters `Prefix`, `Schedule` and `Compression`; the settings are the host's `Billing:Export:*`) |
| Streaming | `kafka` (informational: `KafkaStreamingOptions` are configured in code) |
| Documents | `documents`, `tesseract` (document extraction runs OCR only for tenants that enabled it; see [Documents](../documents/index.md#register-the-services)) |
| Distribution | `distribution-control-plane`, `distribution-grpc` (including `ClaimReplayStore` and `ClaimClockSkewSeconds`, see [Distribution](../distribution/index.md#transport-and-security)) and one id per configured target |
| Runtime | [`prompts`](../prompts/index.md), [`skills`](../skills/index.md), `usage-analytics` |

Observability packages (logging, sinks, OpenTelemetry) do not register module
descriptors; they are configured through `Lari:Observability:*` and
`Logging:*`, see [Observability](../observability/index.md).

## Descriptor and registration contract

Optional packages can register a `ModuleDescriptor` with the host so module
catalogs can report their name, category, configuration, and dependencies.
The descriptor is metadata; it does not load a package or replace dependency
injection. Package registration remains explicit through the package's
`Add*` extension method.

When a host exposes tenant-level module enablement, it must enforce the same
decision at the capability boundary that performs the work. Hiding a screen or
admin endpoint alone is not an authorization boundary. Hosts should keep
credentials in their secret store and avoid putting provider credentials in
tenant-editable configuration.

### Parameter resolution and host pins

Tenant-aware provider, media-generation, vector-store and graph-store clients
resolve each declared parameter in this order: host configuration, the
tenant's stored module value, then the descriptor default. A value missing
from all three sources is omitted. A nonempty host value pins that parameter
and cannot be overridden by the tenant.

A provider endpoint (`BaseUrl`) has a second, host-owned rule that a pin does not
replace: the operator lists the allowed hosts under `Lari:Providers:{Name}:AllowedBaseHosts`,
and a tenant `AllowedBaseHosts` parameter can only narrow that list. See the
[operator endpoint policy](../providers/configuration-reference.md#operator-endpoint-policy).

The canonical host key is `Modules:{module id}:{Parameter}`. ASP.NET Core maps
the environment form `Modules__{module id}__{Parameter}` to that key; for
example, `Modules__openrouter__ApiKey`. The resolver also accepts legacy flat
keys such as `openrouter:ApiKey` and the environment-style alias
`OPENROUTER_API_KEY` (module hyphens become underscores and parameter names
become upper snake case). For example, the alias for `openai-media:ApiKey` is
`OPENAI_MEDIA_API_KEY`. These forms all occupy the host tier and pin the value.

Storage adapters read their parameters from host configuration once at
registration, using the provider-neutral canonical key
`Modules:storage:{provider}:{Parameter}` (`local`, `aws-s3`, `gcp-gcs`,
`azure-blob`) and the environment name `STORAGE_{PROVIDER}_{PARAMETER}`; tenant
values do not reconfigure them. The storage family in the resolver covers
`storage-*` and the three provider ids `aws-s3`, `gcp-gcs` and `azure-blob`, so
the admin API shows the value the adapter uses. See
[Storage providers](../storage/providers.md#storage-adapters-and-configuration-scope).

The `mongodb` and `redis*` connection-string parameters and every parameter of the four storage
modules (`storage-local`, `aws-s3`, `gcp-gcs`, `azure-blob`) are read-only and show the startup
value (`PUT` answers 409).

#### Host-only settings and modules without parameters

A setting a module reads from host configuration only (once at start, not per tenant) is declared with
`ModuleParameterDefinition.HostOnly(...)`: it is read-only, the Configure dialog shows the effective host value (or
the default), and `PUT` answers 409. The host key is `Modules:{module}:{Parameter}` (or the upper-snake environment name).
Declared that way today:

| Module | Host-only parameters |
| --- | --- |
| `youtube` | `RequestTimeoutSeconds`, `UploadTimeoutSeconds` |
| `x`, `linkedin` | `RequestTimeoutSeconds` |
| `tiktok` | `ChunkSizeBytes`, `IdempotencyKeyHonoured`, `RequestTimeoutSeconds`, `UploadTimeoutSeconds` |
| `meta` | `ReelUploadBaseUrl`, `RequestTimeoutSeconds`, `ReelUploadTimeoutSeconds`, `PhotoUploadTimeoutSeconds`, `MaxPhotoUploadBytes`, `ReelSessionLifetimeHours` |
| `instagram` | `RequestTimeoutSeconds`, `ContainerPollAttempts`, `ContainerPollIntervalSeconds` |
| `email` | `MaxMessageCharacters`, `RequestTimeoutSeconds` |
| `musetalk-media` | `BaseUrl`, `ApiKey` (secret), `MaxInputBytes`, `MaxResultBytes` |
| `tesseract` | `DataPath`, `Language` (also `TESSERACT_DATA_PATH`, `TESSERACT_LANGUAGE`) |
| `postgresql` | `ConnectionString` (secret, `ConnectionStrings:Postgres`), like `mongodb` |

These modules have no settings at all, so an empty Configure dialog is correct: `documents`, `in-memory-eventbus`,
`prompts`, `skills`, `mongodb-rag` and `usage-analytics` (its retention and export settings are host options of the
usage services, not module parameters). `in-memory-vector` keeps one placeholder parameter.

### Default enablement of a fresh install

A module is off for a tenant until it is enabled, with two exceptions the host decides: a module whose required parameters the host supplies is enabled for the bootstrap tenant at start (see the [API README](../../Lari/Lari.AI.Api/README.md)), and a host that sets `Lari:Modules:SeedDefaults=true` (the Compose file and the Helm chart do) enables a default set for that tenant: the providers that only need a key, the keyless core modules, Qdrant and Neo4j. `Modules:{id}:Enabled=true|false` overrides one module (a `false` also holds when the defaults are not seeded), `Lari:Modules:DefaultEnabled` replaces the set as written (the built-in set gets `in-memory-vector` when no Qdrant is configured; a list you give does not), and an existing record is never changed. The list and the reasons the other modules stay off are in [Default modules](../../Lari/Lari.AI.Api/README.md#default-modules).

### Parameter types and the Configure dialog

A `ModuleParameterDefinition` can declare, in addition to its name, description, default and `IsSecret`/`IsRequired` flags, the metadata the administration console uses to pick a control and to validate a value. All of it is optional; a descriptor that declares none behaves as before.

| Property | Meaning |
| --- | --- |
| `Type` | `String`, `Secret`, `Bool`, `Int`, `Decimal`, `Enum`, `Url` or `List`. Not declared: a secret is `Secret`, a default of `true` or `false` is `Bool`, a name ending in `Url` with a URL or no default is `Url`, a whole-number default on a name ending in `Seconds`, `Ms`, `Minutes`, `Tokens`, `Retries`, `Attempts`, `Port`, `Count`, `Timeout`, `Limit`, `Dimension` or `Bytes` is `Int`, anything else is `String`. |
| `AllowedValues` | The fixed choices of an `Enum`, each with an optional label. |
| `Min`, `Max`, `Unit` | The inclusive range of an `Int` or `Decimal`, and the unit shown next to the field (`seconds`, `ms`, `tokens`). |
| `OptionsSource` | `model-catalog` means the choices are the provider's own model list (`GET /api/admin/modules/{name}/model-options`). |
| `AllowCustomValue` | A value outside the choices is legitimate (a gateway, a model newer than the cached list, an API version newer than the listed ones). |
| `AgentOverridable`, `AgentOverrideCeiling` | `AgentOverridable` lets an agent override the parameter for its own runs (default `false`; never for a secret, a read-only parameter, a `Url` or an untyped parameter). `AgentOverrideCeiling` on a numeric parameter lets the agent lower the effective value but not raise it. See [Provider settings per agent](../providers/index.md#provider-settings-per-agent). |
| `ValidationPattern`, `FormatHint` | Regular expression a value outside `AllowedValues` must match (for example `^v\d+\.\d+$` for a Graph API version), and a short description of the format. The server answers `400` for a value that does not match, and the dialog shows the message. Applies to an `Enum` with `AllowCustomValue` and to a `String`. |

| Type | Control | Saved as |
| --- | --- | --- |
| `Bool` | Switch | `true` or `false` |
| `Int`, `Decimal` | Numeric input with the range and unit | The number as text |
| `Enum` | Select of the allowed values | The chosen value |
| `Url` | Text input checked as an absolute `http`, `https`, `ws` or `wss` URL | The URL |
| `List` | Tag input | Comma-separated entries |
| `Secret` | Masked input, write-only | Encrypted, never shown again |
| `String` | Text input | The text |
| `Enum` with `OptionsSource = model-catalog` | Combo of the provider's models (live catalog, else the provider's price list), with a "Custom model id…" entry when `AllowCustomValue` is set | The model id |
| `Enum` with `AllowCustomValue` | Combo of the allowed values with a custom entry checked against `ValidationPattern` | The chosen or typed value |

`PUT /api/admin/modules/{name}/parameters/{parameterName}` validates a non-secret value against the type the descriptor declares (`Type` or `AllowedValues`) and answers `400` with a message when it does not fit; an empty value clears the setting. A type that is only inferred is a hint for the control: it never rejects a value, so descriptors written before this metadata existed accept what they always accepted. The model list is read with the tenant's saved credentials and needs the module to be enabled for the tenant, so a provider that has no list yet (not enabled, or the key is not saved) shows a text field with a hint, and the dialog offers the list the next time it is opened.

### Which model is used: agent, module default, host default

Several settings name a model; they apply to different calls, in this order for a run:

1. **The agent's model.** Every model-loop agent has a provider (chat client) and a model, both required in the agent editor. A run uses them. This is the choice you make in the agent editor, and it is what an agent's own turns use.
2. **The parent's model, for a delegated agent that sets none.** A specialist an agent delegates to, and that pins no provider or model (module-seeded specialists do not), uses the model of the agent that called it.
3. **The module's default model** (`Model`, shown as "Default model" in the module's Configure dialog; `ModelId` on Amazon Bedrock and Google Vertex AI). It is the model of the provider's client when a call names none. That covers supporting calls that use a chat client directly (query expansion, reranking, entity extraction, context summarization, description suggestions), which send no model of their own, and the model reported for usage when nothing more specific is known. Setting it does not change the model of any agent that names one. A run that is resumed keeps the provider and model it resolved when it started.

`DefaultAgent:ChatClientName` (with `DefaultAgent:ModelId`) is a host setting, not a fallback. At every start the host registers the built-in `DefaultAgent` definition from it, and when the stored definition differs from the configured one it is registered again from the configuration. Left empty (the default) the agent is automatic: it names no provider and, at run time, uses the first provider of `DefaultAgent:ProviderPreference` that the tenant has enabled and configured. The definition is the host's: an administrator's edits are stored per tenant as an override on top of it and never rewrite it (see [host-defined agents](../core/agents-and-runs.md#host-defined-agents-and-tenant-overrides)). It never changes the module default. See the [default agent](../runtime/default-agent-orchestration.md).

### Secret parameters need an encryption service

A module parameter declared `IsSecret` is stored encrypted (`iv.encryptedValue`)
and is decrypted when a provider, vector store or graph store is built for a
tenant. The registered `ISecretEncryptionService` is required for this. A stored
secret that cannot be used is refused with an `InvalidOperationException` that
names the module and the parameter and never contains the value; it is not passed
on to the provider. Refused cases:

- no encryption service is registered;
- the stored value is plaintext (it has no `iv.encryptedValue` shape);
- the value cannot be decrypted (another key, or a damaged value).

Each refusal increments the `lari.secrets.refused` counter (tags `module` and
`reason`) and adds a `lari.secret.refused` event to the current trace. Non-secret
parameters and host-pinned values are not affected.

To move plaintext secrets stored before encryption was configured, either save
them again through the module configuration, or run
`ModuleSecretMigration.ReencryptPlaintextAsync` once per tenant and module. A host
that cannot migrate yet can set `Secrets:AllowPlaintextSecrets` to `true`
(`Secrets__AllowPlaintextSecrets` as an environment variable); plaintext values are
then used as stored, while ciphertext that cannot be decrypted is still refused.
The option defaults to `false` and is meant as a temporary bridge.

### Secret parameters are never echoed

`GET /api/admin/modules/{name}/parameters` masks a secret parameter in both `value`
and `defaultValue`: when a secret has a value or a declared default, the response
carries `****`, never the content. Descriptors for host-owned connections
(`mongodb` and `redis*`, which read `ConnectionStrings:*` at startup) declare their
secret `ConnectionString` read-only with no default, so the connection string is not
published through the module registry at all. A module that declares a credential as
a default of an `IsSecret` parameter is masked by the endpoint, but keep credentials
out of descriptors: resolve them from host configuration or the secret store.

## Adding a reusable package

1. Add contracts to Core only when multiple capabilities need the same stable
   abstraction.
2. Put an integration in a focused package with a project name that identifies
   the capability and adapter.
3. Expose one explicit dependency-injection extension and register any module
   descriptor from that extension.
4. Keep external SDK references in the adapter package; do not make Core
   depend on a provider, database, or web framework.
5. Document configuration, required credentials, and operational boundaries
   beside the capability guide.
6. For frontend contributions, extend the shared frontend package through its
   module contract; do not copy the shared shell into a product module.

The [multi-tenant host example](../examples/multi-tenant-host.md) shows module enablement, a masked secret parameter and a storage preference per tenant against a running host.
