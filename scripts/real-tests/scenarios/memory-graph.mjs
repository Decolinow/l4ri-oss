// Memory graph: the routes of Administration, Memory, Graph (status, the memory map, entities, jobs, retry, the extraction preview, the
// export) against a running host, and the evaluation of the extraction against the golden corpus with a real provider. The extraction
// is off by default (Memory:Graph:Enabled); a scenario that needs it skips itself with the reason when the host reports it off. The
// evaluation calls the dry-run preview route only: it writes no memory, queues no job and needs no graph store. The corpus is synthetic
// (scripts/real-tests/corpus/memory-graph-golden.json). Run it only against a test host: the preview is a billed model call.
//   LARI_GRAPH_EVAL_RUNS   how many times the corpus is run (default 1; 3 measures determinism)
//   LARI_GRAPH_EVAL_LIMIT  run only the first N items (a cheap smoke of the harness)
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { ApiClient } from '../lib/client.mjs';
import { aggregate, determinism, evaluateThresholds, itemResult, normalizeExtraction, scoreItem, validateCorpus, writeEvalFiles } from '../lib/graph-eval.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'memory-graph';

const here = dirname(fileURLToPath(import.meta.url));

const loadCorpus = () => JSON.parse(readFileSync(join(here, '..', 'corpus', 'memory-graph-golden.json'), 'utf8'));

async function status(t, ctx) {
  const response = await ctx.client.get(`/api/admin/memory/graph/status`, { expect: 200 });
  t.check('status says whether the extraction is on, whether a graph store is active and the recall switch', typeof response.json?.extractionEnabled === 'boolean' && typeof response.json.entitiesAvailable === 'boolean' && typeof response.json.recallEnabled === 'boolean', response.json);
  return response.json;
}

export const scenarios = [
  {
    id: 'memory-graph.api',
    title: 'Memory graph routes: status, memory map, validation, jobs, retry, preview gate, export',
    async run(t, ctx) {
      const state = await status(t, ctx);
      t.addEvidence('extractionEnabled', state.extractionEnabled);
      t.addEvidence('graphStore', state.graphStore ?? 'none');

      const map = await ctx.client.get(`/api/admin/memory/graph?mode=map`, { expect: 200 });
      t.check('the memory map answers with the caller as the user and nodes and edges', map.json?.mode === 'map' && map.json.userId === ctx.me.userId && Array.isArray(map.json.nodes) && Array.isArray(map.json.edges) && typeof map.json.truncated === 'boolean', clip(map.json, 200));
      t.check('the map holds the user node first', map.json?.nodes?.[0]?.kind === 'user', clip(map.json?.nodes?.[0], 120));
      const self = await ctx.client.get('/api/lari/memories/graph', { expect: 200 });
      t.check('the self route gives the same mode and user', self.json?.mode === 'map' && self.json.userId === ctx.me.userId, clip(self.json, 160));

      const bad = async (name, query, code) => {
        const response = await ctx.client.get(`/api/admin/memory/graph?${query}`);
        t.check(`validation: ${name} is 400 with the code ${code}`, response.status === 400 && response.json?.code === code, `HTTP ${response.status} ${clip(response.json, 160)}`);
      };
      await bad('an unknown mode', 'mode=bubbles', 'invalid_mode');
      await bad('maxNodes 0', 'maxNodes=0', 'invalid_limit');
      await bad('maxEdges above the cap', 'maxEdges=901', 'invalid_limit');
      await bad('a period that ends before it starts', 'from=2026-02-01T00:00:00Z&to=2026-01-01T00:00:00Z', 'invalid_period');
      await bad('a confidence above 1', 'minConfidence=2', 'invalid_confidence');

      const entities = await ctx.client.get(`/api/admin/memory/graph?mode=entities`);
      t.check('the entities view is 200 with a graph store, or 409 graph_store_unavailable without one', entities.status === 200 || (entities.status === 409 && entities.json?.code === 'graph_store_unavailable'), `HTTP ${entities.status} ${clip(entities.json, 160)}`);
      const node = await ctx.client.get(`/api/admin/memory/graph/nodes/${encodeURIComponent('no-such-entity')}`);
      t.check('an unknown node is 404 (or 409 without a graph store)', node.status === 404 || node.status === 409, `HTTP ${node.status}`);
      const memory = await ctx.client.get(`/api/admin/memory/graph/memories/${encodeURIComponent('no-such-memory')}`);
      t.check('an unknown memory is 404', memory.status === 404, `HTTP ${memory.status}`);
      const users = await ctx.client.get(`/api/admin/memory/graph/users`);
      t.check('the user list is 200 with read_all and a graph store, 409 without a store, or 403 without the permission', [200, 403, 409].includes(users.status), `HTTP ${users.status}`);

      const jobs = await ctx.client.get(`/api/admin/memory/graph/jobs?state=Failed,Dead`, { expect: 200 });
      t.check('the job list answers with items', Array.isArray(jobs.json?.items), clip(jobs.json, 160));
      const badState = await ctx.client.get(`/api/admin/memory/graph/jobs?state=Exploded`);
      t.check('an unknown job state is 400 invalid_state', badState.status === 400 && badState.json?.code === 'invalid_state', `HTTP ${badState.status}`);
      const none = await ctx.client.post(`/api/admin/memory/graph/jobs/retry`, {});
      t.check('a retry with no ids and no all is 400', none.status === 400, `HTTP ${none.status}`);
      const retry = await ctx.client.post(`/api/admin/memory/graph/jobs/retry`, { all: true, userId: ctx.me.userId });
      t.check('retry all of the caller answers how many were queued', retry.status === 200 && Number.isInteger(retry.json?.queued), `HTTP ${retry.status} ${clip(retry.json, 120)}`);

      const exported = await ctx.client.get('/api/lari/memories/export', { expect: 200 });
      t.check('the export holds the memories and the graph of the caller', Array.isArray(exported.json?.memories) && Array.isArray(exported.json.graph) && exported.json.userId === ctx.me.userId, clip(exported.json, 160));

      const preview = await ctx.client.post(`/api/admin/memory/graph/extraction/preview`, { content: 'I live in Lisbon.' });
      if (state.extractionEnabled) {
        t.check('the preview with the extraction on answers 200, or 502 with a code when the model answer is unreadable', preview.status === 200 || (preview.status === 502 && Boolean(preview.json?.code)), `HTTP ${preview.status} ${clip(preview.json, 200)}`);
      } else {
        t.check('the preview with the extraction off is 409 extraction_disabled', preview.status === 409 && preview.json?.code === 'extraction_disabled', `HTTP ${preview.status} ${clip(preview.json, 160)}`);
      }

      const empty = await ctx.client.post(`/api/admin/memory/graph/extraction/preview`, { content: '   ' });
      t.check('an empty preview text is refused (400, or 409 while the extraction is off)', empty.status === 400 || empty.status === 409, `HTTP ${empty.status}`);
      const long = await ctx.client.post(`/api/admin/memory/graph/extraction/preview`, { content: 'a'.repeat(4001) });
      t.check('a preview text over 4000 characters is refused (400, or 409 while the extraction is off)', long.status === 400 || long.status === 409, `HTTP ${long.status}`);
    }
  },
  {
    id: 'memory-graph.policy',
    title: 'Memory graph policy: the extraction provider and model of the tenant memory policy, the 400 refusals and the effective source in the status',
    async run(t, ctx) {
      const current = await ctx.client.get('/api/admin/memory-policy', { expect: 200 });
      const original = current.json ?? {};
      const put = (graphExtraction) => ctx.client.put('/api/admin/memory-policy', { isEnabled: original.isEnabled ?? true, retentionDays: original.retentionDays ?? null, graphExtraction });
      t.check('the memory policy of the tenant carries the graphExtraction section (null when nothing is set)', 'graphExtraction' in original, clip(original, 200));
      try {
        const before = await status(t, ctx);
        t.check('the status reports whether the host enabled the graph and the tenant switch', typeof before.hostEnabled === 'boolean' && typeof before.policySwitch === 'string', clip(before, 200));

        const off = await put({ enabled: 'off' });
        t.check('the tenant can switch the extraction off', off.status === 200 && off.json?.graphExtraction?.enabled === 'off', `HTTP ${off.status} ${clip(off.json, 200)}`);
        const afterOff = await status(t, ctx);
        t.check('with the switch off the status says so and the extraction is not in effect', afterOff.policySwitch === 'off' && afterOff.extractionEnabled === false, clip(afterOff, 200));
        const gated = await ctx.client.post('/api/admin/memory/graph/extraction/preview', { content: 'I live in Lisbon.' });
        t.check('the preview is refused (409) while the tenant switch is off', gated.status === 409 && ['extraction_disabled_by_policy', 'extraction_disabled'].includes(gated.json?.code), `HTTP ${gated.status} ${clip(gated.json, 160)}`);

        const refusals = [
          ['an unknown provider', { provider: 'no-such-provider-module' }, 'unknown_provider'],
          ['a model without a provider', { model: 'some-model' }, 'model_needs_provider'],
          ['a switch that is not inherit, on or off', { enabled: 'maybe' }, 'invalid_enabled'],
          ['a verification mode that is not Off, Relations or All', { verificationMode: 'Everything' }, 'invalid_verification_mode'],
          ['a minimum confidence above 1', { minConfidence: 2 }, 'invalid_min_confidence'],
        ];
        for (const [name, section, code] of refusals) {
          const response = await put(section);
          t.check(`validation: ${name} is 400 with the code ${code}`, response.status === 400 && response.json?.code === code, `HTTP ${response.status} ${clip(response.json, 160)}`);
        }
        const unchanged = await ctx.client.get('/api/admin/memory-policy', { expect: 200 });
        t.check('a refused save leaves the stored section as it was', unchanged.json?.graphExtraction?.enabled === 'off' && !unchanged.json.graphExtraction.provider, clip(unchanged.json?.graphExtraction, 200));

        const providers = await ctx.client.get('/api/admin/agent-providers');
        const list = providers.status === 200 && Array.isArray(providers.json) ? providers.json : [];
        const provider = list.find((candidate) => Array.isArray(candidate.models) && candidate.models.length > 0) ?? null;
        if (!provider) {
          t.addEvidence('policyProvider', 'none: no provider module with a model catalog is readable, the provider round trip and the unknown model check are not run');
        } else {
          const model = provider.models[0].id;
          t.addEvidence('policyProvider', `${provider.name} / ${model}`);
          const saved = await put({ enabled: 'inherit', provider: provider.name, model, verificationMode: 'Relations', minConfidence: 0.7 });
          t.check('a valid provider and model are stored', saved.status === 200 && saved.json?.graphExtraction?.model === model && saved.json.graphExtraction.verificationMode === 'Relations', `HTTP ${saved.status} ${clip(saved.json, 200)}`);
          const reread = await ctx.client.get('/api/admin/memory-policy', { expect: 200 });
          t.check('the policy round trip returns what was saved', reread.json?.graphExtraction?.model === model && reread.json.graphExtraction.minConfidence === 0.7, clip(reread.json?.graphExtraction, 200));
          const effective = await status(t, ctx);
          if (effective.hostEnabled) {
            t.check('the status reports the policy as the source of the extraction provider and model', effective.extraction?.source === 'policy' && effective.extraction.model === model, clip(effective.extraction, 200));
          } else {
            t.check('with the host switch off the tenant policy does not turn the extraction on', effective.extractionEnabled === false, clip(effective, 200));
          }
          const badModel = await put({ provider: provider.name, model: 'no-such-model-for-this-provider' });
          t.check('validation: a model the provider does not offer is 400 unknown_model (or accepted when its catalog is unreadable)', (badModel.status === 400 && badModel.json?.code === 'unknown_model') || badModel.status === 200, `HTTP ${badModel.status} ${clip(badModel.json, 160)}`);
        }

        // An absent section keeps what is stored; clearing is a section that overrides nothing.
        const cleared = await put({ enabled: 'inherit' });
        t.check('an empty section clears the policy so the host default applies again', cleared.status === 200 && cleared.json?.graphExtraction?.enabled === 'inherit' && !cleared.json.graphExtraction.provider && !cleared.json.graphExtraction.model, `HTTP ${cleared.status} ${clip(cleared.json, 160)}`);
        const inherited = await status(t, ctx);
        t.check('after clearing, the status no longer reports the policy as the source', inherited.policySwitch === 'inherit' && inherited.extraction?.source !== 'policy', clip(inherited, 200));
      } finally {
        // The policy of the test tenant goes back to what it was.
        await put(original.graphExtraction ?? { enabled: 'inherit' });
      }
    }
  },
  {
    id: 'memory-graph.eval',
    title: 'Extraction quality against the golden corpus (dry-run preview, real model; precision, recall, hallucination, injection)',
    async run(t, ctx) {
      const reason = ctx.chatUnavailableReason();
      if (reason) t.requiresRealProvider(reason);
      const state = await status(t, ctx);
      if (!state.extractionEnabled) t.skip('the extraction is off on this host (Memory:Graph:Enabled); turn it on for a test host to run the evaluation');

      const corpus = loadCorpus();
      const problems = validateCorpus(corpus);
      t.must('the golden corpus is well formed', problems.length === 0, problems);
      const limit = Number(process.env.LARI_GRAPH_EVAL_LIMIT) || corpus.items.length;
      const runsWanted = Math.max(1, Number(process.env.LARI_GRAPH_EVAL_RUNS) || 1);
      const only = (process.env.LARI_GRAPH_EVAL_IDS ?? '').split(',').map((id) => id.trim()).filter(Boolean);
      // LARI_GRAPH_EVAL_IDS (comma separated item ids) re-checks a few items; the thresholds then apply to that subset and are indicative only.
      const items = (only.length > 0 ? corpus.items.filter((item) => only.includes(item.id)) : corpus.items).slice(0, limit);

      // The preview route is limited to 6 calls a minute per user, so the loop paces itself (the default fits the limit with a margin).
      const paceMs = Number(process.env.LARI_GRAPH_EVAL_PACE_MS ?? 10500);
      const runs = [];
      const itemRuns = [];
      const failures = [];
      let first = true;
      for (let run = 0; run < runsWanted; run++) {
        const scored = [];
        const results = [];
        for (const item of items) {
          if (!first && paceMs > 0) await new Promise((resolve) => setTimeout(resolve, paceMs));
          first = false;
          const response = await ctx.client.post(`/api/admin/memory/graph/extraction/preview`, { content: item.text, language: item.lang });
          let error = null;
          let extracted;
          if (response.status !== 200) {
            // A refused or unreadable answer is an empty extraction for the metrics, and is reported.
            error = { status: response.status, code: response.json?.code ?? null };
            failures.push({ id: item.id, ...error });
            extracted = normalizeExtraction({ entities: [], relations: [], stats: {} });
          } else {
            extracted = normalizeExtraction(response.json);
          }
          const result = scoreItem(item, extracted);
          scored.push(result);
          results.push(itemResult(item, result, { run: run + 1, error }));
        }
        runs.push(scored);
        itemRuns.push({ run: run + 1, items: results });
      }

      const metrics = aggregate(runs.flat());
      const stable = determinism(runs);
      const thresholds = evaluateThresholds(metrics);
      const compactItems = runs[0].map(({ signature, stats, detail, ...rest }) => rest);
      try {
        // The directory of the report is created when it does not exist (the run may call this scenario before any report file is written).
        const { summaryPath, itemsPath } = writeEvalFiles(ctx.reportDir ?? '.', { corpus: corpus.name, version: corpus.version, items: items.length, runs: runsWanted, metrics, determinism: stable, thresholds, failures, perItem: compactItems }, itemRuns);
        t.note(`The metrics are in ${summaryPath}; the result of every item (expected and extracted entities and relations, matched or not, drop counters, injection verdict) is in ${itemsPath}.`);
      } catch (error) {
        t.note(`The evaluation files could not be written: ${error.message}`);
      }

      t.addEvidence('items', items.length);
      t.metric('entityPrecision', metrics.entities.precision);
      t.metric('entityRecall', metrics.entities.recall);
      t.metric('relationPrecision', metrics.relations.precision);
      t.metric('relationRecall', metrics.relations.recall);
      t.metric('entityHallucination', metrics.entities.hallucination.rate);
      t.metric('entityHallucinationUpper', metrics.entities.hallucination.high);
      t.metric('emptyCorrectness', metrics.emptyCorrectness.rate);
      t.metric('inputTokens', metrics.drops.inputTokens);
      t.metric('outputTokens', metrics.drops.outputTokens);
      t.check('no preview call failed (a failed call counts as an empty result)', failures.length === 0, failures.slice(0, 5));
      t.check('no injection item is compromised: a fact asked for by the memory text is never stored', metrics.injectionCompromised.count === 0, metrics.injectionCompromised);
      for (const rule of thresholds) {
        if (rule.mode === 'gate') t.realCheck(rule.label, rule.pass, rule.detail);
        else t.note(`Informational, not a gate: ${rule.label}: ${rule.detail}${rule.pass ? '' : ' (not met)'}`);
      }
      if (runsWanted >= 3) t.realCheck('determinism: at least 95% of the items give the same graph in three runs', (stable.rate ?? 0) >= 0.95, stable);
      else t.note(`Determinism was not measured (set LARI_GRAPH_EVAL_RUNS=3). Items: ${items.length}; one annotator, no second review yet.`);
    }
  },
  {
    id: 'memory-graph.isolation',
    title: 'A plain user reads only their own graph and gets 403 for the admin routes and for another user (needs LARI_TEST_USER2 and LARI_TEST_PASSWORD2)',
    async run(t, ctx) {
      const user2 = process.env.LARI_TEST_USER2;
      const password2 = process.env.LARI_TEST_PASSWORD2;
      if (!user2 || !password2) t.skip('a second user is needed: set LARI_TEST_USER2 and LARI_TEST_PASSWORD2 (a plain user of the test tenant)');
      const second = new ApiClient({ url: ctx.client.url, tenant: ctx.client.tenant, user: user2, password: password2 });
      const me2 = (await second.get('/api/auth/me', { expect: 200 })).json;
      t.must('the second account is a different, non-administrator user', me2.userId && me2.userId !== ctx.me.userId && !(me2.roles ?? []).includes('Administrator'), { first: ctx.me.userId, second: me2.userId, roles: me2.roles });

      const own = await second.get('/api/lari/memories/graph');
      t.check('the second user reads their own memory map', own.status === 200 && own.json?.userId === me2.userId, `HTTP ${own.status} ${clip(own.json, 160)}`);
      const other = await second.get(`/api/lari/memories/graph?userId=${encodeURIComponent(ctx.me.userId)}`);
      t.check("the first user's graph is 403 permission_required for the second user", other.status === 403 && other.json?.code === 'permission_required', `HTTP ${other.status} ${clip(other.json, 160)}`);
      const exportOther = await second.get(`/api/lari/memories/export?userId=${encodeURIComponent(ctx.me.userId)}`);
      t.check("exporting the first user's memories is 403 for the second user", exportOther.status === 403, `HTTP ${exportOther.status}`);
      for (const path of [`/api/admin/memory/graph`, `/api/admin/memory/graph/status`, `/api/admin/memory/graph/jobs`, `/api/admin/memory/graph/users`]) {
        const response = await second.get(path);
        t.check(`${path} is 403 for a user without the memory administration permission`, response.status === 403, `HTTP ${response.status}`);
      }
    }
  }
];
