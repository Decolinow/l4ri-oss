# Lari.Samples.RetrievalLab

A lab that runs the same twenty queries over one collection under five retrieval configurations (vector only, keyword plus vector with reciprocal rank fusion, with weighted linear fusion, `GraphVector`, and `GraphVector` with a graph slower than its budget) and scores each with recall@5, MRR and nDCG@10 against graded relevance. It runs offline on synthetic data to prove the harness; in real mode the same evaluator runs on your documents and queries against Qdrant and Neo4j. The full guide is [docs/examples/retrieval-lab.md](../../docs/examples/retrieval-lab.md).

## Architecture

```mermaid
flowchart LR
    Q["queries.json (graded relevance)"] --> S["SearchCollectionAsync (5 configurations)"]
    S --> V["Vector source"]
    S --> K["Keyword source"]
    S --> G["Graph source (budget: graphTimeoutMilliseconds)"]
    V --> F["Fusion: RRF, weighted, GraphVector"]
    K --> F
    G --> F
    F --> E["RetrievalMetrics: recall@5, MRR, nDCG@10"]
```

## Packages used

`Lari.AI.Core`, `Lari.AI.Runtime`, `Lari.AI.Documents`, `Lari.AI.VectorStorage.InMemory`, `Lari.AI.VectorStorage.Qdrant`, `Lari.AI.Graph.Neo4j` and `Lari.AI.Providers.OpenRouter` (the last three for real mode only), and `Lari.Samples.Common` (not a package).

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else.

## Run

Windows PowerShell and Linux/macOS (bash), from the repository root:

```text
dotnet run --project Lari/Lari.Samples.RetrievalLab
dotnet run --project Lari/Lari.Samples.RetrievalLab -- --documents <folder> --queries <file>
```

## Expected output

An offline run takes a few seconds and prints the lines below. Two runs print the same text; the tests assert it.

```text
LARI sample: Graph and vector retrieval comparison
Mode: offline

== Step 1: Ingest the knowledge base
Indexed 40 documents, 40 chunks; 20 queries with graded relevance.

== Step 2: Run the five configurations
Configuration                              Recall@5  MRR    nDCG@10
-----------------------------------------  --------  -----  -------
vector only                                0.733     0.760  0.744
keyword + vector (RRF)                     0.875     0.904  0.865
keyword + vector (weighted)                0.858     0.892  0.848
graph + vector (GraphVector)               0.833     0.788  0.780
GraphVector, graph slower than its budget  0.733     0.760  0.744
```

Steps 3 to 6 (the queries where the configurations disagree, the slow-graph check, the policy options and a citation) are in the guide.

The guide also lists the queries where the configurations disagree and the slow-graph check. The numbers prove the harness, not the strategies: the embeddings hash word counts, the keyword index is a stable idf index and the graph is the library's in-memory term-matching store over entities from a lookup table.

## Real mode

Opt-in: `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1`, `OPENROUTER_API_KEY` (secure prompt, never on a command line), and optionally `LARI_SAMPLE_QDRANT_URL` and `LARI_SAMPLE_NEO4J_URI` with `LARI_SAMPLE_NEO4J_USER` and `LARI_SAMPLE_NEO4J_PASSWORD`. No endpoint has a built-in default. Real mode spends money per token (one entity-extraction call and one embedding per chunk), was not run for this repository, and neither backend was started. Details are in the [guide](../../docs/examples/retrieval-lab.md#real-mode).

## How to extend

Add a `HybridSearchConfig` to `RetrievalLab.Configurations`, point `--documents` and `--queries` at your data, or swap the in-memory graph store for `Lari.AI.Graph.Neo4j`. Read the guide's honest limits first.
