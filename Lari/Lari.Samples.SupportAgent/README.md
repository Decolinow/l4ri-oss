# Lari.Samples.SupportAgent

A support agent that answers from help articles (`search_knowledge_base`, `search_document`) and remembers what a user asked it to remember (`save_memory`, `search_memory`). It runs offline: a scripted model, offline embeddings and in-memory stores, with no key, no network and no container. The full guide is [docs/examples/support-agent.md](../../docs/examples/support-agent.md); this page is the short form.

## Architecture

```mermaid
flowchart LR
    KB["data/kb markdown (10 articles)"] --> ING["SampleIngest: IImportDocumentsService"]
    ING --> VS["In-memory vector store, keyword index and catalog"]
    U["User message (ana or bruno)"] --> AG["support agent run"]
    AG -->|"search_knowledge_base / search_document"| VS
    AG -->|"save_memory / search_memory"| MEM["Memory service (full text, per user)"]
    AG --> OUT["Answer with source"]
```

## Packages used

`Lari.AI.Core`, `Lari.AI.Runtime`, `Lari.AI.Documents`, `Lari.AI.VectorStorage.InMemory`, `Lari.AI.Providers.OpenRouter` (real mode only) and `Lari.Samples.Common` (not a package).

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else.

## Run

Windows PowerShell and Linux/macOS (bash) (from the repository root):

```text
dotnet run --project Lari/Lari.Samples.SupportAgent
dotnet run --project Lari/Lari.Samples.SupportAgent -- --policy
dotnet run --project Lari/Lari.Samples.SupportAgent -- --memory-ranking
dotnet run --project Lari/Lari.Samples.SupportAgent -- --interactive --user bruno
dotnet run --project Lari/Lari.Samples.SupportAgent -- --json
```

## Expected output

The default run prints the lines below (the test project asserts them; two runs print the same text). The default run includes a "Relevance floor" step (a floor on a vector-only search: the question the help center does not cover gets no passages). `--policy` adds one more step, "Compare retrieval configurations", that shows the ranking of one query under vector only, keyword only and fused search.

```text
LARI sample: Support agent with retrieval and memory
Mode: offline

== Step 1: Ingest the knowledge base
Article                    Chunks
-------------------------  ------
Community tips             4
Exporting notes            4
Importing from other apps  4
Keyboard shortcuts         4
Plans and billing          4
Resetting your password    4
Sharing notebooks          4
Storage and attachments    4
Sync and offline mode      4
Two-factor authentication  4
Indexed 10 articles, 40 chunks.

== Step 2: Session s1, user ana
You (ana): How do I keep my notes in sync when I work offline?
  tool search_memory -> no saved memory
  tool search_knowledge_base -> 5 passages (Sync and offline mode #0, Sync and offline mode #3, Sync and offline mode #2, Sync and offline mode #1, Exporting notes #0)
  tool search_document -> 2 matches in "Sync and offline mode" (chunks 0, 2)
Agent: Here is what the help center says (source: "Sync and offline mode"): Acme Notes keeps every notebook on your device and copies changes to the cloud when a connection is available. Edits made offline wait in a local queue and are sent in order as soon as the device is back online.

You (ana): I use the Portuguese interface, please reply in Portuguese from now on.
  tool save_memory -> saved (preference)
Agent: Noted. I saved your language preference, so I will reply in Portuguese from now on.

== Step 3: Session s2, user ana
You (ana): How can I export my notes to Markdown?
  tool search_memory -> 1 memory: "Language preference: the user uses the Portuguese interface and wants every reply in Portuguese."
  tool search_knowledge_base -> 5 passages (Exporting notes #1, Exporting notes #0, Exporting notes #3, Exporting notes #2, Community tips #2)
  tool search_document -> 2 matches in "Exporting notes" (chunks 3, 1)
Agent: Resposta em portugues, como voce pediu (fonte: "Exporting notes"): The Markdown export is the best choice when you plan to move to another app. A single note can be exported as PDF, Markdown or DOCX from the note menu.

== Step 4: Session s3, user bruno
You (bruno): How can I export my notes to Markdown?
  tool search_memory -> no saved memory
  tool search_knowledge_base -> 5 passages (Exporting notes #1, Exporting notes #0, Exporting notes #3, Exporting notes #2, Community tips #2)
  tool search_document -> 2 matches in "Exporting notes" (chunks 3, 1)
Agent: Here is what the help center says (source: "Exporting notes"): The Markdown export is the best choice when you plan to move to another app. A single note can be exported as PDF, Markdown or DOCX from the note menu.

You (bruno): Does Acme Notes have an integration with Zeppelin Drive?
  tool search_memory -> no saved memory
  tool search_knowledge_base -> 5 passages (Exporting notes #0, Importing from other apps #0, Plans and billing #0, Resetting your password #3, Sync and offline mode #3)
Agent: I could not find this in the Acme Notes help center, so I will not guess. I can hand your question to a human agent.

You (bruno): How do I turn on dark mode?
  tool search_memory -> no saved memory
  tool search_knowledge_base -> 5 passages (Community tips #1, Sync and offline mode #0, Two-factor authentication #1, Sharing notebooks #2, Resetting your password #2)
  tool search_document -> 2 matches in "Community tips" (chunks 1, 3)
Agent: Here is what the help center says (source: "Community tips"): Open Settings, Appearance and choose Dark, or choose System to follow the device.

== Step 5: Relevance floor
Search: vector only, minimum score 0.45 (offline similarity scale).
You (bruno): How can I export my notes to Markdown?
  tool search_memory -> no saved memory
  tool search_knowledge_base -> 4 passages (Exporting notes #0, Exporting notes #1, Exporting notes #3, Exporting notes #2)
  tool search_document -> 2 matches in "Exporting notes" (chunks 3, 2)
Agent: Here is what the help center says (source: "Exporting notes"): Export before you delete an account: deleted data cannot be restored after 30 days. The Markdown export is the best choice when you plan to move to another app.

You (bruno): Does Acme Notes have an integration with Zeppelin Drive?
  tool search_memory -> no saved memory
  tool search_knowledge_base -> no passages
Agent: I could not find this in the Acme Notes help center, so I will not guess. I can hand your question to a human agent.

Done.
```

## Real mode

Opt-in only: `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1` and `OPENROUTER_API_KEY` (set with the secure prompt of [live provider tests](../../docs/operations/live-provider-tests.md), never on a command line or in a file). Real mode sends the articles and every user message to OpenRouter and spends money per token; it was not run for this repository. Details, variables and the cost note are in the [guide](../../docs/examples/support-agent.md#real-mode).

## How to extend

Replace the articles in `data/kb`, pass your own `IChatClient` through `SupportDeskOptions`, or register durable stores before `AddLariSampleHost`. See the guide's extension points and honest limits.
