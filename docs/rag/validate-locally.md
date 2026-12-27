← [RAG](index.md) · [Documentation home](../README.md)

# Validate RAG locally

This walkthrough starts the Compose install with its bundled Qdrant (vector search) and Neo4j (graph retrieval), adds one embedding provider key, ingests a document and shows where the data ends up. It needs Docker with Compose, `openssl`, about 2 GiB of free memory and a key for an embedding provider (the steps use OpenRouter, which serves chat and embeddings with one key).

## 1. Start the stack

From the repository root (Bash):

```bash
bash scripts/local-stack.sh update
```

The script generates the encryption key and the store passwords once, keeps them in its state file (`~/.local/state/lari-local/env`, or `$LARI_STATE_DIR/env`) and starts the API, the web console, MongoDB, Redis, Qdrant and Neo4j. The stores have no published port. Wait until `bash scripts/local-stack.sh status` shows the stack running and `docker ps` lists `qdrant` and `neo4j` as `healthy` (Neo4j takes up to a minute). To publish the Qdrant dashboard and the Neo4j Browser on `127.0.0.1`, see the inspect overlay in the [Api README](../../Lari/Lari.AI.Api/README.md).

Expected: `api` starts only after both stores are healthy; `http://localhost:8080/health/ready` answers `200`.

## 2. Create the administrator and check the modules

1. Open `http://localhost:3000` and create the first administrator.
2. Open Administration, Platform setup, System, Status. The `qdrant` and `neo4j` modules, `openrouter`, `anthropic`, `google-gemini`, `documents`, `prompts`, `skills`, `usage-analytics`, `in-memory-eventbus` and `storage-local` are enabled for the tenant (the [default module seeding](../../Lari/Lari.AI.Api/README.md#default-modules)). `in-memory-vector` is off on purpose, so Qdrant is the active vector store.

API equivalent (`$TOKEN` is the administrator's access token from `POST /api/auth/login`):

```bash
curl -s -H "Authorization: Bearer $TOKEN" http://localhost:8080/api/admin/modules | grep -o '"name":"[a-z-]*","displayName":"[^"]*"[^}]*"isEnabled":[a-z]*' | head -20
```

## 3. Add the embedding provider key

In Administration, Platform setup, System, Status, open `openrouter`, Configure, paste the API key into `ApiKey` and save. The key is stored encrypted and is never shown again. (The same key serves chat, so it also covers the default agent.) The embedding model defaults to `openai/text-embedding-3-small`, which returns 1536 values, the size the install uses for new collections. Alternative: `Modules__openrouter__ApiKey` in the environment before the stack starts, which pins the key for every tenant.

Using Gemini instead: set `Rag__DefaultEmbeddingModule=google-gemini` and `Rag__EmbeddingDimensions=3072` (the default size of `gemini-embedding-2`) before the stack starts, then save the Gemini API key in the `google-gemini` module. Set `EmbedDimensions` to 1536 on that module instead if you want to keep 1536.

## 4. Create a collection and add a document

1. Open Administration, Knowledge & AI, RAG. Create a collection named `local-check` with embedding dimensions `1536` (the default) and keep it enabled.
2. In the collection, use Add knowledge: paste a short text or upload a `.md`/`.txt` file, for example:

   > Qdrant is the vector store of the install. Neo4j holds the document graph. Acme Corp renewed its support contract in March, and Maria Lopez is the account owner.

3. Expected: the document becomes `Ready` with a chunk count of at least 1 (a short text is one chunk). `Failed` with an error means the embedding call failed: check the key, the model and the size (see [Embedding size](#embedding-size)).

API equivalents:

```bash
curl -s -X POST http://localhost:8080/api/admin/rag/collections -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"name":"local-check","description":"local validation","embeddingDimensions":1536,"isEnabled":true}'
# note the "id" of the answer, then:
curl -s -X POST http://localhost:8080/api/admin/rag/collections/$COLLECTION_ID/documents -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"title":"Install note","tags":["demo"],"importance":3,"content":"Qdrant is the vector store of the install. Neo4j holds the document graph. Acme Corp renewed its support contract in March, and Maria Lopez is the account owner."}'
```

## 5. Query

In the RAG screen run a search for `who owns the Acme account`. Expected: at least one result whose text is the chunk you added, with a score. API: `POST /api/admin/rag/collections/$COLLECTION_ID/search` with `{"query":"who owns the Acme account","limit":5}`.

With the default hybrid configuration derived from the enabled modules, the search combines vector (Qdrant), keyword (Neo4j) and graph (Neo4j) sources.

## 6. See the points in Qdrant

With the inspect overlay published (see step 1) open `http://localhost:6333/dashboard`, then Collections. There is one collection for the catalog collection (its name starts with the tenant and collection name) holding one point per chunk, with a payload that carries the title, description, tags, importance, `documentId` and `chunkIndex`. The REST equivalent:

```bash
curl -s http://localhost:6333/collections
curl -s http://localhost:6333/collections/<name>            # "points_count": 1, vector size 1536, "Cosine"
curl -s -X POST http://localhost:6333/collections/<name>/points/scroll -H 'Content-Type: application/json' -d '{"limit":3,"with_payload":true}'
```

Without the overlay there is no published port; run the same requests inside the container, which has no `curl`, through bash:

```bash
docker exec "$(docker ps -qf name=qdrant)" bash -c \
  "exec 3<>/dev/tcp/127.0.0.1/6333; printf 'GET /collections HTTP/1.0\r\n\r\n' >&3; cat <&3"
```

The overlay binds `127.0.0.1` only. Do not publish these ports on a shared machine: Qdrant has no API key in this install.

## 7. See the graph in Neo4j

```bash
NEO4J_PASSWORD="$(grep '^NEO4J_PASSWORD=' "${LARI_STATE_DIR:-$HOME/.local/state/lari-local}/env" | cut -d= -f2-)"
docker exec "$(docker ps -qf name=neo4j)" cypher-shell -u neo4j -p "$NEO4J_PASSWORD" \
  "MATCH (n) RETURN labels(n) AS labels, count(*) AS nodes ORDER BY nodes DESC"
```

Expected: `:Document` and `:Chunk` nodes for the document (one `:Document`, one `:Chunk` for a short text), each carrying `tenantId` and `collectionId`. `:Entity` nodes appear when entity extraction is on, which it is by default in this install (`Rag__EntityExtraction__Enabled`, about one chat call per four chunks that carry prose, using the provider that answers for the default agent; set it to `false` to save those calls). If you turned it off, set it back to `true` and add the document again. Then `MATCH (e:Entity) RETURN e LIMIT 10` lists the extracted entities. With the overlay, the Neo4j Browser at `http://localhost:7474` (connect to `bolt://localhost:7687`, user `neo4j`) shows the same.

## 8. Clean up

```bash
bash scripts/local-stack.sh stop        # keeps every volume and the saved keys
bash scripts/local-stack.sh recreate    # deletes the volumes and the saved keys after a confirmation
```

The API keeps tenants, the collection catalog and documents in MongoDB, so after a restart the catalog is intact. With `--persistence memory` the catalog is empty after a restart while Qdrant and Neo4j still hold the old points; use `recreate` for a clean slate.

## Embedding size

The collection's `embeddingDimensions` (default `Rag:EmbeddingDimensions`, 1536 in Compose) must equal the output size of the embedding model. Qdrant fixes the size when the collection is created. A model that returns another size makes the first document `Failed` before the vector store is called, with `Embedding dimension mismatch: embedding model '<module>' returned N dimensions but collection '<name>' expects M` (the same check as memory); the host-default model is named "the host embedding generator". The Bedrock default `amazon.titan-embed-text-v2:0` only returns 256, 512 or 1024 dimensions, so 1536 is impossible with it: set `Rag:EmbeddingDimensions=1024` (or create the collection with 1024) when you use it. To change the size, create a new collection with the right size and add the documents again; the dimension of an existing collection cannot be changed. Sizes: OpenRouter `openai/text-embedding-3-small` 1536; Gemini `gemini-embedding-001` 3072 unless `EmbedDimensions` (128 to 3072) is set.

The collection form (RAG screen, New collection) has an **Embedding module** field (the enabled model providers; empty means the host default) and an optional **Embedding model** id (empty uses the module's model). A collection that names no module uses `Rag:DefaultEmbeddingModule` (Compose and Helm: `openrouter`); the module must be enabled for the tenant and hold its key. The API takes `embeddingModuleName` and `embeddingModel` on the collection body. After creation the form shows both read-only with the guard text: the module or model of a collection that has documents cannot be changed, so create a new collection and re-index to change it. Set the **Dimensions** field to the size the chosen module returns.

## What the automated tests cover

| Check | How |
| --- | --- |
| Compose file reads, and refuses to start without `NEO4J_PASSWORD` | `docker compose config` for the default, `web`, opt-out, inspect and CLI-agents variants. |
| API registers Qdrant and Neo4j from the Compose settings, enables both for the first tenant, and resolves them as the active vector and graph store | API tests `CoreApiRagBackendsTests` and `CoreApiDefaultModuleSeedingTests`. |
| Stores healthy, internal-only, hardened; a collection created through the API appears in Qdrant | `scripts/smoke-oss-rag-stores.sh`. |
| Embedding, ingestion, search, points and graph nodes (steps 4 to 7) | The walkthrough above and the `rag` suite of the [real-world validation](../operations/real-world-validation.md); both need an embedding key and a running stack. |
