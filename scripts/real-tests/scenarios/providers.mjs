// Providers matrix: for every configured chat provider its docs assistant of the base data (lari-demo-docs-assistant-<provider>, on the
// provider's own default model) answers a deterministic prompt through a streaming run; usage and cost are read from the trace; per-agent provider options are
// checked; the Anthropic prompt cache is measured over a conversation; every embedding-capable provider embeds a batch of three documents.
import { VALUES } from '../fixtures/manifest.mjs';
import { useFixture } from '../lib/fixtures.mjs';
import { callToolPrompt, ledgerOfAgent, useEchoTool } from '../lib/helpers.mjs';
import { createCollection, probeEmbedding, searchCollection, sourcesOf, waitIndexed } from '../lib/rag.mjs';
import { camelKeys, eventsOfType, pick, outputText, startRun, toolCalls, usageOf, waitForRun } from '../lib/runs.mjs';
import { streamRun } from '../lib/signalr.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'providers';

const SYSTEM = 'You are a test assistant. Reply with exactly what the user asks for and nothing else.';

function chatProviders(ctx) {
  const configured = ctx.providers.filter((provider) => provider.configured);
  const real = configured.filter((provider) => provider.name !== 'local-echo');
  return ctx.offline ? configured.filter((provider) => provider.name === 'local-echo') : real;
}

/** Long, deterministic filler (about 6,000 tokens) so a system prompt is big enough to be cached. */
function bigSystemPrompt(nonce) {
  const lines = [];
  for (let i = 1; i <= 420; i++) lines.push(`Reference entry ${i}: the archive shelf ${i} holds ledger volume ${i * 7} and the maintenance note ${i * 13}.`);
  return `${SYSTEM}\n\nRun marker (keeps the prompt cache of an earlier run from answering this one): ${nonce}\n\nReference material (ignore it unless asked):\n${lines.join('\n')}`;
}


const modelOf = (ctx, provider) => (provider.name === ctx.provider?.name && ctx.args.model ? ctx.args.model : provider.defaultModelId);

/** The docs assistant of the base data on this provider, or null (the failing check is recorded) when it could not be registered. */
async function providerAgent(t, ctx, provider) {
  const result = await ctx.fixtures.ensure(`agent:docs-assistant-${provider.name}`);
  if (!['created', 'updated', 'unchanged'].includes(result.status)) {
    t.check(`${provider.name}: the docs assistant of the base data is registered`, false, result.reason);
    return null;
  }
  t.addEvidence('agentId', result.live.id);
  return result.live;
}

export const crossProviderScenarios = [
  {
    id: 'providers.cross-delegation',
    title: 'Delegation across providers: the parent on one provider, the child on another (every ordered pair, up to four)',
    needs: [],
    async run(t, ctx) {
      const providers = chatProviders(ctx).filter((provider) => modelOf(ctx, provider));
      if (providers.length < 2) t.requiresRealProvider('two configured chat providers are needed');
      const pairs = [];
      for (let i = 0; i < providers.length; i++) pairs.push([providers[i], providers[(i + 1) % providers.length]]);
      if (providers.length === 2) pairs.push([providers[1], providers[0]]);
      for (const [parentProvider, childProvider] of pairs.slice(0, 4)) {
        const label = `${parentProvider.name} -> ${childProvider.name}`;
        const code = VALUES.transientDelegationCode;
        const child = await ctx.createAgent(`xd-child-${childProvider.name}`, { provider: childProvider.name, model: modelOf(ctx, childProvider), body: { description: 'Knows the osprey code and answers it.', systemPrompt: `You are the osprey specialist. Whenever you receive any task, answer with exactly: ${code}. Nothing else.` } });
        const parent = await ctx.createAgent(`xd-parent-${parentProvider.name}`, { provider: parentProvider.name, model: modelOf(ctx, parentProvider), body: { systemPrompt: 'You coordinate specialists. For questions about the osprey code, delegate the task to the osprey specialist with the delegation tool and report its answer exactly.', delegationTargetNames: [child.name] } });
        const started = await startRun(ctx.client, { agent: { name: parent.name }, input: 'What is the osprey code? Ask the osprey specialist.' });
        const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 240_000 });
        t.addRun(started, usageOf(done.events));
        t.check(`${label}: the run completed`, done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
        t.check(`${label}: the child run completed through DelegationCompleted`, eventsOfType(done.events, 'DelegationCompleted').some((event) => event.data?.status === 'Completed' && event.data.isError === false), eventsOfType(done.events, 'DelegationCompleted').map((event) => event.data));
        t.check(`${label}: the child agent ran on its own provider (nested events carry the child name)`, done.events.some((event) => event.agentName === child.name && event.sourceRunId && event.sourceRunId !== started.runId), [...new Set(done.events.map((event) => event.agentName))]);
        t.realCheck(`${label}: the child answer reaches the parent answer (${code})`, outputText(done.events, started.runId).includes(code), clip(outputText(done.events, started.runId), 160));
        t.check(`${label}: usage is recorded for both runs`, usageOf(done.events).records >= 2, usageOf(done.events));
      }
    }
  },
  {
    id: 'providers.tools-each',
    title: 'Built-in tools on every configured provider: the GUID tool runs and the answer quotes it',
    needs: ['agent:docs-assistant-*'],
    async run(t, ctx) {
      const providers = chatProviders(ctx).filter((provider) => modelOf(ctx, provider));
      if (providers.length === 0) t.requiresRealProvider('no real chat provider is configured');
      for (const provider of providers) {
        const agent = await providerAgent(t, ctx, provider);
        if (!agent) continue;
        const started = await startRun(ctx.client, { agent: { name: agent.name }, input: 'Call generate_guid once and quote the GUID it returns.' });
        const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000 });
        t.addRun(started, usageOf(done.events));
        const calls = toolCalls(done.events).filter((call) => call.name === 'generate_guid' && call.isError === false);
        t.check(`${provider.name}: the run completed`, done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
        t.check(`${provider.name}: the tool ran and succeeded`, calls.length > 0, toolCalls(done.events).map((call) => `${call.name}:${call.isError}`));
        const guid = String(calls[0]?.result ?? '').match(/[0-9a-f]{8}-[0-9a-f-]{27}/i)?.[0];
        t.realCheck(`${provider.name}: the answer quotes the GUID the tool returned`, Boolean(guid) && outputText(done.events, started.runId).toLowerCase().includes(guid.toLowerCase()), clip(outputText(done.events, started.runId), 160));
      }
    }
  },
  {
    id: 'providers.approval-each',
    title: 'Tool approval on every configured provider: the run pauses, the approval resumes it, the answer cites the result',
    needs: ['tool:echo-approval', 'agent:docs-assistant-*'],
    async run(t, ctx) {
      const providers = chatProviders(ctx).filter((provider) => modelOf(ctx, provider));
      if (providers.length === 0) t.requiresRealProvider('no real chat provider is configured');
      for (const provider of providers) {
        const { exposedName, marker } = await useEchoTool(t, ctx, 'approval');
        const agent = await providerAgent(t, ctx, provider);
        if (!agent) continue;
        const started = await startRun(ctx.client, { agent: { name: agent.name }, input: callToolPrompt(ctx, exposedName) });
        const paused = await waitForRun(ctx.client, started.runId, { stopAtApproval: true, timeoutMs: 120_000 });
        t.check(`${provider.name}: the run paused for approval`, paused.paused, `${paused.state}: ${paused.terminal?.message ?? ''}`);
        if (!paused.paused) continue;
        const toolCallId = eventsOfType(paused.events, 'ApprovalRequested')[0]?.data?.toolCallId;
        await ctx.client.post(`/api/lari/runs/${started.runId}/approvals/${encodeURIComponent(toolCallId)}/approve`, {}, { expect: 200 });
        const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000 });
        t.addRun(started, usageOf(done.events));
        t.check(`${provider.name}: the run completed after the approval`, done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
        t.check(`${provider.name}: the approved tool ran once`, toolCalls(done.events).filter((call) => call.name === exposedName && call.isError === false).length === 1, toolCalls(done.events).map((call) => `${call.name}:${call.isError}`));
        t.realCheck(`${provider.name}: the answer cites the tool result (the marker)`, outputText(done.events, started.runId).includes(marker), clip(outputText(done.events, started.runId), 160));
      }
    }
  }
];

export const scenarios = [
  {
    id: 'providers.chat-matrix',
    title: 'Per provider: default model, deterministic PONG, usage and cost in the trace',
    needs: ['agent:docs-assistant-*'],
    async run(t, ctx) {
      const providers = chatProviders(ctx);
      if (providers.length === 0) t.requiresRealProvider('no real chat provider is configured');
      for (const provider of providers) {
        const model = provider.name === ctx.provider?.name && ctx.args.model ? ctx.args.model : provider.defaultModelId ?? (provider.name === 'local-echo' ? 'local-echo-1' : null);
        if (!model) {
          t.check(`${provider.name}: a default model is known`, false, 'no default model: pass --model');
          continue;
        }
        const agent = await providerAgent(t, ctx, provider);
        if (!agent) continue;
        const ledgerBefore = await ledgerOfAgent(ctx, agent.id);
        const started = await startRun(ctx.client, { agent: { name: agent.name }, input: 'Reply with exactly the word PONG' });
        const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000 });
        const usage = usageOf(done.events);
        t.addRun(started, usage);
        t.check(`${provider.name} (${model}): the run completed`, done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
        const answer = outputText(done.events, started.runId).trim();
        t.realCheck(`${provider.name}: the answer is exactly PONG`, /^[\s"'`*.!]*PONG[\s"'`*.!]*$/i.test(answer), clip(answer, 120));
        t.check(`${provider.name}: usage tokens are reported (> 0)`, usage.input > 0 && usage.output > 0, usage);
        const priced = usage.priced > 0;
        if (provider.name === 'local-echo') t.check('local-echo: the cost is unpriced (no price list)', !priced || usage.cost >= 0, usage);
        else if (priced && /(^|\/)free$|:free$/i.test(String(model))) t.check(`${provider.name}: a free model (${model}) reports a cost of 0`, usage.cost === 0, usage);
        else if (priced) t.check(`${provider.name}: the priced model reports a cost > 0`, usage.cost > 0, usage);
        else {
          t.check(`${provider.name}: the default model has a price`, false, `no price for ${model}: the run records an unknown cost (add an override or check the catalog)`);
        }
        t.metric(`matrix.${provider.name}`, { model, tokens: usage.total, cost: usage.cost, priced, durationMs: done.ms, answer: clip(answer, 60) });
        // The usage ledger agrees with the trace once the background write has landed (within 20%).
        // The agent is persistent: its ledger holds the runs of earlier days too, so the growth is compared, not the total.
        const ledger = await ctx.until(async () => {
          const row = await ledgerOfAgent(ctx, agent.id);
          return row.tokens > ledgerBefore.tokens ? row : null;
        }, { timeoutMs: 20_000 });
        t.check(`${provider.name}: the usage ledger holds the run's tokens`, ledger && Math.abs(ledger.tokens - ledgerBefore.tokens - usage.total) <= Math.max(2, usage.total * 0.2), { ledgerGrowth: ledger ? ledger.tokens - ledgerBefore.tokens : null, trace: usage.total });
      }
    }
  },
  {
    id: 'providers.streaming',
    title: 'Streaming run: incremental events by polling and live over SignalR',
    needs: ['agent:minimal'],
    async run(t, ctx) {
      const reason = ctx.chatUnavailableReason();
      if (reason) t.requiresRealProvider(reason);
      const agent = await useFixture(t, ctx, 'agent:minimal');
      const started = await startRun(ctx.client, { agent: { name: agent.name }, input: ctx.offline ? 'count: one two three four five six seven eight nine ten' : 'Write the numbers from 1 to 40 separated by single spaces, nothing else.' });
      // Subscribe at once, in parallel with polling: the live path sees events as they are published.
      const live = streamRun(ctx.client, started.runId, { timeoutMs: 180_000 });
      const polled = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000 });
      const stream = await live;
      t.addRun(started, usageOf(polled.events));
      t.must('the run completed', polled.state === 'Completed', `${polled.state}: ${polled.terminal?.message ?? ''}`);
      const deltas = eventsOfType(polled.events, 'OutputDeltaProduced');
      t.check('the answer arrived in more than one delta event', deltas.length >= 2, `${deltas.length} delta`);
      const stamps = deltas.map((event) => Date.parse(event.timestamp));
      t.realCheck('the deltas are spread over time (the model streamed, it was not sent at once)', stamps.length > 1 && stamps.at(-1) - stamps[0] >= 150, `${stamps.at(-1) - stamps[0]} ms between the first and last delta`);
      t.check('the event sequence is strictly increasing', polled.events.every((event, index) => index === 0 || event.sequence > polled.events[index - 1].sequence), 'sequence not increasing');
      if (stream.ok) {
        const liveTypes = stream.events.map((entry) => entry.event.type);
        t.check('SignalR: the hub delivered the run events and the terminal event', liveTypes.includes('RunCompleted'), liveTypes.join(','));
        t.check('SignalR: the same delta events as the events route', liveTypes.filter((type) => type === 'OutputDeltaProduced').length === deltas.length, `${liveTypes.filter((type) => type === 'OutputDeltaProduced').length} vs ${deltas.length}`);
        const arrivals = stream.events.filter((entry) => entry.event.type === 'OutputDeltaProduced').map((entry) => entry.receivedAt);
        t.realCheck('SignalR: the deltas arrived live over time', arrivals.length > 1 && arrivals.at(-1) - arrivals[0] >= 100, `${arrivals.at(-1) - arrivals[0]} ms`);
        t.metric('streamPath', 'signalr-websocket');
      } else {
        t.check('SignalR: the run hub connection works', false, stream.error);
        t.metric('streamPath', `polling (SignalR failed: ${stream.error})`);
      }
    }
  },
  {
    id: 'providers.agent-options',
    title: 'Per-agent provider options are stored and take effect (Anthropic prompt caching in the trace)',
    needs: [],
    async run(t, ctx) {
      const providers = chatProviders(ctx).filter((provider) => provider.name !== 'local-echo');
      if (providers.length === 0) t.requiresRealProvider('no real chat provider is configured');
      for (const provider of providers) {
        const response = await ctx.client.get(`/api/admin/agent-providers/${provider.name}/options`);
        const options = response.ok ? (response.json?.options ?? []) : [];
        t.metric(`options.${provider.name}`, options.map((option) => `${option.name}:${option.type}`));
        if (options.length === 0) {
          t.skipCheck(`${provider.name}: agent-overridable options`, 'the provider declares none');
          continue;
        }
        const pick = options.find((option) => option.type === 'bool') ?? options.find((option) => option.type === 'enum' && (option.allowedValues ?? []).length > 1);
        if (!pick) {
          t.skipCheck(`${provider.name}: set an option`, 'no boolean or enum option to flip');
          continue;
        }
        const value = pick.type === 'bool' ? String(pick.providerValue !== 'true') : pick.allowedValues.map((entry) => entry.value).find((entry) => entry !== pick.providerValue);
        const agent = await ctx.createAgent(`options-${provider.name}`, { provider: provider.name, model: provider.defaultModelId, body: { systemPrompt: SYSTEM, providerOptions: { [pick.name]: value } } });
        t.check(`${provider.name}: the option ${pick.name}=${value} is stored on the agent`, agent.providerOptions?.[pick.name] === value, agent.providerOptions);
      }
      const anthropic = providers.find((provider) => provider.name === 'anthropic');
      if (!anthropic) {
        t.skipCheck('Anthropic prompt caching is visible in the trace', 'the anthropic provider is not configured');
        return;
      }
      const system = bigSystemPrompt(ctx.stamp);
      const cached = await ctx.createAgent('cache-on', { provider: 'anthropic', model: anthropic.defaultModelId, body: { systemPrompt: system, providerOptions: { PromptCaching: 'true', CacheTtl: '5m' } } });
      const plain = await ctx.createAgent('cache-off', { provider: 'anthropic', model: anthropic.defaultModelId, body: { systemPrompt: system, providerOptions: { PromptCaching: 'false' } } });
      const run = async (agent) => {
        const started = await startRun(ctx.client, { agent: { name: agent.name }, input: 'Reply with exactly the word PONG' });
        const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000 });
        t.addRun(started, usageOf(done.events));
        return camelKeys(pick(eventsOfType(done.events, 'UsageRecorded')[0]?.data, 'tokens'));
      };
      const first = await run(cached);
      const second = await run(cached);
      const off = await run(plain);
      t.metric('promptCache', { first, second, off });
      t.check('caching on: the first run writes the prompt cache (cacheWriteTokens > 0)', (first.cacheWriteTokens ?? 0) > 0, first);
      t.check('caching on: the second run reads the cache (cacheReadTokens > 0)', (second.cacheReadTokens ?? 0) > 0, second);
      t.check('caching off: the same prompt records no cache tokens', !(off.cacheWriteTokens > 0) && !(off.cacheReadTokens > 0), off);
    }
  },
  {
    id: 'providers.prefix-cache',
    title: 'Anthropic prompt cache over a five-turn conversation, five times with caching on and five times off',
    needs: [],
    async run(t, ctx) {
      const anthropic = chatProviders(ctx).find((provider) => provider.name === 'anthropic');
      if (!anthropic) t.requiresRealProvider('the anthropic provider is not configured');
      const model = modelOf(ctx, anthropic);
      const inputs = ['Reply with exactly the word ONE', 'Reply with exactly the word TWO', 'Reply with exactly the word THREE', 'Reply with exactly the word FOUR', 'Reply with exactly the word FIVE'];
      const totals = {};
      for (const caching of ['true', 'false']) {
        const conversations = [];
        for (let repeat = 1; repeat <= 5; repeat++) {
          // A new system prompt per conversation, so no conversation starts from the cache of an earlier one.
          const agent = await ctx.createAgent(`prefix-${caching}-${repeat}`, { provider: 'anthropic', model, body: { systemPrompt: bigSystemPrompt(`${ctx.stamp}-${caching}-${repeat}`), providerOptions: { PromptCaching: caching, CacheTtl: '5m' } } });
          const rounds = [];
          let sessionId;
          for (const input of inputs) {
            const started = await startRun(ctx.client, { agent: { name: agent.name }, input, sessionId });
            sessionId = started.sessionId;
            const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000 });
            const usage = usageOf(done.events);
            t.addRun(started, usage);
            t.must(`caching ${caching}, conversation ${repeat}, round ${rounds.length + 1}: the run completed`, done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
            const tokens = eventsOfType(done.events, 'UsageRecorded').map((event) => camelKeys(pick(event.data, 'tokens')));
            const sum = (name) => tokens.reduce((total, entry) => total + (entry?.[name] ?? 0), 0);
            const round = { input: sum('inputTokens'), cacheRead: sum('cacheReadTokens'), cacheWrite: sum('cacheWriteTokens'), cost: usage.cost, unpriced: usage.unpriced };
            // The input count of Anthropic leaves the cached tokens out.
            const prompt = round.input + round.cacheRead + round.cacheWrite;
            round.hitRatio = prompt > 0 ? Number((round.cacheRead / prompt).toFixed(3)) : 0;
            rounds.push(round);
          }
          conversations.push(rounds);
        }
        const all = conversations.flat();
        const later = conversations.flatMap((rounds) => rounds.slice(1));
        totals[caching] = {
          cost: all.reduce((total, round) => total + round.cost, 0),
          unpriced: all.reduce((total, round) => total + round.unpriced, 0),
          laterHitRatio: later.reduce((total, round) => total + round.hitRatio, 0) / later.length
        };
        t.metric(`prefixCache.${caching === 'true' ? 'on' : 'off'}`, { model, ...totals[caching], conversations });
      }
      t.check('caching on: the later rounds read the cache', totals.true.laterHitRatio > 0, totals.true);
      t.check('caching off: no round reads the cache', totals.false.laterHitRatio === 0, totals.false);
      t.check('every call is priced, so the two costs compare', totals.true.unpriced === 0 && totals.false.unpriced === 0, totals);
    }
  },
  {
    id: 'providers.embeddings',
    title: 'Embeddings per capable provider: vector length, batch of three, similarity order, usage',
    needs: [],
    async run(t, ctx) {
      const capable = ctx.providers.filter((provider) => provider.configured && provider.embedCapable && (ctx.offline ? provider.name === 'local-echo' : provider.name !== 'local-echo'));
      if (capable.length === 0) t.requiresRealProvider('no embedding-capable provider is configured (OpenRouter and Google Gemini embed)');
      const documents = [
        { name: 'cat-1.md', text: '# A cat\n\nThe cat sat on the warm windowsill and purred in the afternoon sun.\n' },
        { name: 'cat-2.md', text: '# A kitten\n\nA kitten curled up asleep in the sunny window next to the plants.\n' },
        { name: 'finance.md', text: '# Revenue\n\nQuarterly revenue grew twelve percent, driven by subscription sales and lower churn.\n' }
      ];
      for (const provider of capable) {
        const probe = await probeEmbedding(ctx, provider.name);
        if (probe.error) {
          t.check(`${provider.name}: the embedding size can be measured`, false, probe.error);
          continue;
        }
        t.metric(`embeddingDimensions.${provider.name}`, probe.dimensions);
        t.check(`${provider.name}: the mismatch error names both sizes`, /returned \d+ dimensions/.test(probe.message) && /expects 7/.test(probe.message), probe.message);
        const collection = await createCollection(ctx, { name: ctx.tmp(`emb-${provider.name}`.slice(0, 40)), dimensions: probe.dimensions, module: provider.name, scenario: true });
        const form = new FormData();
        for (const doc of documents) form.append('Files', new Blob([doc.text], { type: 'text/markdown' }), doc.name);
        const before = (await ctx.client.get('/api/admin/analytics/usage', { expect: 200 })).json;
        const imported = await ctx.client.request('POST', `/api/admin/rag/collections/${collection.id}/import`, { form, timeoutMs: 180_000 });
        t.check(`${provider.name}: a batch of 3 documents imported (HTTP 200 or 202)`, imported.status === 200 || imported.status === 202, `HTTP ${imported.status} ${imported.text.slice(0, 200)}`);
        const results = Array.isArray(imported.json) ? imported.json : [];
        t.check(`${provider.name}: every file of the batch succeeded`, results.length === 3 && results.every((entry) => entry.succeeded !== false), results);
        const state = await waitIndexed(ctx, collection.id, { timeoutMs: 180_000, expected: 3 });
        t.check(`${provider.name}: all 3 documents are Ready with chunks`, state.ready.length === 3 && state.chunks >= 3, state.docs.map((doc) => `${doc.title}:${doc.status}:${doc.error ?? ''}`));
        const search = await searchCollection(ctx, collection.id, 'a feline resting near a window', 3);
        const order = sourcesOf(search.results);
        const catRanks = order.map((source, index) => (/cat|kitten/i.test(source) ? index : -1)).filter((index) => index >= 0);
        if (ctx.offline) {
          t.check(`${provider.name}: search returns the three documents`, order.length === 3, order);
          t.skipCheck(`${provider.name}: the cat documents rank above the finance document`, 'the offline hashed embedding is lexical: no shared words between the query and the cats', 'requires-real-provider');
        } else {
          t.check(`${provider.name}: the two cat documents rank above the finance document (similarity sanity)`, catRanks.length === 2 && catRanks.every((rank) => rank < 2), order);
        }
        t.check(`${provider.name}: scores are sorted high to low`, search.results.every((result, index) => index === 0 || search.results[index - 1].score >= result.score), search.results.map((result) => result.score));
        const after = await ctx.until(async () => {
          const report = (await ctx.client.get('/api/admin/analytics/usage', { expect: 200 })).json;
          const sum = (report) => (report.embeddingByPurpose ?? []).reduce((total, row) => total + (row.totalTokens ?? row.tokens ?? 0), 0);
          return sum(report) > sum(before) ? report : null;
        }, { timeoutMs: 20_000 });
        t.check(`${provider.name}: the embedding usage ledger recorded tokens for the batch`, Boolean(after), 'embeddingByPurpose did not grow');
        if (after && !ctx.offline) {
          const costOf = (report) => (report.embeddingByPurpose ?? []).reduce((total, row) => total + (row.totalCost ?? row.cost ?? 0), 0);
          t.check(`${provider.name}: the embedding model is priced (cost grew)`, costOf(after) > costOf(before), 'cost did not grow: the embedding model has no price');
        }
        t.addEvidence('collectionId', collection.id);
      }
    }
  }
];
scenarios.push(...crossProviderScenarios);
