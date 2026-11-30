# Lari.Samples.Common

Shared offline doubles and host composition for the Lari.AI example projects. It is not a sample, not a package and not published. Samples and their tests reference it; no library project does, and the architecture tests keep it that way (they exempt the `Lari.Samples.` prefix from the library dependency rules).

The manual is in the [sample template](../../docs/examples/sample-template.md#how-to-use-the-common-project). This page lists the surface and the checklist for a new sample.

## Surface

All types are in the namespace `Lari.Samples.Common`.

| Type | Purpose |
| --- | --- |
| `ScriptedChatClient` | A deterministic `IChatClient` playing a script (text, tool calls, reactions). Implements the streaming and non-streaming calls, records every request and reports deterministic usage. |
| `ScriptStep` | One step of a script: `Text`, `ToolCall`, `ToolCalls` or `Reply` (a reaction computed from the request). |
| `ScriptedRequest` | A recorded model call: messages, options, `LastUserText`, `LastToolResultText`, `Contains(value)`. |
| `ScriptedChatClientProvider` | Exposes one chat client as an `IChatClientProvider` under a name. |
| `AddLariSampleHost`, `SampleOptions`, `SampleHostDefaults` | One call that composes the in-memory agent runtime and its services, as the reference host does without the web layer. |
| `EnableSampleModulesAsync` | Enables the chat client module (and any extra modules) for a tenant. |
| `DeterministicEmbeddingGenerator` | A 16-dimension SHA-256 embedding generator (moved here from the retrieval worker sample, same vectors). |
| `FakeVectorEmbeddingSeed` | The vector of a text and cosine similarity, for retrieval examples. |
| `BagOfWordsEmbeddingGenerator` | A 256-dimension generator that hashes words (lower case, no accents, crude stem) into signed buckets, so texts that share words are close. Gives retrieval examples a usable ranking offline; it has no notion of meaning. Pass it as `SampleOptions.EmbeddingGenerator` together with `SampleOptions.EmbeddingDimensions`. |
| `LexicalKeywordBackend` | A process-local `IKeywordRetrievalBackend` with idf scoring whose order does not depend on the order chunks were indexed in (the ingestion runner indexes them in parallel). `AddLariSampleHost` registers it and sets `Rag:Keyword:AllowProcessLocalIndex`. |
| `SampleIngest`, `SampleCollection`, `SampleFile`, `IngestedFile` | The ingest path of the retrieval examples: create a collection, extract each file with the tenant-aware extractor (OCR only when the `tesseract` module is enabled for the tenant), then chunk, embed and index it with the page spans the extractor reported. A file that cannot be read is reported with a stable error code (`document_malformed`, `unsupported_format`, `empty_document`, `import_refused`), never the parser's message. |
| `CapturingLogProvider`, `CapturedLog` | An `ILoggerProvider` that keeps log lines at or above a level in memory, so an example or a test can show that the library logged a warning. Register it before `AddLariSampleHost`. |
| `ScriptedRequest.ToolCallsOfCurrentTurn()` (extension), `ScriptedToolCall` | The tool calls (name, arguments, result) of the current turn, for the reactive rule of a scripted model. |
| `RagToolResults`, `RagPassage`, `RagDocumentMatch` | Parsers for what `search_knowledge_base` (the `<PASSAGES>` envelope) and `search_document` (JSON) return, including the optional page label. |
| `FakeOcrService` | An `IOcrService` returning the text registered for the SHA-256 of the image bytes (`Register(bytes, text)`, or `RegisterHash(sha256, text)` for a fixture file that stores the hash). |
| `SampleDocumentFactory`, `DocxBlock` | Builds small valid `.docx` (headings, paragraphs, tables, embedded PNG images), text `.pdf` (one entry per page), `.xlsx` (one sheet per entry) and `.png` files with no tool installed, to generate committed fixtures or to build a document in a test. |
| `FakeSpeechSynthesisClient`, `FakeVoiceDesignClient`, `FakeVoiceCloningClient`, `FakeTalkingAvatarClient` | Generation ports returning small fixed payloads. |
| `FakeMedia` | The payloads: silent WAV, MP4 header blob, SRT, PNG. |
| `FakeAsyncGenerationClient<TRequest, TResult>` | Submit, check and fetch jobs that finish after N status calls. |
| `FakeSocialUpstream`, `FakeSocialPlatform`, `FakeFailure`, `FakeFailureKind`, `FakeUpstreamRequest` | A loopback server (`http`, or `https` with a throwaway certificate through `StartHttpsAsync`) imitating publish and status routes of five social networks, with idempotency replay and failure injection. |
| `InMemoryDistributedLockService` | A functional lock with lease expiry for offline two-node runs. |
| `ManualTimeProvider`, `SequentialIdGenerator` | A clock that moves only when told, and stable ordered ids. |
| `SampleMode`, `SampleRunMode` | `LARI_SAMPLE_MODE` (offline by default) and `LARI_SAMPLE_CONFIRM_COST`. |
| `SampleConsole` | Banner, step headers, fixed-width tables, `--json`. |

Real keys are never read here. The secure prompt pattern for entering one is in [live provider tests](../../docs/operations/live-provider-tests.md): `Read-Host -AsSecureString`, copied into the sample's own variable for that terminal only.

## Checklist for a new sample

1. **Project file** `Lari/Lari.Samples.<Name>/Lari.Samples.<Name>.csproj`: copy `Lari.Samples.ConsoleAgent.csproj` (`net10.0`, `IsPackable` false, a `ProjectReference` per package paired with its `LariUse*Package` conditional `PackageReference`, static relative paths inside the checkout) and add a reference to this project.
2. **Test project** `Lari/Lari.Samples.<Name>.Tests/`: copy `Lari.Samples.Common.Tests.csproj` (`xunit.v3`, Microsoft Testing Platform, `IsTestProject`). It runs the sample end to end offline in under 30 seconds (checked by `scripts/run-sample-tests.sh`), with `[Fact(Timeout = 120000)]`, a limit that a stalled machine cannot expire, and `TestContext.Current.CancellationToken`. No test reads a `LARI_SAMPLE_*` variable except to assert that offline mode ignores it.
3. **Solution**: add both projects to `Lari.slnx`. Do not add them to the pack list.
4. **Data**: synthetic files only, under `Lari/Lari.Samples.<Name>/data/`. No real person, company, account, number or key.
5. **Determinism**: inject `ManualTimeProvider` and `SequentialIdGenerator`, or keep ids, timestamps and durations out of the printed lines.
6. **README.md** in the project folder with these sections: purpose, a Mermaid architecture diagram, packages used, prerequisites, run commands for Windows PowerShell and for Linux/macOS (bash), expected offline output, real mode (variables, cost and data-handling warning), how to extend.
7. **Guide** `docs/examples/<name>.md` from the [template](../../docs/examples/sample-template.md#guide-skeleton), a row in the [example index](../../docs/examples/index.md), the examples line of `docs/README.md`, counts in `README.md` and `docs/packages/index.md`, and a `CHANGELOG.md` entry.
8. **Checks**: `dotnet build Lari.slnx`, the sample's tests, `Lari.AI.Architecture.Tests`, `node scripts/check-doc-links.mjs`, `node scripts/check-mojibake.mjs`.

CI runs every `Lari.Samples.*.Tests` project in the step "Run sample smoke tests" (`scripts/run-sample-tests.sh`) and fails a project that takes longer than 30 seconds.

## Limits

- `SampleOptions.EmbeddingDimensions` (default 16, the length of `DeterministicEmbeddingGenerator`) is written to `Rag:EmbeddingDimensions` and `Memory:EmbeddingDimensions`. Set it whenever you pass another generator: the memory backends are built for that length, and a mismatch makes `save_memory` fail with `Embedding dimension mismatch: the vector store expects N-dimensional vectors but the embedding model returned M`.
- The runtime wants a GUID as the chat session id. Map labels to GUIDs yourself when you want readable session names.

- `AddLariSampleHost` is a convenience for samples, not a library API. The reference host (`Lari/Lari.AI.Api/Program.cs`) remains the place to read a real composition.
- `FakeSocialUpstream` serves only the routes it documents (no Facebook Reels, Instagram, photo uploads or scheduling). Facebook, X and LinkedIn accept a plain `http` loopback address; YouTube and TikTok need the `https` form (see the [social publishing example](../../docs/examples/social-publisher.md)).
- `InMemoryDistributedLockService` is process-local; it simulates two nodes inside one process, not two processes.
