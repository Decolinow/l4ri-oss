← [Examples](index.md) · [Documentation home](../README.md)

# Sample template and shared project

This page is for a contributor who adds an example project. It gives the skeleton of the guide every example ships, the checklist a new example must satisfy, and a short manual for `Lari.Samples.Common`, the shared project that lets every example run offline. The finished examples are listed in the [example index](index.md).

## What an example is

An example is a small console application under `Lari/Lari.Samples.<Name>/` that shows several Lari.AI packages working together, with a smoke test project `Lari/Lari.Samples.<Name>.Tests/` that runs it end to end. Three rules shape every example:

- **Offline by default.** With no key, no network and no container, the example runs against deterministic fakes from `Lari.Samples.Common` and prints the same lines every time.
- **Real providers by opt-in.** `LARI_SAMPLE_MODE=real` plus the variables the example's README names switch to real services. Real mode prints a cost and data-handling warning and needs `LARI_SAMPLE_CONFIRM_COST=1` before the first paid call.
- **Synthetic data only.** Sample data lives under `Lari/Lari.Samples.<Name>/data/` and contains no real person, company, account, number or key.

## Guide skeleton

Copy this outline to `docs/examples/<name>.md` and fill every section. Keep the README in the project folder to the same sections, shorter.

~~~markdown
← [Examples](index.md) · [Documentation home](../README.md)

# <Example title>

One paragraph: what the example shows and who it is for.

## What it shows
Bullet list of the library capabilities used, each linking to its guide.

## Architecture
A Mermaid diagram: the sample, `Lari.Samples.Common` fakes, and the LARI packages.

## Packages used
Table: package, why the example uses it.

## Prerequisites
.NET SDK version (see `global.json`). Offline mode needs nothing else. Real mode: the variables and the services.

## Run it
Windows PowerShell:
    dotnet run --project Lari/Lari.Samples.<Name>
Linux/macOS (bash):
    dotnet run --project Lari/Lari.Samples.<Name>
Options (for example `--json`).

## Expected output
The exact stable lines of an offline run. The smoke test asserts them.

## Real mode
Variables, how to enter a key (secure prompt, never on a command line), the cost estimate and what data leaves the machine.

## Extension points
Where to plug in your own tool, store or provider.

## Troubleshooting
Symptom and fix, one per row.

## Related documentation
Links to the guides of the packages used.
~~~

## Checklist for a new sample

1. **Project file.** Copy `Lari/Lari.Samples.ConsoleAgent/Lari.Samples.ConsoleAgent.csproj`: `net10.0`, `IsPackable` false, one `ProjectReference` per package, each paired with the `LariUse*Package` conditional `PackageReference`. A `ProjectReference` `Include` is a static relative path inside the checkout. Add a `ProjectReference` to `..\Lari.Samples.Common\Lari.Samples.Common.csproj`.
2. **Name.** The prefix `Lari.Samples.` is required: the architecture tests exempt exactly that prefix from the library dependency rules, and recognise a test project by the `.Tests` suffix.
3. **Test project.** Copy `Lari/Lari.Samples.Common.Tests/Lari.Samples.Common.Tests.csproj` (`xunit.v3`, Microsoft Testing Platform runner, `IsTestProject`) and reference the sample project. Every test that runs the sample uses `[Fact(Timeout = 120000)]` (a limit that a stalled machine cannot expire; the 30-second budget of a sample is checked by `scripts/run-sample-tests.sh`) and `TestContext.Current.CancellationToken`. No test reads a `LARI_SAMPLE_*` variable except to assert that offline mode ignores it.
4. **Solution.** Add both projects to `Lari.slnx`. Samples are not packed: `scripts/pack-framework.ps1` packs an explicit list, so a new project is not packed unless someone adds it there.
5. **Data.** Synthetic files under `Lari/Lari.Samples.<Name>/data/`, copied to the output with `<None Include="data\**" CopyToOutputDirectory="PreserveNewest" />`.
6. **Determinism.** Inject a `ManualTimeProvider` and a `SequentialIdGenerator` (or leave ids, timestamps and durations out of the printed lines). The same run prints the same lines.
7. **Documentation.** A `README.md` in the project folder, the guide `docs/examples/<name>.md`, a row in the [example index](index.md) (mode, what it shows, run command), the examples line of [docs/README.md](../README.md), the counts in `README.md` and [the package inventory](../packages/index.md) when a project is added, and a [CHANGELOG](../../CHANGELOG.md) entry.
8. **Checks.** `dotnet build Lari.slnx` with warnings as errors, the sample's tests, `Lari.AI.Architecture.Tests`, `node scripts/check-doc-links.mjs` and `node scripts/check-mojibake.mjs`.

CI builds the solution, runs every test project, and then runs the sample test projects again as a separate step, "Run sample smoke tests" (`scripts/run-sample-tests.sh`). That step prints each project's duration and fails a project that takes longer than 30 seconds, so a slow example shows up on its own.

## How to use the common project

`Lari.Samples.Common` is a class library under `Lari/Lari.Samples.Common/`. It is not a sample, is not packed and is referenced only by samples and their tests; the architecture tests keep every library project from referencing it. Everything is in the namespace `Lari.Samples.Common`. Its surface is small on purpose; a sample that needs something else keeps it in its own project, and a thing several samples need is added here by the next task that finds the need.

| Type | Use it for |
| --- | --- |
| `ScriptedChatClient`, `ScriptStep`, `ScriptedRequest`, `ScriptedChatClientProvider` | A fake model that plays a script. See below. |
| `AddLariSampleHost`, `SampleOptions`, `SampleHostDefaults`, `EnableSampleModulesAsync` | The in-memory agent runtime and the services around it, in one call. |
| `DeterministicEmbeddingGenerator`, `FakeVectorEmbeddingSeed` | Embeddings without a provider; vector and cosine helpers for retrieval examples. |
| `BagOfWordsEmbeddingGenerator`, `LexicalKeywordBackend` | Offline retrieval that ranks by shared words, with a stable order; see the note below. |
| `SampleIngest`, `RagToolResults` | The shared ingest path (collection, tenant-aware extraction, import with page spans) and parsers for the retrieval tool results. |
| `FakeOcrService` | An `IOcrService` that returns the text registered for the SHA-256 of the image bytes. |
| `ScriptedRequest.ToolCallsOfCurrentTurn()`, `CapturingLogProvider` | The tool calls of the current turn for a scripted rule, and an in-memory log capture to show that the library logged a warning. |
| `SampleDocumentFactory`, `DocxBlock` | Small valid `.docx`, `.pdf`, `.xlsx` and `.png` files built in code, to generate committed binary fixtures (add a nested `.gitattributes` that marks them binary and keeps the text fixtures LF) or to build a document in a test. |
| `FakeSpeechSynthesisClient`, `FakeVoiceDesignClient`, `FakeVoiceCloningClient`, `FakeTalkingAvatarClient`, `FakeMedia` | The generation ports with small fixed payloads (silent WAV, MP4 header blob, SRT, PNG). |
| `FakeAsyncGenerationClient<TRequest, TResult>` | The submit, check and fetch job pattern, finishing after N status calls, so polling code runs. |
| `FakeSocialUpstream` | A loopback Kestrel server imitating the publish and status routes of Meta, LinkedIn, X, YouTube and TikTok, with idempotency replay and failure injection (a failure can hit the request that creates the item or, with `OnUpload`, the video upload that follows it). |
| `InMemoryDistributedLockService` | A working `IDistributedLockService` with lease expiry, for offline two-node runs. |
| `ManualTimeProvider`, `SequentialIdGenerator` | A clock that only moves when told, and stable ordered ids. |
| `SampleMode`, `SampleRunMode` | Reads `LARI_SAMPLE_MODE` and `LARI_SAMPLE_CONFIRM_COST`. |
| `SampleConsole` | Banner, step headers, fixed-width tables and a `--json` switch. |

### Compose a host and run an agent

```csharp
var chat = new ScriptedChatClient()
    .Then(ScriptStep.ToolCall("add", new Dictionary<string, object?> { ["left"] = 258, ["right"] = 852 }))
    .Then(ScriptStep.Reply(request => ScriptStep.Text($"The sum is {request.LastToolResultText}.")));

var services = new ServiceCollection();
services.AddLariSampleHost(new SampleOptions { ChatClient = chat });
await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
await provider.EnableSampleModulesAsync();          // modules start disabled per tenant, as in the reference host

var tools = provider.GetRequiredService<InMemoryToolRegistry>();
await tools.RegisterAsync(new MathTools());          // a class with [ToolName("add")] methods
var add = (await tools.ListAsync(ToolQuery.All)).First(t => t.Name == "add");

var agent = AgentDefinitions.CreateDefault(
    name: "calculator", description: "Adds numbers.", systemPrompt: "Use the add tool.", tools: [add],
    chatClientName: SampleHostDefaults.ChatClientName, modelId: "scripted-model",
    tenantId: SampleHostDefaults.TenantId);
await provider.GetRequiredService<IMutableAgentRegistry>().RegisterAsync(agent);

await foreach (var evt in provider.GetRequiredService<IAgentRuntime>().RunAsync(
    new AgentRunRequest(agent.Id, "How much is 258 plus 852?") { TenantId = SampleHostDefaults.TenantId }))
{
    // OutputDeltaProduced, ToolCallCompleted, UsageRecorded, RunCompleted ...
}
```

Rules that keep an example reliable:

- **The script is the contract.** Each model call that no rule answers takes the next step of the script. A step is `ScriptStep.Text(...)`, `ScriptStep.ToolCall(name, args)`, `ScriptStep.ToolCalls(...)` or `ScriptStep.Reply(request => step)` (a reaction computed from the request, for example from `request.LastToolResultText`). `client.WhenRequest(rule)` adds a persistent rule that is tried before the script and consumes nothing. An exhausted script throws, so a run that asks the model one time too many fails loudly.
- **Assert what the model was sent.** `client.Requests` records every call (messages, options, streaming or not). `client.NeverReceived("value")` is true when no request contained the value in any message, which is how a privacy example proves that a value was masked before the model saw it.
- **Usage is deterministic.** Input and output tokens are `ceil(characters / 4)` over the request and the answer, so cost and budget examples print stable numbers. Set the divisor in the constructor.
- **Agents and tenants.** Agents carry `tenantId: SampleHostDefaults.TenantId` (`sample-tenant`) and the chat client name `scripted`. `EnableSampleModulesAsync(tenantId, extraModules)` enables the chat client module and any module names the sample's tools or stores use; without it, registering the agent throws `ModuleNotEnabledException`, which is what the reference host does too.
- **Real mode.** Pass a real `IChatClient` as `SampleOptions.ChatClient` (and a real embedding generator as `SampleOptions.EmbeddingGenerator`); nothing else in the host changes. Build the real client only after `SampleMode.TryConfirmCost` returned true.
- **Workspace.** The agent workspace defaults to a new folder under the system temp directory, never the repository. Set `SampleOptions.WorkspaceDirectory` to choose another.

`AddLariSampleHost` repeats the public `AddLari*` calls of the reference host (`Lari/Lari.AI.Api/Program.cs`) without the web layer. It is a convenience for samples, not a library API; read the reference host to see the composition a real host should use. It generates a throwaway `LARI_ENCRYPTION_KEY` per host instance (nothing is persisted), registers an in-memory module registry, provider store, pricing services, module-gated registries, run event bus, single-node orchestrator, document services, retrieval services and the in-memory vector store. Add your own registrations before the call when you need another store: the calls use `TryAdd` where the library does.

### Fakes that need a note

- **`FakeSocialUpstream`** is started with `await FakeSocialUpstream.StartAsync()` and disposed with `await using`. Point an adapter's `ApiBaseUrl` at `upstream.BaseAddress`. It records every request (the `Authorization` header is replaced by a placeholder; a token sent in a request body or query, as Meta does, is recorded as sent, so use only synthetic tokens), `upstream.EffectCount` is the number of posts really created, and a request that repeats an `Idempotency-Key` or `X-Lari-Idempotency-Key` header is answered with the first response without a new effect while `HonourIdempotency(platform, true)` holds (the default); switch it off to show the duplicate a retry causes on a service that ignores the key. `InjectFailure(new FakeFailure(platform, kind, status, retryAfterSeconds, times))` makes the next publish requests fail: `Status` (rejected, no effect, for example 429 with `Retry-After`), `AfterEffect` (the post is created but the response is an error) or `Timeout` (the request hangs until the client gives up). It serves the publish and status routes listed in its type documentation only. Facebook, X and LinkedIn accept a plain `http` loopback address; YouTube and TikTok insist on `https` for the upload addresses they are given, so start the `https` form with `FakeSocialUpstream.StartHttpsAsync()` (a throwaway self-signed certificate created in memory) and accept its certificate with `IsTrustedCertificate` in the certificate validation callback of that client only. The handler route of `FakeHttpMessageHandler` in `Lari.AI.Testing.Http` remains available.
- **Offline retrieval.** `DeterministicEmbeddingGenerator` hashes the whole text, so similar texts are not close and a vector ranking is arbitrary. A retrieval example passes `new SampleOptions { EmbeddingGenerator = new BagOfWordsEmbeddingGenerator(), EmbeddingDimensions = BagOfWordsEmbeddingGenerator.Dimensions }` instead: words are hashed into signed buckets, so texts that share words are close, and a tiny text-derived component breaks exact ties by content rather than by random chunk id. `AddLariSampleHost` also registers `LexicalKeywordBackend`: the library's in-memory keyword backend orders equal scores by indexing order, and the ingestion runner indexes chunks in parallel, so two runs could rank differently. Both stand-ins count shared words and know nothing about meaning; say so in your README. Create the collection with `SampleIngest.CreateCollectionAsync` (enable `in-memory-vector` for the tenant first) and index files with `SampleIngest.IngestAsync`; `RagToolResults.ParsePassages` and `ParseDocumentMatches` read the tool results.

- **`FakeAsyncGenerationClient`** reports `InProgress` for the first N status calls of a job and `Completed` afterwards (or `Failed` with a code you set), keeps its state per job id and collapses a repeated idempotency key to one job.
- **`FakeVoiceCloningClient.CloneCalls`** lets a consent-gate example assert that nothing was cloned before consent.
- **`InMemoryDistributedLockService`** takes a `TimeProvider`; with a `ManualTimeProvider` a test expires a lease on demand. It is process-local and only for offline runs.
- **`SampleConsole`** takes the command-line arguments and an optional writer. With `--json` the human text is suppressed and `WriteResults()` prints the values given to `Result(key, value)` and `Table(key, ...)` as one JSON object with keys in ordinal order. A smoke test passes a `StringWriter` and asserts the text.

### Keys and real mode

A sample never reads a key from a file and never accepts one on a command line. The documented way to set a key for one terminal is the secure prompt used in [live provider tests](../operations/live-provider-tests.md): read it with `Read-Host -AsSecureString` and copy it into the environment variable the example's README names, in that terminal only. `SampleMode` carries only the mode and the cost confirmation; the keys are the example's own variables.

## Related documentation

- [Example index](index.md) and the [framework feature examples](framework-features.md).
- [Scripts: sample smoke tests](../../scripts/README.md#sample-smoke-tests).
