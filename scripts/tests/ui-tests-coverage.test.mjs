// Unit tests of the coverage map of the real UI validation (scripts/ui-tests/coverage-map.mjs) and of the screen list it reads from the
// source of the web console. No browser, no host.
import assert from 'node:assert/strict';
import { dirname, resolve } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { buildMap, mapScreens, totals } from '../ui-tests/coverage-map.mjs';
import { parseRoutes, parseUnion, resolvePath } from '../ui-tests/lib/routes.mjs';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');

test('routes are read from both declaration styles and unions from one or several lines', () => {
  assert.deepEqual(parseRoutes("{ id: 'home', path: '/' }, adminRoute('users', '/admin/users')"), [{ id: 'home', path: '/' }, { id: 'users', path: '/admin/users' }]);
  assert.deepEqual(parseUnion("export type V =\n  | 'a'\n  | 'b';", 'V'), ['a', 'b']);
  assert.deepEqual(parseUnion('nothing', 'V'), []);
});

test('a route with a parameter resolves to a real address, or to null without one', () => {
  const screen = { path: '/chat/:sessionId', param: 'sessionId' };
  assert.equal(resolvePath(screen, { sessionId: 'a b' }), '/chat/a%20b');
  assert.equal(resolvePath(screen, {}), null);
  assert.equal(resolvePath({ path: '/x', param: null }, {}), '/x');
});

test('a screen is exercised when a scenario names it, rendered when only a sweep opens it, pending for a skipped stub', () => {
  const mapped = mapScreens(
    [{ path: '/a', kind: 'route' }, { path: '/b', kind: 'route' }, { path: '/c', kind: 'route' }],
    [{ id: 'ui.x.sweep', routes: ['*'], pending: false }, { id: 'ui.x.a', routes: ['/a'], pending: false }, { id: 'ui.x.c', routes: ['/c'], pending: true }]
  );
  assert.deepEqual(mapped.map((entry) => entry.status), ['exercised', 'rendered', 'pending']);
  assert.deepEqual(totals(mapped), { total: 3, exercised: 1, pending: 1, rendered: 1, 'not covered': 0 });
});

test('every screen of the console is at least rendered by a sweep, and the main screens are exercised', async () => {
  const mapped = await buildMap(root);
  assert.ok(mapped.length >= 30, `only ${mapped.length} screens were read from the source`);
  assert.equal(totals(mapped)['not covered'], 0, mapped.filter((entry) => entry.status === 'not covered').map((entry) => entry.path).join(', '));
  for (const path of ['/', '/admin/users', '/admin/budgets', '/admin/rag', '/admin/secrets', '/admin/access-profiles', '/preferences']) assert.equal(mapped.find((entry) => entry.path === path)?.status, 'exercised', `${path} is not exercised`);
});
