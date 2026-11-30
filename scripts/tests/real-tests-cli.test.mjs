// Unit tests of the pure helpers of the `cli` suite of the real-world validation (scripts/real-tests/lib/cli.mjs): route discovery with the Haiku
// guard, the cost the catalogue gives, the event-shape invariants and the leak detectors. No host, no network, no key.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { CORE_ANSWER_TYPES, DEFAULT_HAIKU, answerOf, cliAgentBody, expectedCost, nearly, pickRoute, providerKeyFailure, providerKeyReason, rawStreamLeak, secretLeaks, shapeDifference, shapeProblems, usageDetail } from '../real-tests/lib/cli.mjs';

const options = (models, kind = 'claude-code') => [{ executionKind: kind, profileId: 'claude-code', revision: '1', connections: [{ id: 'anthropic', provider: 'anthropic', revision: '1', models: models.map((id) => ({ id, name: id })) }] }];

test('the route is a Haiku model of the Claude Code profile: the cheapest default, a pinned one, never a dearer model', () => {
  assert.deepEqual(pickRoute(options(['claude-sonnet-5-5', DEFAULT_HAIKU])), { profileId: 'claude-code', connectionId: 'anthropic', provider: 'anthropic', modelId: DEFAULT_HAIKU });
  assert.equal(pickRoute(options(['claude-haiku-4-5', DEFAULT_HAIKU])).modelId, DEFAULT_HAIKU, 'the cheapest Haiku is preferred');
  assert.equal(pickRoute(options(['claude-haiku-4-5', 'claude-sonnet-5-5'])).modelId, 'claude-haiku-4-5');
  assert.equal(pickRoute(options([DEFAULT_HAIKU, 'claude-haiku-4-5']), { wanted: 'claude-haiku-4-5' }).modelId, 'claude-haiku-4-5');
  assert.match(pickRoute(options(['claude-sonnet-5-5'])).reason, /no Haiku model/);
  assert.match(pickRoute(options([DEFAULT_HAIKU]), { wanted: 'claude-sonnet-5-5' }).reason, /not a Haiku model offered/);
  assert.match(pickRoute([]).reason, /no claude-code execution profile/);
  assert.match(pickRoute(options(['claude-haiku-4-5'], 'codex')).reason, /no claude-code execution profile/);
  assert.match(pickRoute(undefined).reason, /--cli-agents/, 'the reason names how to enable the profile');
});

test('the agent body carries the CLI fields and no native provider', () => {
  const body = cliAgentBody({ profileId: 'p', connectionId: 'c', modelId: 'm' }, 'lari-demo-tmp-cli-x', { toolNames: ['t'] });
  assert.equal(body.executionKind, 'claude-code');
  assert.deepEqual([body.executionProfileId, body.providerConnectionId, body.modelId, body.name], ['p', 'c', 'm', 'lari-demo-tmp-cli-x']);
  assert.deepEqual(body.toolNames, ['t']);
  assert.ok(!('chatClientName' in body));
  assert.ok(body.tags.includes('lari-demo-tmp'));
});

const usageEvent = (tokens, cost) => ({ type: 'UsageRecorded', sequence: 5, data: { Tokens: tokens, EstimatedCost: cost } });

test('usage is summed with the cache parts, whatever the case of the keys, and unpriced records are counted apart', () => {
  const sum = usageDetail([usageEvent({ InputTokens: 10, OutputTokens: 5, CacheReadTokens: 1000, CacheWriteTokens: 200 }, 0.001), { type: 'UsageRecorded', data: { tokens: { inputTokens: 1, outputTokens: 2 } } }, { type: 'OutputDeltaProduced' }]);
  assert.deepEqual(sum, { input: 11, output: 7, cacheRead: 1000, cacheWrite: 200, cost: 0.001, records: 2, unpriced: 1 });
});

test('the expected cost applies each rate to its own tokens (Haiku 5.5: 0.1 / 0.5 / 0.01 / 0.125 per million)', () => {
  const prices = { per_1m_input_tokens: 0.1, per_1m_output_tokens: 0.5, per_1m_cache_read_tokens: 0.01, per_1m_cache_write_tokens: 0.125 };
  const cost = expectedCost({ input: 10, output: 20, cacheRead: 10_000, cacheWrite: 4_000 }, prices);
  assert.ok(nearly(cost, (10 * 0.1 + 20 * 0.5 + 10_000 * 0.01 + 4_000 * 0.125) / 1e6));
  assert.equal(expectedCost({ input: 1, output: 0, cacheRead: 5, cacheWrite: 0 }, { per_1m_input_tokens: 1 }), null, 'a missing rate that is needed gives null, never a guess');
  assert.equal(expectedCost({ input: 0, output: 0, cacheRead: 0, cacheWrite: 0 }, { per_1m_input_tokens: 1 }), 0);
  assert.equal(expectedCost({ input: 1, output: 1 }, null), null);
  assert.ok(nearly(1.01, 1) && !nearly(1.03, 1));
});

const ev = (type, sequence, data) => ({ type, sequence, data });

test('a well-formed run has no shape problem; each invariant has its own message', () => {
  const good = [ev('RunStarted', 1), ev('OutputDeltaProduced', 2, 'x'), ev('UsageRecorded', 3), ev('RunCompleted', 4, { output: 'x' })];
  assert.deepEqual(shapeProblems(good, { outputOf: 'x' }), []);
  assert.match(shapeProblems(good, { outputOf: 'y' }).join(), /differs from the streamed deltas/);
  assert.match(shapeProblems([]).join(), /no events/);
  assert.match(shapeProblems([ev('OutputDeltaProduced', 1), ev('RunCompleted', 2)]).join(), /not RunStarted/);
  assert.deepEqual(shapeProblems([ev('BudgetExceeded', 1)], { requireStart: false }), []);
  assert.match(shapeProblems([ev('RunStarted', 2), ev('RunCompleted', 2)]).join(), /sequence not increasing/);
  assert.match(shapeProblems([ev('RunStarted', 1), ev('RunCompleted', 2), ev('RunFailed', 3)]).join(), /2 terminal events/);
  assert.match(shapeProblems([ev('RunStarted', 1), ev('RunCompleted', 2), ev('OutputDeltaProduced', 3)]).join(), /not the last|outside the run/);
  assert.match(shapeProblems([ev('RunStarted', 1), ev('Nonsense', 2), ev('RunCompleted', 3)]).join(), /unknown event types: Nonsense/);
  assert.match(shapeProblems([ev('RunStarted', 1), ev('ToolCallCompleted', 2, { toolCallId: 'a' }), ev('RunCompleted', 3)]).join(), /without a ToolCallRequested/);
  assert.deepEqual(shapeProblems([ev('RunStarted', 1), ev('ToolCallRequested', 2, { toolCallId: 'a' }), ev('ToolCallCompleted', 3, { toolCallId: 'a' }), ev('RunCompleted', 4)]), []);
  assert.match(shapeProblems([ev('RunStarted', 1), ev('UsageRecorded', 2), ev('RunCancelled', 3), ev('UsageRecorded', 4)]).join(), /outside the run|not the last/);
});

test('the event type difference is two sorted lists; the core answer types are the ones a plain answer shares', () => {
  const cli = [ev('RunStarted', 1), ev('ToolCallRequested', 2), ev('RunCompleted', 3)];
  const native = [ev('RunStarted', 1), ev('ModelRequestStarted', 2), ev('AgentStarted', 3), ev('RunCompleted', 4)];
  assert.deepEqual(shapeDifference(cli, native), { cliOnly: ['ToolCallRequested'], nativeOnly: ['AgentStarted', 'ModelRequestStarted'] });
  assert.deepEqual(CORE_ANSWER_TYPES, ['RunStarted', 'OutputDeltaProduced', 'UsageRecorded', 'RunCompleted']);
});

test('the answer is the root output deltas joined; a child run is left out', () => {
  const events = [{ type: 'OutputDeltaProduced', runId: 'r', data: 'PO' }, { type: 'OutputDeltaProduced', runId: 'r', message: 'NG' }, { type: 'OutputDeltaProduced', runId: 'c', sourceRunId: 'c', data: 'child' }];
  assert.equal(answerOf(events, 'r'), 'PONG');
});

test('a raw stream-json line or field in a visible text is detected; ordinary braces are not', () => {
  assert.equal(rawStreamLeak('{"type":"stream_event","event":{"type":"content_block_delta"}}'), 'a stream-json line');
  assert.equal(rawStreamLeak('PONG\n{"type":"result","subtype":"success"}'), 'a stream-json line');
  assert.equal(rawStreamLeak('x "session_id": "abc"'), 'a stream-json field');
  assert.equal(rawStreamLeak('{"type":"text_delta","text":"hi"}'), 'a stream-json field');
  assert.equal(rawStreamLeak('PONG'), null);
  assert.equal(rawStreamLeak('Here is JSON: {"name":"a","type":"person"}'), null);
  assert.equal(rawStreamLeak(undefined), null);
});

test('secret-like text is named, never echoed; clean events pass', () => {
  assert.deepEqual(secretLeaks({ a: 'hello', b: [1, 2] }), []);
  assert.ok(secretLeaks('key sk-ant-api03-abcdefghij').includes('an Anthropic key'));
  assert.ok(secretLeaks('ANTHROPIC_API_KEY=x').includes('the key variable name'));
  assert.ok(secretLeaks('Authorization: Bearer abcdefghijklmnopqrstuv').includes('a bearer token'));
  assert.ok(secretLeaks('LARI_BRIDGE_TOKEN').length > 0);
  assert.ok(secretLeaks('X-Api-Key: y').length > 0);
  assert.ok(!JSON.stringify(secretLeaks('sk-ant-api03-abcdefghij')).includes('abcdefghij'));
});

test('the skip reason says the Anthropic provider module has no ApiKey, unless the connection carries its own key', () => {
  const missing = [{ name: 'openai', missing: [] }, { name: 'anthropic', missing: ['ApiKey'] }];
  assert.match(providerKeyReason(missing, {}), /Anthropic provider module has no ApiKey/);
  assert.match(providerKeyReason(missing, {}), /Admin > Modules/);
  assert.equal(providerKeyReason(missing, { LARI_CLI_ENV_KEY: '1' }), null);
  assert.equal(providerKeyReason([{ name: 'anthropic', missing: [] }], {}), null);
  assert.equal(providerKeyReason([], {}), null);
  assert.equal(providerKeyReason(undefined, {}), null);
});

test('a run that failed because the module has no key is recognised from its events', () => {
  assert.equal(providerKeyFailure([{ type: 'RunFailed', data: { message: 'The anthropic provider module has no ApiKey configured for this tenant; set it under Admin > Modules.' } }]), true);
  assert.equal(providerKeyFailure([{ type: 'RunFailed', data: { message: 'rate limited' } }]), false);
  assert.equal(providerKeyFailure(undefined), false);
});

test('a Completed needs a Requested before it: a native batch Requested has no call id, a CLI one carries it and must match', () => {
  const nativeBatch = [ev('RunStarted', 1), ev('ToolCallRequested', 2, undefined), ev('ToolCallCompleted', 3, { toolCallId: 'x' }), ev('RunCompleted', 4)];
  assert.deepEqual(shapeProblems(nativeBatch), []);
  const cli = [ev('RunStarted', 1), ev('ToolCallRequested', 2, { toolCallId: 'ws-1', toolName: 'workspace_read_file' }), ev('ToolCallCompleted', 3, { toolCallId: 'ws-1' }), ev('RunCompleted', 4)];
  assert.deepEqual(shapeProblems(cli), []);
  cli[2] = ev('ToolCallCompleted', 3, { toolCallId: 'ws-2' });
  assert.match(shapeProblems(cli).join(), /without a ToolCallRequested of the same call/);
});
