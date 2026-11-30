// The fictional account of the screenshot gallery: its configuration, the replacement pairs for the real account, and source-level checks
// that the scenes use it (no hard-coded login, no real password on screen).
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { DEFAULT_DEMO_ACCOUNT, SHOWN_PASSWORD, buildProfileMasks, demoAccount, initialsOf } from '../screenshots/demo-account.mjs';

const dir = join(dirname(fileURLToPath(import.meta.url)), '..', 'screenshots');
const source = (name) => readFileSync(join(dir, name), 'utf8');

test('the default account is fictional: ada, Ada Admin, ada@example.test', () => {
  assert.deepEqual({ ...demoAccount({}) }, { login: 'ada', displayName: 'Ada Admin', email: 'ada@example.test' });
  assert.deepEqual({ ...DEFAULT_DEMO_ACCOUNT }, { login: 'ada', displayName: 'Ada Admin', email: 'ada@example.test' });
  assert.ok(demoAccount({}).email.endsWith('.test'), 'the address must use the reserved .test domain');
});

test('the LARI_DEMO_* variables override each value; blank values keep the default', () => {
  const account = demoAccount({ LARI_DEMO_LOGIN: ' grace ', LARI_DEMO_NAME: 'Grace Hopper', LARI_DEMO_EMAIL: 'grace@example.test' });
  assert.deepEqual({ ...account }, { login: 'grace', displayName: 'Grace Hopper', email: 'grace@example.test' });
  assert.deepEqual({ ...demoAccount({ LARI_DEMO_LOGIN: '', LARI_DEMO_NAME: '   ' }) }, { ...DEFAULT_DEMO_ACCOUNT });
});

test('an invalid login or address is refused', () => {
  assert.throws(() => demoAccount({ LARI_DEMO_LOGIN: 'two words' }), /LARI_DEMO_LOGIN/);
  assert.throws(() => demoAccount({ LARI_DEMO_EMAIL: 'not-an-address' }), /LARI_DEMO_EMAIL/);
});

test('the avatar initials come from the first two words of the display name', () => {
  assert.equal(initialsOf('Ada Admin'), 'AA');
  assert.equal(initialsOf('  grace brewster hopper '), 'GB');
  assert.equal(initialsOf('Madonna'), 'M');
  assert.equal(initialsOf('   '), '?');
});

test('the real login, display name and address are replaced by the fictional ones, the address first', () => {
  const demo = demoAccount({});
  const masks = buildProfileMasks({ email: 'real.person@example.org', displayName: 'Real Person' }, 'real.person', demo);
  assert.deepEqual(masks, [['real.person@example.org', 'ada@example.test'], ['Real Person', 'Ada Admin'], ['real.person', 'ada']]);
  const apply = (text) => masks.reduce((out, [from, to]) => out.split(from).join(to), 'Real Person <real.person@example.org> (real.person)');
  assert.equal(apply(), 'Ada Admin <ada@example.test> (ada)');
});

test('nothing is replaced when the account is already the fictional one, and a missing profile is tolerated', () => {
  const demo = demoAccount({});
  assert.deepEqual(buildProfileMasks({ email: demo.email, displayName: demo.displayName }, demo.login, demo), []);
  assert.deepEqual(buildProfileMasks(undefined, undefined, demo), []);
});

test('the password placeholder is fixed and short', () => {
  assert.equal(SHOWN_PASSWORD, 'demo-password');
  assert.ok(SHOWN_PASSWORD.length <= 16);
});

test('the scenes and seeds take the account from the configuration, not from a literal', () => {
  for (const name of ['lib.mjs', 'phaseA.mjs', 'scenes-a.mjs', 'scenes-b.mjs', 'scenes-e.mjs', 'scenes-f.mjs', 'scenes-h.mjs', 'seed1.mjs', 'seed2.mjs', 'seed3.mjs', 'seed4.mjs', 'seed5.mjs', 'seed6.mjs']) {
    assert.ok(!/ada\.admin|ada@example\.com/.test(source(name)), `${name} still has a hard-coded demo account`);
  }
});

test('the first-access picture shows the placeholder and the real password is typed only after it', () => {
  const text = source('phaseA.mjs');
  const placeholder = text.indexOf('fill(SHOWN_PASSWORD)');
  const picture = text.indexOf("shot(p, 'access-first-access')");
  const real = text.indexOf('fill(PASSWORD)');
  assert.ok(placeholder > 0 && picture > placeholder && real > picture, 'order must be placeholder, picture, real password');
  assert.match(text, /fill\(DEMO\.login\)/);
  assert.match(text, /fill\(DEMO\.displayName\)/);
  assert.match(text, /fill\(DEMO\.email\)/);
});

test('the sign-in scenes type the fictional login and the placeholder, never the real credentials', () => {
  const text = source('scenes-a.mjs');
  const signIn = text.split('\n').filter((line) => line.includes("getByLabel('Username or email').fill"));
  assert.equal(signIn.length, 2);
  for (const line of signIn) {
    assert.match(line, /fill\(DEMO\.login\)/);
    assert.match(line, /getByLabel\('Password'\)\.fill\(SHOWN_PASSWORD\)/);
    assert.ok(!/LARI_ADMIN/.test(line));
  }
});

test('a real login that equals the real display name stays a login after "@" (the users list prints "@login")', () => {
  const demo = demoAccount({});
  const masks = buildProfileMasks({ email: 'andre@example.org', displayName: 'andre' }, 'andre', demo);
  const apply = (text) => masks.reduce((out, [from, to]) => out.split(from).join(to), text);
  assert.equal(apply('andre <andre@example.org>'), 'Ada Admin <ada@example.test>');
  assert.equal(apply('@andre · andre@example.org'), '@ada · ada@example.test');
});
