// Unit tests of the coverage map of the real-world validation (scripts/real-tests/lib/coverage.mjs): the routes read from the API reference,
// the calls read from scenario sources and the matching between them. No host, no network.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { areaOf, countStatuses, extractCalls, mapCoverage, normalizePath, parseDocumentedRoutes, pathMatches } from '../real-tests/lib/coverage.mjs';

const DOC = [
  '## Admin — RAG (`/api/admin/rag`)',
  '',
  '| Method | Endpoint | Description |',
  '| --- | --- | --- |',
  '| `GET` / `POST` | `/api/admin/rag/policies` | List or create |',
  '| `GET` / `PUT` / `DELETE` | `/api/admin/rag/policies/{policyId}` | One policy |',
  '| `GET` | `/api/admin/storage/preferences/usages` | Usages |',
  '| `GET` | `/api/admin/storage/preferences/{usage}` | One override |',
  '',
  '### `GET /api/lari/status`',
  '### `POST /api/auth/login`',
  'Some `GET /not/a/route` text.',
  '| `GET` | `/other/path` | not an api route |'
].join('\r\n');

test('the documented routes are read from table rows and headings, one per method, with their section', () => {
  const routes = parseDocumentedRoutes(DOC);
  assert.deepEqual(routes.map((route) => route.key), [
    'GET /api/admin/rag/policies', 'POST /api/admin/rag/policies',
    'GET /api/admin/rag/policies/{}', 'PUT /api/admin/rag/policies/{}', 'DELETE /api/admin/rag/policies/{}',
    'GET /api/admin/storage/preferences/usages', 'GET /api/admin/storage/preferences/{}',
    'GET /api/lari/status', 'POST /api/auth/login'
  ]);
  assert.equal(routes[0].heading, 'Admin — RAG (/api/admin/rag)');
  assert.equal(parseDocumentedRoutes(DOC).length, parseDocumentedRoutes(DOC.replace(/\r\n/g, '\n')).length, 'line endings do not change the result');
});

test('paths are normalized: placeholders, query, trailing slash and case', () => {
  assert.equal(normalizePath('/api/Admin/rag/policies/${policy.id}?x=1'), '/api/admin/rag/policies/{}');
  assert.equal(normalizePath('/api/a/{id}/b/'), '/api/a/{}/b');
  assert.ok(pathMatches('/api/a/{policyId}', '/api/a/${id}'));
  assert.ok(pathMatches('/api/a/{x}', '/api/a/usages'));
  assert.ok(!pathMatches('/api/a/usages', '/api/a/other'));
  assert.ok(!pathMatches('/api/a/{x}', '/api/a/b/c'));
  assert.equal(areaOf('/api/admin/rag/policies/{policyId}'), 'admin/rag/policies');
  assert.equal(areaOf('/api/lari/runs/{runId}/events'), 'lari/runs');
  assert.equal(areaOf('/api/admin/memory/policies'), 'admin/memory/policies');
});

test('calls are read with their method from client calls, request(), write helpers; other path strings are only mentions', () => {
  const source = [
    "await ctx.client.get('/api/admin/rag/policies', { expect: 200 });",
    'await ctx.client.put(`/api/admin/rag/policies/${policy.id}`, body);',
    "const r = await client.request('DELETE', `/api/admin/rag/policies/${id}`);",
    "await write(fx, 'POST', '/api/admin/rag/policies', body);",
    "const targets = [{ list: '/api/admin/storage/preferences/usages' }];",
    "ctx.client.post('/health/ready', {})",
    "await ctx.client.post(`/api/lari/runs/${runId}/approvals/${encodeURIComponent(id)}/reject?reason=${encodeURIComponent('no')}`, {}, { expect: 200 });"
  ].join('\n');
  const { called, mentioned } = extractCalls(source);
  assert.deepEqual(called.map((call) => `${call.method} ${normalizePath(call.path)}`).sort(), [
    'DELETE /api/admin/rag/policies/{}', 'GET /api/admin/rag/policies', 'POST /health/ready', 'POST /api/admin/rag/policies', 'PUT /api/admin/rag/policies/{}', 'POST /api/lari/runs/{}/approvals/{}/reject'
  ].sort());
  assert.deepEqual(mentioned.map((mention) => mention.path), ['/api/admin/storage/preferences/usages']);
});

test('a call claims the most specific documented route of its method, and the status says how it was seen', () => {
  const routes = parseDocumentedRoutes(DOC);
  const mapped = mapCoverage(routes, [
    { name: 'a', source: "ctx.client.get('/api/admin/storage/preferences/usages');\nctx.client.get('/api/admin/rag/policies');" },
    { name: 'b', source: "const x = ['/api/admin/storage/preferences/some-usage'];\nctx.client.del(`/api/admin/rag/policies/${id}`);" }
  ]);
  const status = Object.fromEntries(mapped.map((route) => [route.key, route.status]));
  assert.equal(status['GET /api/admin/storage/preferences/usages'], 'called');
  assert.equal(status['GET /api/admin/storage/preferences/{}'], 'mentioned', 'the literal /usages call does not also cover the {usage} route; a path string does');
  assert.equal(status['GET /api/admin/rag/policies'], 'called');
  assert.equal(status['POST /api/admin/rag/policies'], 'not covered', 'a GET does not cover the POST of the same path');
  assert.equal(status['DELETE /api/admin/rag/policies/{}'], 'called');
  assert.equal(status['PUT /api/admin/rag/policies/{}'], 'not covered');
  assert.deepEqual(mapped.find((route) => route.key === 'GET /api/admin/rag/policies').called, ['a']);
  assert.deepEqual(countStatuses(mapped), { called: 3, mentioned: 1, 'not covered': 5, total: 9 });
});

test('a call with a placeholder where a route has a literal reads as the placeholder route; a glued suffix is a query, not a segment', () => {
  const routes = parseDocumentedRoutes(DOC);
  const mapped = mapCoverage(routes, [{ name: 'a', source: "ctx.client.get(`/api/admin/storage/preferences/${usage}`);\nctx.client.get(`/api/admin/rag/policies${query}`);" }]);
  const status = Object.fromEntries(mapped.map((route) => [route.key, route.status]));
  assert.equal(status['GET /api/admin/storage/preferences/{}'], 'called');
  assert.equal(status['GET /api/admin/storage/preferences/usages'], 'not covered');
  assert.equal(status['GET /api/admin/rag/policies'], 'called');
  assert.equal(normalizePath('/api/admin/memory-policy${query}'), '/api/admin/memory-policy');
  assert.equal(normalizePath('/api/a/${id}/b'), '/api/a/{}/b');
});

test('the real API reference parses to a plausible route list and every area has a name', async () => {
  const { readFileSync } = await import('node:fs');
  const { fileURLToPath } = await import('node:url');
  const text = readFileSync(fileURLToPath(new URL('../../docs/api/index.md', import.meta.url)), 'utf8');
  const routes = parseDocumentedRoutes(text);
  assert.ok(routes.length > 150, `only ${routes.length} routes were read`);
  assert.ok(routes.some((route) => route.key === 'POST /api/lari/runs'));
  assert.ok(routes.some((route) => route.key === 'GET /api/admin/memory/ranking-policy'));
  assert.ok(routes.every((route) => areaOf(route.path).length > 0));
});

test('a raw fetch of the host url counts as a GET call, and the method of its init is honoured', () => {
  const source = [
    "const a = await fetch(`${client.url}/api/auth/external/${provider}?tenantId=x`, { redirect: 'manual' });",
    "const b = await fetch(`${client.url}/api/auth/external/complete/google`, { redirect: 'manual' });",
    "const c = await fetch(`${client.url}/api/x/y`, { method: 'POST' });"
  ].join('\n');
  const { called } = extractCalls(source);
  assert.deepEqual(called.map((call) => `${call.method} ${normalizePath(call.path)}`), ['GET /api/auth/external/{}', 'GET /api/auth/external/complete/google', 'POST /api/x/y']);
});
