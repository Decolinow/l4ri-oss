// The names and values of the realistic gallery data (see live-fixtures.mjs). No imports: the data is checked by scripts/tests/screenshots-live-fixtures.test.mjs
// without a browser, a host or any installed package.

/** The access profiles of the gallery (the scenes edit, review, delete-guard and delete-confirm these). */
export const PROFILE = { auditor: 'Run auditor', curator: 'Knowledge curator', temporary: 'Seasonal reviewer', integrations: 'Integration owner', costs: 'Cost controller' };
export const PROFILE_DEFS = [
  { name: PROFILE.auditor, description: 'Reads the run history and the audit trail of the whole tenant, changes nothing.', permissions: ['lari.audit.read', 'lari.runs.read_all'] },
  { name: PROFILE.curator, description: 'Manages collections, memory policies and the graph.', permissions: ['lari.knowledge.manage'] },
  { name: PROFILE.integrations, description: 'Registers the API tools and MCP servers that agents may call.', permissions: ['lari.integrations.manage', 'lari.runs.execute'] },
  { name: PROFILE.costs, description: 'Sets budgets and reads the usage and cost reports.', permissions: ['lari.billing.manage', 'lari.usage.read'] },
  { name: PROFILE.temporary, description: 'For the holiday reviewers; not used by anyone at the moment.', permissions: ['lari.usage.read'] },
];
/** The reserved e-mail domain of the fictional company: a subdomain of example.test, which never resolves. */
export const MAIL = 'northwind.example.test';
/** The people: login, name, e-mail and the profile they hold (a built-in profile is named by its id). */
export const PEOPLE = [
  { userName: 'owen.hartley', displayName: 'Owen Hartley', profile: PROFILE.auditor },
  { userName: 'priya.nair', displayName: 'Priya Nair', profile: 'developer' },
  { userName: 'marcus.webb', displayName: 'Marcus Webb', profile: 'operator' },
  { userName: 'elena.rossi', displayName: 'Elena Rossi', profile: PROFILE.curator },
  { userName: 'dev.patel', displayName: 'Dev Patel', profile: PROFILE.integrations },
  { userName: 'sofia.lindgren', displayName: 'Sofia Lindgren', profile: PROFILE.costs },
  { userName: 'hana.kobayashi', displayName: 'Hana Kobayashi', profile: 'viewer' },
].map((p) => ({ ...p, email: `${p.userName}@${MAIL}` }));
/** The person that the "Used by" and "Users" scenes talk about. */
export const USER = PEOPLE[0];
/** Earlier conversations of the administrator (created empty, with a title: no model call, no cost). */
export const CHATS = [
  'Draft a reply to a customer asking about returning worn boots',
  'Compare the waterproof jackets in the autumn catalogue',
  'Summarise last week\'s shipping delays by carrier',
  'How do I add a price override for a new model?',
  'Explain the difference between full-text and vector memory',
  'Plan the spring catalogue refresh',
];
/** Non-blocking budgets, so that the Budgets screen shows live figures (found by their definition; only those that the tool created are removed again). */
export const BUDGETS = [
  { scope: 'tenant', limitType: 'Tokens', limit: 50_000_000, period: 'Monthly', alertThreshold: 0.8 },
  { scope: 'agent', agent: 'lari-demo-docs-assistant', limitType: 'Tokens', limit: 5_000_000, period: 'Monthly', alertThreshold: 0.8 },
  { scope: 'agent', agent: 'lari-demo-ops-assistant', limitType: 'Currency', limit: 20, period: 'Monthly', alertThreshold: 0.7 },
];
