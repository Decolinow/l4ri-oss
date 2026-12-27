// The RAG corpus: the list of documentation files and the gold questions, plus the --validate-corpus check that proves
// every gold fact exists in the files it is attributed to (and that every 'negative' term is absent from the corpus).
import { existsSync, readFileSync, statSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { hasFact, norm } from './util.mjs';

const here = dirname(fileURLToPath(import.meta.url));
export const REPO_ROOT = resolve(here, '..', '..', '..');
const CORPUS_DIR = resolve(here, '..', 'corpus');

const EXCLUDED_PREFIXES = ['docs/roadmap/', 'docs/adr/', 'docs/proposals/', 'docs/oss-planning-archive/', 'docs/documentation-coverage.md', 'docs/pending-work.md', 'docs/observability/performance-and-storage-review.md', 'docs/operations/verification-2026-11-24-infra-cluster.md', 'scripts/internal/'];

// The small corpus keeps the run cheap (every file is embedded and, with entity extraction on, sent to a chat model; every question is
// a model run): a fixed selection of the gold questions in each difficulty, the files they need and a few more files as distractors.
// The full corpus (every file, every question) is for a periodic quality check.
const SMALL_QUESTION_IDS = ['d01', 'd02', 'd03', 'd04', 'd05', 'n01', 'n02', 'n03', 'n04', 'n05', 'm01', 'm02', 'm04', 'x01', 'x02', 'x03', 'c01', 'c02'];
const SMALL_DISTRACTORS = 4;

/** 'small' (default; env LARI_RAG_CORPUS or --corpus) or 'full'. */
export function corpusSize() {
  return (process.env.LARI_RAG_CORPUS || 'small').toLowerCase() === 'full' ? 'full' : 'small';
}

export function loadCorpus(size = corpusSize()) {
  const allFiles = JSON.parse(readFileSync(join(CORPUS_DIR, 'rag-files.json'), 'utf8')).files;
  const allQuestions = JSON.parse(readFileSync(join(CORPUS_DIR, 'rag-questions.json'), 'utf8')).questions;
  if (size === 'full') return { files: allFiles, questions: allQuestions };
  const questions = allQuestions.filter((question) => SMALL_QUESTION_IDS.includes(question.id));
  const needed = new Set(questions.flatMap((question) => question.sources ?? []));
  const distractors = allFiles.filter((file) => !needed.has(file)).slice(0, SMALL_DISTRACTORS);
  const files = allFiles.filter((file) => needed.has(file) || distractors.includes(file));
  return { files, questions };
}

/** 'en' (default: the documentation corpus) or 'pt' (the Portuguese set), from LARI_RAG_QUESTIONS. */
export function questionSet() {
  return (process.env.LARI_RAG_QUESTIONS || 'en').toLowerCase() === 'pt' ? 'pt' : 'en';
}

export function loadPortugueseCorpus() {
  const { files, questions } = JSON.parse(readFileSync(join(CORPUS_DIR, 'rag-questions-pt.json'), 'utf8'));
  return { files, questions };
}

export function readCorpusFile(relativePath) {
  return readFileSync(join(REPO_ROOT, relativePath), 'utf8');
}

/** Validates the corpus; returns a list of problems (empty when sound) and logs a summary. */
export function validateCorpus({ log = () => {} } = {}) {
  const { files, questions } = loadCorpus('full');
  const problems = [];
  let bytes = 0;
  const text = new Map();
  for (const file of files) {
    if (EXCLUDED_PREFIXES.some((prefix) => file.startsWith(prefix))) problems.push(`${file}: is in a maintainer-only or excluded path`);
    if (!file.startsWith('docs/') || !file.endsWith('.md')) problems.push(`${file}: only docs/**/*.md files belong in the corpus`);
    const full = join(REPO_ROOT, file);
    if (!existsSync(full)) {
      problems.push(`${file}: does not exist`);
      continue;
    }
    bytes += statSync(full).size;
    text.set(file, readFileSync(full, 'utf8'));
  }
  if (new Set(files).size !== files.length) problems.push('the file list has duplicates');
  const all = [...text.values()].map(norm).join('\n');

  const ids = new Set();
  const counts = {};
  for (const question of questions) {
    if (ids.has(question.id)) problems.push(`${question.id}: duplicate id`);
    ids.add(question.id);
    counts[question.difficulty] = (counts[question.difficulty] ?? 0) + 1;
    if (!question.question?.trim()) problems.push(`${question.id}: no question text`);
    if (question.difficulty === 'negative') {
      if (!question.absent?.length) problems.push(`${question.id}: a negative question needs 'absent' terms`);
      for (const term of question.absent ?? []) if (all.includes(norm(term))) problems.push(`${question.id}: the term '${term}' occurs in the corpus, so the question is answerable`);
      continue;
    }
    if (!question.sources?.length) problems.push(`${question.id}: no expected source`);
    if (!question.facts?.length || question.facts.length > 3) problems.push(`${question.id}: needs 1 to 3 facts`);
    for (const source of question.sources ?? []) if (!text.has(source)) problems.push(`${question.id}: the source ${source} is not in the corpus file list`);
    const sourceText = (question.sources ?? []).map((source) => text.get(source) ?? '').join('\n');
    for (const proof of question.proof ?? []) if (!all.includes(norm(proof))) problems.push(`${question.id}: the proof text '${proof}' does not exist in the corpus`);
    for (const fact of question.facts ?? []) {
      if (!hasFact(sourceText, fact)) problems.push(`${question.id}: no alternative of ${JSON.stringify(fact)} exists in ${question.sources.join(' or ')}`);
    }
  }

  log(`Corpus: ${files.length} files, ${(bytes / 1024).toFixed(0)} KB; ${questions.length} questions (${Object.entries(counts).map(([name, count]) => `${name} ${count}`).join(', ')})`);
  if (files.length < 40 || files.length > 50) problems.push(`expected 40 to 50 files, found ${files.length}`);
  if (questions.length < 30) problems.push(`expected at least 30 questions, found ${questions.length}`);
  for (const problem of problems) log(`PROBLEM ${problem}`);
  if (problems.length === 0) log('Corpus is sound: every gold fact exists in its expected source and no negative question is answerable.');
  return problems;
}

/** The public-mirror rule applied to the corpus manifest itself: nothing private may be uploaded to a provider. */
export function forbiddenInCorpus() {
  const { files } = loadCorpus('full');
  // The link to the private repository is rewritten by the public export, so it is not a leak of the public text.
  const patterns = [/C:\\Users\\/, /Users\/[^/\s]+\//, /sk-[A-Za-z0-9]{20,}/];
  const hits = [];
  for (const file of files) {
    const content = readCorpusFile(file);
    for (const pattern of patterns) if (pattern.test(content)) hits.push(`${file}: ${pattern}`);
  }
  return hits;
}
