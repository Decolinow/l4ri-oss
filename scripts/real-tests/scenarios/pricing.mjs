// Pricing: the overview lists the models in use with the source of their price; a chat price override changes the
// recorded cost of the next run; reverting it restores the table price. Overrides are host-wide: they are tagged,
// scoped to one scenario and always reverted. The runs are made by the minimal agent of the base data (lari-demo-minimal).
import { ApiClient } from '../lib/client.mjs';
import { useFixture } from '../lib/fixtures.mjs';
import { findPriceRow, runAgent, setChatPrice } from '../lib/helpers.mjs';

export const suite = 'pricing';

const PROMPT = 'Reply with exactly the word OK.';
const IN_PER_1M = 1000;
const OUT_PER_1M = 2000;

const expectedCost = (usage) => (usage.input * IN_PER_1M + usage.output * OUT_PER_1M) / 1e6;

export const scenarios = [
  {
    id: 'pricing.overview',
    title: 'Overview lists the model in use with the source of its price',
    needs: ['agent:minimal'],
    async run(t, ctx) {
      const reason = ctx.chatUnavailableReason();
      if (reason) t.requiresRealProvider(reason);
      const agent = await useFixture(t, ctx, 'agent:minimal');
      const { result, usage } = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(result, usage);
      t.must('the run completed', result.state === 'Completed', result.terminal?.message);
      const { overview, rows } = await findPriceRow(ctx, ctx.model);
      t.check('the overview reports its catalog date and staleness', Boolean(overview.catalog?.asOf) && typeof overview.catalog.isStale === 'boolean', overview.catalog);
      t.check('the overview says price overrides are host-wide', overview.overridesScope === 'host', overview.overridesScope);
      const used = rows.find((row) => (row.usedByAgents ?? []).includes(agent.name)) ?? rows[0];
      if (!used) {
        if (ctx.offline) {
          t.skipCheck('the model appears in the overview', 'the offline model is in no price list', 'skipped');
          t.check('the run reports its cost as unpriced', usage.unpriced > 0, usage);
          return;
        }
        t.check(`the model '${ctx.model}' appears in the overview`, false, 'no row: the model is unknown to the price lists; costs will be unknown');
        return;
      }
      t.check('the row lists the agent that uses the model', (used.usedByAgents ?? []).includes(agent.name), used.usedByAgents);
      if (used.effective?.source === 'unknown') {
        // The overview and the run agree: no price is known. Fine for the offline model, a finding for a real one.
        t.check('the overview and the run agree that the model has no price', usage.unpriced > 0, usage);
        if (ctx.offline) {
          t.note('Offline model: the overview row has source "unknown" and no prices, as the run reports an unpriced cost.');
          return;
        }
        t.check(`the model '${ctx.model}' has a known price`, false, `the overview row of ${used.provider}/${used.modelId} has source "unknown": runs record no cost and budgets cannot count it`);
        return;
      }
      t.check("the effective price has a source (catalog, provider, override)", ['catalog', 'provider', 'override', 'table'].includes(used.effective?.source) || Boolean(used.effective?.source), used.effective);
      t.check('the effective price has an input and an output price', used.effective?.prices?.per_1m_input_tokens != null && used.effective.prices.per_1m_output_tokens != null, used.effective);
      t.check('the run recorded a cost for the priced model', usage.priced > 0 && usage.cost > 0, usage);
      t.metric('priceRow', { provider: used.provider, source: used.effective?.source, verified: used.isVerified, asOf: used.asOf });
    }
  },
  {
    id: 'pricing.override-follows',
    title: 'A chat price override changes the recorded cost of the next run; reverting restores the table price',
    needs: ['agent:minimal'],
    async run(t, ctx) {
      const reason = ctx.chatUnavailableReason();
      if (reason) t.requiresRealProvider(reason);
      const agent = await useFixture(t, ctx, 'agent:minimal');
      const base = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(base.result, base.usage);
      t.must('the baseline run completed', base.result.state === 'Completed', base.result.terminal?.message);
      const basePerToken = base.usage.priced > 0 ? base.usage.cost / base.usage.total : null;

      let last = null;
      const price = await setChatPrice(t, ctx, {
        inputPer1M: IN_PER_1M,
        outputPer1M: OUT_PER_1M,
        // The name a model resolves under is the provider's own: keep the override only when the next run is priced by it.
        verify: async () => {
          last = await runAgent(ctx.client, agent.name, PROMPT);
          t.addRun(last.result, last.usage);
          return last.usage.priced > 0 && Math.abs(last.usage.cost - expectedCost(last.usage)) <= expectedCost(last.usage) * 0.02 + 1e-9;
        }
      });
      t.addEvidence('overrideId', price.id);
      t.metric('overrideProviderName', price.provider);
      if (price.provider === 'unknown') ctx.finding(`The price override of '${ctx.model}' takes effect only under the provider name 'unknown' (the client reports no provider name); see the overview row of the model.`);
      t.check('the run after the override records the overridden cost', last?.usage.priced > 0 && Math.abs(last.usage.cost - expectedCost(last.usage)) <= expectedCost(last.usage) * 0.02 + 1e-9, { usage: last?.usage, expected: last && expectedCost(last.usage) });
      const { row } = await findPriceRow(ctx, ctx.model);
      if (row && row.provider.toLowerCase() === price.provider.toLowerCase()) t.check('the overview shows the override as the effective source', row.override != null && row.effective?.source === 'override', row.effective);
      else if (row) {
        t.skipCheck('the overview shows the override as the effective source', `the overview row is listed under '${row.provider}' while the override took effect under '${price.provider}'`, 'skipped');
        ctx.finding(`The overview row of '${ctx.model}' is listed under provider '${row.provider}' but the override only takes effect under '${price.provider}', so the Pricing screen does not show the override on that row.`);
      } else t.skipCheck('the overview shows the override as the effective source', 'the model has no overview row', 'skipped');

      await price.remove();
      const after = await runAgent(ctx.client, agent.name, PROMPT);
      t.addRun(after.result, after.usage);
      if (basePerToken == null) {
        t.check('after the revert the model is unpriced again (cost unknown)', after.usage.priced === 0, after.usage);
      } else {
        const perToken = after.usage.cost / after.usage.total;
        t.check('after the revert the cost per token is the table price again (within 10%)', Math.abs(perToken - basePerToken) <= basePerToken * 0.1, { before: basePerToken, after: perToken });
      }
      const overrides = (await ctx.client.get('/api/admin/pricing/overrides', { expect: 200 })).json ?? [];
      t.check('the override is gone from the list', !overrides.some((item) => item.id === price.id), 'still listed');
    }
  },
  {
    id: 'pricing.permission',
    title: 'Writing a price override needs lari.tenants.manage (clear message otherwise)',
    async run(t, ctx) {
      let client = ctx.client;
      if (ctx.permissions.has('lari.tenants.manage')) {
        const user2 = process.env.LARI_TEST_USER2;
        const password2 = process.env.LARI_TEST_PASSWORD2;
        if (!user2 || !password2) t.skip('the test account has lari.tenants.manage, so the refusal path cannot be exercised with it; set LARI_TEST_USER2 and LARI_TEST_PASSWORD2 (a user without the permission) to see it');
        client = new ApiClient({ url: ctx.client.url, tenant: ctx.client.tenant, user: user2, password: password2 });
        const me2 = (await client.get('/api/auth/me', { expect: 200 })).json;
        if ((me2.permissions ?? []).includes('lari.tenants.manage') || (me2.roles ?? []).includes('Administrator')) t.skip('the second user may manage tenants too, so the refusal path cannot be exercised');
      }
      const response = await client.post('/api/admin/pricing/overrides', { provider: 'unknown', modelName: 'rt-permission-probe', kind: 'chat', currency: 'USD', note: 'permission probe', prices: { per_1m_input_tokens: 1, per_1m_output_tokens: 1 } });
      if (response.status === 201) await ctx.client.del(`/api/admin/pricing/overrides/${response.json.id}`);
      t.check('the refusal is HTTP 403', response.status === 403, `HTTP ${response.status}`);
      t.note('The Pricing screen should say that the permission lari.tenants.manage is missing: check the wording in the UI.');
    }
  },
  {
    id: 'pricing.media-cost',
    title: 'Media cost recording',
    async run(t, ctx) {
      const media = ctx.modules.filter((module) => /media|image|speech|video|voice|avatar/i.test(`${module.category} ${module.name}`) && module.isEnabled);
      if (media.length === 0) t.skip('no media provider module is enabled on this host (image, speech, video and avatar generation are not exercised)');
      t.skip(`media modules are enabled (${media.map((module) => module.name).join(', ')}) but generation spends real money per call; exercise them by hand and read the cost in the usage analytics`);
    }
  }
];
