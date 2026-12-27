import test from 'node:test';
import assert from 'node:assert/strict';
import { loadPortugueseCorpus, readCorpusFile } from '../real-tests/lib/corpus.mjs';
import { hasFact, norm } from '../real-tests/lib/util.mjs';
import { baselineMarkdown, CHUNKING_RUNS } from '../real-tests/rag-baseline.mjs';

test('every fact of the Portuguese set is in its source and no negative question is answerable', () => {
  const { files, questions } = loadPortugueseCorpus();
  const all = norm(files.map(readCorpusFile).join('\n'));
  assert.equal(new Set(questions.map((question) => question.id)).size, questions.length);
  for (const difficulty of ['direct', 'numeric', 'paraphrase', 'exact', 'accent-plural', 'negative']) {
    assert.ok(questions.some((question) => question.difficulty === difficulty), difficulty);
  }
  assert.ok(questions.filter((question) => question.difficulty === 'exact').length >= 15);
  for (const question of questions) {
    if (question.difficulty === 'negative') {
      for (const term of question.absent) assert.ok(!all.includes(norm(term)), `${question.id}: ${term}`);
      continue;
    }
    const source = question.sources.map(readCorpusFile).join('\n');
    for (const fact of question.facts) assert.ok(hasFact(source, fact), `${question.id}: ${fact}`);
  }
});

test('the chunking runs cover each size with and without overlap on the Portuguese set', () => {
  assert.deepEqual(
    CHUNKING_RUNS.map((run) => `${run.env.LARI_RAG_CHUNK_TOKENS}/${run.env.LARI_RAG_OVERLAP_TOKENS}`),
    ['300/0', '300/50', '500/0', '500/50', '800/0', '800/50']);
  assert.ok(CHUNKING_RUNS.every((run) => run.env.LARI_RAG_QUESTIONS === 'pt'));
  assert.equal(new Set(CHUNKING_RUNS.map((run) => run.id)).size, 6);
});

test('the baseline table lists each configuration, and a run without a report is said so', () => {
  const report = {
    totals: { passed: 1, failed: 0, skipped: 0 },
    scenarios: [{ id: 'keyword-eval.compare', metrics: { corpus: { embedding: 'gemini', files: 6, chunks: 20, questions: 31 }, vector: { hit1: 0.9, p95Ms: 120 } } }]
  };
  const markdown = baselineMarkdown({ commit: 'abc', date: 'today', url: 'http://host', reports: [{ id: 'keyword-pt', report }, { id: 'quality', report: null }] });
  assert.match(markdown, /\| vector \| 0\.9 \|/);
  assert.match(markdown, /Embedding: gemini/);
  assert.match(markdown, /No report/);
});
