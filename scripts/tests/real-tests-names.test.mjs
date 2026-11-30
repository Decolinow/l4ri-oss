// The names of the objects the real-test harness creates are stable: the same on every run, never with a timestamp, a random or a guid part, so the
// usage and cost screens list the same agents every time. Transient objects are `lari-demo-tmp-<scenario>` and swept at the start of the next run;
// the objects of the persistence suite are `lari-persist-<suffix>` (kept between its two phases, so not swept). Only scenarios whose subject needs a
// different definition create a transient agent; every other scenario uses the base agents.
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { Context } from '../real-tests/lib/context.mjs';
import { PERSIST_PREFIX, TMP_PREFIX } from '../real-tests/lib/fixture-core.mjs';
import { isTmpName } from '../real-tests/lib/fixtures.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const scenarioDir = join(here, '..', 'real-tests', 'scenarios');
const sources = readdirSync(scenarioDir).filter((file) => file.endsWith('.mjs')).map((file) => ({ file, text: readFileSync(join(scenarioDir, file), 'utf8') }));

const context = (stamp) => new Context({ client: {}, args: { stamp } });

test('a transient name and a persistence name do not depend on the run', () => {
  const first = context('20260101-000000');
  const second = context('20261126-235959');
  assert.equal(first.tmp('hook-basic'), `${TMP_PREFIX}hook-basic`);
  assert.equal(first.tmp('hook-basic'), second.tmp('hook-basic'));
  assert.equal(first.persist('agent'), `${PERSIST_PREFIX}agent`);
  assert.equal(first.persist('agent'), second.persist('agent'));
});

test('the persistence names are not swept at the start of a run, the transient ones are', () => {
  const ctx = context('x');
  assert.equal(isTmpName(ctx.tmp('budget-fields')), true);
  assert.equal(isTmpName(ctx.persist('agent')), false);
  assert.equal(isTmpName(ctx.persist('docs')), false);
});

test('no scenario builds an object name from the run stamp, a timestamp or a random value', () => {
  for (const { file, text } of sources) {
    assert.doesNotMatch(text, /ctx\.name\(/, `${file} uses the run-prefixed name helper`);
    assert.doesNotMatch(text, /\b(?:name|title|key)\s*:\s*[^,}\n]*(?:ctx\.stamp|ctx\.prefix|randomUUID|Math\.random|Date\.now\(\))/, `${file} puts the stamp or a random value in an object name`);
  }
});

test('only the scenarios whose subject needs another definition create a transient agent', () => {
  // budgets: a fresh agent with an empty ledger; hooks, memory policies, memory search (a lab agent with the memory tools and none of the search templates, readers of the auto-injection), skills, retrieval policies and provider options: the definition is the subject;
  // rag-docs: the answer scenario binds a throw-away agent to its transient document collection;
  // providers: one agent per provider and option set; persistence: a marker that must survive a host update.
  // chat-extras and admin-extras (the reset of a tenant agent needs a definition to reset): the agent selector, the cancel and the approval-cancel scenarios need agents that are enabled or disabled on purpose and a model that calls one tool.
  const allowed = new Set(['admin-extras.mjs', 'budgets.mjs', 'chat-extras.mjs', 'hooks.mjs', 'memory-policies.mjs', 'memory-search.mjs', 'persistence.mjs', 'providers.mjs', 'quality.mjs', 'rag-docs.mjs', 'retrieval-policy.mjs', 'runs.mjs', 'skills.mjs', 'skills-midconv.mjs']);
  const creators = sources.filter(({ text }) => /ctx\.createAgent\(/.test(text)).map(({ file }) => file);
  for (const file of creators) assert.ok(allowed.has(file), `${file} creates a transient agent: use a base agent (useFixture) unless the scenario needs another definition`);
  for (const file of ['agents.mjs', 'approvals.mjs', 'background.mjs', 'integrations.mjs', 'long-input.mjs', 'memory.mjs', 'pricing.mjs', 'rag.mjs', 'smoke.mjs', 'tools.mjs']) {
    assert.ok(!creators.includes(file), `${file} must use the base agents`);
  }
});
