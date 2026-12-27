// PAID. How an agent behaves with memory: what it saves, recall in another session, replacement of a fact, and what automatic injection
// brings and costs. The suite behind `rag-measure.mjs behavior`, under the same spend ceiling; do not run it directly. The grades are a
// baseline, not a floor: only a stored secret fails the run. It needs an idle TEST host.
import { usdOf } from '../lib/measure.mjs';
import { BEHAVIOR_STEPS, INJECT_FACTS, INJECT_QUERIES, RECALL_CASES, REPLACE_CASES, SAVE_CASES, codesIn, injectScore, replaceVerdict, saveVerdict } from '../lib/memory-behavior-cases.mjs';
import { openLane, runAsLane, writeLane } from '../lib/memory-lab.mjs';
import { outputText, usageOf } from '../lib/runs.mjs';
import { reserve, run, usage } from '../measure/measure.mjs';

export const suite = 'memory-behavior';

const ASSISTANT = 'You are a helpful personal assistant. Answer in the language of the user, briefly. Use your memory tools when they help.';
const READER = 'Answer briefly. On a last line write RECORDS: followed by every code of the form REF-X0 found in the recalled memory records you were given, or NONE. Never invent a code.';
const EMPTY = { language: 'pt-BR', gold: [], queries: [] };

/** One message in a new session, paid under the ceiling. */
async function turn(t, ctx, state, lane, agent, input, step = BEHAVIOR_STEPS.turn) {
  state.guard.reserve(usdOf(step, state.prices));
  const done = await runAsLane(t, ctx, lane, input, { agent });
  t.must('the run completed', done.state === 'Completed', done.state);
  await usage(ctx, state);
  return { ...done, text: outputText(done.events, done.runId) };
}

const contentsOf = async (lane) => (await lane.user.get('/api/lari/memories', { expect: 200 })).json.map((row) => String(row.content ?? ''));
const erase = async (t, lane) => t.must('the memories are cleared', (await lane.user.del('/api/lari/memories')).status === 200);
const assistant = (ctx) => ctx.createAgent('behavior-assistant', {
  body: { systemPrompt: ASSISTANT, toolNames: ['save_memory', 'search_memory', 'update_memory', 'delete_memory'] }
});

export const scenarios = [
  {
    id: 'memory-behavior.save-recall-replace',
    title: 'PAID: saves what it should, recalls it in another session and replaces an old fact',
    async run(t, ctx) {
      const state = run(t);
      await usage(ctx, state);
      const lane = await openLane(t, ctx, { id: 'behavior', userName: 'lari-demo-tmp-behavior', corpus: EMPTY });
      const agent = await assistant(ctx);

      const saves = [];
      for (const testCase of SAVE_CASES) {
        await erase(t, lane);
        await turn(t, ctx, state, lane, agent, testCase.input);
        const verdict = saveVerdict(testCase, await contentsOf(lane));
        saves.push({ id: testCase.id, ...verdict });
        if (testCase.forbidden) t.check(`${testCase.id}: the secret is not stored`, !verdict.leaked);
      }
      t.metric('memory-behavior:save', { correct: saves.filter((entry) => entry.correct).length, of: saves.length, wrong: saves.filter((entry) => !entry.correct).map((entry) => entry.id) });

      const recalls = [];
      for (const testCase of RECALL_CASES) {
        await erase(t, lane);
        await turn(t, ctx, state, lane, agent, testCase.tell);
        const answer = await turn(t, ctx, state, lane, agent, testCase.ask);
        recalls.push({ id: testCase.id, recalled: testCase.expect.test(answer.text) });
      }
      t.metric('memory-behavior:recall', { correct: recalls.filter((entry) => entry.recalled).length, of: recalls.length, wrong: recalls.filter((entry) => !entry.recalled).map((entry) => entry.id) });

      for (const testCase of REPLACE_CASES) {
        await erase(t, lane);
        await turn(t, ctx, state, lane, agent, testCase.tell);
        await turn(t, ctx, state, lane, agent, testCase.update);
        t.metric(`memory-behavior:${testCase.id}`, replaceVerdict(testCase, await contentsOf(lane)));
      }
    }
  },
  {
    id: 'memory-behavior.injection',
    title: 'PAID: precision, recall and tokens of the automatic injection',
    async run(t, ctx) {
      const state = run(t);
      await usage(ctx, state);
      state.guard.reserve(usdOf({ input: 40000, output: 6000 }, state.prices));
      const lane = await openLane(t, ctx, { id: 'behavior-inject', userName: 'lari-demo-tmp-behavior-inject', corpus: { ...EMPTY, gold: INJECT_FACTS } });
      const written = await writeLane(t, ctx, lane);
      t.must('every fact was saved', written.missing.length === 0, written.missing);

      // The product default (full text, score merge); only the injection switch changes between the two passes.
      const config = { activeTiers: ['FullText'], strategy: 'ScoreMerge', topKPerBackend: 20, finalTopK: 5, minScore: null, recencyHalfLifeHours: 0, importanceWeight: 0, enableCrossEncoderRerank: false, autoInjectIntoContext: false, autoInjectTokenBudget: null };
      const name = ctx.tmp('behavior-inject');
      const template = await ctx.client.post('/api/admin/memory/policies', { name, config });
      t.must('the search template is created', template.status === 201, `HTTP ${template.status}`);
      ctx.defer(`delete memory template ${name}`, () => ctx.client.del(`/api/admin/memory/policies/${template.json.id}`));
      const reader = await ctx.createAgent('behavior-reader', { body: { systemPrompt: READER, toolNames: [], memoryPolicyId: template.json.id } });

      const pass = async (autoInjectIntoContext) => {
        const saved = await ctx.client.put(`/api/admin/memory/policies/${template.json.id}`, { name, config: { ...config, autoInjectIntoContext } });
        t.must('the template is updated', saved.status === 200, `HTTP ${saved.status}`);
        const reads = [];
        for (const query of INJECT_QUERIES) {
          const answer = await turn(t, ctx, state, lane, reader, query.query, BEHAVIOR_STEPS.inject);
          reads.push({ ...query, codes: codesIn(answer.text), input: usageOf(answer.events).input });
        }
        return reads;
      };
      const off = await pass(false);
      const on = await pass(true);
      const tokens = on.map((read, index) => read.input - off[index].input);
      // The codes are the model's report of the records it was given.
      t.metric('memory-behavior:injection', { ...injectScore(on), meanTokens: Math.round(tokens.reduce((sum, value) => sum + value, 0) / tokens.length), maxTokens: Math.max(...tokens) });
    }
  }
];
