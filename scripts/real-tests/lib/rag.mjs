// RAG helpers: collections, document upload through the real upload route, indexing wait, search, embedding probe.
import { sleep } from './util.mjs';

/** Deletes a collection of this name when one is left over (a stopped run): the stable transient names must be free. */
export async function removeCollectionNamed(ctx, name) {
  const list = (await ctx.client.get('/api/admin/rag/collections')).json;
  for (const leftover of (Array.isArray(list) ? list : []).filter((entry) => entry.name === name)) await ctx.client.del(`/api/admin/rag/collections/${leftover.id}`);
}

/** The embedding-capable providers that are configured, in the order the harness prefers them. */
export function embeddingProviders(ctx) {
  const order = ['openrouter', 'google-gemini', 'local-echo'];
  const capable = ctx.providers.filter((provider) => provider.configured && provider.embedCapable);
  return capable.sort((a, b) => (order.indexOf(a.name) + 1 || 99) - (order.indexOf(b.name) + 1 || 99));
}

export function pickEmbeddingProvider(ctx) {
  const wanted = ctx.args['embedding-module']?.toLowerCase();
  const all = embeddingProviders(ctx);
  if (wanted) return all.find((provider) => provider.name.toLowerCase() === wanted) ?? null;
  // An offline dry run embeds with local-echo; against real providers the first real one is used.
  if (ctx.offline) return all.find((provider) => provider.name === 'local-echo') ?? null;
  // The base data embeds with Google Gemini (gemini-embedding-2) when it is configured, so every run measures and uses the same size.
  return all.find((provider) => provider.name === 'google-gemini') ?? all.find((provider) => provider.name !== 'local-echo') ?? null;
}

/** Creates a TRANSIENT collection (removed again at the end of the run) and returns the collection record. Named `lari-demo-tmp-<suffix>`. */
export async function createCollection(ctx, { name, dimensions, module, model = null, hybridSearch = null, scenario = false }) {
  if (name.startsWith('lari-demo-') && !name.startsWith('lari-demo-tmp-')) throw new Error(`Refusing to create the transient collection '${name}': the base data is registered by the fixture engine; a scenario collection is named lari-demo-tmp-<scenario>.`);
  await removeCollectionNamed(ctx, name);
  // A real embedding model has hundreds of dimensions. A tiny size is a test bug (the size probe is the only legitimate user and deletes its collection).
  if (!Number.isInteger(dimensions) || dimensions < 32) throw new Error(`Refusing to create the collection '${name}' with ${dimensions} dimensions: measure the real size with probeEmbedding first.`);
  const body = { name, description: 'Real-world validation collection. Safe to delete.', embeddingDimensions: dimensions, isEnabled: true, embeddingModuleName: module, embeddingModel: model };
  if (hybridSearch) body.hybridSearch = hybridSearch;
  const response = await ctx.client.post('/api/admin/rag/collections', body, { expect: 201 });
  const collection = response.json;
  ctx.defer(`delete collection ${name}`, () => ctx.client.del(`/api/admin/rag/collections/${collection.id}`), { scenario });
  return collection;
}

/** Uploads a text as a file through the upload route. Returns { status, doc, error }. */
export async function uploadDocument(ctx, collectionId, { fileName, title, content, contentType = 'text/markdown', tags = '', replace = false, importance = 3, fields = {} }) {
  const form = new FormData();
  form.append('File', new Blob([content], { type: contentType }), fileName);
  form.append('Title', title);
  form.append('Importance', String(importance));
  // Further form fields of the upload route: PolicyId, Strategy, MaxTokensPerChunk, OverlapTokens, SemanticBreakpointPercentile.
  for (const [key, value] of Object.entries(fields)) form.append(key, String(value));
  if (tags) form.append('Tags', tags);
  const response = await ctx.client.request('POST', `/api/admin/rag/collections/${collectionId}/documents/upload${replace ? '?replace=true' : ''}`, { form, timeoutMs: 300_000 });
  return { status: response.status, doc: response.ok ? response.json : null, error: response.ok ? null : (response.json?.message ?? response.json?.detail ?? response.text.slice(0, 300)), response };
}

export async function listDocuments(ctx, collectionId) {
  return (await ctx.client.get(`/api/admin/rag/collections/${collectionId}/documents`, { expect: 200 })).json ?? [];
}

/** Polls until no document is Processing (or the timeout). Returns { docs, ready, failed, processing, chunks }. */
export async function waitIndexed(ctx, collectionId, { timeoutMs = 600_000, expected = null } = {}) {
  const started = Date.now();
  let docs = [];
  while (Date.now() - started < timeoutMs) {
    docs = await listDocuments(ctx, collectionId);
    const processing = docs.filter((doc) => doc.status === 'Processing' || doc.status === 'Deleting');
    if (processing.length === 0 && (expected == null || docs.length >= expected)) break;
    await sleep(2000);
  }
  const ready = docs.filter((doc) => doc.status === 'Ready');
  return {
    docs,
    ready,
    failed: docs.filter((doc) => doc.status === 'Failed'),
    processing: docs.filter((doc) => doc.status === 'Processing' || doc.status === 'Deleting'),
    chunks: ready.reduce((sum, doc) => sum + (doc.chunkCount ?? 0), 0),
    ms: Date.now() - started
  };
}

export async function searchCollection(ctx, collectionId, query, limit = 5, { explain = false } = {}) {
  const response = await ctx.client.post(`/api/admin/rag/collections/${collectionId}/search${explain ? '?explain=true' : ''}`, { query, limit });
  // With explain=true a host answers { results, summary }; an older one ignores it and answers the list.
  const results = Array.isArray(response.json) ? response.json : Array.isArray(response.json?.results) ? response.json.results : [];
  return { status: response.status, results, summary: response.json?.summary ?? null, error: response.ok ? null : (response.json?.message ?? response.text.slice(0, 200)) };
}

/** The source (document title, a repo path in the corpus collection) of each result, in rank order. */
export const sourcesOf = (results) => results.map((result) => result.metadata?.title ?? result.metadata?.fileName ?? '');

/**
 * Finds the real vector size of an embedding module: a throwaway collection with a wrong size and one tiny document
 * makes the embedding check name both sizes ("returned N dimensions but collection expects M"). Returns
 * { dimensions, message } or { error } when the embedder cannot be used (no key, no embedding generator).
 * The throwaway collection (deliberately sized 7) is deleted at once, with or without --keep, so it never stays on the host,
 * and the answer is remembered for the module and model during the run (one probe, not one per scenario).
 */
export async function probeEmbedding(ctx, module, { model = null } = {}) {
  ctx.probeCache ??= new Map();
  const cacheKey = `${module}|${model ?? ''}`;
  if (ctx.probeCache.has(cacheKey)) return ctx.probeCache.get(cacheKey);
  const result = await probeEmbeddingOnce(ctx, module, model);
  if (!result.error) ctx.probeCache.set(cacheKey, result);
  return result;
}

async function probeEmbeddingOnce(ctx, module, model) {
  const wrong = 7; // deliberately wrong: the size check names the real one
  const name = `lari-demo-tmp-probe-${module}`.slice(0, 60);
  await removeCollectionNamed(ctx, name);
  const created = await ctx.client.post('/api/admin/rag/collections', { name, description: 'Real-world validation probe: measures the embedding size. Deleted at once.', embeddingDimensions: wrong, isEnabled: true, embeddingModuleName: module, embeddingModel: model }, { expect: 201 });
  const collection = created.json;
  try {
    const upload = await uploadDocument(ctx, collection.id, { fileName: 'probe.txt', title: 'probe', content: 'The cat sat on the warm windowsill and purred.', contentType: 'text/plain' });
    let message = upload.error ?? '';
    if (upload.doc?.status === 'Failed') message = upload.doc.error ?? '';
    if (upload.doc && upload.doc.status !== 'Failed' && upload.doc.status !== 'Processing') return { error: `a collection of ${wrong} dimensions accepted the embedding (the size check did not fire)` };
    if (upload.doc?.status === 'Processing') {
      const done = await waitIndexed(ctx, collection.id, { timeoutMs: 60_000 });
      message = done.failed[0]?.error ?? '';
    }
    const match = /returned (\d+) dimensions/i.exec(message) ?? /(\d+)-dimensional/i.exec(message);
    if (!match) return { error: message || `HTTP ${upload.status}` };
    return { dimensions: Number(match[1]), message };
  } finally {
    await ctx.client.del(`/api/admin/rag/collections/${collection.id}`).catch(() => {});
  }
}
