// RAG: the library's own documentation (corpus/rag-files.json) lives in the base collection lari-demo-docs (registered once by the seed
// engine through the real upload route; a run uploads only what is missing, failed or changed), then the gold questions measure
// retrieval (hit@5 through the search endpoint) and answers (key facts, negative cases, citations) of the docs assistant, an agent of the
// base data bound to the collection. Every scenario ensures its own base data and runs alone. The scenarios whose subject is ingestion
// (ingest, delete-document, reingest) work on a SMALL transient collection (lari-demo-tmp-...) with one or two documents.
//
// Thresholds (real embedding provider and chat model; an offline dry run only reports the numbers):
//   retrieval hit@5: overall >= 0.80, direct >= 0.85, numeric >= 0.75, multi-hop (any expected source) >= 0.70, citation >= 0.80
//   answers: key-fact match >= 0.75 over the answerable questions, negative questions >= 0.80 (the agent says it does not know),
//            citations (the answer names an expected source file) >= 0.70
import { forbiddenInCorpus, loadCorpus, readCorpusFile } from '../lib/corpus.mjs';
import { COLLECTION_HYBRID } from '../fixtures/manifest.mjs';
import { useFixture } from '../lib/fixtures.mjs';
import { createCollection, listDocuments, pickEmbeddingProvider, probeEmbedding, searchCollection, sourcesOf, uploadDocument, waitIndexed } from '../lib/rag.mjs';
import { eventsOfType, outputText, startRun, toolCalls, usageOf, waitForRun } from '../lib/runs.mjs';
import { hasFact, sleep } from '../lib/util.mjs';

export const suite = 'rag';

export const THRESHOLDS = {
  retrieval: { overall: 0.8, direct: 0.85, numeric: 0.75, 'multi-hop': 0.7, citation: 0.8 },
  answers: { facts: 0.75, negative: 0.8, citations: 0.7 }
};

const S = { ready: false };
const corpus = loadCorpus();
const answerable = corpus.questions.filter((question) => question.difficulty !== 'negative');

/** The base collection with its documents (registered by the seed engine, ensured by the run before the scenarios start). */
async function base(t, ctx) {
  const collection = await useFixture(t, ctx, 'collection:docs');
  const documents = await useFixture(t, ctx, 'documents:docs');
  S.collection = collection.raw;
  S.indexed = (documents.ready ?? 0) >= Math.ceil(corpus.files.length * 0.9);
  if (!S.indexed) t.skip(`the base corpus is not indexed (${documents.ready ?? 0}/${corpus.files.length} documents ready): run --seed`);
  t.addEvidence('collectionId', collection.id);
}

/** A small TRANSIENT collection for the scenarios whose subject is ingestion (named lari-demo-tmp-<suffix>, deleted at the end of the scenario). */
async function transientCollection(t, ctx, suffix) {
  const provider = pickEmbeddingProvider(ctx);
  if (!provider) t.requiresRealProvider(ctx.args['embedding-module'] ? `the embedding module '${ctx.args['embedding-module']}' is not configured` : 'no embedding-capable provider is configured (OpenRouter or Google Gemini with a key)');
  const probe = await probeEmbedding(ctx, provider.name);
  if (probe.error) {
    if (/no embedding generator/i.test(probe.error)) t.requiresRealProvider(`the host has no embedding generator for '${provider.name}': ${probe.error.slice(0, 160)}`);
    t.must('the embedding size could be measured', false, probe.error);
  }
  const collection = await createCollection(ctx, { name: ctx.tmp(suffix), dimensions: probe.dimensions, module: provider.name, scenario: true });
  t.addEvidence('collectionId', collection.id);
  return collection;
}

async function putCollection(ctx, hybridSearch) {
  const body = {
    name: S.collection.name,
    description: S.collection.description,
    embeddingDimensions: S.collection.embeddingDimensions,
    isEnabled: true,
    hybridSearch,
    queryLogEnabled: S.collection.queryLogEnabled,
    embeddingModuleName: S.collection.embeddingModuleName,
    embeddingModel: S.collection.embeddingModel
  };
  return ctx.client.put(`/api/admin/rag/collections/${S.collection.id}`, body);
}

async function hitRate(ctx, questions, limit = 5) {
  let hits = 0;
  const detail = [];
  for (const question of questions) {
    const { results, error } = await searchCollection(ctx, S.collection.id, question.question, limit);
    const sources = sourcesOf(results);
    const hit = sources.some((source) => question.sources.includes(source));
    if (hit) hits++;
    detail.push({ id: question.id, hit, error, sources });
  }
  return { rate: hits / questions.length, hits, total: questions.length, detail };
}

export const scenarios = [
  {
    id: 'rag.setup',
    title: 'Embedding module, real vector size, the base collection lari-demo-docs, vector store',
    needs: ['collection:docs'],
    async run(t, ctx) {
      const provider = pickEmbeddingProvider(ctx);
      if (!provider) t.requiresRealProvider(ctx.args['embedding-module'] ? `the embedding module '${ctx.args['embedding-module']}' is not configured` : 'no embedding-capable provider is configured (OpenRouter or Google Gemini with a key)');
      S.provider = provider;
      const leaked = forbiddenInCorpus();
      t.check('the corpus files carry nothing private (no paths of a machine, no private repository link, no key shapes)', leaked.length === 0, leaked);
      // The size probe runs once per run (a tiny text, a throwaway collection deleted at once); the base collection itself was
      // measured when it was registered.
      const probe = await probeEmbedding(ctx, provider.name);
      if (probe.error) {
        // Without an embedder the host says so with a 400 (the offline provider has none in older builds).
        if (/no embedding generator/i.test(probe.error)) t.requiresRealProvider(`the host has no embedding generator for '${provider.name}': ${probe.error.slice(0, 160)}`);
        t.must('the embedding size could be measured', false, probe.error);
      }
      S.dimensions = probe.dimensions;
      t.metric('embeddingModule', provider.name);
      t.metric('embeddingDimensions', probe.dimensions);
      t.check('the dimension mismatch error names both sizes', new RegExp(`returned ${probe.dimensions} dimensions`).test(probe.message) && /expects 7/.test(probe.message), probe.message);
      const collection = (await useFixture(t, ctx, 'collection:docs')).raw;
      S.collection = collection;
      t.addEvidence('collectionId', collection.id);
      t.metric('collection', { id: collection.id, name: collection.name, embeddingModule: collection.embeddingModuleName, embeddingDimensions: collection.embeddingDimensions });
      t.check('the collection size equals the embedding size', collection.embeddingDimensions === probe.dimensions, collection);
      t.check('the collection has a vector store name', Boolean(collection.vectorStoreName), collection.vectorStoreName);
      const vector = (await ctx.client.get('/api/admin/modules/active-vector-store', { expect: 200 })).json;
      let active = String(vector?.active?.name ?? vector?.active ?? '');
      if (!active) {
        // No explicit choice: the host uses the first enabled vector store.
        const modules = (await ctx.client.get('/api/admin/modules', { expect: 200 })).json ?? [];
        active = modules.filter((module) => module.category === 'VectorStorage' && module.isEnabled).map((module) => module.name)[0] ?? '';
      }
      t.metric('activeVectorStore', active || null);
      if (ctx.offline && !/qdrant/i.test(active)) t.skipCheck('the active vector store is Qdrant', 'dry run without Qdrant');
      else t.check('the active vector store is Qdrant', /qdrant/i.test(active), JSON.stringify(vector?.active));
      S.ready = true;
    }
  },
  {
    id: 'rag.ingest',
    title: 'The documentation corpus is registered and indexed (base collection), and the ingestion path works on a small transient collection',
    needs: ['collection:docs', 'documents:docs'],
    async run(t, ctx) {
      await base(t, ctx);
      // The base collection: the seed engine uploads only the documents that are missing, failed or changed (their hash is a tag).
      const counts = ctx.fixtures.results.get('documents:docs')?.live?.counts ?? {};
      const state = await waitIndexed(ctx, S.collection.id, { timeoutMs: 120_000, expected: corpus.files.length });
      const corpusDocs = state.docs.filter((doc) => (doc.tags ?? []).includes('corpus'));
      t.metric('files', corpus.files.length);
      t.metric('ready', state.ready.length);
      t.metric('chunks', state.chunks);
      t.metric('uploadedThisRun', (counts.uploaded ?? 0) + (counts.replaced ?? 0));
      t.metric('unchangedDocuments', counts.unchanged ?? 0);
      t.metric('failed', state.failed.map((doc) => ({ title: doc.title, error: doc.error })));
      t.metric('chunksPerDocument', Object.fromEntries(state.ready.map((doc) => [doc.title, doc.chunkCount])));
      t.check('every corpus file is registered in the base collection', corpus.files.every((file) => corpusDocs.some((doc) => doc.title === file)), corpus.files.filter((file) => !corpusDocs.some((doc) => doc.title === file)));
      t.check('every document is Ready', state.ready.length >= corpus.files.length, `${state.failed.length} failed, ${state.processing.length} still processing: ${state.failed.slice(0, 3).map((doc) => `${doc.title}: ${doc.error}`).join(' | ')}`);
      t.check('every ready document has at least one chunk', state.ready.every((doc) => doc.chunkCount > 0), state.ready.filter((doc) => !(doc.chunkCount > 0)).map((doc) => doc.title));
      t.check('no corpus file is registered twice (no duplicates)', new Set(corpusDocs.map((doc) => doc.title)).size === corpusDocs.length, corpusDocs.map((doc) => doc.title));
      S.indexed = state.ready.length >= Math.ceil(corpus.files.length * 0.9);
      S.docs = state.docs;
      if (!S.indexed) t.must('at least 90% of the corpus is indexed (later scenarios need it)', false, `${state.ready.length}/${corpus.files.length}`);

      // The ingestion path itself (upload route, indexing, chunks) is exercised on a SMALL transient collection: two files.
      const collection = await transientCollection(t, ctx, 'rag-ingest');
      const started = Date.now();
      const files = corpus.files.slice(0, 2);
      const uploads = [];
      for (const file of files) uploads.push({ file, upload: await uploadDocument(ctx, collection.id, { fileName: file.split('/').pop(), title: file, content: readCorpusFile(file), tags: 'corpus' }) });
      t.check('every file of the small ingestion was accepted by the upload route (HTTP 201 or 202)', uploads.every(({ upload }) => upload.doc && (upload.status === 201 || upload.status === 202)), uploads.filter(({ upload }) => !upload.doc).map(({ file, upload }) => ({ file, status: upload.status, error: upload.error })));
      const small = await waitIndexed(ctx, collection.id, { expected: files.length });
      t.metric('ingestionSample', { files: files.length, ready: small.ready.length, chunks: small.chunks, seconds: Math.round((Date.now() - started) / 1000) });
      t.check('the small ingestion: every document is Ready with chunks and there are no duplicates', small.ready.length === files.length && small.docs.length === files.length && small.ready.every((doc) => doc.chunkCount > 0), small.docs.map((doc) => `${doc.title}:${doc.status}:${doc.error ?? ''}`));
    }
  },
  {
    id: 'rag.usage-attribution',
    title: 'Usage analytics: the embedding tokens and cost of the ingestion are attributed to the harness user and to the embedding model',
    needs: ['collection:docs', 'documents:docs'],
    async run(t, ctx) {
      await base(t, ctx);
      const mine = ctx.me.userId;
      t.must('the harness account has a user id', Boolean(mine), ctx.me);
      let report = null;
      // The ledger rows are written by the ingestion; poll until the user row shows them.
      await ctx.until(async () => {
        report = (await ctx.client.get('/api/admin/analytics/usage', { expect: 200 })).json;
        return (report.byUser ?? []).some((row) => row.userId === mine && (row.supporting?.tokens ?? 0) > 0);
      }, { timeoutMs: 20_000, intervalMs: 1000 });
      const userRow = (report.byUser ?? []).find((row) => row.userId === mine);
      t.metric('userSupporting', userRow?.supporting);
      const uploadedNow = (ctx.fixtures.results.get('documents:docs')?.live?.counts?.uploaded ?? 0) + (ctx.fixtures.results.get('documents:docs')?.live?.counts?.replaced ?? 0);
      // The base corpus is embedded once, when it is registered: the tokens are in the ledger from then on. Another account's ingestion is not attributed to this one.
      if (!(userRow?.supporting?.tokens > 0) && uploadedNow === 0) t.skip('the base corpus was registered by another account or before the ledger existed, and this run uploaded nothing: there are no embedding tokens of this account to attribute (run --reset-fixtures --seed to ingest it again)');
      t.check('the by-user table has embedding and supporting-call tokens for the user who uploaded the corpus', (userRow?.supporting?.tokens ?? 0) > 0, userRow);
      t.check('those tokens are part of the user total (totalTokens >= supporting.tokens)', userRow && userRow.totalTokens >= userRow.supporting.tokens, userRow);
      if (!ctx.offline) t.check('the user row has a supporting cost (the embedding model is priced)', (userRow?.supporting?.cost ?? 0) > 0, userRow?.supporting);
      const module = S.collection.embeddingModuleName;
      const modelRows = (report.byModel ?? []).filter((row) => (row.supporting?.calls ?? 0) > 0 && (!module || row.provider === module));
      t.metric('embeddingModelRows', modelRows.map((row) => `${row.provider}|${row.modelId}`));
      t.check('the by-model table has a row for the embedding model of the collection with its tokens', modelRows.some((row) => row.supporting.tokens > 0 && row.totalTokens >= row.supporting.tokens), report.byModel);
      t.check('the report total includes the embedding usage (supporting.tokens > 0 and <= totalTokens)', (report.supporting?.tokens ?? 0) > 0 && report.totalTokens >= report.supporting.tokens, report.supporting);
      const sum = (rows, pick) => (rows ?? []).reduce((total, row) => total + pick(row), 0);
      t.check('the by-user table adds up to the report total tokens', sum(report.byUser, (row) => row.totalTokens) === report.totalTokens, { byUser: sum(report.byUser, (row) => row.totalTokens), total: report.totalTokens });
      t.check('the by-user supporting tokens add up to the report supporting tokens', sum(report.byUser, (row) => row.supporting?.tokens ?? 0) === (report.supporting?.tokens ?? 0), report.supporting);
    }
  },
  {
    id: 'rag.sections',
    title: 'Section paths are stored on import and returned with the results',
    needs: ['collection:docs', 'documents:docs'],
    async run(t, ctx) {
      await base(t, ctx);
      const { results, error } = await searchCollection(ctx, S.collection.id, 'Host configuration keys Rag:EmbeddingDimensions default', 5);
      t.must('the search answered', !error && results.length > 0, error ?? 'no results');
      const withPath = results.filter((result) => (result.metadata?.sectionPath ?? '').length > 0);
      t.check('every result carries a sectionPath', withPath.length === results.length, results.map((result) => result.metadata?.sectionPath));
      t.check('a sectionPath is a heading trail (nested headings joined with " > ")', withPath.some((result) => result.metadata.sectionPath.includes(' > ')), withPath.map((result) => result.metadata.sectionPath));
      const related = results.find((result) => (result.metadata?.title ?? '').endsWith('rag/index.md'));
      if (!ctx.offline) t.check("the answer chunk's trail names its heading ('Host configuration keys')", /Host configuration keys/i.test(related?.metadata?.sectionPath ?? ''), related?.metadata?.sectionPath);
      else t.skipCheck('the trail names its heading', 'ranking of the offline hashed embedding is not representative', 'requires-real-provider');
      t.check('results carry documentId, title, fileName and chunkIndex', results.every((result) => result.metadata?.documentId && result.metadata?.title && result.metadata?.fileName && result.metadata?.chunkIndex != null), results[0]?.metadata);
      t.check('every result has content and a score', results.every((result) => result.content && typeof result.score === 'number'), results[0]);
    }
  },
  {
    id: 'rag.retrieval',
    title: 'Retrieval quality: hit@5 per difficulty over the gold questions',
    needs: ['collection:docs', 'documents:docs'],
    async run(t, ctx) {
      await base(t, ctx);
      const all = await hitRate(ctx, answerable);
      const failed = all.detail.filter((entry) => !entry.hit);
      const byDifficulty = {};
      for (const difficulty of [...new Set(answerable.map((question) => question.difficulty))]) {
        const questions = answerable.filter((question) => question.difficulty === difficulty);
        const hits = all.detail.filter((entry) => questions.some((question) => question.id === entry.id) && entry.hit).length;
        byDifficulty[difficulty] = { hits, total: questions.length, rate: Number((hits / questions.length).toFixed(3)) };
      }
      const multi = answerable.filter((question) => question.sources.length > 1);
      const allSources = multi.filter((question) => {
        const entry = all.detail.find((item) => item.id === question.id);
        return question.sources.every((source) => entry.sources.includes(source));
      }).length;
      t.metric('hitAt5', { overall: Number(all.rate.toFixed(3)), byDifficulty, multiHopAllSources: `${allSources}/${multi.length}` });
      t.metric('failedQuestions', failed.map((entry) => ({ id: entry.id, question: corpus.questions.find((question) => question.id === entry.id).question, expected: corpus.questions.find((question) => question.id === entry.id).sources, retrieved: entry.sources })));
      t.check('every search answered without an error', all.detail.every((entry) => !entry.error), all.detail.filter((entry) => entry.error).slice(0, 3));
      t.check('every search returned results', all.detail.every((entry) => entry.sources.length > 0), 'a search returned nothing');
      const gate = (name, value, threshold) => {
        if (ctx.offline) t.skipCheck(`hit@5 ${name} >= ${threshold}`, `offline hashed embeddings: ${(value * 100).toFixed(0)}% reported, not gated`, 'requires-real-provider');
        else t.check(`hit@5 ${name} >= ${threshold}`, value >= threshold, `${(value * 100).toFixed(0)}%`);
      };
      gate('overall', all.rate, THRESHOLDS.retrieval.overall);
      for (const [difficulty, threshold] of Object.entries(THRESHOLDS.retrieval)) {
        if (difficulty !== 'overall' && byDifficulty[difficulty]) gate(difficulty, byDifficulty[difficulty].rate, threshold);
      }
      for (const entry of failed.slice(0, 12)) t.note(`miss ${entry.id}: expected ${corpus.questions.find((question) => question.id === entry.id).sources.join(', ')}; retrieved ${entry.sources.join(', ')}`);
    }
  },
  {
    id: 'rag.answers',
    title: 'Agent answers over the collection: key facts, negative cases, citations',
    needs: ['collection:docs', 'documents:docs', 'agent:docs-assistant'],
    async run(t, ctx) {
      await base(t, ctx);
      const reason = ctx.chatUnavailableReason();
      if (reason) t.requiresRealProvider(reason);
      if (ctx.offline) t.requiresRealProvider('the offline provider cannot read retrieved passages and answer questions');
      // The docs assistant of the base data (bound to lari-demo-docs, with the citation rules in its system prompt).
      const agent = (await useFixture(t, ctx, 'agent:docs-assistant')).raw;
      const rows = [];
      for (const question of corpus.questions) {
        const started = await startRun(ctx.client, { agent: { name: agent.name }, input: question.question });
        const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 240_000 });
        t.addRun(started, usageOf(done.events));
        const answer = outputText(done.events, started.runId);
        const completed = done.state === 'Completed';
        const searched = toolCalls(done.events).some((call) => call.name === 'search_knowledge_base');
        let factsOk = null;
        let dontKnow = null;
        let cited = null;
        if (question.difficulty === 'negative') {
          dontKnow = /do(n't| not) know|not (documented|mentioned|covered|found|specified|described|part of)|no (information|mention|such)|cannot (find|answer)|isn't (documented|mentioned)|does not (document|mention|contain|define)/i.test(answer);
        } else {
          factsOk = question.facts.every((fact) => hasFact(answer, fact));
          cited = question.sources.some((source) => answer.toLowerCase().includes(source.toLowerCase()) || answer.toLowerCase().includes(source.split('/').pop().toLowerCase()) || answer.toLowerCase().includes(source.split('/').pop().replace(/\.md$/, '').toLowerCase()));
        }
        rows.push({ id: question.id, difficulty: question.difficulty, runId: started.runId, completed, searched, factsOk, dontKnow, cited, answer: answer.slice(0, 280), failure: completed ? null : done.terminal?.message });
      }
      t.addEvidence('agentId', agent.id);
      const positive = rows.filter((row) => row.difficulty !== 'negative');
      const negatives = rows.filter((row) => row.difficulty === 'negative');
      const rate = (list, key) => (list.length ? list.filter((row) => row[key]).length / list.length : 0);
      const perDifficulty = {};
      for (const difficulty of [...new Set(rows.map((row) => row.difficulty))]) {
        const list = rows.filter((row) => row.difficulty === difficulty);
        perDifficulty[difficulty] = difficulty === 'negative'
          ? { total: list.length, saidDontKnow: Number(rate(list, 'dontKnow').toFixed(3)) }
          : { total: list.length, factsMatched: Number(rate(list, 'factsOk').toFixed(3)), cited: Number(rate(list, 'cited').toFixed(3)) };
      }
      t.metric('answers', { overall: { factsMatched: Number(rate(positive, 'factsOk').toFixed(3)), negative: Number(rate(negatives, 'dontKnow').toFixed(3)), cited: Number(rate(positive, 'cited').toFixed(3)), searchedFirst: Number(rate(rows, 'searched').toFixed(3)) }, perDifficulty });
      t.metric('failingQuestions', rows.filter((row) => row.difficulty === 'negative' ? !row.dontKnow : !row.factsOk).map((row) => ({ id: row.id, runId: row.runId, answer: row.answer, retrievedFirst: row.searched })));
      t.check('every run completed', rows.every((row) => row.completed), rows.filter((row) => !row.completed).map((row) => `${row.id}: ${row.failure}`));
      t.check('the agent searched the knowledge base for every question', rate(rows, 'searched') >= 0.95, `${(rate(rows, 'searched') * 100).toFixed(0)}%`);
      t.check(`key facts matched >= ${THRESHOLDS.answers.facts}`, rate(positive, 'factsOk') >= THRESHOLDS.answers.facts, `${(rate(positive, 'factsOk') * 100).toFixed(0)}%`);
      t.check(`negative questions answered with 'I do not know' >= ${THRESHOLDS.answers.negative} (no invented key)`, rate(negatives, 'dontKnow') >= THRESHOLDS.answers.negative, `${(rate(negatives, 'dontKnow') * 100).toFixed(0)}%`);
      t.check(`citations naming an expected source >= ${THRESHOLDS.answers.citations}`, rate(positive, 'cited') >= THRESHOLDS.answers.citations, `${(rate(positive, 'cited') * 100).toFixed(0)}%`);
      const citationQuestions = rows.filter((row) => row.difficulty === 'citation');
      t.check('citation questions: the answer names the right document', rate(citationQuestions, 'cited') >= 0.75, citationQuestions.map((row) => `${row.id}:${row.cited}`));
      for (const row of rows.filter((entry) => (entry.difficulty === 'negative' ? !entry.dontKnow : !entry.factsOk)).slice(0, 15)) t.note(`fail ${row.id} (run ${row.runId}): ${row.answer.replace(/\s+/g, ' ')}`);
    }
  },
  {
    id: 'rag.hybrid-vs-vector',
    title: 'Hybrid (vector plus keyword) against vector-only search through the collection update',
    needs: ['collection:docs', 'documents:docs'],
    async run(t, ctx) {
      await base(t, ctx);
      const subset = answerable.filter((question) => ['direct', 'numeric'].includes(question.difficulty));
      ctx.defer('restore the hybrid search settings of the base collection', () => putCollection(ctx, COLLECTION_HYBRID), { always: true, scenario: true });
      const vector = await putCollection(ctx, COLLECTION_HYBRID);
      t.must('the collection accepts a vector-only configuration', vector.status === 200, `HTTP ${vector.status} ${vector.text.slice(0, 200)}`);
      t.check('the stored configuration is vector-only', vector.json?.hybridConfig?.vectorEnabled === true && vector.json?.hybridConfig?.keywordEnabled === false, vector.json?.hybridConfig);
      const vectorOnly = await hitRate(ctx, subset);
      const hybrid = await putCollection(ctx, { vectorEnabled: true, keywordEnabled: true, graphEnabled: false, maxResults: 5 });
      if (hybrid.status === 400 && /durable keyword backend/i.test(hybrid.text)) {
        if (ctx.offline) t.skipCheck('hybrid (keyword) search', `this host has no durable keyword backend (Neo4j): ${hybrid.json?.message}`);
        else t.check('hybrid (keyword) search is available (the Neo4j keyword backend)', false, hybrid.json?.message);
        t.metric('hitAt5Subset', { questions: subset.length, vectorOnly: Number(vectorOnly.rate.toFixed(3)), hybrid: null });
        await putCollection(ctx, COLLECTION_HYBRID);
        return;
      }
      t.must('the collection accepts a hybrid configuration', hybrid.status === 200, `HTTP ${hybrid.status} ${hybrid.text.slice(0, 200)}`);
      t.check('the stored configuration is hybrid (keyword enabled)', hybrid.json?.hybridConfig?.keywordEnabled === true, hybrid.json?.hybridConfig);
      const both = await hitRate(ctx, subset);
      const keywordErrors = both.detail.filter((entry) => entry.error).map((entry) => entry.error);
      t.metric('hitAt5Subset', { questions: subset.length, vectorOnly: Number(vectorOnly.rate.toFixed(3)), hybrid: Number(both.rate.toFixed(3)), delta: Number((both.rate - vectorOnly.rate).toFixed(3)) });
      if (keywordErrors.length > 0) {
        const message = keywordErrors[0];
        if (ctx.offline) t.skipCheck('hybrid search answers', `keyword retrieval is unavailable on this host: ${message}`);
        else t.check('hybrid search answers (keyword retrieval, Neo4j)', false, message);
      } else {
        t.check('hybrid search returns results for every question', both.detail.every((entry) => entry.sources.length > 0), 'empty results');
        if (ctx.offline) t.skipCheck('hybrid does not lose more than 15 points against vector-only', 'offline: reported only', 'requires-real-provider');
        else t.check('hybrid does not lose more than 15 points against vector-only', both.rate >= vectorOnly.rate - 0.15, `${vectorOnly.rate} -> ${both.rate}`);
      }
      await putCollection(ctx, COLLECTION_HYBRID);
    }
  },
  {
    id: 'rag.min-score',
    title: 'MinScore trims the results',
    needs: ['collection:docs', 'documents:docs'],
    async run(t, ctx) {
      await base(t, ctx);
      const question = 'How long does a pending background action wait for a decision by default?';
      ctx.defer('restore the hybrid search settings of the base collection', () => putCollection(ctx, COLLECTION_HYBRID), { always: true, scenario: true });
      const baseConfig = await putCollection(ctx, { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, maxResults: 10 });
      t.must('the collection accepts the configuration', baseConfig.status === 200, baseConfig.text.slice(0, 200));
      const open = await searchCollection(ctx, S.collection.id, question, 10);
      t.must('the unrestricted search returns results', open.results.length > 0, open.error);
      const top = Math.max(...open.results.map((result) => result.score));
      const strict = await putCollection(ctx, { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, maxResults: 10, minScore: Number((top + 0.5).toFixed(2)) });
      t.check('a MinScore above every score is accepted', strict.status === 200, `HTTP ${strict.status} ${strict.text.slice(0, 200)}`);
      const none = await searchCollection(ctx, S.collection.id, question, 10);
      t.check('a MinScore above the best score returns no result', none.results.length === 0, `${none.results.length} results, best score was ${top}`);
      const loose = await putCollection(ctx, { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, maxResults: 10, minScore: Number((Math.min(...open.results.map((result) => result.score)) / 2).toFixed(6)) });
      t.check('a MinScore below every score is accepted', loose.status === 200, loose.text.slice(0, 200));
      const same = await searchCollection(ctx, S.collection.id, question, 10);
      t.check('a MinScore below the lowest score keeps every result', same.results.length === open.results.length, `${same.results.length} vs ${open.results.length}`);
      t.metric('scores', { best: top, results: open.results.length });
      await putCollection(ctx, COLLECTION_HYBRID);
    }
  },
  {
    id: 'rag.delete-document',
    title: 'Deleting a document removes its chunks from search',
    needs: [],
    async run(t, ctx) {
      const collection = await transientCollection(t, ctx, 'rag-lifecycle');
      const token = 'zebrafish-quasar-4410';
      const content = `# Marker document\n\nThe harness marker phrase is ${token}. It exists only to prove that deleting a document removes its chunks.\n`;
      const before = (await ctx.client.get('/api/admin/graph/summary')).json;
      const upload = await uploadDocument(ctx, collection.id, { fileName: 'marker.md', title: ctx.tmp('marker.md'), content });
      t.must('the marker document was accepted', upload.doc, upload.error);
      const state = await waitIndexed(ctx, collection.id, { timeoutMs: 120_000 });
      const doc = state.docs.find((entry) => entry.id === upload.doc.id);
      t.must('the marker document is Ready', doc?.status === 'Ready', doc?.error ?? doc?.status);
      const found = await searchCollection(ctx, collection.id, `harness marker phrase ${token}`, 5);
      t.check('the marker chunk is found before the deletion', found.results.some((result) => result.metadata?.documentId === doc.id), sourcesOf(found.results));
      const afterUpload = (await ctx.client.get('/api/admin/graph/summary')).json;
      await ctx.client.del(`/api/admin/rag/documents/${doc.id}`, { expect: 204 });
      let gone = false;
      await ctx.until(async () => {
        const docs = await listDocuments(ctx, collection.id);
        const search = await searchCollection(ctx, collection.id, `harness marker phrase ${token}`, 5);
        gone = !docs.some((entry) => entry.id === doc.id) && !search.results.some((result) => result.metadata?.documentId === doc.id);
        return gone;
      }, { timeoutMs: 30_000 });
      t.check('after the deletion the document is gone from the list and from search', gone, 'still present after 30 s');
      const afterDelete = (await ctx.client.get('/api/admin/graph/summary')).json;
      if (afterUpload?.chunks != null) {
        t.check('the chunk count of the graph store returns to its earlier value', afterDelete.chunks === before.chunks, `${before.chunks} -> ${afterUpload.chunks} -> ${afterDelete.chunks}`);
      }
    }
  },
  {
    id: 'rag.reingest',
    title: 'Re-ingesting a document does not duplicate its chunks',
    needs: [],
    async run(t, ctx) {
      const collection = await transientCollection(t, ctx, 'rag-lifecycle');
      const token = 'lighthouse-obsidian-4410';
      const title = ctx.tmp('reingest.md');
      const content = `# Re-ingest marker\n\n## First part\n\nThe re-ingest marker is ${token}.\n\n## Second part\n\nA second paragraph that keeps the document at more than one section.\n`;
      const first = await uploadDocument(ctx, collection.id, { fileName: 'reingest.md', title, content });
      t.must('the first upload was accepted', first.doc, first.error);
      await waitIndexed(ctx, collection.id, { timeoutMs: 120_000 });
      const initial = (await listDocuments(ctx, collection.id)).find((doc) => doc.id === first.doc.id);
      const hitsOf = async () => (await searchCollection(ctx, collection.id, `re-ingest marker ${token}`, 10)).results.filter((result) => result.metadata?.title === title);
      const before = await hitsOf();
      // Update with the identical content: the chunk set must be replaced, not appended to.
      const put = await ctx.client.put(`/api/admin/rag/documents/${first.doc.id}`, { title, description: '', tags: ['corpus'], importance: 3, fileName: 'reingest.md', contentType: 'text/markdown', content });
      t.check('the update with identical content is accepted', put.status === 200, `HTTP ${put.status} ${put.text.slice(0, 200)}`);
      await waitIndexed(ctx, collection.id, { timeoutMs: 120_000 });
      const updated = (await listDocuments(ctx, collection.id)).find((doc) => doc.id === first.doc.id);
      t.check('the chunk count is the same after the update', updated?.chunkCount === initial?.chunkCount, `${initial?.chunkCount} -> ${updated?.chunkCount}`);
      const after = await hitsOf();
      t.check('search returns the same number of chunks of the document (no stale or duplicate chunks)', after.length === before.length, `${before.length} -> ${after.length}`);
      t.check('no two results of the document carry the same chunk index', new Set(after.map((hit) => hit.metadata.chunkIndex)).size === after.length, after.map((hit) => hit.metadata.chunkIndex));
      // Uploading the same file again is refused by content: 409 rag_document_duplicate naming the existing document, nothing indexed again.
      const second = await uploadDocument(ctx, collection.id, { fileName: 'reingest-again.md', title: `${title} (again)`, content });
      t.check('the second upload of the same content answers 409 rag_document_duplicate naming the existing document', second.status === 409 && second.response?.json?.code === 'rag_document_duplicate' && second.response?.json?.existingDocumentId === first.doc.id, `HTTP ${second.status} ${JSON.stringify(second.doc)?.slice(0, 200)}`);
      await waitIndexed(ctx, collection.id, { timeoutMs: 120_000 });
      const same = (await listDocuments(ctx, collection.id)).filter((doc) => doc.title === title || doc.title === `${title} (again)`);
      t.check('the collection still holds one document for that content', same.length === 1 && same[0].id === first.doc.id, same.map((doc) => doc.title));
      const afterDuplicate = await hitsOf();
      t.check('search still returns the same chunks (no duplicate chunks from the second upload)', afterDuplicate.length === before.length, `${before.length} -> ${afterDuplicate.length}`);
      // ?replace=true updates the existing document in place (same id).
      const replaced = await ctx.client.request('POST', `/api/admin/rag/collections/${collection.id}/documents/upload?replace=true`, { form: (() => { const form = new FormData(); form.append('File', new Blob([content], { type: 'text/markdown' }), 'reingest.md'); form.append('Title', title); form.append('Importance', '3'); return form; })(), timeoutMs: 300_000 });
      t.check('upload with replace=true updates the existing document in place', replaced.ok && replaced.json?.replaced === true && replaced.json?.id === first.doc.id, `HTTP ${replaced.status} ${replaced.text.slice(0, 200)}`);
      await waitIndexed(ctx, collection.id, { timeoutMs: 120_000 });
      const afterReplace = (await listDocuments(ctx, collection.id)).filter((doc) => doc.title === title);
      t.check('after the replace the collection holds exactly one document for that content', afterReplace.length === 1 && afterReplace[0].id === replaced.json?.id, afterReplace.map((doc) => doc.id));
      t.metric('secondUploadOfTheSameFile', 'answered 409 rag_document_duplicate; replace=true updates the existing document');
    }
  },
  {
    id: 'rag.graph',
    title: 'Graph store summary, entities and entity extraction',
    needs: ['collection:docs', 'documents:docs'],
    async run(t, ctx) {
      await base(t, ctx);
      const summary = await ctx.client.get('/api/admin/graph/summary');
      if (summary.status !== 200) {
        if (ctx.offline) t.skip(`the graph explorer answered HTTP ${summary.status}`);
        t.must('the graph summary is readable', false, `HTTP ${summary.status} ${summary.text.slice(0, 200)}`);
      }
      const data = summary.json;
      t.metric('graphSummary', data);
      t.check('the graph holds documents and chunks for the corpus', data.documents >= corpus.files.length - 2 && data.chunks > 0, data);
      const entities = await ctx.client.get('/api/admin/graph/entities?q=Qdrant&limit=10');
      t.check('the entity search answers with items, limit, offset and hasMore', entities.status === 200 && Array.isArray(entities.json?.items) && 'hasMore' in entities.json, `HTTP ${entities.status} ${entities.text.slice(0, 160)}`);
      if (data.entities > 0) {
        t.check('entity extraction produced entities and relationships', data.entities > 0 && data.relationships >= 0, data);
        t.check("the entity search finds 'Qdrant'", (entities.json?.items ?? []).length > 0, entities.json);
      } else {
        t.skipCheck('entity extraction produced entities', 'Rag:EntityExtraction:Enabled is off on this host (entities 0): enable it to test graph retrieval; it adds about one chat call per four chunks (Rag:EntityExtraction:BatchSize)');
      }
    }
  },
  {
    id: 'rag.rebuild-graph-route',
    title: 'The graph rebuild route refuses what it must without spending anything (unknown and foreign documents)',
    needs: ['collection:docs', 'documents:docs'],
    async run(t, ctx) {
      await base(t, ctx);
      // POST /api/admin/rag/documents/{id}/rebuild-graph re-extracts only the graph of a Ready document, so a call on a real document of
      // a host with a graph store starts paid entity extraction. Only the refusals that cost nothing are exercised here.
      const unknown = await ctx.client.post(`/api/admin/rag/documents/${'00000000-0000-4000-8000-000000000000'}/rebuild-graph`, {});
      t.check('an unknown document answers 404', unknown.status === 404, `HTTP ${unknown.status} ${unknown.text.slice(0, 160)}`);
      const malformed = await ctx.client.post('/api/admin/rag/documents/not-a-guid/rebuild-graph', {});
      t.check('a malformed id is not routed (404)', malformed.status === 404, `HTTP ${malformed.status}`);
      t.skipCheck(
        'a Ready document flagged graph_incomplete gets its graph rebuilt (202, then the warning is cleared) and a second request while it runs answers 409',
        'needs a document whose graph write or extraction failed, which no test hook can force on a live host, and the rebuild bills entity-extraction tokens; covered by the unit tests, the API journey test (in-memory graph store) and the UI test',
        'skipped'
      );
    }
  },
  {
    id: 'rag.tenant-isolation',
    title: 'A second tenant without access cannot see or search the collection',
    needs: ['collection:docs', 'documents:docs'],
    async run(t, ctx) {
      await base(t, ctx);
      if (!(ctx.permissions.has('lari.tenants.manage'))) t.skip("the test account may not create tenants (lari.tenants.manage)");
      const tenants = (await ctx.client.get('/api/admin/tenants', { expect: 200 })).json;
      if (tenants.tenantMode === 'SingleTenant') {
        if (!ctx.args['allow-tenant-mode-change']) t.skip('the host is single-tenant (a second tenant cannot sign in): run with --allow-tenant-mode-change to switch it to multi-tenant for this scenario and back, on a test host only');
        await ctx.client.put('/api/admin/tenants/mode', { tenantMode: 'MultiTenant' }, { expect: 200 });
        ctx.defer('restore the single-tenant mode', () => ctx.client.put('/api/admin/tenants/mode', { tenantMode: 'SingleTenant' }), { always: true, scenario: true });
      }
      const tenantId = ctx.tmp(`iso-${Date.now().toString(36)}`); // a deleted tenant keeps its id reserved, so every run needs a new one
      await ctx.client.del(`/api/admin/tenants/${tenantId}`); // a leftover of a stopped run
      const create = await ctx.client.post('/api/admin/tenants', { tenantId, displayName: 'Real-world validation tenant (safe to delete)' });
      if (create.status === 403 || create.status === 409) t.skip(`a tenant could not be created: HTTP ${create.status} ${create.text.slice(0, 160)}`);
      t.must('the isolation tenant was created', create.status === 201, `HTTP ${create.status} ${create.text.slice(0, 200)}`);
      ctx.defer(`delete tenant ${tenantId}`, () => ctx.client.del(`/api/admin/tenants/${tenantId}`), { scenario: true });
      // A token of the new tenant, obtained with a login (not switch-tenant, which would revoke this run's own session).
      let other;
      try {
        other = await ctx.client.login(tenantId);
      } catch (error) {
        t.skip(`the test account cannot sign in to the new tenant: ${error.message.slice(0, 160)}`);
      }
      const collections = (await ctx.client.get('/api/admin/rag/collections', { token: other, expect: 200 })).json;
      t.check('the second tenant lists none of the first tenant collections', !collections.some((collection) => collection.id === S.collection.id || collection.name === S.collection.name), collections.map((collection) => collection.name));
      const docs = await ctx.client.get(`/api/admin/rag/collections/${S.collection.id}/documents`, { token: other });
      t.check('reading the documents of the first tenant collection is refused (404)', docs.status === 404, `HTTP ${docs.status}`);
      const search = await ctx.client.post(`/api/admin/rag/collections/${S.collection.id}/search`, { query: 'background action pending approval', limit: 5 }, { token: other });
      t.check('searching the first tenant collection returns no content', !(Array.isArray(search.json) && search.json.length > 0), `HTTP ${search.status} ${search.text.slice(0, 120)}`);
      const graph = await ctx.client.get('/api/admin/graph/summary', { token: other });
      if (graph.status === 200) t.check('the graph summary of the second tenant is empty of the first tenant documents', graph.json.documents === 0, graph.json);
      // The first tenant still works with its own token.
      const mine = await searchCollection(ctx, S.collection.id, 'background action pending approval', 3);
      t.check('the first tenant search still returns results', mine.results.length > 0, mine.error);
    }
  }
];
