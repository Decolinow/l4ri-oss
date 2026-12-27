#!/usr/bin/env node
// Measures the current RAG and memory behaviour against each optional setting on the Portuguese sets, before any default changes.
//
//   node scripts/real-tests/rag-measure.mjs plan                       FREE, offline: checks the sets, lists the arms and the reserved spend.
//   node scripts/real-tests/rag-measure.mjs paid --url <test host> --confirm-paid [--model-arms] [--max-usd 2] [--label x] [--out <folder>]
//                                                                      PAID: embeddings and chat calls on an idle test host.
//                                                                      The rerank and HyDE arms run only with --model-arms (or
//                                                                      LARI_MEASURE_MODEL_ARMS=1), after their estimate is printed; the
//                                                                      rerank ones also need LARI_MEASURE_RERANK_MODEL (small, cheap).
//   node scripts/real-tests/rag-measure.mjs behavior --url <test host> --confirm-paid [--max-usd 2] [--out <folder>]
//                                                                      PAID, apart from `paid`: how an agent uses memory.
//   node scripts/real-tests/rag-measure.mjs compare <a/measure.json> <b/measure.json>
//                                                                      FREE: two runs side by side (keyword analyzer of the host).
//
// Credentials come from the environment, as for run.mjs. The ceiling can never be above US$ 2.
import { execFileSync, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';
import { loadPortugueseCorpus, readCorpusFile } from './lib/corpus.mjs';
import { MAX_USD, MEMORY_ARMS, PRICES, RAG_ARMS, armUsd, compareMarkdown, fingerprint, measureMarkdown, planUsd, rowsOf } from './lib/measure.mjs';
import { behaviorUsd } from './lib/memory-behavior-cases.mjs';
import { CORPORA } from './lib/memory-search-cases.mjs';

const here = dirname(fileURLToPath(import.meta.url));

export function plan(prices = PRICES, { modelArms = true } = {}) {
  const corpus = loadPortugueseCorpus();
  const texts = corpus.files.map(readCorpusFile);
  const questions = corpus.questions.filter((question) => question.difficulty !== 'negative').length;
  const negatives = corpus.questions.length - questions;
  const corpusTokens = Math.ceil(texts.join('').length / 4);
  return {
    set: fingerprint([JSON.stringify(corpus), ...texts, JSON.stringify(CORPORA['pt-BR'])]),
    questions,
    memoryQueries: CORPORA['pt-BR'].queries.length,
    usd: planUsd({ corpusTokens, questions, negatives, prices, modelArms }),
    modelArms: RAG_ARMS.filter((arm) => arm.call).map((arm) => ({ id: arm.id, usd: armUsd(arm, { corpusTokens, questions, prices }) }))
  };
}

/** The estimate of the arms that call a model, printed before any of them can run. */
function printModelArms(planned) {
  console.log(`Arms that call a model (estimate, upper bound; they run only with --model-arms or LARI_MEASURE_MODEL_ARMS=1):`);
  for (const arm of planned.modelArms) console.log(`  rag:${arm.id} US$ ${arm.usd.toFixed(3)}`);
  console.log(`  all of them: US$ ${planned.modelArms.reduce((sum, arm) => sum + arm.usd, 0).toFixed(2)}`);
}

function main() {
  const { values, positionals } = parseArgs({
    allowPositionals: true,
    options: {
      url: { type: 'string' }, out: { type: 'string' }, label: { type: 'string', default: '' }, 'confirm-paid': { type: 'boolean', default: false }, 'model-arms': { type: 'boolean', default: false },
      'max-usd': { type: 'string', default: String(MAX_USD) }, 'price-in': { type: 'string', default: String(PRICES.inputPerM) }, 'price-out': { type: 'string', default: String(PRICES.outputPerM) }
    }
  });
  const [command = 'plan', ...files] = positionals;
  const prices = { inputPerM: Number(values['price-in']), outputPerM: Number(values['price-out']) };
  if (!(prices.inputPerM > 0 && prices.outputPerM > 0)) throw new Error('--price-in and --price-out must be numbers above 0.');
  if (command === 'compare') {
    if (files.length !== 2) throw new Error('compare needs two measure.json files.');
    return console.log(compareMarkdown(...files.map((file) => JSON.parse(readFileSync(resolve(file), 'utf8')))));
  }
  const modelArms = values['model-arms'] || process.env.LARI_MEASURE_MODEL_ARMS === '1';
  // 'plan' shows the whole cost; a run reserves only what it was asked to run.
  const planned = plan(prices, { modelArms: command === 'plan' || modelArms });
  if (command === 'plan') {
    console.log(`Evaluation set ${planned.set}: ${planned.questions} search questions, ${planned.memoryQueries} memory queries.`);
    for (const [area, arms] of [['rag', RAG_ARMS], ['memory', MEMORY_ARMS]]) for (const arm of arms) console.log(`  ${area}:${arm.id}${arm.base ? ` against ${arm.base}` : ''}${arm.decision ? ` (${arm.decision})` : ''}`);
    console.log(`Reserved at most: US$ ${planned.usd.total.toFixed(2)} (search ${planned.usd.rag.toFixed(2)}, memory ${planned.usd.memory.toFixed(2)}); ceiling US$ ${MAX_USD}.`);
    printModelArms(planned);
    console.log(`Memory behaviour (separate command 'behavior'): US$ ${behaviorUsd(prices).toFixed(2)} reserved at most.`);
    return;
  }
  if (command !== 'paid' && command !== 'behavior') throw new Error(`Unknown command '${command}' (plan, paid, behavior, compare).`);
  const behavior = command === 'behavior';
  const reserved = behavior ? behaviorUsd(prices) : planned.usd.total;
  const url = values.url ?? process.env.LARI_URL;
  const maxUsd = Number(values['max-usd']);
  if (!url) throw new Error('Give --url or LARI_URL: the idle test host to measure.');
  if (!values['confirm-paid']) throw new Error(`This command spends money (up to US$ ${maxUsd}). Add --confirm-paid.`);
  if (!(maxUsd > 0 && maxUsd <= MAX_USD)) throw new Error(`--max-usd must be above 0 and at most ${MAX_USD}.`);
  if (reserved > maxUsd) throw new Error(`The full run reserves US$ ${reserved.toFixed(2)}, above the ceiling of ${maxUsd}.`);
  if (!behavior) {
    printModelArms(planned);
    console.log(modelArms ? 'Model arms: asked for.' : 'Model arms: not asked for, they are reported as not run.');
  }

  const date = new Date().toISOString();
  const out = resolve(values.out ?? join(here, 'reports', `${behavior ? 'behavior' : 'measure'}-${date.replace(/[:.]/g, '-')}`));
  mkdirSync(out, { recursive: true });
  const commit = execFileSync('git', ['rev-parse', 'HEAD'], { cwd: here, encoding: 'utf8' }).trim();
  const child = spawnSync(process.execPath, [join(here, 'run.mjs'), '--url', url, '--report', out, '--scenarios-dir', join(here, behavior ? 'behavior' : 'measure'), '--suite', behavior ? 'memory-behavior' : 'measure'], {
    stdio: 'inherit',
    env: { ...process.env, LARI_MEASURE_MAX_USD: String(maxUsd), LARI_MEASURE_MODEL_ARMS: modelArms ? '1' : '', LARI_MEASURE_PRICE_IN: String(prices.inputPerM), LARI_MEASURE_PRICE_OUT: String(prices.outputPerM) }
  });
  const file = join(out, 'report.json');
  if (!existsSync(file)) throw new Error('The run wrote no report.');
  if (behavior) {
    // The grades are in report.json and its page; there are no arms to tabulate.
    console.log(`Behaviour report of ${commit} written to ${out}`);
    process.exitCode = child.status ?? 1;
    return;
  }
  const result = { commit, date, url, set: planned.set, label: values.label, rows: rowsOf(JSON.parse(readFileSync(file, 'utf8'))) };
  writeFileSync(join(out, 'measure.json'), JSON.stringify(result, null, 1));
  writeFileSync(join(out, 'measure.md'), measureMarkdown(result));
  console.log(`Measurement written to ${join(out, 'measure.md')}`);
  process.exitCode = child.status ?? 1;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) main();
