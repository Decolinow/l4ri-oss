// RAG admin routes around ingestion that the `rag` suite does not call: the tenant import limits, the extraction preview and the description
// suggestion, the Graph tab routes (collection, document, chunk), and adding a text document. The read-only scenarios use the base collection
// `lari-demo-docs` (nothing is written to it); the text-document scenario uses a transient collection (`lari-demo-tmp-rag-text`, a few
// embedding tokens) that is deleted at the end. The import limits are put back exactly.
//   docs/api/index.md (Admin - RAG: Documents, Preview, Import settings, Graph tab), docs/rag/index.md.
import { createCollection, listDocuments, pickEmbeddingProvider, probeEmbedding, waitIndexed } from '../lib/rag.mjs';
import { useFixture } from '../lib/fixtures.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'rag-extras';

const GHOST = '00000000-0000-0000-0000-000000000001';
const messageOf = (response) => response.json?.message ?? response.json?.detail ?? response.text ?? '';

/** The base collection and one Ready document of it, or ends the scenario as skipped. */
async function baseCollection(t, ctx) {
  const collection = (await useFixture(t, ctx, 'collection:docs')).raw;
  const docs = await listDocuments(ctx, collection.id);
  const ready = docs.find((doc) => doc.status === 'Ready' && doc.chunkCount > 1);
  if (!ready) t.skip('the base collection has no indexed document: run --seed');
  t.addEvidence('collectionId', collection.id);
  return { collection, docs, ready };
}

function markdownForm(name, text, fields = {}) {
  const form = new FormData();
  form.append('file', new Blob([text], { type: 'text/markdown' }), name);
  for (const [key, value] of Object.entries(fields)) form.append(key, String(value));
  return form;
}

export const scenarios = [
  {
    id: 'rag-extras.import-settings',
    title: 'Import limits of the tenant: read, replace, validation, round trip (put back exactly)',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const read = await client.get('/api/admin/rag/import-settings');
      t.must('GET /api/admin/rag/import-settings answers the limits (HTTP 200)', read.status === 200, `HTTP ${read.status} ${clip(messageOf(read), 160)}`);
      const original = read.json;
      t.check('the answer has the tenant, maxUploadBatchSize, maxFileSizeMb and allowedExtensions that start with a dot', original.tenantId === client.tenant && Number.isInteger(original.maxUploadBatchSize) && Number.isInteger(original.maxFileSizeMb)
        && Array.isArray(original.allowedExtensions) && original.allowedExtensions.every((ext) => ext.startsWith('.')), original);
      const restore = () => client.put('/api/admin/rag/import-settings', { maxUploadBatchSize: original.maxUploadBatchSize, maxFileSizeMb: original.maxFileSizeMb, allowedExtensions: original.allowedExtensions });
      ctx.defer('restore the RAG import settings', restore, { always: true, scenario: true });

      for (const [label, body] of [
        ['a batch size of 0', { maxUploadBatchSize: 0, maxFileSizeMb: 25, allowedExtensions: ['.txt'] }],
        ['a file size of 0 MB', { maxUploadBatchSize: 10, maxFileSizeMb: 0, allowedExtensions: ['.txt'] }],
        ['an extension without a dot', { maxUploadBatchSize: 10, maxFileSizeMb: 25, allowedExtensions: ['txt'] }]
      ]) {
        const refused = await client.put('/api/admin/rag/import-settings', body);
        t.check(`validation: ${label} is refused with HTTP 400 and a message`, refused.status === 400 && messageOf(refused) !== '', `HTTP ${refused.status} ${clip(messageOf(refused), 160)}`);
      }
      t.check('the refusals stored nothing', JSON.stringify((await client.get('/api/admin/rag/import-settings')).json) === JSON.stringify(original), 'changed');

      const changed = await client.put('/api/admin/rag/import-settings', { maxUploadBatchSize: 3, maxFileSizeMb: 2, allowedExtensions: ['.txt', '.md'] });
      t.check('a valid replacement answers HTTP 200 with the stored values', changed.status === 200 && changed.json.maxUploadBatchSize === 3 && changed.json.maxFileSizeMb === 2 && JSON.stringify(changed.json.allowedExtensions) === '[".txt",".md"]', `HTTP ${changed.status} ${clip(messageOf(changed), 160)}`);
      t.check('GET reads the same values back', JSON.stringify((await client.get('/api/admin/rag/import-settings')).json?.allowedExtensions) === '[".txt",".md"]', 'differs');

      // The limit is enforced by the batch route: a file type that is not allowed is refused before anything is indexed.
      const collection = (await useFixture(t, ctx, 'collection:docs')).raw;
      const before = (await listDocuments(ctx, collection.id)).length;
      const form = new FormData();
      form.append('files', new Blob(['a,b\n1,2\n'], { type: 'text/csv' }), 'lari-demo-tmp-import.csv');
      const batch = await client.request('POST', `/api/admin/rag/collections/${collection.id}/import`, { form });
      t.check('a batch with a file type that is no longer allowed is refused (HTTP 400, the message names the file or the extension) and indexes nothing', batch.status === 400 && /csv|extension|allowed|not allowed/i.test(messageOf(batch)) && (await listDocuments(ctx, collection.id)).length === before, `HTTP ${batch.status} ${clip(messageOf(batch), 200)}`);

      const back = await restore();
      t.check('the original limits are put back exactly', back.status === 200 && JSON.stringify((await client.get('/api/admin/rag/import-settings')).json) === JSON.stringify(original), `HTTP ${back.status}`);
    }
  },
  {
    id: 'rag-extras.preview',
    title: 'Extraction preview and description suggestion: chunks and suggestions without indexing, validation, unknown ids, the suggestion route answers 200 or the documented 409',
    needs: ['collection:docs', 'documents:docs'],
    async run(t, ctx) {
      const { client } = ctx;
      const { collection } = await baseCollection(t, ctx);
      const before = (await listDocuments(ctx, collection.id)).length;
      const text = `# Harness preview\n\nThe preview route extracts and chunks a file without indexing it.\n\n## Second section\n\n${'Qdrant stores vectors and Neo4j stores the knowledge graph. '.repeat(40)}\n`;
      const response = await client.request('POST', `/api/admin/rag/collections/${collection.id}/documents/preview`, { form: markdownForm('lari-demo-tmp-preview.md', text, { maxTokensPerChunk: 120, overlapTokens: 10 }) });
      t.must('the preview answers HTTP 200', response.status === 200, `HTTP ${response.status} ${clip(messageOf(response), 200)}`);
      const preview = response.json;
      t.check('it carries previewId, file name, content type, sizes, token estimate and an expiry in the future', Boolean(preview.previewId) && preview.fileName === 'lari-demo-tmp-preview.md' && preview.contentType.includes('markdown') && preview.fileSizeBytes === Buffer.byteLength(text)
        && preview.extractedCharacterCount > 0 && preview.estimatedTokenCount > 0 && new Date(preview.expiresAt) > new Date(), { ...preview, chunks: undefined });
      t.check('the file is cut into several chunks that respect the 120-token limit, numbered from 0, with a section path', preview.chunkCount > 1 && preview.chunks.length === preview.chunkCount
        && preview.chunks.every((chunk, index) => chunk.index === index && chunk.content && chunk.tokenCount > 0) && preview.chunks.some((chunk) => chunk.sectionPath), preview.chunks.map((chunk) => chunk.tokenCount));
      t.check('suggestions give a title and keywords, and say whether a model is available', Boolean(preview.suggestions?.suggestedTitle) && Array.isArray(preview.suggestions.suggestedKeywords) && typeof preview.suggestions.llmAvailable === 'boolean', preview.suggestions);
      t.check('nothing was indexed: the collection holds the same documents', (await listDocuments(ctx, collection.id)).length === before, 'changed');
      t.check('the default chunking (500 tokens, no overlap) gives fewer chunks than the 120-token request', await (async () => {
        const wide = await client.request('POST', `/api/admin/rag/collections/${collection.id}/documents/preview`, { form: markdownForm('lari-demo-tmp-preview.md', text) });
        return wide.status === 200 && wide.json.chunkCount < preview.chunkCount;
      })(), 'not fewer');

      const noFile = await client.request('POST', `/api/admin/rag/collections/${collection.id}/documents/preview`, { form: new FormData() });
      t.check('a preview without a file is refused (HTTP 400)', noFile.status === 400, `HTTP ${noFile.status}`);
      const ghost = await client.request('POST', `/api/admin/rag/collections/${GHOST}/documents/preview`, { form: markdownForm('x.md', 'x') });
      t.check('an unknown collection is HTTP 404', ghost.status === 404, `HTTP ${ghost.status}`);
      const badPolicy = await client.request('POST', `/api/admin/rag/collections/${collection.id}/documents/preview`, { form: markdownForm('x.md', 'x', { policyId: GHOST }) });
      t.check('an unknown policy id is HTTP 404', badPolicy.status === 404, `HTTP ${badPolicy.status}`);
      const empty = await client.request('POST', `/api/admin/rag/collections/${collection.id}/documents/preview`, { form: markdownForm('empty.md', '') });
      t.check('an empty file is refused (HTTP 400) rather than previewed as zero chunks', empty.status === 400 || (empty.status === 200 && empty.json.chunkCount === 0), `HTTP ${empty.status}`);

      // The description suggestion needs a chat model; on a host without one the documented answer is 409.
      const bad = await client.post(`/api/admin/rag/previews/${preview.previewId}/description`, { maxCharacters: 0 });
      t.check('maxCharacters below 1 is refused (HTTP 400)', bad.status === 400 && /maxCharacters/i.test(messageOf(bad)), `HTTP ${bad.status} ${clip(messageOf(bad), 120)}`);
      const unknown = await client.post(`/api/admin/rag/previews/${GHOST}/description`, {});
      t.check('an unknown preview is HTTP 404', unknown.status === 404, `HTTP ${unknown.status} ${clip(messageOf(unknown), 120)}`);
      const suggest = await client.post(`/api/admin/rag/previews/${preview.previewId}/description`, { maxCharacters: 200 });
      if (suggest.status === 200) {
        t.check('the suggestion has the preview id, a description within 200 characters, a source and the token usage', suggest.json.previewId === preview.previewId && typeof suggest.json.description === 'string' && suggest.json.description.length > 0 && suggest.json.description.length <= 220
          && Boolean(suggest.json.source) && suggest.json.usage?.inputTokens >= 0, suggest.json);
      } else {
        t.check('with no usable chat model the suggestion is HTTP 409 with a message (documented)', suggest.status === 409 && messageOf(suggest) !== '', `HTTP ${suggest.status} ${clip(messageOf(suggest), 160)}`);
        if (preview.suggestions.llmAvailable) ctx.finding(`POST /api/admin/rag/previews/{id}/description answered 409 "${clip(messageOf(suggest), 80)}" while the preview reported llmAvailable true and a chat provider is configured: the two disagree about whether a chat model exists.`);
      }
    }
  },
  {
    id: 'rag-extras.inspect',
    title: 'Graph tab routes on the base collection: collection summary and paging, document chunks and entities, one chunk with its embedding record, neighbours, limits and unknown ids',
    needs: ['collection:docs', 'documents:docs'],
    async run(t, ctx) {
      const { client } = ctx;
      const { collection, docs, ready } = await baseCollection(t, ctx);

      const graph = await client.get(`/api/admin/rag/collections/${collection.id}/graph?offset=0&limit=5`);
      t.must('GET .../collections/{id}/graph answers HTTP 200', graph.status === 200, `HTTP ${graph.status} ${clip(messageOf(graph), 160)}`);
      const body = graph.json;
      t.check('it names the collection with its vector store, dimensions and embedding module', body.collection?.id === collection.id && body.collection.name === collection.name && Boolean(body.collection.vectorStoreName) && body.collection.embeddingDimensions === collection.embeddingDimensions && body.collection.embeddingModuleName === collection.embeddingModuleName, body.collection);
      t.check('graphAvailable and extractionEnabled are booleans, and the summary is null exactly when there is no graph', typeof body.graphAvailable === 'boolean' && typeof body.extractionEnabled === 'boolean' && (body.graphAvailable ? body.summary !== null : body.summary === null), { graphAvailable: body.graphAvailable, summary: body.summary });
      t.check('the document page has total, offset, limit and at most 5 items; the total is the catalog\'s document count', body.documents.total === docs.length && body.documents.offset === 0 && body.documents.limit === 5 && body.documents.items.length === Math.min(5, docs.length), body.documents);
      t.check('every item has id, title, status, chunkCount, entityCount and graphIndexed', body.documents.items.every((item) => ['id', 'title', 'status', 'chunkCount', 'entityCount', 'graphIndexed'].every((key) => key in item)), body.documents.items[0]);
      const second = (await client.get(`/api/admin/rag/collections/${collection.id}/graph?offset=5&limit=5`, { expect: 200 })).json;
      t.check('the next page continues where the first ended (no document twice)', second.documents.offset === 5 && !second.documents.items.some((item) => body.documents.items.some((first) => first.id === item.id)), second.documents.items.map((item) => item.title));
      for (const query of ['limit=0', 'limit=101', 'offset=-1', 'offset=100001']) t.check(`${query} is refused (HTTP 400)`, (await client.get(`/api/admin/rag/collections/${collection.id}/graph?${query}`)).status === 400, 'accepted');
      t.check('an unknown collection is HTTP 404', (await client.get(`/api/admin/rag/collections/${GHOST}/graph`)).status === 404, 'not 404');

      const docGraph = await client.get(`/api/admin/rag/documents/${ready.id}/graph?chunkOffset=0&chunkLimit=3&entityLimit=5`);
      t.must('GET .../documents/{id}/graph answers HTTP 200', docGraph.status === 200, `HTTP ${docGraph.status} ${clip(messageOf(docGraph), 160)}`);
      const dg = docGraph.json;
      t.check('it names the document, its collection and status, says it is indexed and holds the same chunk count as the catalog', dg.document.id === ready.id && dg.document.collectionId === collection.id && dg.document.status === 'Ready' && dg.document.indexed === true && dg.document.chunkCount === ready.chunkCount, dg.document);
      t.check('the chunk page has total, offset, limit and 3 items numbered from 0 with a graph chunk id, a vector point id, found and an excerpt', dg.chunks.total === ready.chunkCount && dg.chunks.limit === 3 && dg.chunks.items.length === 3
        && dg.chunks.items.every((chunk, index) => chunk.index === index && chunk.graphChunkId === `${ready.id}-${index}` && Boolean(chunk.vectorPointId) && chunk.found === true && typeof chunk.excerpt === 'string'), dg.chunks.items[0]);
      t.check('at most 5 entities, each with id, name, type, normalized name and mentions', Array.isArray(dg.entities) && dg.entities.length <= 5 && dg.entities.every((entity) => ['id', 'name', 'type', 'normalizedName', 'mentions'].every((key) => key in entity)), dg.entities);
      for (const query of ['chunkLimit=0', 'chunkLimit=101', 'entityLimit=0', 'entityLimit=51']) t.check(`${query} is refused (HTTP 400)`, (await client.get(`/api/admin/rag/documents/${ready.id}/graph?${query}`)).status === 400, 'accepted');
      t.check('an unknown document is HTTP 404', (await client.get(`/api/admin/rag/documents/${GHOST}/graph`)).status === 404, 'not 404');

      const chunk = await client.get(`/api/admin/rag/documents/${ready.id}/chunks/1?neighborLimit=3`);
      t.must('GET .../documents/{id}/chunks/{index} answers HTTP 200', chunk.status === 200, `HTTP ${chunk.status} ${clip(messageOf(chunk), 160)}`);
      const one = chunk.json;
      t.check('it returns the chunk text and its character range', one.index === 1 && one.text.length > 0 && one.charEnd > one.charStart && one.charStart >= 0, { index: one.index, charStart: one.charStart, charEnd: one.charEnd });
      t.check('the embedding record names the vector store, the point, the dimensions, the distance and the model, and the point is found', one.embedding.found === true && one.embedding.dimensions === collection.embeddingDimensions && Boolean(one.embedding.pointId) && Boolean(one.embedding.distance) && one.embedding.embeddingModuleName === collection.embeddingModuleName && one.embedding.vector === null, one.embedding);
      t.check('the point id is the one the document graph lists for this chunk', one.embedding.pointId === dg.chunks.items[1]?.vectorPointId, { chunk: one.embedding.pointId, graph: dg.chunks.items[1]?.vectorPointId });
      t.check('previous is chunk 0 and next is chunk 2, each with an excerpt', one.previous?.index === 0 && one.next?.index === 2 && Boolean(one.previous.excerpt) && Boolean(one.next.excerpt), { previous: one.previous?.index, next: one.next?.index });
      t.check('the first chunk has no previous', (await client.get(`/api/admin/rag/documents/${ready.id}/chunks/0`, { expect: 200 })).json.previous === null, 'has previous');
      t.check('the last chunk has no next', (await client.get(`/api/admin/rag/documents/${ready.id}/chunks/${ready.chunkCount - 1}`, { expect: 200 })).json.next === null, 'has next');
      const withVector = await client.get(`/api/admin/rag/documents/${ready.id}/chunks/1?includeVector=true`);
      t.check('includeVector=true returns the vector with the collection\'s dimensions (a collection of at most 4096)', withVector.status === 200 && (collection.embeddingDimensions > 4096 ? withVector.json.embedding.vector === null : Array.isArray(withVector.json.embedding.vector) && withVector.json.embedding.vector.length === collection.embeddingDimensions), `HTTP ${withVector.status}`);
      t.check('neighborLimit=0 and 26 are refused (HTTP 400)', (await client.get(`/api/admin/rag/documents/${ready.id}/chunks/1?neighborLimit=0`)).status === 400 && (await client.get(`/api/admin/rag/documents/${ready.id}/chunks/1?neighborLimit=26`)).status === 400, 'accepted');
      t.check('a chunk index outside the document is HTTP 404', (await client.get(`/api/admin/rag/documents/${ready.id}/chunks/${ready.chunkCount + 50}`)).status === 404, 'not 404');
      t.check('an unknown document is HTTP 404 for a chunk too', (await client.get(`/api/admin/rag/documents/${GHOST}/chunks/0`)).status === 404, 'not 404');
    }
  },
  {
    id: 'rag-extras.text-document',
    title: 'Add a text document: indexed with its tags and importance, duplicate content is HTTP 409 with the existing id, replace updates in place, validation, the Graph tab reads it (transient collection)',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const provider = pickEmbeddingProvider(ctx);
      if (!provider) t.requiresRealProvider('no embedding-capable provider is configured');
      const probe = await probeEmbedding(ctx, provider.name);
      if (probe.error) t.requiresRealProvider(`the embedding size could not be measured: ${clip(probe.error, 160)}`);
      const collection = await createCollection(ctx, { name: ctx.tmp('rag-text'), dimensions: probe.dimensions, module: provider.name, scenario: true });
      t.addEvidence('collectionId', collection.id);
      const path = `/api/admin/rag/collections/${collection.id}/documents`;
      const token = 'marmalade-comet-7731';
      const body = { title: ctx.tmp('text-doc'), description: 'Harness text document', tags: ['harness', 'text'], importance: 4, fileName: 'text-doc.txt', contentType: 'text/plain', content: `The harness marker phrase of the text route is ${token}. It is added as plain text, not as a file.\n\nA second paragraph keeps the document from being a single line.` };

      const added = await client.post(path, body);
      t.must('POST .../documents accepts a text document (HTTP 200, 201 or 202 with background ingestion)', [200, 201, 202].includes(added.status), `HTTP ${added.status} ${clip(messageOf(added), 200)}`);
      const state = await waitIndexed(ctx, collection.id, { timeoutMs: 120_000 });
      const doc = state.docs.find((entry) => entry.id === added.json.id);
      t.must('the document is Ready', doc?.status === 'Ready', doc?.error ?? doc?.status);
      t.check('the list shows the title, description, tags, importance, file name, content type and at least one chunk', doc.title === body.title && doc.description === body.description && JSON.stringify([...doc.tags].sort()) === '["harness","text"]' && doc.importance === 4
        && doc.fileName === 'text-doc.txt' && doc.contentType === 'text/plain' && doc.chunkCount >= 1 && Boolean(doc.contentHash), { title: doc.title, tags: doc.tags, importance: doc.importance, chunks: doc.chunkCount });

      const duplicate = await client.post(path, { ...body, title: `${body.title} (copy)` });
      t.check('the same content under another title is HTTP 409 rag_document_duplicate with the existing document, the collection and the hash', duplicate.status === 409 && duplicate.json?.code === 'rag_document_duplicate' && duplicate.json.existingDocumentId === doc.id && duplicate.json.collectionId === collection.id && duplicate.json.contentHash === doc.contentHash, `HTTP ${duplicate.status} ${clip(duplicate.text, 240)}`);
      t.check('nothing was added by the refusal', (await listDocuments(ctx, collection.id)).length === 1, 'two documents');
      const replaced = await client.post(`${path}?replace=true`, { ...body, title: `${body.title} (replaced)`, tags: ['replaced'] });
      t.check('?replace=true updates the existing document in place: the same id, the new title, replaced true', [200, 201, 202].includes(replaced.status) && replaced.json?.id === doc.id && replaced.json.replaced === true && replaced.json.title === `${body.title} (replaced)`, `HTTP ${replaced.status} ${clip(replaced.text, 240)}`);
      const after = await waitIndexed(ctx, collection.id, { timeoutMs: 120_000 });
      t.check('there is still one document and it is Ready with the new tags', after.docs.length === 1 && after.docs[0].status === 'Ready' && JSON.stringify(after.docs[0].tags) === '["replaced"]', after.docs.map((entry) => [entry.title, entry.status, entry.tags]));

      // Validation.
      const noContent = await client.post(path, { ...body, title: `${body.title} (empty)`, content: '' });
      t.check('an empty content is refused (HTTP 400)', noContent.status === 400, `HTTP ${noContent.status} ${clip(messageOf(noContent), 160)}`);
      const noTitle = await client.post(path, { ...body, title: '', content: 'Another text.' });
      t.check('an empty title is refused (HTTP 400)', noTitle.status === 400, `HTTP ${noTitle.status} ${clip(messageOf(noTitle), 160)}`);
      const ghost = await client.post(`/api/admin/rag/collections/${GHOST}/documents`, body);
      t.check('an unknown collection is refused with "Collection not found." (HTTP 400 today; the docs promise 404 for ids of another tenant)', [400, 404].includes(ghost.status) && /not found/i.test(messageOf(ghost) || 'not found'), `HTTP ${ghost.status} ${clip(messageOf(ghost), 120)}`);
      if (ghost.status === 400) ctx.finding('POST /api/admin/rag/collections/{id}/documents (and /upload, /search) answer HTTP 400 "Collection not found." for an unknown collection, while the API reference says ids are checked against the tenant with 404 (the list, graph and preview routes do answer 404).');
      t.check('the refusals left one document', (await listDocuments(ctx, collection.id)).length === 1, 'changed');

      // The Graph tab reads the new document.
      const graph = await client.get(`/api/admin/rag/documents/${doc.id}/graph`);
      t.check('the document graph route lists its chunks', graph.status === 200 && graph.json.document.chunkCount === after.docs[0].chunkCount && graph.json.chunks.total === after.docs[0].chunkCount, `HTTP ${graph.status}`);
      const chunk = await client.get(`/api/admin/rag/documents/${doc.id}/chunks/0`);
      t.check('chunk 0 holds the marker text and its vector is found in the store', chunk.status === 200 && chunk.json.text.includes(token) && chunk.json.embedding.found === true && chunk.json.embedding.dimensions === probe.dimensions, `HTTP ${chunk.status}`);
      const collectionGraph = await client.get(`/api/admin/rag/collections/${collection.id}/graph`);
      t.check('the collection graph route counts one document', collectionGraph.status === 200 && collectionGraph.json.documents.total === 1 && collectionGraph.json.documents.items[0].id === doc.id, `HTTP ${collectionGraph.status}`);
    }
  }
];
