// The coverage map of the real-world validation: which of the documented API routes (docs/api/index.md) do the harness scenarios call?
// Pure functions (no network, no host): they read the documentation and the sources of the scenarios as text. The map is static analysis,
// so it has two levels of evidence: a route is "called" when a scenario (or a helper of the harness) calls it with an HTTP method and a path
// that matches, and "mentioned" when the path appears only as a string (a table of paths, a path built in a loop) without a method that
// can be read. A route that is neither is "not covered". Unit-tested in scripts/tests/real-tests-coverage.test.mjs.

const METHODS = ['GET', 'POST', 'PUT', 'PATCH', 'DELETE'];

/** One path pattern of the documentation or of a call: placeholders ({id}, ${id}) become `{}`, query and trailing slash go. */
export function normalizePath(path) {
  return String(path)
    .split('?')[0]
    .replace(/\$\{[^}]*\}/g, '{}')
    .replace(/\{[^}]*\}/g, '{}')
    // A placeholder glued to a literal (`/api/x${query}`) is a query string or a suffix the scenario adds, not a path segment.
    .replace(/([^/{}])\{\}$/, '$1')
    .replace(/\/+$/, '')
    .toLowerCase();
}

/**
 * The routes the API reference documents: table rows (`| `GET` / `POST` | `/api/...` |`) and headings (`### `GET /api/...``). A row with
 * several methods is one route per method. Returns [{ method, path, line, heading }] where `heading` is the section it sits in.
 */
export function parseDocumentedRoutes(markdown) {
  const routes = [];
  const seen = new Set();
  let heading = '';
  const add = (method, path, line) => {
    if (!path.startsWith('/api/') && !path.startsWith('/hubs/') && !path.startsWith('/health')) return;
    const key = `${method} ${normalizePath(path)}`;
    if (seen.has(key)) return;
    seen.add(key);
    routes.push({ method, path, key, line, heading });
  };
  markdown.split(/\r?\n/).forEach((text, index) => {
    const title = /^#{2,4}\s+(.*)$/.exec(text);
    if (title) {
      heading = title[1].replace(/`/g, '').trim();
      // `### `GET /api/x``  or  `### `GET /api/x`, `GET /api/y``
      for (const match of text.matchAll(/`((?:GET|POST|PUT|PATCH|DELETE)(?:\s*\/\s*(?:GET|POST|PUT|PATCH|DELETE))*)\s+(\/[^`\s]+)`/g)) {
        for (const method of match[1].split('/').map((part) => part.trim())) add(method, match[2], index + 1);
      }
      return;
    }
    const row = /^\|\s*([^|]+?)\s*\|\s*([^|]+?)\s*\|/.exec(text);
    if (!row) return;
    const methods = [...row[1].matchAll(/`?(GET|POST|PUT|PATCH|DELETE)`?/g)].map((match) => match[1]);
    const path = /`(\/[^`\s]+)`/.exec(row[2]);
    if (methods.length > 0 && path) for (const method of methods) add(method, path[1], index + 1);
  });
  return routes;
}

/**
 * The calls a source file makes: { method, path } from `client.get('/api/..')`, `.post`, `.put`, `.del`, `request('PUT', '/api/..')`,
 * and `{ method, path }` of the string paths it mentions without a method (a loop over a table of paths).
 */
export function extractCalls(source) {
  const called = [];
  const direct = new Set();
  const verbs = { get: 'GET', post: 'POST', put: 'PUT', del: 'DELETE', delete: 'DELETE', patch: 'PATCH' };
  const quote = '[`\'"]';
  // A path: literal characters and `${...}` blocks, which may hold quotes of their own (`${encodeURIComponent('x')}`).
  const path = '(/(?:[^\'"`$]|\\$\\{[^}]*\\}|\\$)*?)';
  for (const match of source.matchAll(new RegExp(`\\.(get|post|put|del|delete|patch)\\(\\s*(${quote})${path}\\2`, 'g'))) {
    called.push({ method: verbs[match[1]], path: match[3] });
    direct.add(match.index + match[0].indexOf(match[3]));
  }
  for (const match of source.matchAll(new RegExp(`request\\(\\s*(${quote})(GET|POST|PUT|PATCH|DELETE)\\1\\s*,\\s*(${quote})${path}\\3`, 'g'))) {
    called.push({ method: match[2], path: match[4] });
    direct.add(match.index + match[0].indexOf(match[4]));
  }
  // The route of a helper that takes the method elsewhere: `write(fx, 'POST', '/api/..')`.
  for (const match of source.matchAll(new RegExp(`(?:write|send|call)\\([^)]*?(${quote})(GET|POST|PUT|PATCH|DELETE)\\1\\s*,\\s*(${quote})${path}\\3`, 'g'))) {
    called.push({ method: match[2], path: match[4] });
    direct.add(match.index + match[0].indexOf(match[4]));
  }
  // A raw `fetch(`${client.url}/api/..`, { redirect: 'manual' })`: the redirect routes of the external sign-in cannot go through the JSON client. A GET unless the call says otherwise.
  for (const match of source.matchAll(new RegExp('fetch\\(\\s*`\\$\\{[^}]*\\.url\\}' + path + '`', 'g'))) {
    const init = /^[^)]*?method:\s*['"](GET|POST|PUT|PATCH|DELETE)['"]/.exec(source.slice(match.index + match[0].length, match.index + match[0].length + 160));
    called.push({ method: init ? init[1] : 'GET', path: match[1] });
    direct.add(match.index + match[0].indexOf(match[1]));
  }
  const mentioned = [];
  for (const match of source.matchAll(new RegExp(`(${quote})(/(?:api|hubs)/(?:[^'"\`\\s$]|\\$\\{[^}]*\\}|\\$)*)\\1`, 'g'))) {
    if (!direct.has(match.index + 1)) mentioned.push({ method: null, path: match[2] });
  }
  return { called, mentioned };
}

/** True when the call pattern `call` (placeholders as {}) can be the documented route pattern `doc`. */
export function pathMatches(doc, call) {
  const a = normalizePath(doc).split('/');
  const b = normalizePath(call).split('/');
  if (a.length !== b.length) return false;
  return a.every((segment, index) => segment === b[index] || segment === '{}' || b[index] === '{}');
}

/** How specific a documented pattern is: its number of literal segments (the most specific match claims a call). */
const specificity = (path) => normalizePath(path).split('/').filter((segment) => segment !== '{}').length;

/**
 * The documented routes a call can be: when the call has a placeholder where a route has a literal (`/preferences/${usage}` against
 * `/preferences/usages`), the routes that have a placeholder there are the better reading and the literal ones are dropped.
 */
function candidates(routes, call) {
  const fits = routes.filter((route) => pathMatches(route.path, call));
  const callSegments = normalizePath(call).split('/');
  const shaped = fits.filter((route) => callSegments.every((segment, index) => segment !== '{}' || normalizePath(route.path).split('/')[index] === '{}'));
  return shaped.length > 0 ? shaped : fits;
}

/**
 * Matches calls to documented routes. `files` is [{ name, source }]. Returns each route with { called: [file names], mentioned: [file names] }.
 * A call claims the most specific documented route of its method that fits (so `/usages` does not also count `/{usage}`).
 */
export function mapCoverage(routes, files) {
  const result = routes.map((route) => ({ ...route, called: new Set(), mentioned: new Set() }));
  for (const file of files) {
    const { called, mentioned } = extractCalls(file.source);
    for (const call of called) {
      const fits = candidates(result.filter((route) => route.method === call.method), call.path);
      if (fits.length === 0) continue;
      const best = Math.max(...fits.map((route) => specificity(route.path)));
      for (const route of fits.filter((candidate) => specificity(candidate.path) === best)) route.called.add(file.name);
    }
    for (const mention of mentioned) {
      const fits = candidates(result, mention.path);
      if (fits.length === 0) continue;
      const best = Math.max(...fits.map((route) => specificity(route.path)));
      for (const route of fits.filter((candidate) => specificity(candidate.path) === best)) route.mentioned.add(file.name);
    }
  }
  return result.map((route) => ({ ...route, called: [...route.called].sort(), mentioned: [...route.mentioned].sort(), status: route.called.size > 0 ? 'called' : route.mentioned.size > 0 ? 'mentioned' : 'not covered' }));
}

/** The area of a route: the part of its path after `/api/` up to the first placeholder, at most three segments (`admin/rag/policies`). */
export function areaOf(path) {
  const parts = normalizePath(path).replace(/^\/(?:api|hubs)\//, '').split('/').filter(Boolean);
  const literal = [];
  for (const part of parts) {
    if (part === '{}') break;
    literal.push(part);
    if (literal.length === 3) break;
  }
  return literal.join('/') || parts[0] || '';
}

/** Counts by status of a mapped route list. */
export function countStatuses(mapped) {
  const counts = { called: 0, mentioned: 0, 'not covered': 0, total: mapped.length };
  for (const route of mapped) counts[route.status]++;
  return counts;
}

export { METHODS };
