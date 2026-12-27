← [Examples](index.md) · [Documentation home](../README.md)

# Graph and vector retrieval comparison

A console lab that runs the same twenty queries over one collection under five retrieval configurations (vector only, keyword plus vector with reciprocal rank fusion, keyword plus vector with weighted linear fusion, `GraphVector`, and `GraphVector` with a graph that is slower than its budget) and scores each with recall, MRR and nDCG against graded relevance. It is for an adopter who wants to judge the opt-in graph strategy on a knowledge base of their own: offline it proves the harness on synthetic data, and in real mode the same evaluator runs on your documents, your queries and your Qdrant and Neo4j. The strategy has ranking tests but no representative evaluation; this lab is the tool to make one, and it is not that evaluation.

## What it shows

- **Hybrid search configurations.** One collection (`IRagManagementService`), the five `HybridSearchConfig` values written to it in turn, and the same `SearchCollectionAsync` call for each ([hybrid search and fusion](../rag/index.md#hybrid-search-and-fusion)).
- **Fusion strategies.** Reciprocal rank fusion, weighted linear fusion and `GraphVector` (per-source min-max normalisation, weights renormalised over the sources that answered, and a 0.10 bonus for a chunk found by both).
- **A graph source under a budget.** With `GraphTimeoutMilliseconds` of 50 and a graph that takes longer, every search falls back to the vector ranking at full scale.
- **Retrieval policy options.** Step 5 writes more of `HybridSearchConfig` to the same collection: `RerankerEnabled` with `RerankerKind.Heuristic` (the fused score times a term-overlap boost, offline) and the relevance floor `MinScore`, and prints recall, MRR, the mean number of results and the queries that came back empty. A floor only removes results, so a floor that is too high for the score scale empties queries (a floor of 0.4 on the vector-only score empties 7 of 20; a floor of 0.03 on a two-source RRF score keeps 4.7 results per query). The scale of the floor depends on the ranking in use; see [relevance floor](../rag/index.md#relevance-floor). In an agent these options live on a RAG policy; the lab writes them to the collection, which is where a search without a policy reads them.
- **Citations.** Step 6 reads the citation data a result carries (`RagMetadataKeys.Title`, `SectionPath`, `PageStart` and `PageEnd`, `CharStart` and `CharEnd`). The sample documents are Markdown, so a result has a section path and a character range and no page; a PDF chunk also carries pages (see the [document Q&A example](document-qa.md)).
- **An evaluation harness.** Recall at 5, mean reciprocal rank and nDCG at 10 with graded relevance, a table, and the queries where the configurations disagree.
- **Entity extraction and the document graph.** Ingestion extracts entities per chunk (`IEntityExtractor`) and writes them to the graph (`IGraphDocumentStore`). Offline the extractor is a lookup table; real mode uses `ChatModelEntityExtractor` with a chat model.
- **Real backends.** `AddLariQdrantVectorStore` and `AddLariNeo4jMemory` with endpoints and the password only from environment variables, no default (code and documentation here; not run).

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
    KB["data/kb (40 documents)"] --> ING["SampleIngest + IEntityExtractor"]
    ING --> V
    ING --> K
    ING --> G
```

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Core`, `Lari.AI.Runtime` | Collections, hybrid search, fusion strategies, the graph ports and `ChatModelEntityExtractor`. |
| `Lari.AI.Documents` | Extraction and chunking. |
| `Lari.AI.VectorStorage.InMemory` | The offline vector store. |
| `Lari.AI.VectorStorage.Qdrant`, `Lari.AI.Graph.Neo4j` | Real-mode backends (referenced by the real mode). |
| `Lari.AI.Providers.OpenRouter` | Chat and embedding clients of real mode. |
| `Lari.Samples.Common` (not a package) | Offline embeddings and keyword index, `SampleIngest`, the capturing log provider. |

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else.

## Run it

Windows PowerShell and Linux/macOS (bash), from the repository root:

```text
dotnet run --project Lari/Lari.Samples.RetrievalLab
dotnet run --project Lari/Lari.Samples.RetrievalLab -- --documents <folder> --queries <file>
```

| Option | Effect |
| --- | --- |
| `--documents <folder>` | Your documents (one file per document; a key is `title#chunk`, where the title is the file name without its extension). |
| `--hyde` | Real mode only: every search runs with HyDE, the answers written by the chat model (one more paid call per search). Run with and without it on the same data to measure what HyDE changes. |
| `--no-embedding-task` | Embeds documents and queries without the `EmbeddingTask` that tells a model which is which. Run with and without it in real mode, with a model that has separate roles, to measure what the query embedding changes. |
| `--timings` | Adds a table with the p50 and p95 search latency of each configuration and how many graph searches fell back at the graph budget. Off by default, because times differ between runs. |
| `--queries <file>` | Your queries: `[{ "id": "q1", "query": "...", "relevant": { "Title#0": 2, "Other#0": 1 } }]`, with grade 2 for an answer and 1 for related. |
| `--entities <file>` | An entity table for the offline extractor: `[{ "name": "...", "type": "...", "aliases": [] }]`. |
| `--json` | Prints the collected results as one JSON object. |
| `--write-sample-data <folder>` | Regenerates the synthetic knowledge base and queries (see below). |

The knowledge base is generated by code (`LabData`) so the facts stay consistent, and committed under `Lari/Lari.Samples.RetrievalLab/data`: 40 short documents about a fictional organisation (six projects, six systems, eight people, two policies) and 20 queries with graded relevance. Every name is invented.

## Expected output

An offline run prints this and takes a few seconds. Two runs print the same text and the smoke tests assert it.

```text
LARI sample: Graph and vector retrieval comparison
Mode: offline

== Step 1: Ingest the knowledge base
Indexed 40 documents, 40 chunks; 20 queries with graded relevance.

== Step 2: Run the five configurations
Configuration                              Recall@5  MRR    nDCG@10
-----------------------------------------  --------  -----  -------
vector only                                0.733     0.742  0.741
keyword + vector (RRF)                     0.842     0.931  0.874
keyword + vector (weighted)                0.892     0.938  0.892
graph + vector (GraphVector)               0.783     0.813  0.791
GraphVector, graph slower than its budget  0.733     0.742  0.741

== Step 3: Queries where the configurations disagree
7 of 20 queries have a different top result in at least one configuration (top result shown).
Query  vector                     RRF                   weighted               GraphVector           slow graph
-----  -------------------------  --------------------  ---------------------  --------------------  -------------------------
q02    Beacon status              Beacon overview       Beacon overview        Beacon status         Beacon status
q11    Odette Vanterpool profile  Atlas overview        Atlas overview         Atlas overview        Odette Vanterpool profile
q15    Caspian Ruiz profile       Caspian Ruiz profile  Isolde Brandt profile  Caspian Ruiz profile  Caspian Ruiz profile
q16    Delta status               Delta overview        Delta risks            Delta risks           Delta status
q17    On-call policy             Beacon overview       Notifier overview      Beacon overview       On-call policy
q19    Ember status               Ember overview        Ember overview         Ember status          Ember status
q20    Caspian Ruiz profile       On-call policy        On-call policy         Caspian Ruiz profile  Caspian Ruiz profile

== Step 4: Graph slower than its budget
The 50 ms graph budget cut the graph search short on 20 of 20 queries; each of them continued with vector results only.
Ranking of the slow-graph run equals the vector-only ranking: yes.

== Step 5: Policy options: reranker and relevance floor
Configuration             Recall@5  MRR    Results/query  Empty queries
------------------------  --------  -----  -------------  -------------
vector only               0.733     0.742  10.0           0
keyword + vector (RRF)    0.842     0.931  10.0           0
RRF + heuristic reranker  0.833     0.956  10.0           0
vector only, floor 0.4    0.442     0.525  1.4            7
RRF, floor 0.03           0.825     0.925  4.7            0
A floor only removes results (it never adds any), so recall can fall and a query can come back empty; the scale of the floor depends on the ranking (see the guide).

== Step 6: What a citation can carry
Top result of q01: title 'Atlas overview', section 'Atlas overview', pages 'none (Markdown has no pages)', characters '0-202'.

These numbers come from hashed word counts, an idf keyword index and a lookup table of entities: they prove the harness, not the strategies.
Done.
```

The lab asks for 10 results from a collection of 40 chunks, so the default candidate pool (`max(4 x 10, 20)` = 40) reaches every chunk of every source; set `candidatePoolSize` to `maxResults` to fuse a shallower pool. One query in twenty moves Recall@5 by about 0.03 on this set, so measure with your own queries.

How to read it, and what not to read into it:

- **The numbers prove the harness, not the strategies.** Offline embeddings hash word counts (no meaning), the keyword index is a stable idf index, and the graph is built from a lookup table. A different synthetic set, a real embedding model and a real entity extractor give different numbers, and nothing here says which strategy is better in general.
- **The slow-graph row equals the vector-only row by design.** The graph source is cut at 50 ms, the search continues with vector results only, and the weights renormalise so the vector scores keep full scale (top score 1.0). That is the documented fallback, shown working.
- **Graph retrieval here is term matching.** The graph source is the library's `InMemoryGraphDocumentStore` behind `GraphRetrievalBackend`: it splits the query into words, ignores function words, and returns the chunks that hold at least one word (in their text, in the name of one of their extracted entities, or in their section path), the chunks with more matched words first. The library backend scores each match by its position in that order, so `GraphVector` fusion weighs the graph order, not the number of matched words. There is no multi-hop traversal in the library's graph port or in this lab, and the entities do not link aliases (a query that says "Ledger" does not find a chunk that only says "the ledger service" unless the word is in the chunk text or an entity name).
- **Disagreement.** Step 3 lists the queries whose top result differs between configurations; the metrics hide that, and it is where to look when you bring your own data.

## Metrics

Relevance is graded: 2 answers the question, 1 is related, anything else is 0. A result is a chunk key `title#chunkIndex`.

| Metric | Definition |
| --- | --- |
| Recall@5 | Relevant keys among the first 5 results divided by the number of relevant keys. |
| MRR | Mean of 1 / rank of the first relevant result within the first 10 (0 when none). |
| nDCG@10 | DCG of the first 10 results divided by the best possible DCG, with the grade as the gain and 1 / log2(rank + 1) as the discount. |

The harness test reproduces hand-computed values on a three-query fixture.

## Real mode

Opt-in and meant for your own data. Nothing has a built-in default for an endpoint, and no secret is read from a file or a command line:

| Variable | Meaning |
| --- | --- |
| `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1` | Real providers; confirms that the run may spend money. |
| `OPENROUTER_API_KEY`, `OPENROUTER_MODEL`, `OPENROUTER_EMBED_MODEL` | The chat model (also used for entity extraction) and the embedding model. Enter the key with the secure prompt of [live provider tests](../operations/live-provider-tests.md). |
| `LARI_SAMPLE_EMBED_DIMENSIONS` | Vector length of the embedding model (default 1536). |
| `LARI_SAMPLE_QDRANT_URL` | Optional. `host:port` (plain gRPC) or an `http(s)` URL. Without it the vector store stays in process. |
| `LARI_SAMPLE_NEO4J_URI`, `LARI_SAMPLE_NEO4J_USER`, `LARI_SAMPLE_NEO4J_PASSWORD` | Optional, all three together. Without them the graph stays in process. Set the password with a secure prompt. |

Real mode registers `AddLariQdrantVectorStore` and `AddLariNeo4jMemory` after the sample host, so they replace its in-memory stores, and extracts entities with `ChatModelEntityExtractor`. Bring `--documents` and `--queries` of your own: the point of the lab is to measure your data. Neither backend was started for this repository, so the real-mode path is unverified; the Neo4j graph adapter loads its driver lazily, and a Qdrant or Neo4j you already run should be a test instance, never one that holds data you care about.

Cost: ingestion makes one entity-extraction model call per chunk and one embedding call per chunk, and every query is one embedding call plus a graph query; nothing in the offline run costs anything. A hosted provider charges per token and the numbers vary from run to run.

## Extension points

- **Your configurations.** `RetrievalLab.Configurations` is a list of `HybridSearchConfig` values; add one (another weight split, another `RrfK`) and it appears in the table.
- **Your metrics.** `RetrievalMetrics` is three small functions over a ranked list of keys.
- **Your graph.** The lab registers `InMemoryGraphDocumentStore` (a development and test store) and `GraphRetrievalBackend`; register `Lari.AI.Graph.Neo4j` for a real graph (real mode does).
- **A representative evaluation.** None is recorded yet; this lab can serve it.

## Honest limits

- The knowledge base and the queries are synthetic and small; the embeddings count words, not meaning; the entity table is exactly the entities the documents mention. Offline numbers say nothing about a real corpus.
- One document is one chunk here, so a key is `title#0`. Your documents may have several chunks per document; keys are then `title#n`.
- The library's `InMemoryGraphDocumentStore` matches by terms (any word of the query, ranked by the number of words matched) and stays a development and test store: nothing is persisted, there is no stemming and no alias linking. The Neo4j store still matches the whole query as a substring of the chunk, so graph hits on Neo4j differ from the offline ones.
- The library's `GraphRetrievalBackend` returns the chunk id, index and section but nothing that names the document, so a chunk only the graph found would have no title. The lab adds the title in a small decorator (`TitledGraphBackend`, from the documents it ingested) to key results as `title#chunk`; a host that shows document titles for graph-only hits has the same gap.
- `DefaultRagManagementService` is registered without a logger, so its own warning when a graph search exceeds its budget (and its other warnings) go to a null logger and cannot be observed. The lab counts and logs the cut in its own graph wrapper instead.
- Ties: the library's in-memory keyword backend orders equal scores by the order chunks were indexed in, and ingestion indexes them in parallel; the lab uses the sample's stable keyword index and embeddings, so two runs rank the same.
- The lab compares first-stage retrieval, a heuristic reranker and a relevance floor. It does not configure a chat-model reranker (`RerankerKind.ChatModel` with `RerankModelId`) or multi-query expansion, which need a chat model; HyDE runs only with `--hyde`. The heuristic reranker keeps the same candidates and reorders them; it cannot find a chunk the first stage missed.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| `GraphVector` equals vector only on your data | The graph returned nothing: no word of the query (function words are ignored) appears in a chunk text, an entity name or a section (extend `entities.json` so ingestion extracts the names, or use a real extractor). |
| A relevant key never matches | A key is the file name without its extension plus `#` and the chunk index; check `Indexed N documents, M chunks` and use `title#0` for single-chunk documents. |
| Real mode exits with code 1 | Set `OPENROUTER_API_KEY`, and the three Neo4j variables together. |
| Real mode exits with code 3 | Set `LARI_SAMPLE_CONFIRM_COST=1`. |

## Related documentation

- [RAG guide: hybrid search and fusion](../rag/index.md#hybrid-search-and-fusion).
- [Support agent example](support-agent.md) (the same collection, searched by an agent), [document Q&A example](document-qa.md), [sample template](sample-template.md) and the [common project](../../Lari/Lari.Samples.Common/README.md).
