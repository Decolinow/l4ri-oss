// The realistic gallery data of a live stack (scripts/screenshots/live-fixtures-data.mjs) must look like a real install and stay harmless:
// fictional people on the reserved example.test domain, no name that marks a test object, valid references between people and profiles.
import test from 'node:test';
import assert from 'node:assert/strict';
import { PROFILE, PROFILE_DEFS, PEOPLE, MAIL, USER, CHATS, BUDGETS } from '../screenshots/live-fixtures-data.mjs';

const BUILT_IN = new Set(['administrator', 'developer', 'operator', 'viewer']);
const TEST_MARKER = /lari-demo|tmp|test round|real tests|fixture|\bshots?\b/i;

test('people use the reserved example.test domain and distinct logins', () => {
  assert.match(MAIL, /(^|\.)example\.test$/);
  assert.equal(new Set(PEOPLE.map((p) => p.userName)).size, PEOPLE.length);
  for (const p of PEOPLE) {
    assert.equal(p.email, `${p.userName}@${MAIL}`);
    assert.match(p.displayName, /^\p{Lu}\p{L}+( \p{Lu}\p{L}+)+$/u, p.displayName);
    assert.doesNotMatch(`${p.userName} ${p.displayName}`, TEST_MARKER);
  }
  assert.ok(PEOPLE.includes(USER));
});

test('every person holds a profile that exists (a built-in one by id, a custom one by name)', () => {
  const custom = new Set(PROFILE_DEFS.map((d) => d.name));
  for (const p of PEOPLE) assert.ok(BUILT_IN.has(p.profile) || custom.has(p.profile), `${p.userName} -> ${p.profile}`);
  for (const name of Object.values(PROFILE)) assert.ok(custom.has(name), name);
});

test('profiles, conversations and budgets carry no test marker', () => {
  for (const d of PROFILE_DEFS) { assert.doesNotMatch(`${d.name} ${d.description}`, TEST_MARKER, d.name); assert.ok(d.permissions.every((x) => /^lari\.[a-z_.]+$/.test(x))); }
  assert.equal(new Set(PROFILE_DEFS.map((d) => d.name)).size, PROFILE_DEFS.length);
  for (const title of CHATS) assert.doesNotMatch(title, TEST_MARKER, title);
  assert.equal(new Set(CHATS).size, CHATS.length);
  // a budget must never block the work of the capture
  for (const b of BUDGETS) assert.ok(b.limit >= (b.limitType === 'Currency' ? 20 : 5_000_000), JSON.stringify(b));
});
