// Does the keyword (Neo4j BM25) source improve retrieval? Data for decision RG-ING-06. An extra suite, not part of `--suite all`:
//   LARI_RAG_CORPUS=full node scripts/real-tests/run.mjs --url <test host> --scenarios-dir scripts/real-tests/extra --suite keyword-eval
//
// LARI_RAG_QUESTIONS=pt            the Portuguese set instead of the documentation corpus.
// LARI_RAG_OPTIONS=1               also runs each optional search setting against the run it extends.
// LARI_RAG_CHUNK_TOKENS, LARI_RAG_OVERLAP_TOKENS   chunking of the uploaded documents, to compare sizes and overlaps.
//
// keyword-eval.usage    GET only: which collections, RAG policies and agents end up searching with keyword on.
// keyword-eval.compare  WRITES: needs a TEST host with a durable keyword backend and a real embedding provider (costs embeddings, and
//                       chat calls when ingestion extracts entities). It uploads the gold corpus into its own transient collection,
//                       runs the same questions with keyword off and on, changes only that collection and deletes it at the end.
import { loadCorpus, loadPortugueseCorpus, corpusSize, questionSet, readCorpusFile } from '../lib/corpus.mjs';
import { createCollection, pickEmbeddingProvider, probeEmbedding, searchCollection, sourcesOf, uploadDocument, waitIndexed } from '../lib/rag.mjs';
import { hasFact } from '../lib/util.mjs';

export const suite = 'keyword-eval';

const BASE = { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, maxResults: 10 };
const CONFIGS = [
  { name: 'vector', hybridSearch: BASE },
  { name: 'keyword-rrf', hybridSearch: { ...BASE, keywordEnabled: true, fusionType: 'ReciprocalRankFusion' } },
  { name: 'keyword-weighted', hybridSearch: { ...BASE, keywordEnabled: true, fusionType: 'WeightedLinear' } }
];

const RRF = CONFIGS[1].hybridSearch;
const RERANK = { ...RRF, rerankerEnabled: true, rerankerKind: 'ChatModel' };

// Each optional setting next to the configuration it changes, which is the one it is compared with.
if (process.env.LARI_RAG_OPTIONS === '1') {
  CONFIGS.push(
    { name: 'rrf-stopwords', base: 'keyword-rrf', hybridSearch: { ...RRF, keywordDropStopWords: true } },
    { name: 'vector-lexical-content', base: 'vector', hybridSearch: { ...BASE, lexicalIncludesContent: true } },
    { name: 'vector-compact', base: 'vector', hybridSearch: { ...BASE, compactPassages: true } },
    { name: 'rrf-rerank', base: 'keyword-rrf', hybridSearch: RERANK },
    { name: 'rrf-rerank-limited', base: 'rrf-rerank', hybridSearch: { ...RERANK, rerankCandidateLimit: 10, rerankBoundedOutput: true, rerankTimeoutMilliseconds: 15000 } },
    { name: 'rrf-rerank-neutral', base: 'rrf-rerank', hybridSearch: { ...RERANK, rerankLanguageNeutralPrompt: true } }
  );
}

const chunkFields = () => Object.fromEntries([
  ['MaxTokensPerChunk', process.env.LARI_RAG_CHUNK_TOKENS],
  ['OverlapTokens', process.env.LARI_RAG_OVERLAP_TOKENS]
].filter(([, value]) => value));

const mean = (values) => Number((values.reduce((sum, value) => sum + value, 0) / (values.length || 1)).toFixed(3));

export function score(question, results, ms) {
  const sources = sourcesOf(results);
  const rank = sources.findIndex((source) => question.sources.includes(source)) + 1;
  const top5 = sources.slice(0, 5);
  const text = results.slice(0, 5).map((result) => result.content ?? '').join('\n');
  return {
    id: question.id,
    difficulty: question.difficulty,
    hit1: rank === 1 ? 1 : 0,
    hit5: rank >= 1 && rank <= 5 ? 1 : 0,
    mrr: rank ? 1 / rank : 0,
    sourceRecall5: question.sources.filter((source) => top5.includes(source)).length / question.sources.length,
    factRecall5: (question.facts ?? []).filter((fact) => hasFact(text, fact)).length / (question.facts?.length || 1),
    ms,
    order: results.map((result) => `${result.metadata?.title}:${result.metadata?.chunkIndex}`).join('|')
  };
}

export function summarize(rows) {
  const pick = (list) => Object.fromEntries(['hit1', 'hit5', 'mrr', 'sourceRecall5', 'factRecall5'].map((key) => [key, mean(list.map((row) => row[key]))]));
  const times = rows.map((row) => row.ms).sort((a, b) => a - b);
  return {
    questions: rows.length,
    ...pick(rows),
    p50Ms: times[Math.floor(times.length / 2)],
    p95Ms: times[Math.max(0, Math.ceil(times.length * 0.95) - 1)],
    byDifficulty: Object.fromEntries([...new Set(rows.map((row) => row.difficulty))].map((name) => [name, pick(rows.filter((row) => row.difficulty === name))]))
  };
}

export const scenarios = [
  {
    id: 'keyword-eval.usage',
    title: 'Read-only: which collections, RAG policies and agents search with the keyword source',
    async run(t, ctx) {
      const get = async (path) => (await ctx.client.get(path, { expect: 200 })).json ?? [];
      const collections = await get('/api/admin/rag/collections');
      const policies = await get('/api/admin/rag/policies');
      const agents = await get('/api/admin/agents');
      const keywordOf = (config) => (config ? Boolean(config.keywordEnabled) : 'not set (module default: on)');
      t.metric('collections', collections.map((item) => ({ name: item.name, keyword: keywordOf(item.hybridConfig) })));
      t.metric('policies', policies.map((item) => ({ name: item.name, keyword: keywordOf(item.hybridConfig ?? item.hybridSearch) })));
      t.metric('agentsWithRagPolicy', agents.filter((agent) => agent.ragPolicyId).map((agent) => ({ agent: agent.name, policy: policies.find((policy) => policy.id === agent.ragPolicyId)?.name ?? agent.ragPolicyId })));
      t.check('the lists were read', Array.isArray(collections) && Array.isArray(policies));
    }
  },
  {
    id: 'keyword-eval.compare',
    title: 'Gold questions with and without the keyword source, on a transient collection',
    async run(t, ctx) {
      const corpus = questionSet() === 'pt' ? loadPortugueseCorpus() : loadCorpus(corpusSize());
      const questions = corpus.questions.filter((question) => question.difficulty !== 'negative');
      const provider = pickEmbeddingProvider(ctx);
      if (!provider || provider.name === 'local-echo') t.requiresRealProvider('the comparison is meaningless without a real embedding provider');
      const probe = await probeEmbedding(ctx, provider.name);
      t.must('the embedding size could be measured', !probe.error, probe.error);
      const name = ctx.tmp('keyword-eval');
      const collection = await createCollection(ctx, { name, dimensions: probe.dimensions, module: provider.name, hybridSearch: BASE, scenario: true });
      for (const file of corpus.files) {
        const upload = await uploadDocument(ctx, collection.id, { fileName: file.replace(/\//g, '-'), title: file, content: readCorpusFile(file), fields: chunkFields() });
        t.must(`uploaded ${file}`, Boolean(upload.doc), upload.error);
      }
      const state = await waitIndexed(ctx, collection.id, { timeoutMs: 1_800_000, expected: corpus.files.length });
      t.must('every document is indexed', state.ready.length === corpus.files.length, { ready: state.ready.length, failed: state.failed.length });

      const runs = {};
      for (const config of CONFIGS) {
        const saved = await ctx.client.put(`/api/admin/rag/collections/${collection.id}`, {
          name, description: collection.description, embeddingDimensions: probe.dimensions, isEnabled: true,
          embeddingModuleName: provider.name, hybridSearch: config.hybridSearch
        });
        t.must(`the collection accepts ${config.name}`, saved.status === 200, `HTTP ${saved.status} ${saved.text.slice(0, 200)}`);
        runs[config.name] = [];
        for (const question of questions) {
          const started = Date.now();
          const { results, error } = await searchCollection(ctx, collection.id, question.question, 10);
          t.must(`search answered (${config.name}, ${question.id})`, !error, error);
          runs[config.name].push(score(question, results, Date.now() - started));
        }
      }

      t.metric('corpus', { questionSet: questionSet(), size: corpusSize(), chunking: chunkFields(), files: corpus.files.length, chunks: state.chunks, questions: questions.length, embedding: provider.name });
      for (const config of CONFIGS) t.metric(config.name, summarize(runs[config.name]));
      for (const config of CONFIGS.slice(1)) {
        const rows = runs[config.name];
        const against = config.base ?? 'vector';
        const baseline = runs[against];
        const changed = rows.filter((row, index) => row.order !== baseline[index].order).length;
        t.metric(`${config.name} against ${against}`, {
          rankingsChanged: changed,
          better: rows.filter((row, index) => row.mrr > baseline[index].mrr).map((row) => row.id),
          worse: rows.filter((row, index) => row.mrr < baseline[index].mrr).map((row) => row.id)
        });
        // A keyword source that fails is dropped without an error, so identical rankings mean it did not answer.
        if (!config.base) t.check(`${config.name}: the keyword source took part`, changed > 0, 'every ranking equals vector-only: check the host log for keyword:failed or keyword:skipped');
      }
    }
  }
];
