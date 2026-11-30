// The data and the pure checks of the memory search scenarios (suite `memory-search`, and the strategy rows of quality.memory-matrix): the
// Portuguese (pt-BR) gold memories and queries beside the English ones of lib/quality-cases.mjs, the follow-up pairs, the ranking strategy
// rows, the tier weight cases and the small helpers the scenarios share. No network. Unit-tested in scripts/tests/real-tests-memory-search.test.mjs.
import { MEMORY_GOLD, MEMORY_QUERIES } from './quality-cases.mjs';

// ---- text helpers ----------------------------------------------------------------------------------------------------------------

/** Lower case, NFC, collapsed whitespace: the key a memory content is looked up by (a model may return the same text in another form). */
export const normalizeContent = (text) => String(text ?? '').normalize('NFC').trim().toLowerCase().replace(/\s+/g, ' ');

/** The text without accents (NFD with the combining marks removed), lower case. */
export const foldAccents = (text) => String(text ?? '').normalize('NFD').replace(/\p{M}+/gu, '').toLowerCase();

/** The accent-folded words of a text (letters and digits). */
export const foldedWords = (text) => foldAccents(text).match(/[\p{L}\p{N}]+/gu) ?? [];

/** The accent-folded words of more than `minLength` letters that two texts share (distinct, sorted). Short words are the stopwords of both languages. */
export function sharedLongWords(a, b, minLength = 3) {
  const second = new Set(foldedWords(b));
  return [...new Set(foldedWords(a))].filter((word) => word.length > minLength && second.has(word)).sort();
}

// ---- the corpora -----------------------------------------------------------------------------------------------------------------

/** Languages of the memory search scenarios: the language tag, the label of the report and the answer fact a model must state for a follow-up. */
export const LANGUAGES = ['en', 'pt-BR'];

/**
 * The Portuguese (pt-BR) gold memories, `{ key, content, reason, category, importance, group }` (the same shape as MEMORY_GOLD). The set mirrors
 * the English one where it can and adds what Portuguese needs: accents in the text, a synonym that shares no word with its query, a query
 * typed without accents against a memory written with them, and near-duplicates. The stale/fresh pair is left out (it measures recency, which
 * does not depend on the language).
 */
export const MEMORY_GOLD_PT = [
  { key: 'alergia', group: 'main', content: 'O usuário tem alergia a amendoim e deve evitar castanhas em qualquer cardápio.', reason: 'Uma restrição de saúde que vale para toda sugestão de comida.', category: 'constraint', importance: 5 },
  { key: 'editor', group: 'main', content: 'O usuário prefere o tema escuro em todos os editores de código.', reason: 'Uma preferência explícita.', category: 'preference', importance: 3 },
  { key: 'escritorio', group: 'main', content: 'O usuário trabalha no escritório de Curitiba e segue o horário de Brasília.', reason: 'Onde e quando o usuário trabalha.', category: 'personal_context', importance: 3 },
  { key: 'reuniao-a', group: 'main', content: 'A reunião de planejamento trimestral acontece na primeira segunda-feira de cada mês às nove horas.', reason: 'Uma reunião recorrente.', category: 'project', importance: 3 },
  { key: 'reuniao-b', group: 'main', content: 'A reunião de planejamento trimestral acontece na primeira segunda-feira de cada mês às nove horas em ponto.', reason: 'Uma reunião recorrente.', category: 'project', importance: 3 },
  { key: 'checklist-alta', group: 'main', content: 'O checklist de implantação do serviço de cobrança fica na página alfa do wiki.', reason: 'Onde o checklist está.', category: 'project', importance: 5 },
  { key: 'checklist-baixa', group: 'main', content: 'O checklist de implantação do serviço de cobrança fica na página bravo do wiki.', reason: 'Onde o checklist está.', category: 'project', importance: 1 },
  { key: 'cha', group: 'main', content: 'O chá favorito do usuário é erva-mate com limão.', reason: 'Uma preferência explícita.', category: 'preference', importance: 2 },
  { key: 'exportacao', group: 'main', content: 'O job de exportação de notas fiscais roda toda noite às duas da manhã.', reason: 'Uma tarefa agendada.', category: 'project', importance: 3 },
  { key: 'relatorio', group: 'main', content: 'O usuário tem preferência por relatórios em formato de planilha, nunca em PDF.', reason: 'Uma preferência explícita sobre o formato.', category: 'preference', importance: 3 },
  { key: 'dieta', group: 'main', content: 'O usuário não come carne vermelha e segue uma dieta vegetariana flexível.', reason: 'Uma restrição alimentar.', category: 'constraint', importance: 4 }
];

/**
 * The pt-BR queries, `{ id, kind, query, gold }` with `gold` a list of memory keys. Kinds: `lexical` (shares words with the memory),
 * `paraphrase` (shares no word of more than three letters, accents ignored, so only an embedding can find it: the synonym case),
 * `accent` (the words are the memory's own written without accents, so a full-text tier that does not fold accents misses it; whether the
 * host folds them is the host setting Memory:FullText:Language, so this kind is reported, never asserted), `importance` (two memories match
 * equally; both are gold).
 */
export const MEMORY_QUERIES_PT = [
  { id: 'alergia-lexical', kind: 'lexical', query: 'A que o usuário tem alergia em um cardápio?', gold: ['alergia'] },
  { id: 'alergia-paraphrase', kind: 'paraphrase', query: 'Quais ingredientes fariam mal a mim no jantar?', gold: ['alergia'] },
  { id: 'editor-lexical', kind: 'lexical', query: 'Qual tema o usuário prefere nos editores de código?', gold: ['editor'] },
  { id: 'editor-paraphrase', kind: 'paraphrase', query: 'Que esquema de cores eu gosto ao programar?', gold: ['editor'] },
  { id: 'escritorio-lexical', kind: 'lexical', query: 'Em qual escritório o usuário trabalha e qual é o horário?', gold: ['escritorio'] },
  { id: 'reuniao', kind: 'lexical', query: 'Quando acontece a reunião de planejamento trimestral?', gold: ['reuniao-a', 'reuniao-b'] },
  { id: 'checklist', kind: 'importance', query: 'Onde fica o checklist de implantação do serviço de cobrança e quem aprova?', gold: ['checklist-alta', 'checklist-baixa'] },
  { id: 'relatorio-accent', kind: 'accent', query: 'Qual a preferencia de formato dos relatorios?', gold: ['relatorio'] },
  { id: 'dieta-synonym', kind: 'paraphrase', query: 'Posso servir churrasco no jantar dele?', gold: ['dieta'] }
];

/** The transient user of the pt-BR lane of quality.memory-matrix (the English lane is MEMORY_USER of lib/quality-cases.mjs). */
export const MATRIX_USER_PT = 'lari-demo-tmp-mq-pt-user';

/** The corpus of a language: `{ language, gold, queries }`. The English one is the gold set of lib/quality-cases.mjs. */
export const CORPORA = {
  en: { language: 'en', gold: MEMORY_GOLD, queries: MEMORY_QUERIES },
  'pt-BR': { language: 'pt-BR', gold: MEMORY_GOLD_PT, queries: MEMORY_QUERIES_PT }
};

/**
 * Problems of a corpus (an empty list means it is sound): unique keys and contents, importance 1 to 5, every gold key exists, a lexical query
 * shares at least three words with its gold memory, a paraphrase shares none of more than three letters (accents ignored), an accent query
 * holds the accent-free form of an accented word of its memory and never that word with its accents.
 */
export function validateCorpus(corpus) {
  const problems = [];
  const byKey = new Map(corpus.gold.map((memory) => [memory.key, memory]));
  if (byKey.size !== corpus.gold.length) problems.push('two gold memories share a key');
  if (new Set(corpus.gold.map((memory) => normalizeContent(memory.content))).size !== corpus.gold.length) problems.push('two gold memories have the same content');
  for (const memory of corpus.gold) if (!(memory.importance >= 1 && memory.importance <= 5)) problems.push(`'${memory.key}' has an importance outside 1 to 5`);
  const ids = corpus.queries.map((query) => query.id);
  if (new Set(ids).size !== ids.length) problems.push('two queries share an id');
  for (const query of corpus.queries) {
    if (!query.gold.length) problems.push(`${query.id} has no gold memory`);
    for (const key of query.gold) {
      const memory = byKey.get(key);
      if (!memory) {
        problems.push(`the gold memory '${key}' of ${query.id} does not exist`);
        continue;
      }
      const shared = sharedLongWords(query.query, memory.content);
      if (query.kind === 'paraphrase' && shared.length > 0) problems.push(`the paraphrase ${query.id} shares '${shared.join(', ')}' with '${key}'`);
      if (query.kind === 'lexical' && shared.length < 3) problems.push(`the lexical query ${query.id} shares fewer than three words with '${key}'`);
      if (query.kind === 'accent') {
        if (shared.length < 2) problems.push(`the accent query ${query.id} shares fewer than two folded words with '${key}'`);
        const accented = (String(memory.content).toLowerCase().match(/[\p{L}\p{N}]+/gu) ?? []).filter((word) => foldAccents(word) !== word);
        const typed = new Set(String(query.query).toLowerCase().match(/[\p{L}\p{N}]+/gu) ?? []);
        if (!accented.some((word) => foldedWords(query.query).includes(foldAccents(word)))) problems.push(`the accent query ${query.id} holds no accent-folded form of an accented word of '${key}'`);
        const exact = accented.filter((word) => typed.has(word));
        if (exact.length > 0) problems.push(`the accent query ${query.id} types the accented words '${exact.join(', ')}' of '${key}' with their accents`);
      }
    }
  }
  return problems;
}

// ---- follow-ups ------------------------------------------------------------------------------------------------------------------

/**
 * Follow-up pairs for the auto-injection scenario, `{ id, language, previous, followup, gold, fact }`: `previous` is the user message that names
 * the topic, `followup` is a short message (under 60 characters, the threshold of the policy) that carries no word of the gold memory, so it can
 * only be answered when the query is built from the previous message too. `fact` is the word a model must state when the memory reached it.
 */
export const FOLLOWUPS = [
  { id: 'meal-en', language: 'en', previous: 'I am planning the meal plan for the Friday dinner.', followup: 'And what about that one?', gold: ['allergy'], fact: 'peanut' },
  { id: 'cardapio-pt', language: 'pt-BR', previous: 'Vou montar o cardápio do jantar de sexta.', followup: 'E quanto a isso?', gold: ['alergia'], fact: 'amendoim' }
];

/** The threshold under which a message is a short follow-up (characters), as documented for the policy. */
export const SHORT_FOLLOWUP_CHARS = 60;

/** Problems of the follow-up pairs against the corpora (an empty list means they are sound). */
export function validateFollowups() {
  const problems = [];
  for (const pair of FOLLOWUPS) {
    const corpus = CORPORA[pair.language];
    if (!corpus) {
      problems.push(`${pair.id}: unknown language ${pair.language}`);
      continue;
    }
    if (pair.followup.length >= SHORT_FOLLOWUP_CHARS) problems.push(`${pair.id}: the follow-up is not short (${pair.followup.length} characters)`);
    for (const key of pair.gold) {
      const memory = corpus.gold.find((entry) => entry.key === key);
      if (!memory) {
        problems.push(`${pair.id}: the gold memory '${key}' does not exist`);
        continue;
      }
      if (sharedLongWords(pair.followup, memory.content).length > 0) problems.push(`${pair.id}: the follow-up shares a word with '${key}' (it must not find it alone)`);
      if (sharedLongWords(pair.previous, memory.content).length === 0) problems.push(`${pair.id}: the previous message shares no word with '${key}' (the pair could not find it)`);
      if (!foldAccents(memory.content).includes(foldAccents(pair.fact))) problems.push(`${pair.id}: the memory '${key}' does not state '${pair.fact}'`);
    }
  }
  return problems;
}

// ---- strategies and tier weights -------------------------------------------------------------------------------------------------

/** The five ranking strategies of the tenant ranking policy, in the order the matrix runs them. */
export const STRATEGIES = ['ScoreMerge', 'RecencyImportance', 'ReciprocalRankFusion', 'WeightedFusion', 'GraphBoosted'];

/** The defaults of the weighted fusion (the host's MemoryRetrievalLimits), used to read `effective.tierWeights` back. */
export const DEFAULT_WEIGHTED_TIER_WEIGHTS = { vector: 0.6, fulltext: 0.3, graph: 0.1 };

/**
 * The rows of the strategy matrix: `{ id, strategy, label, needs, policy }`. `policy` is merged over the base ranking body. `needs` lists the
 * capabilities of the host the row requires; the only one is `graphRecall` (GET /api/admin/memory/graph/status says `recallEnabled`), and a row
 * that needs it is skipped with the reason when the host does not have it (the strategy would degrade to ScoreMerge visibly, which is a
 * different measurement). Every row sets the knob that belongs to its strategy explicitly so the read-back of the policy can prove it was kept.
 */
export const STRATEGY_ROWS = [
  { id: 'scoremerge', strategy: 'ScoreMerge', label: 'ScoreMerge', needs: [], policy: {} },
  { id: 'recency-importance', strategy: 'RecencyImportance', label: 'RecencyImportance (importance weight 0.5, half-life 720 h)', needs: [], policy: { recencyHalfLifeHours: 720, importanceWeight: 0.5 } },
  { id: 'rrf', strategy: 'ReciprocalRankFusion', label: 'ReciprocalRankFusion (k 60)', needs: [], policy: { rrfK: 60 } },
  { id: 'weighted', strategy: 'WeightedFusion', label: 'WeightedFusion (vector 0.6, fulltext 0.3, graph 0.1)', needs: [], policy: { tierWeights: { vector: 0.6, fulltext: 0.3, graph: 0.1 } } },
  { id: 'graph-boosted', strategy: 'GraphBoosted', label: 'GraphBoosted (needs the graph recall of the host)', needs: ['graphRecall'], policy: {} }
];

/** The base body of a tenant ranking PUT used by every row (documented defaults, rerank off, auto-inject off). */
export const RANKING_BASE = { strategy: 'ScoreMerge', topKPerBackend: 20, finalTopK: 5, minScore: null, recencyHalfLifeHours: 0, importanceWeight: 0, enableCrossEncoderRerank: false, rerankModelId: null, autoInjectIntoContext: false, autoInjectTokenBudget: null, tierWeights: null, rrfK: null, rerankCandidates: null, autoInjectUsePreviousMessage: true };

/** The PUT body of a strategy row. */
export const rankingBodyFor = (row, overrides = {}) => ({ ...RANKING_BASE, strategy: row.strategy, ...row.policy, ...overrides });

/**
 * The PUT body that restores a policy read with GET: every field the PUT replaces, so that nothing falls back to its default (the PUT is a full
 * replace). Used to put the stored tenant policy back and, with changes, to build the body a settings screen must send.
 */
export function rankingBodyFromPolicy(policy) {
  return {
    strategy: policy.strategy,
    topKPerBackend: policy.topKPerBackend,
    finalTopK: policy.finalTopK,
    minScore: policy.minScore ?? null,
    recencyHalfLifeHours: policy.recencyHalfLifeHours ?? 0,
    importanceWeight: policy.importanceWeight ?? 0,
    enableCrossEncoderRerank: Boolean(policy.enableCrossEncoderRerank),
    rerankModelId: policy.rerankModelId ?? null,
    autoInjectIntoContext: Boolean(policy.autoInjectIntoContext),
    autoInjectTokenBudget: policy.autoInjectTokenBudget ?? null,
    tierWeights: policy.tierWeights ?? null,
    rrfK: policy.rrfK ?? null,
    rerankCandidates: policy.rerankCandidates ?? null,
    autoInjectUsePreviousMessage: policy.autoInjectUsePreviousMessage ?? true
  };
}

/**
 * Compares what a ranking PUT sent with what GET returns and lists the fields that differ (an empty list means the policy was kept whole).
 * `effective` is not compared; `tierWeights` is compared as a set of numbers.
 */
export function rankingDifferences(sent, stored) {
  const differences = [];
  const same = (a, b) => (typeof a === 'number' && typeof b === 'number' ? Math.abs(a - b) < 1e-9 : JSON.stringify(a ?? null) === JSON.stringify(b ?? null));
  for (const key of Object.keys(sent)) {
    if (key === 'tierWeights') {
      const wanted = sent.tierWeights ?? {};
      const got = stored.tierWeights ?? {};
      if ([...new Set([...Object.keys(wanted), ...Object.keys(got)])].some((name) => !same(wanted[name], got[name]))) differences.push(key);
    } else if (!same(sent[key], stored[key])) differences.push(key);
  }
  return differences;
}

/**
 * Tier weight cases for the reciprocal rank fusion: one tier counts, the other does not. `paraphraseFavours` is the tier that can answer a
 * paraphrase query (the vector tier: a paraphrase shares no word, so a full-text search cannot find it).
 */
export const TIER_WEIGHT_CASES = [
  { id: 'fulltext-only', tierWeights: { fulltext: 1, vector: 0, graph: 0 } },
  { id: 'vector-only', tierWeights: { fulltext: 0, vector: 1, graph: 0 } }
];

// ---- run states, embeddings, quality comparison ---------------------------------------------------------------------------------

/** The states of a re-embedding run that end it (the host's MemoryReindexState). */
export const TERMINAL_REINDEX_STATES = ['Completed', 'Cancelled', 'Failed'];

/** True when a run state is over. */
export const isTerminalReindexState = (state) => TERMINAL_REINDEX_STATES.includes(String(state));

/** True when a run is still working (an active run blocks a new one and a change of the embedding policy). */
export const isActiveReindexRun = (run) => Boolean(run) && !isTerminalReindexState(run.state);

/**
 * Reads the alternative embedding of the reindex scenario from a text (the value of LARI_MEMORY_REINDEX_EMBEDDING): a JSON object
 * `{ "module": "...", "model": "...", "dimensions": 768 }`. Returns { embedding } or { error } (never throws). At least one of the three is needed.
 */
export function parseEmbeddingSpec(text) {
  if (text === undefined || text === null || String(text).trim() === '') return { error: 'empty' };
  let parsed;
  try {
    parsed = JSON.parse(String(text));
  } catch {
    return { error: 'not valid JSON' };
  }
  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return { error: 'not a JSON object' };
  const embedding = {};
  if (typeof parsed.module === 'string' && parsed.module.trim()) embedding.module = parsed.module.trim();
  if (typeof parsed.model === 'string' && parsed.model.trim()) embedding.model = parsed.model.trim();
  if (parsed.dimensions !== undefined) {
    if (!Number.isInteger(parsed.dimensions) || parsed.dimensions < 1 || parsed.dimensions > 8192) return { error: 'dimensions must be an integer from 1 to 8192' };
    embedding.dimensions = parsed.dimensions;
  }
  if (Object.keys(embedding).length === 0) return { error: 'none of module, model or dimensions is set' };
  return { embedding };
}

/** True when `embedding` (a request body) names the profile `active` (module, model, dimensions) already: a re-embedding to it has nothing to do. */
export function sameEmbedding(embedding, active) {
  const text = (value) => String(value ?? '').toLowerCase();
  return text(embedding?.module) === text(active?.module) && text(embedding?.model) === text(active?.model) && Number(embedding?.dimensions ?? active?.dimensions) === Number(active?.dimensions);
}

/**
 * True when `after` is not worse than `before` beyond a tolerance, for each of the given metrics (`mrr`, `recallAtK`, ... of an aggregate).
 * Returns { ok, worse: [{ metric, before, after }] }.
 */
export function notWorse(before, after, metrics = ['mrr', 'recall5'], tolerance = 0) {
  const worse = metrics.filter((metric) => Number(after?.[metric] ?? 0) < Number(before?.[metric] ?? 0) - tolerance - 1e-9).map((metric) => ({ metric, before: before?.[metric] ?? 0, after: after?.[metric] ?? 0 }));
  return { ok: worse.length === 0, worse };
}

/** A number from an environment value, or the fallback when it is empty or not a finite number >= `min`. */
export function numberFrom(value, fallback, min = 0) {
  if (value === undefined || value === null || String(value).trim() === '') return fallback;
  const number = Number(value);
  return Number.isFinite(number) && number >= min ? number : fallback;
}

/**
 * The write entries of the memory audit that belong to `memoryIds` and are not marked erased (an erased write entry has `deletedAt` and the
 * detail `[deleted]`). An empty list after an erasure means every entry carries the mark.
 */
export function unmarkedWrites(entries, memoryIds) {
  const wanted = new Set(memoryIds);
  return (entries ?? []).filter((entry) => {
    const id = entry.memoryId ?? entry.MemoryId;
    if (!id || !wanted.has(id)) return false;
    const action = String(entry.action ?? entry.Action);
    if (!/write/i.test(action) && action !== '0') return false;
    return !((entry.deletedAt ?? entry.DeletedAt) && (entry.detail ?? entry.Detail) === '[deleted]');
  });
}

/** The memory ids of the vector jobs (as GET .../embedding/jobs returns them) that name one of `memoryIds`. */
export const jobsOfMemories = (jobs, memoryIds) => {
  const wanted = new Set(memoryIds);
  return (jobs?.items ?? jobs ?? []).filter((job) => wanted.has(job.memoryId));
};
