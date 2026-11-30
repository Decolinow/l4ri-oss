// The screens of the web console, read from the source of frontend/packages/web (no browser, no host): the routes of the core and
// administration modules and the views a screen keeps in its address (`?tab=`, `?view=`). The navigation scenarios render every one of
// them and the coverage map (coverage-map.mjs) checks which are only rendered and which a scenario exercises.
import { readFileSync } from 'node:fs';
import { join } from 'node:path';

const FRONTEND = ['frontend', 'packages', 'web', 'src'];
const read = (root, ...parts) => readFileSync(join(root, ...FRONTEND, ...parts), 'utf8');

/** `{ id, path }` of every route declared in a module source: `{ id: 'x', path: '/x' ...}` and `adminRoute('id', '/path')`. */
export function parseRoutes(source) {
  const routes = [];
  for (const match of source.matchAll(/\{\s*id:\s*'([^']+)'\s*,\s*path:\s*'([^']+)'/g)) routes.push({ id: match[1], path: match[2] });
  for (const match of source.matchAll(/adminRoute\(\s*'([^']+)'\s*,\s*'([^']+)'/g)) routes.push({ id: match[1], path: match[2] });
  return routes;
}

/** The members of `export type Name = 'a' | 'b' | ...;` (also over several lines), or []. */
export function parseUnion(source, name) {
  const match = new RegExp(String.raw`export type ${name}\s*=\s*([^;]+);`).exec(source);
  return match ? [...match[1].matchAll(/'([^']+)'/g)].map((entry) => entry[1]) : [];
}

const VIEWS = [
  // [type, address of the default view, address template of the others, which screen]
  { type: 'SystemSubTab', base: '/admin', pattern: (value) => `/admin?tab=${value}`, screen: 'System' },
  { type: 'SystemStatusView', base: '/admin?tab=status', pattern: (value) => `/admin?tab=status&view=${value}`, screen: 'System, Status' },
  { type: 'PricingView', base: '/admin/pricing', pattern: (value) => `/admin/pricing?view=${value}`, screen: 'Pricing' },
  { type: 'AgentsView', base: '/admin/agents', pattern: (value) => `/admin/agents?view=${value}`, screen: 'Agents' },
  { type: 'TenantsView', base: '/admin/tenants', pattern: (value) => `/admin/tenants?view=${value}`, screen: 'Tenants' },
  // The Graph menu entry was merged into the Graph tab of RAG (shown while a graph storage module is enabled).
  { type: 'RagView', base: '/admin/rag', pattern: (value) => `/admin/rag?view=${value}`, screen: 'RAG' }
];

/** Every screen address of the console: `{ id, path, kind: 'route' | 'view', param? }`. A route with a parameter (`/chat/:sessionId`) names it. */
export function listScreens(root) {
  const routes = [...parseRoutes(read(root, 'app', 'frontend', 'coreFrontendModule.tsx')), ...parseRoutes(read(root, 'app', 'frontend', 'adminFrontendModule.tsx'))];
  const screens = routes.map((route) => ({ id: route.id, path: route.path, kind: 'route', param: /:(\w+)/.exec(route.path)?.[1] ?? null }));
  const navigation = read(root, 'pages', 'AdminPage', 'adminNavigation.ts');
  for (const view of VIEWS) {
    for (const value of parseUnion(navigation, view.type)) {
      const path = view.pattern(value);
      if (path === view.base || screens.some((screen) => screen.path === path)) continue;
      // The first member of every union is the default view, which is the plain route (already listed).
      if (value === parseUnion(navigation, view.type)[0]) continue;
      screens.push({ id: `${view.screen.toLowerCase().replace(/[^a-z]+/g, '-')}:${value}`, path, kind: 'view', param: null });
    }
  }
  return screens;
}

/** The concrete address of a screen with a parameter (a real session or run id), or null when none is available. */
export function resolvePath(screen, params) {
  if (!screen.param) return screen.path;
  const value = params[screen.param];
  return value ? screen.path.replace(`:${screen.param}`, encodeURIComponent(value)) : null;
}
