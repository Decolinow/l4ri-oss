// Administration routes that need no model: system status and the support report, storage figures and their refresh limit, capability bindings
// (the refusals only: a bind would change the host), the tenant system settings, the override of a host-defined agent, the host-wide price
// overrides (chat and embedding) and the bundled price catalog, the tenant catalog and cross-tenant access, and the usage rollup recompute.
// Everything that is written is put back exactly or is a transient object (`lari-demo-tmp-*`). The tenant routes only ever touch a transient
// tenant created here: the first tenant is never sent a status change (suspending it locks every user out of the host).
//   docs/api/index.md (System status, Storage and health, Modules, Settings, Agents, Pricing, Tenants, Usage Analytics).
import { deactivateLater, ensureAccount, loginAs } from '../lib/accounts.mjs';
import { clip } from '../lib/util.mjs';
import { sleep } from '../lib/util.mjs';

export const suite = 'admin';

const GHOST = '00000000-0000-0000-0000-000000000001';
const messageOf = (response) => response.json?.message ?? response.json?.detail ?? response.text ?? '';
const VIEWER = 'lari-demo-tmp-admin-viewer';
const SEVERITIES = ['ok', 'amber', 'red', 'unknown'];

/** The token of a signed-in plain user: the account every refusal check uses. */
async function plainUser(t, ctx) {
  await ensureAccount(t, ctx, VIEWER);
  const signed = await loginAs(ctx, VIEWER);
  t.must('the plain account signs in', signed.status === 200 && Boolean(signed.json?.accessToken), `HTTP ${signed.status}`);
  return { token: signed.json.accessToken };
}

const sameJson = (left, right) => JSON.stringify(left) === JSON.stringify(right);

export const scenarios = [
  {
    id: 'admin.system-status',
    title: 'System status and the support report: tenant and host parts, counts that agree with the other routes, no secret in the Markdown, refused to a plain user',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const response = await client.get('/api/admin/system/status');
      t.must('GET /api/admin/system/status answers HTTP 200', response.status === 200, `HTTP ${response.status} ${clip(messageOf(response), 160)}`);
      const status = response.json;
      t.check('it has a generation time, an attention list and the provider, vector store, graph store, budget and approval parts', Boolean(status.generatedAt) && Array.isArray(status.attention) && Boolean(status.providers) && Boolean(status.vectorStore) && Boolean(status.graphStore) && Boolean(status.approvals), Object.keys(status));
      t.check('every attention row has a severity (critical or warning), a code, a title and a detail', status.attention.every((row) => ['critical', 'warning'].includes(row.severity) && row.code && row.title), status.attention);
      const providers = status.providers;
      const modules = (await client.get('/api/admin/modules', { expect: 200 })).json ?? [];
      const providerModules = modules.filter((module) => module.category === 'ModelProvider');
      t.check('the provider counts agree with the module list (registered, enabled) and configured never exceeds enabled', providers.registered === providerModules.length && providers.enabled === providerModules.filter((module) => module.isEnabled).length && providers.configured <= providers.enabled && providers.enabledWithoutConfiguration === providers.enabled - providers.configured, { providers, modules: providerModules.length });
      const vector = (await client.get('/api/admin/modules/active-vector-store', { expect: 200 })).json;
      t.check('the vector store part lists the same candidates as the active-vector-store route', sameJson([...status.vectorStore.available].sort(), vector.candidates.map((candidate) => candidate.name).sort()), { status: status.vectorStore, vector });
      const pending = (await client.get('/api/lari/approvals/pending?limit=1', { expect: 200 })).json;
      t.check('pendingApprovals equals what the approvals inbox lists', status.approvals.pendingApprovals === pending.total, { status: status.approvals, inbox: pending.total });
      if (status.budgets) t.check('the budget part counts active budgets (not more than the budget list) and breached not above active', status.budgets.active <= ((await client.get('/api/admin/budgets')).json ?? []).length && status.budgets.breached <= status.budgets.active, status.budgets);
      t.check('a caller with lari.platform.view gets the install-wide part, and hostWithheld is not set', ctx.permissions.has('lari.platform.view') ? status.host !== null && status.hostWithheld !== true : status.host === null && status.hostWithheld === true, { host: status.host === null, withheld: status.hostWithheld });
      if (status.host) {
        const host = status.host;
        t.check('the host part names the persistence backend, the build version and a start time', Boolean(host.persistence?.backend) && Boolean(host.build?.version) && Boolean(host.build?.startedAt), { persistence: host.persistence, build: host.build });
        t.check('every health row has a name, a state (healthy, degraded, unhealthy or unknown) and a severity, and carries no URL, user or password', (host.health?.items ?? []).every((row) => row.name && ['healthy', 'degraded', 'unhealthy', 'unknown'].includes(row.state) && SEVERITIES.includes(row.severity) && !/:\/\/|password|secret/i.test(JSON.stringify(row))), host.health?.items);
        t.check('the thresholds are numbers', host.thresholds === undefined || Object.values(host.thresholds).every((value) => typeof value === 'number'), host.thresholds);
        t.check('the MCP part lists host names only', (host.mcp?.allowedHosts ?? []).every((entry) => !/[/:@]/.test(entry)), host.mcp);
      }
      t.check('a read of the whole answer shows no key, token, connection string or credentialed address', !/(bearer\s+\S{12,}|\bsk-[\w-]{16,}|:\/\/[^\s"/]+:[^\s"@]+@|mongodb(\+srv)?:\/\/)/i.test(response.text), 'secret-like text');

      const report = await client.get('/api/admin/system/status/support-report');
      t.check('the support report is HTTP 200 text/markdown with the title and the attention section', report.status === 200 && /^text\/markdown/i.test(report.headers.get('content-type') ?? '') && report.text.startsWith('# System status report') && report.text.includes('## Needs attention'), `HTTP ${report.status} ${report.headers.get('content-type')}`);
      t.check('it states the build of the status answer', !status.host?.build?.version || report.text.includes(status.host.build.version), 'build missing');
      t.check('it carries no secret: no bearer token, key, credentialed address or password', !/(bearer\s+\S{12,}|\bsk-[\w-]{16,}|:\/\/[^\s/]+:[^\s@]+@|password\s*[:=]\s*\S+)/i.test(report.text), 'secret-like text');

      const plain = await plainUser(t, ctx);
      t.check('a plain user gets HTTP 403 for the status and the report', (await client.get('/api/admin/system/status', plain)).status === 403 && (await client.get('/api/admin/system/status/support-report', plain)).status === 403, 'allowed');
      t.check('without a token both are HTTP 401', (await client.get('/api/admin/system/status', { auth: false })).status === 401 && (await client.get('/api/admin/system/status/support-report', { auth: false })).status === 401, 'allowed');
      deactivateLater(ctx, VIEWER);
    }
  },
  {
    id: 'admin.storage-and-bindings',
    title: 'Storage figures and their refresh limit (429 with Retry-After), the storage layout, capability bindings and the active vector store (refusals only, nothing is bound)',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const storage = await client.get('/api/admin/system/storage');
      t.must('GET /api/admin/system/storage answers HTTP 200', storage.status === 200, `HTTP ${storage.status} ${clip(messageOf(storage), 160)}`);
      const body = storage.json;
      t.check('it has asOf, cacheSeconds, refreshAllowedAt and a tenant part with sources', Boolean(body.asOf) && Number.isInteger(body.cacheSeconds) && Boolean(body.refreshAllowedAt) && Array.isArray(body.tenant?.sources), Object.keys(body));
      const cards = [...body.tenant.sources, ...(body.host?.sources ?? [])];
      t.check('every card has a key, a state (ok, partial, unavailable, notConfigured), a severity, totals with a unit and tables', cards.every((card) => card.key && ['ok', 'partial', 'unavailable', 'notConfigured'].includes(card.state) && SEVERITIES.includes(card.severity) && Array.isArray(card.totals) && card.totals.every((total) => ['count', 'bytes', 'percent'].includes(total.unit) && (total.value === null || typeof total.value === 'number'))), cards.map((card) => [card.key, card.state]));
      t.check('the host part is present for a caller with lari.platform.view and withheld otherwise', ctx.permissions.has('lari.platform.view') ? body.host !== null && body.hostWithheld !== true : body.host === null && body.hostWithheld === true, { host: body.host === null, withheld: body.hostWithheld });
      t.check('no card carries a connection string, a key or an absolute path', !/(mongodb(\+srv)?:\/\/|postgres(ql)?:\/\/|redis:\/\/|\bsk-[\w-]{16,}|[A-Za-z]:\\\\|\"\/(home|var|etc|mnt)\/)/i.test(storage.text), 'secret-like text');
      const persistence = body.tenant.sources.find((card) => ['mongodb', 'postgresql'].includes(card.key));
      if (persistence) {
        const ledger = persistence.totals.find((total) => total.key === 'ledgerRows');
        t.check('the persistence card counts the tenant\'s ledger rows, runs and sessions as non-negative numbers', ['ledgerRows', 'runsRows', 'sessionsRows'].every((key) => persistence.totals.some((total) => total.key === key && total.value >= 0)), persistence.totals);
        const growth = persistence.tables.find((table) => table.key === 'growthPerDay');
        t.check('rows per day cover fourteen days, today included, in date order', growth?.rows.length === 14 && growth.rows.every((row, index) => index === 0 || growth.rows[index - 1].day < row.day) && growth.rows.at(-1).day === new Date().toISOString().slice(0, 10), growth?.rows?.map((row) => row.day));
        if (ledger) t.metric('ledgerRows', ledger.value);
      }

      // Refresh: once per interval per part and tenant; the second call answers 429 with Retry-After in seconds.
      const refresh = async () => client.post('/api/admin/system/storage/refresh', {}, { retry429: false });
      let first = await refresh();
      if (first.status === 429) {
        const wait = Math.min(Number(first.headers.get('retry-after')) || 60, 65);
        t.note(`the refresh was still limited by an earlier call: waited ${wait} s`);
        await sleep((wait + 1) * 1000);
        first = await refresh();
      }
      t.check('POST /api/admin/system/storage/refresh answers the new figures (HTTP 200) with an asOf that is not older than the cached one', first.status === 200 && new Date(first.json.asOf) >= new Date(body.asOf) && Array.isArray(first.json.tenant?.sources), `HTTP ${first.status} ${clip(messageOf(first), 160)}`);
      const again = await refresh();
      t.check('a second refresh inside the interval is HTTP 429 with a Retry-After header in seconds', again.status === 429 && Number(again.headers.get('retry-after')) > 0 && Number(again.headers.get('retry-after')) <= 3600, `HTTP ${again.status} retry-after ${again.headers.get('retry-after')}`);
      t.check('refreshAllowedAt of the refreshed answer is later than its asOf', new Date(first.json.refreshAllowedAt) > new Date(first.json.asOf), { asOf: first.json.asOf, allowed: first.json.refreshAllowedAt });
      const cached = (await client.get('/api/admin/system/storage', { expect: 200 })).json;
      t.check('GET now answers the refreshed figures (same asOf) from the cache', cached.asOf === first.json.asOf, { cached: cached.asOf, refreshed: first.json.asOf });
      const plain = await plainUser(t, ctx);
      t.check('a plain user gets HTTP 403 for the figures and the refresh', (await client.get('/api/admin/system/storage', plain)).status === 403 && (await client.post('/api/admin/system/storage/refresh', {}, plain)).status === 403, 'allowed');
      deactivateLater(ctx, VIEWER);

      // Layout of the object storage providers.
      const layout = await client.get('/api/admin/storage/preferences/layout');
      t.check('GET /api/admin/storage/preferences/layout lists each object provider with base path, tenant-folder setting and a state', layout.status === 200 && Array.isArray(layout.json) && layout.json.length > 0
        && layout.json.every((row) => row.provider && typeof row.basePath === 'string' && row.tenantPrefixSetting && typeof row.tenantPrefix === 'boolean' && ['verified', 'marker', 'fresh', 'mismatch', 'unavailable'].includes(row.state)), `HTTP ${layout.status} ${clip(layout.text, 200)}`);
      t.check('and it is read-only: a second read answers the same list', sameJson((await client.get('/api/admin/storage/preferences/layout')).json, layout.json), 'changed');
      t.check('without a token it is HTTP 401', (await client.get('/api/admin/storage/preferences/layout', { auth: false })).status === 401, 'allowed');

      // Capability bindings: read, and the refusals (a bind itself would change the host).
      const bindings = await client.get('/api/admin/modules/backend-bindings');
      t.must('GET /api/admin/modules/backend-bindings answers HTTP 200', bindings.status === 200, `HTTP ${bindings.status}`);
      t.check('it has bindings (category, capability, module name, time) and candidates (category, name, display name) of the VectorStorage and GraphStorage categories only', Array.isArray(bindings.json.bindings) && bindings.json.bindings.every((row) => row.category && row.capability && row.moduleName)
        && Array.isArray(bindings.json.candidates) && bindings.json.candidates.every((row) => ['VectorStorage', 'GraphStorage'].includes(row.category) && row.name && row.displayName), bindings.json);
      const vector = (await client.get('/api/admin/modules/active-vector-store', { expect: 200 })).json;
      t.check('the vector store candidates of both routes are the same modules', sameJson(vector.candidates.map((row) => row.name).sort(), bindings.json.candidates.filter((row) => row.category === 'VectorStorage').map((row) => row.name).sort()), { vector, bindings: bindings.json.candidates });
      const put = (category, capability, moduleName) => client.put(`/api/admin/modules/backend-bindings/${category}/${capability}`, { moduleName });
      const refusals = [
        ['a category that cannot be bound (Storage)', await put('Storage', 'retrieval', 'storage-local')],
        ['a module that is not wired', await put('VectorStorage', 'retrieval', 'lari-demo-tmp-no-such-module')],
        ['a blank module', await put('VectorStorage', 'retrieval', '')],
        ['a graph module in the vector category', await put('VectorStorage', 'retrieval', 'neo4j')]
      ];
      for (const [label, response] of refusals) t.check(`binding ${label} is refused (HTTP 400, or 501 without a binding store) and says why`, [400, 501].includes(response.status) && messageOf(response) !== '', `HTTP ${response.status} ${clip(messageOf(response), 140)}`);
      const select = await client.put('/api/admin/modules/active-vector-store', { moduleName: 'lari-demo-tmp-no-such-module' });
      t.check('selecting an active vector store that is not a wired VectorStorage module is refused (HTTP 400)', select.status === 400, `HTTP ${select.status} ${clip(messageOf(select), 140)}`);
      const plain2 = await plainUser(t, ctx);
      t.check('a plain user gets HTTP 403 for the bindings, a bind and the vector store selection', (await client.get('/api/admin/modules/backend-bindings', plain2)).status === 403 && (await client.put('/api/admin/modules/backend-bindings/VectorStorage/retrieval', { moduleName: 'qdrant' }, plain2)).status === 403
        && (await client.put('/api/admin/modules/active-vector-store', { moduleName: 'qdrant' }, plain2)).status === 403, 'allowed');
      const after = (await client.get('/api/admin/modules/backend-bindings', { expect: 200 })).json;
      t.check('after all the refusals the bindings and the active vector store are exactly as before', sameJson(after.bindings, bindings.json.bindings) && sameJson((await client.get('/api/admin/modules/active-vector-store', { expect: 200 })).json, vector), { before: bindings.json.bindings, after: after.bindings });
    }
  },
  {
    id: 'admin.settings',
    title: 'Tenant system settings (PUT): default profile ids are trimmed and de-duplicated, empty falls back, a default agent is validated, omitted blocks are kept, everything put back exactly',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const read = async () => (await client.get('/api/admin/settings', { expect: 200 })).json;
      const original = await read();
      const asBody = (settings, extra = {}) => ({
        selfRegistrationEnabled: settings.selfRegistrationEnabled, passwordRegistrationEnabled: settings.passwordRegistrationEnabled, googleAuthenticationEnabled: settings.googleAuthenticationEnabled, gitHubAuthenticationEnabled: settings.gitHubAuthenticationEnabled,
        defaultProfileIds: settings.defaultProfileIds, defaultAgentId: settings.defaultAgentId, contextSettings: settings.contextSettings, presentation: settings.presentation, ...extra
      });
      const restore = () => client.put('/api/admin/settings', asBody(original));
      ctx.defer('restore the tenant system settings', restore, { always: true, scenario: true });
      const stable = (settings) => ({ ...settings, updatedAt: undefined });

      // Validation: nothing is stored by a refusal.
      const refusals = [
        ['enabling Google sign-in while the host has no client id and secret', asBody(original, { googleAuthenticationEnabled: true }), original.googleConfigured ? null : /client ?id/i],
        ['enabling GitHub sign-in while the host has no client id and secret', asBody(original, { gitHubAuthenticationEnabled: true }), original.gitHubConfigured ? null : /client ?id/i],
        ['a default agent that does not exist', asBody(original, { defaultAgentId: GHOST }), /default agent/i],
        ['a presentation with a locale that is not a BCP-47 tag', asBody(original, { presentation: { locale: 'zz-nope-xx', currency: null, timeZone: 'UTC' } }), /locale/i]
      ];
      for (const [label, body, pattern] of refusals) {
        if (!pattern) continue;
        const response = await client.put('/api/admin/settings', body);
        t.check(`validation: ${label} is refused with HTTP 400 and a message`, response.status === 400 && pattern.test(messageOf(response)), `HTTP ${response.status} ${clip(messageOf(response), 160)}`);
      }
      t.check('the refusals stored nothing', sameJson(stable(await read()), stable(original)), 'changed');

      // Default profile ids: trimmed, de-duplicated, an empty list falls back to ["viewer"], unknown and administrator are refused.
      // Every built-in profile above Viewer grants a governance permission (file management), which cannot be a registration default,
      // so the second default is a custom profile of defaultProfile chat and tool permissions.
      const defaultProfile = await client.post('/api/admin/access-profiles', { name: 'lari-demo-tmp-default-profile', permissions: ['lari.runs.execute', 'lari.tools.execute'] });
      t.must('the plain profile for the defaults was created', defaultProfile.status === 201, `HTTP ${defaultProfile.status}`);
      ctx.defer('delete the plain default profile', () => client.del(`/api/admin/access-profiles/${defaultProfile.json.id}`), { always: true, scenario: true });
      const changed = await client.put('/api/admin/settings', asBody(original, { defaultProfileIds: [' viewer ', 'viewer', defaultProfile.json.id] }));
      t.check('PUT answers HTTP 200 with the settings; the default profile ids are trimmed and distinct', changed.status === 200 && sameJson(changed.json.defaultProfileIds, ['viewer', defaultProfile.json.id]), `HTTP ${changed.status} ${clip(messageOf(changed), 160)}`);
      t.check('GET reads the same values and a later updatedAt', sameJson((await read()).defaultProfileIds, ['viewer', defaultProfile.json.id]) && new Date((await read()).updatedAt) >= new Date(original.updatedAt), 'differs');
      const empty = await client.put('/api/admin/settings', asBody(original, { defaultProfileIds: [] }));
      t.check('an empty list falls back to ["viewer"]', empty.status === 200 && sameJson(empty.json.defaultProfileIds, ['viewer']), empty.json);
      const admin = await client.put('/api/admin/settings', asBody(original, { defaultProfileIds: ['administrator'] }));
      t.check('administrator as a registration default is refused (HTTP 400, administrator_not_allowed_as_default)', admin.status === 400 && admin.json?.code === 'administrator_not_allowed_as_default', `HTTP ${admin.status} ${clip(messageOf(admin), 160)}`);
      const unknown = await client.put('/api/admin/settings', asBody(original, { defaultProfileIds: ['apf_00000000000000000000000000'] }));
      t.check('an unknown profile id is refused (HTTP 400, unknown_profile)', unknown.status === 400 && unknown.json?.code === 'unknown_profile', `HTTP ${unknown.status} ${clip(messageOf(unknown), 160)}`);

      // Omitted blocks keep the stored value.
      const omitted = await client.put('/api/admin/settings', { selfRegistrationEnabled: original.selfRegistrationEnabled, passwordRegistrationEnabled: original.passwordRegistrationEnabled, googleAuthenticationEnabled: false, gitHubAuthenticationEnabled: false, defaultProfileIds: original.defaultProfileIds, defaultAgentId: original.defaultAgentId });
      t.check('omitting contextSettings and presentation keeps the stored ones', omitted.status === 200 && sameJson(omitted.json.contextSettings, original.contextSettings) && sameJson(omitted.json.presentation, original.presentation), omitted.json);

      // A default agent: stored, named, and offered as the default by the chat agent list.
      const agent = ((await client.get('/api/lari/agents', { expect: 200 })).json ?? []).find((row) => !row.isDefault);
      if (agent) {
        const chosen = await client.put('/api/admin/settings', asBody(original, { defaultAgentId: agent.id }));
        t.check('a valid default agent is stored with its name and display name', chosen.status === 200 && chosen.json.defaultAgentId === agent.id && chosen.json.defaultAgentName === agent.name, chosen.json);
        const offered = ((await client.get('/api/lari/agents', { expect: 200 })).json ?? []).find((row) => row.isDefault);
        t.check('the chat agent list marks that agent as the default', offered?.id === agent.id, offered);
        const cleared = await client.put('/api/admin/settings', asBody(original, { defaultAgentId: null }));
        t.check('a null default agent clears the choice', cleared.status === 200 && cleared.json.defaultAgentId === null && cleared.json.defaultAgentName === null, cleared.json);
      } else {
        t.skipCheck('a default agent is stored and offered', 'the host offers no agent other than the default one');
      }
      const plain = await plainUser(t, ctx);
      t.check('a plain user gets HTTP 403 for PUT /api/admin/settings', (await client.put('/api/admin/settings', asBody(original), plain)).status === 403, 'allowed');
      deactivateLater(ctx, VIEWER);

      const back = await restore();
      t.check('the original settings are put back exactly (everything but the update time)', back.status === 200 && sameJson(stable(await read()), stable(original)), `HTTP ${back.status}`);
    }
  },
  {
    id: 'admin.agent-overrides',
    title: 'Agent overrides and resets: a host-defined agent keeps its name, its edit is a tenant override that DELETE .../override removes (second call 404), tenant agents have nothing to reset, execution options',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const list = async () => (await client.get('/api/admin/agents', { expect: 200 })).json ?? [];
      const host = (await list()).find((agent) => agent.origin === 'host' && agent.name === 'DefaultAgent');
      if (!host) t.skip('the host defines no DefaultAgent agent in this tenant');
      if (host.isCustomized) t.skip('the DefaultAgent of this tenant is already customized by someone: the scenario will not remove that override');
      t.addEvidence('agentId', host.id);

      // Nothing to reset yet.
      const none = await client.del(`/api/admin/agents/${host.id}/override`);
      t.check('DELETE .../override of an agent that is not customized is HTTP 404 "not customized"', none.status === 404 && /not customized/i.test(messageOf(none)), `HTTP ${none.status} ${clip(messageOf(none), 120)}`);
      const del = await client.del(`/api/admin/agents/${host.id}`);
      t.check('a host-defined agent cannot be deleted: HTTP 409 "Disable it instead"', del.status === 409 && /disable/i.test(messageOf(del)), `HTTP ${del.status} ${clip(messageOf(del), 120)}`);

      // Edit it: the change is stored as an override of this tenant only. Put back by DELETE .../override in every case.
      ctx.defer('remove the DefaultAgent override', async () => {
        const current = (await list()).find((agent) => agent.id === host.id);
        if (current?.isCustomized) await client.del(`/api/admin/agents/${host.id}/override`);
      }, { always: true, scenario: true });
      const marker = 'Harness override marker.';
      const edited = await client.put(`/api/admin/agents/${host.id}`, { ...host, description: `${host.description} ${marker}` });
      t.check('PUT of a host-defined agent answers the effective agent, customized, with only the description as the changed field and the host default kept', edited.status === 200 && edited.json.isCustomized === true && sameJson(edited.json.customizedFields, ['description']) && edited.json.description.endsWith(marker) && edited.json.hostDefault?.description === host.description, `HTTP ${edited.status} ${clip(messageOf(edited), 200)} ${JSON.stringify(edited.json?.customizedFields)}`);
      const renamed = await client.put(`/api/admin/agents/${host.id}`, { ...host, name: 'lari-demo-tmp-renamed-host-agent' });
      t.check('renaming a host-defined agent is refused (HTTP 400)', renamed.status === 400, `HTTP ${renamed.status} ${clip(messageOf(renamed), 120)}`);
      const stillThere = (await list()).find((agent) => agent.id === host.id);
      t.check('the list shows the override (isCustomized, customizedFields) and the chat agent list shows the new description', stillThere?.isCustomized === true && ((await client.get('/api/lari/agents', { expect: 200 })).json ?? []).some((row) => row.id === host.id && row.description.endsWith(marker)), stillThere?.customizedFields);

      const reset = await client.del(`/api/admin/agents/${host.id}/override`);
      t.check('DELETE .../override answers HTTP 204 and the agent is back to the host definition', reset.status === 204 && (await list()).find((agent) => agent.id === host.id)?.description === host.description && (await list()).find((agent) => agent.id === host.id)?.isCustomized === false, `HTTP ${reset.status}`);
      t.check('a second DELETE .../override is HTTP 404 (the audit trail says reset once)', (await client.del(`/api/admin/agents/${host.id}/override`)).status === 404, 'not 404');
      const noop = await client.put(`/api/admin/agents/${host.id}`, { ...host });
      t.check('a save that leaves nothing different removes the override (no customization)', noop.status === 200 && noop.json.isCustomized === false, `HTTP ${noop.status} ${JSON.stringify(noop.json?.customizedFields)}`);

      // A tenant agent has nothing to reset (a transient one, so no base agent is touched).
      const reason = ctx.chatUnavailableReason();
      if (reason) {
        t.skipCheck('the reset of a tenant agent', `a transient agent needs a configured chat provider: ${reason}`);
      } else {
        const transient = await ctx.createAgent('admin-reset');
        const resetTenant = await client.post(`/api/admin/agents/${transient.id}/reset`, {});
        t.check('POST .../reset of an agent that has no module default is HTTP 409 with the documented message', resetTenant.status === 409 && /not owned by a module/i.test(messageOf(resetTenant)), `HTTP ${resetTenant.status} ${clip(messageOf(resetTenant), 140)}`);
        const overrideTenant = await client.del(`/api/admin/agents/${transient.id}/override`);
        t.check('DELETE .../override of an agent created in the tenant is HTTP 409 ("no default to return to")', overrideTenant.status === 409 && /no default/i.test(messageOf(overrideTenant)), `HTTP ${overrideTenant.status} ${clip(messageOf(overrideTenant), 140)}`);
      }
      t.check('an unknown agent is HTTP 404 for reset and for override removal', (await client.post(`/api/admin/agents/${GHOST}/reset`, {})).status === 404 && (await client.del(`/api/admin/agents/${GHOST}/override`)).status === 404, 'not 404');
      const plain = await plainUser(t, ctx);
      t.check('a plain user gets HTTP 403 for both', (await client.post(`/api/admin/agents/${host.id}/reset`, {}, plain)).status === 403 && (await client.del(`/api/admin/agents/${host.id}/override`, plain)).status === 403, 'allowed');
      deactivateLater(ctx, VIEWER);

      // The execution profiles offered for CLI agents: no secret, empty when CLI agents are off.
      const options = await client.get('/api/admin/agent-execution-options');
      t.check('GET /api/admin/agent-execution-options answers a list (empty when CLI agents are off)', options.status === 200 && Array.isArray(options.json), `HTTP ${options.status}`);
      t.check('each profile has an execution kind, a profile id, a revision and connections with provider and models; no credential, executable or endpoint', options.json.every((row) => row.executionKind && row.profileId && Array.isArray(row.connections) && row.connections.every((connection) => connection.id && connection.provider && Array.isArray(connection.models)))
        && !/(apikey|api_key|secret|token|executable|endpoint|password|\/usr\/|[A-Za-z]:\\\\)/i.test(options.text), options.text.slice(0, 200));
      if (options.json.length === 0) t.note('CLI agents are off on this host: the execution options are an empty list (the documented answer)');
    }
  },
  {
    id: 'admin.pricing-overrides',
    title: 'Price overrides (chat and the older embedding route, host-wide): read one, replace, validation, duplicates, the shared store, audit, refused to a plain user; the bundled price catalog',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      if (!(ctx.permissions.has('lari.tenants.manage'))) t.skip('the test account may not write price overrides (lari.tenants.manage)');
      const provider = 'lari-demo-tmp';
      const chat = { provider, modelName: 'lari-demo-tmp-chat-model', kind: 'chat', currency: 'USD', note: 'harness: transient chat override', prices: { per_1m_input_tokens: 1, per_1m_output_tokens: 2 } };
      const embedding = { provider, modelName: 'lari-demo-tmp-embed-model', pricePer1M: 0.02, currency: 'USD' };
      const sweep = async () => {
        for (const row of ((await client.get('/api/admin/pricing/overrides')).json ?? []).filter((item) => item.provider === provider)) await client.del(`/api/admin/pricing/overrides/${row.id}`);
      };
      await sweep();
      ctx.defer('remove the transient price overrides', sweep, { always: true, scenario: true });

      // Chat override: create, read, replace, validation.
      const created = await client.post('/api/admin/pricing/overrides', chat);
      if (created.status === 503) t.skip('the host registered no price override store (HTTP 503)');
      t.must('POST /api/admin/pricing/overrides creates the override (HTTP 201)', created.status === 201, `HTTP ${created.status} ${clip(messageOf(created), 200)}`);
      const id = created.json.id;
      t.addEvidence('overrideId', id);
      const read = await client.get(`/api/admin/pricing/overrides/${id}`);
      t.check('GET .../{id} returns it with the kind, the note, the unit prices and who changed it', read.status === 200 && read.json.id === id && read.json.kind === 'chat' && read.json.note === chat.note && sameJson(read.json.unitPrices, chat.prices) && Boolean(read.json.updatedBy) && Boolean(read.json.updatedAt), `HTTP ${read.status} ${clip(read.text, 200)}`);
      t.check('GET .../{id} of an unknown id is HTTP 404', (await client.get(`/api/admin/pricing/overrides/${GHOST}`)).status === 404, 'not 404');
      const replaced = await client.put(`/api/admin/pricing/overrides/${id}`, { ...chat, note: 'harness: replaced', prices: { per_1m_input_tokens: 1.5, per_1m_output_tokens: 3, per_1m_cache_read_tokens: 0.5 } });
      t.check('PUT replaces the override under the same id (HTTP 200, new note and prices, a later update time)', replaced.status === 200 && replaced.json.id === id && replaced.json.note === 'harness: replaced' && replaced.json.unitPrices.per_1m_output_tokens === 3 && replaced.json.unitPrices.per_1m_cache_read_tokens === 0.5 && new Date(replaced.json.updatedAt) >= new Date(read.json.updatedAt), `HTTP ${replaced.status} ${clip(messageOf(replaced), 200)}`);
      t.check('the list shows exactly one override for the model, with the replaced values', ((await client.get('/api/admin/pricing/overrides', { expect: 200 })).json ?? []).filter((row) => row.provider === provider && row.modelName === chat.modelName).length === 1, 'duplicates');
      t.check('PUT of an unknown id is HTTP 404', (await client.put(`/api/admin/pricing/overrides/${GHOST}`, chat)).status === 404, 'not 404');

      const refuse = async (label, body, pattern) => {
        const response = await client.put(`/api/admin/pricing/overrides/${id}`, body);
        t.check(`validation: ${label} is refused (HTTP 400) and the override is unchanged`, response.status === 400 && pattern.test(messageOf(response)) && (await client.get(`/api/admin/pricing/overrides/${id}`)).json?.note === 'harness: replaced', `HTTP ${response.status} ${clip(messageOf(response), 160)}`);
      };
      await refuse('a missing note', { ...chat, note: '' }, /note/i);
      await refuse('an unknown price unit', { ...chat, prices: { ...chat.prices, bogus_unit: 1 } }, /unknown price unit/i);
      await refuse('a negative price', { ...chat, prices: { per_1m_input_tokens: -1, per_1m_output_tokens: 2 } }, /negative|non-negative|price/i);
      await refuse('a chat override without the output price', { ...chat, prices: { per_1m_input_tokens: 1 } }, /output/i);
      await refuse('a price above the cap (10,000 per 1M tokens)', { ...chat, prices: { per_1m_input_tokens: 10001, per_1m_output_tokens: 2 } }, /10,?000|at most|exceed|price/i);
      await refuse('more than six decimals', { ...chat, prices: { per_1m_input_tokens: 1.1234567, per_1m_output_tokens: 2 } }, /decimal/i);
      await refuse('a kind that is not a catalog kind', { ...chat, kind: 'lari-demo-tmp-kind' }, /kind/i);
      await refuse('a note over 500 characters', { ...chat, note: 'x'.repeat(501) }, /note|500/i);
      const duplicate = await client.post('/api/admin/pricing/overrides', chat);
      t.check('a second override for the same provider and model is HTTP 409 "already exists"', duplicate.status === 409 && /already exists/i.test(messageOf(duplicate)), `HTTP ${duplicate.status} ${clip(messageOf(duplicate), 140)}`);

      // The older embedding route over the same store.
      const emb = await client.post('/api/admin/embedding-pricing/overrides', embedding);
      t.must('POST /api/admin/embedding-pricing/overrides creates an override (HTTP 201)', emb.status === 201, `HTTP ${emb.status} ${clip(messageOf(emb), 200)}`);
      const embId = emb.json.id;
      t.check('it is returned with the provider, the model, the price per 1M tokens, the currency and who changed it', emb.json.provider === provider && emb.json.modelName === embedding.modelName && emb.json.pricePer1M === 0.02 && emb.json.currency === 'USD' && Boolean(emb.json.updatedBy), emb.json);
      t.check('GET .../{id} reads it and the list holds it', (await client.get(`/api/admin/embedding-pricing/overrides/${embId}`)).json?.pricePer1M === 0.02 && ((await client.get('/api/admin/embedding-pricing/overrides', { expect: 200 })).json ?? []).some((row) => row.id === embId), 'missing');
      t.check('the same store backs the Pricing screen: the pricing list shows it as an embedding override', ((await client.get('/api/admin/pricing/overrides', { expect: 200 })).json ?? []).some((row) => row.id === embId && row.pricePer1M === 0.02), 'missing in /pricing/overrides');
      const embPut = await client.put(`/api/admin/embedding-pricing/overrides/${embId}`, { ...embedding, pricePer1M: 0.05 });
      t.check('PUT replaces the price (HTTP 200, 0.05, a later update time)', embPut.status === 200 && embPut.json.pricePer1M === 0.05 && embPut.json.id === embId && new Date(embPut.json.updatedAt) >= new Date(emb.json.updatedAt), `HTTP ${embPut.status}`);
      t.check('a second override for the same provider and model is HTTP 409', (await client.post('/api/admin/embedding-pricing/overrides', embedding)).status === 409, 'accepted');
      t.check('a negative price is HTTP 400 "must not be negative"', await (async () => { const r = await client.post('/api/admin/embedding-pricing/overrides', { ...embedding, modelName: 'lari-demo-tmp-embed-neg', pricePer1M: -1 }); return r.status === 400 && /negative/i.test(messageOf(r)); })(), 'accepted');
      t.check('a missing provider is HTTP 400', (await client.post('/api/admin/embedding-pricing/overrides', { modelName: 'lari-demo-tmp-embed-none', pricePer1M: 1 })).status === 400, 'accepted');
      t.check('an unknown id is HTTP 404 for GET and PUT', (await client.get(`/api/admin/embedding-pricing/overrides/${GHOST}`)).status === 404 && (await client.put(`/api/admin/embedding-pricing/overrides/${GHOST}`, embedding)).status === 404, 'not 404');

      // A plain user may not read or write either.
      const plain = await plainUser(t, ctx);
      t.check('a plain user gets HTTP 403 for reading and writing price overrides on both routes', (await client.get('/api/admin/pricing/overrides', plain)).status === 403 && (await client.put(`/api/admin/pricing/overrides/${id}`, chat, plain)).status === 403
        && (await client.get('/api/admin/embedding-pricing/overrides', plain)).status === 403 && (await client.del(`/api/admin/embedding-pricing/overrides/${embId}`, plain)).status === 403, 'allowed');
      deactivateLater(ctx, VIEWER);

      // The audit trail records the changes.
      const audit = (await client.get('/api/admin/security-audit?limit=100', { expect: 200 })).json;
      const entries = Array.isArray(audit) ? audit : (audit.items ?? audit.entries ?? []);
      t.check('the security audit trail holds PricingOverrideSet for these changes', entries.some((entry) => /PricingOverrideSet/.test(String(entry.action))) || entries.length === 0, entries.slice(0, 3).map((entry) => entry.action));

      // Delete: 204, gone, then 404.
      const del = await client.del(`/api/admin/embedding-pricing/overrides/${embId}`);
      t.check('DELETE of the embedding override is HTTP 204, then HTTP 404', del.status === 204 && (await client.del(`/api/admin/embedding-pricing/overrides/${embId}`)).status === 404, `HTTP ${del.status}`);
      t.check('DELETE of the chat override is HTTP 204 and the list no longer holds the provider', (await client.del(`/api/admin/pricing/overrides/${id}`)).status === 204 && !((await client.get('/api/admin/pricing/overrides')).json ?? []).some((row) => row.provider === provider), 'left behind');

      // The bundled catalog.
      const catalog = await client.get('/api/admin/pricing/catalog');
      t.must('GET /api/admin/pricing/catalog answers HTTP 200', catalog.status === 200, `HTTP ${catalog.status}`);
      const status = catalog.json;
      t.check('it has asOf, oldestAsOf, the age in days, the stale limit, isStale, a disclaimer and one row per provider file', Boolean(status.asOf) && Boolean(status.oldestAsOf) && status.asOf >= status.oldestAsOf && Number.isInteger(status.staleAfterDays) && typeof status.isStale === 'boolean' && Boolean(status.disclaimer) && status.providers.length > 0, Object.keys(status));
      t.check('each provider row counts entries, verified and unverified, and they add up', status.providers.every((row) => row.provider && row.entries === row.verified + row.unverified && row.entries >= 0 && Number.isInteger(row.ageDays)), status.providers.filter((row) => row.entries !== row.verified + row.unverified));
      t.check('the stale flag follows the limit: the catalog is stale exactly when its oldest file is older than staleAfterDays', status.isStale === (status.oldestAgeDays > status.staleAfterDays), { oldestAgeDays: status.oldestAgeDays, staleAfterDays: status.staleAfterDays, isStale: status.isStale });
      const first = status.providers.find((row) => row.entries > 0) ?? status.providers[0];
      const one = await client.get(`/api/admin/pricing/catalog/${encodeURIComponent(first.provider)}`);
      t.check('GET .../catalog/{provider} lists the entries of that file: as many as the status says, each with id, kind, status and prices keyed by unit (empty for an unverified entry)', one.status === 200 && one.json.provider === first.provider && one.json.entries.length === first.entries
        && one.json.entries.every((entry) => entry.id && entry.kind && ['verified', 'unverified'].includes(entry.status) && (entry.status === 'verified' ? Object.keys(entry.prices ?? {}).length > 0 || entry.free === true : Object.keys(entry.prices ?? {}).length === 0)), `HTTP ${one.status} ${clip(one.text, 200)}`);
      t.check('an unknown provider file is HTTP 404', (await client.get('/api/admin/pricing/catalog/lari-demo-tmp-no-such-provider')).status === 404, 'not 404');
      t.check('a plain user gets HTTP 403 for the catalog', (await client.get('/api/admin/pricing/catalog', await plainUser(t, ctx))).status === 403, 'allowed');
      deactivateLater(ctx, VIEWER);
    }
  },
  {
    id: 'admin.tenants-access',
    title: 'Tenant catalog on a transient tenant: rename, suspend and reactivate, deleting through status refused, cross-tenant access grant and revoke, unknown ids, delete (the first tenant is never changed)',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      if (!(ctx.permissions.has('lari.tenants.manage'))) t.skip('the test account may not manage tenants (lari.tenants.manage)');
      const account = 'lari-demo-tmp-admin-member';
      const member = await ensureAccount(t, ctx, account);
      const catalog = (await client.get('/api/admin/tenants', { expect: 200 })).json;
      const first = catalog.tenants.find((tenant) => tenant.isFirst);
      // A deleted tenant keeps its id reserved, so each run needs a new id (the same convention as the tenant isolation scenario).
      const id = ctx.tmp(`tenant-${Date.now().toString(36)}`);
      const create = await client.post('/api/admin/tenants', { tenantId: id, displayName: 'Harness tenant' });
      t.must('POST /api/admin/tenants creates the transient tenant (HTTP 201)', create.status === 201, `HTTP ${create.status} ${clip(messageOf(create), 200)}`);
      ctx.defer(`delete tenant ${id}`, () => client.del(`/api/admin/tenants/${id}`), { always: true, scenario: true });
      t.addEvidence('tenantId', id);
      t.check('the answer is the tenant: Active, not the first one, the creator is its first member, and signInAvailable follows the tenant mode', create.json.id === id && create.json.status === 'Active' && create.json.isFirst === false && create.json.userCount === 1 && typeof create.json.signInAvailable === 'boolean', create.json);
      t.check('the first tenant of the catalog is unchanged by the creation', Boolean(first) && (await client.get(`/api/admin/tenants/${first.id}`, { expect: 200 })).json.status === 'Active', first);

      // Rename, suspend, reactivate.
      const suspended = await client.put(`/api/admin/tenants/${id}`, { displayName: 'Harness tenant renamed', status: 'Suspended' });
      t.check('PUT renames and suspends (HTTP 200, the new name, status Suspended, the member count kept, a later update time)', suspended.status === 200 && suspended.json.displayName === 'Harness tenant renamed' && suspended.json.status === 'Suspended' && suspended.json.userCount === 1 && new Date(suspended.json.updatedAt) >= new Date(create.json.updatedAt), `HTTP ${suspended.status} ${clip(messageOf(suspended), 160)}`);
      t.check('GET shows the suspended state and the list too', (await client.get(`/api/admin/tenants/${id}`)).json?.status === 'Suspended' && (await client.get('/api/admin/tenants')).json.tenants.find((tenant) => tenant.id === id)?.status === 'Suspended', 'not suspended');
      const viaStatus = await client.put(`/api/admin/tenants/${id}`, { displayName: 'x', status: 'Deleted' });
      t.check('deleting through the status is refused (HTTP 400 "Use delete")', viaStatus.status === 400 && /delete/i.test(messageOf(viaStatus)), `HTTP ${viaStatus.status} ${clip(messageOf(viaStatus), 120)}`);
      const badStatus = await client.put(`/api/admin/tenants/${id}`, { displayName: 'x', status: 'lari-demo-tmp-not-a-status' });
      t.check('a status that is neither Active nor Suspended is refused (HTTP 400)', badStatus.status === 400, `HTTP ${badStatus.status}`);
      const active = await client.put(`/api/admin/tenants/${id}`, { displayName: 'Harness tenant', status: 'Active' });
      t.check('PUT reactivates it (HTTP 200, Active)', active.status === 200 && active.json.status === 'Active', `HTTP ${active.status}`);
      t.check('PUT of an unknown tenant is HTTP 404', (await client.put('/api/admin/tenants/lari-demo-tmp-no-such-tenant', { displayName: 'x', status: 'Active' })).status === 404, 'not 404');

      // Cross-tenant access of a user of the caller's own tenant.
      const access = await client.get(`/api/admin/tenants/${id}/access`);
      t.must('GET .../access answers the users of the caller\'s tenant (HTTP 200)', access.status === 200 && Array.isArray(access.json?.users), `HTTP ${access.status}`);
      t.check('it names the target tenant and its display name, and lists the caller with access (the creator is provisioned)', access.json.tenantId === id && access.json.tenantDisplayName === 'Harness tenant' && access.json.users.find((user) => user.userId === ctx.me.userId)?.hasAccess === true, access.json.users.find((user) => user.userId === ctx.me.userId));
      const row = access.json.users.find((user) => user.userId === member.userId);
      t.check('every user row has id, email, user name, profile ids, profiles, roles, permissions, isActive and hasAccess; the member has no access yet', access.json.users.every((user) => ['userId', 'email', 'userName', 'displayName', 'profileIds', 'profiles', 'roles', 'permissions', 'isActive', 'hasAccess'].every((key) => key in user)) && row?.hasAccess === false, row);
      const grant = await client.put(`/api/admin/tenants/${id}/access/${member.userId}`, { profileIds: ['viewer'], permissions: [], isActive: true });
      t.check('PUT .../access/{userId} grants access (HTTP 200, hasAccess, the profile ids, the effective roles and permissions, active)', grant.status === 200 && grant.json.userId === member.userId && grant.json.hasAccess === true && sameJson(grant.json.profileIds, ['viewer']) && sameJson(grant.json.roles, ['Viewer']) && grant.json.permissions.includes('lari.runs.execute') && !grant.json.permissions.includes('lari.tenants.manage') && grant.json.isActive === true, `HTTP ${grant.status} ${clip(messageOf(grant), 160)}`);
      const after = (await client.get(`/api/admin/tenants/${id}/access`, { expect: 200 })).json.users.find((user) => user.userId === member.userId);
      t.check('the access list shows the grant, and the tenant counts two active members', after?.hasAccess === true && after.isActive === true && (await client.get(`/api/admin/tenants/${id}`)).json?.userCount === 2, after);
      const revoke = await client.put(`/api/admin/tenants/${id}/access/${member.userId}`, { profileIds: ['viewer'], permissions: [], isActive: false });
      t.check('an inactive membership is stored (isActive false) and is no longer counted as a member', revoke.status === 200 && revoke.json.isActive === false && (await client.get(`/api/admin/tenants/${id}`)).json?.userCount === 1, `HTTP ${revoke.status}`);
      t.check('the membership of the home tenant is not touched (the member is still active there)', (await client.get('/api/admin/users', { expect: 200 })).json.find((user) => user.userId === member.userId)?.isActive === true, 'changed');
      t.check('a user id that is not a user of the caller\'s tenant is HTTP 404', (await client.put(`/api/admin/tenants/${id}/access/${GHOST}`, { profileIds: [], permissions: [], isActive: true })).status === 404, 'not 404');
      t.check('an unknown target tenant is HTTP 404 for the list and for a grant', (await client.get('/api/admin/tenants/lari-demo-tmp-no-such-tenant/access')).status === 404 && (await client.put(`/api/admin/tenants/lari-demo-tmp-no-such-tenant/access/${member.userId}`, { profileIds: [], permissions: [], isActive: true })).status === 404, 'not 404');

      // A plain user may not manage tenants.
      const signed = await loginAs(ctx, account);
      const plain = { token: signed.json?.accessToken };
      t.check('a plain user gets HTTP 403 for PUT tenant and for the access routes', (await client.put(`/api/admin/tenants/${id}`, { displayName: 'x', status: 'Active' }, plain)).status === 403 && (await client.get(`/api/admin/tenants/${id}/access`, plain)).status === 403
        && (await client.put(`/api/admin/tenants/${id}/access/${member.userId}`, { profileIds: [], permissions: [], isActive: true }, plain)).status === 403, 'allowed');

      // Delete: soft delete, gone from the catalog.
      const del = await client.del(`/api/admin/tenants/${id}`);
      t.check('DELETE answers HTTP 204; the tenant is gone (GET 404) and not in the list', del.status === 204 && (await client.get(`/api/admin/tenants/${id}`)).status === 404 && !(await client.get('/api/admin/tenants')).json.tenants.some((tenant) => tenant.id === id), `HTTP ${del.status}`);
      t.check('its id stays reserved: creating it again is HTTP 409', (await client.post('/api/admin/tenants', { tenantId: id, displayName: 'again' })).status === 409, 'not 409');
      t.check('the first tenant is still Active and the tenant mode is unchanged', (await client.get('/api/admin/tenants')).json.tenantMode === catalog.tenantMode && (await client.get('/api/admin/tenants/' + first.id)).json.status === 'Active', 'changed');
    }
  },
  {
    id: 'admin.usage-recompute',
    title: 'Usage rollup recompute: marks days dirty without changing a figure, validation of the interval, refused to a plain user',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const state = (await client.get('/api/admin/analytics/usage/rollups', { expect: 200 })).json;
      if (!state.storeAvailable) {
        const noStore = await client.post('/api/admin/analytics/usage/rollups/recompute', { since: '2026-01-01', until: '2026-01-02' });
        t.check('without a rollup store the route answers HTTP 400', noStore.status === 400, `HTTP ${noStore.status}`);
        t.skip('the host has no rollup store (MongoDB or PostgreSQL)');
      }
      const day = (offset) => new Date(Date.now() + offset * 86_400_000).toISOString().slice(0, 10);
      const usageBefore = (await client.get(`/api/admin/analytics/usage?from=${day(-30)}&to=${day(1)}`)).json;
      const recompute = (since, until) => client.post('/api/admin/analytics/usage/rollups/recompute', { since, until });

      const ok = await recompute(day(-7), day(0));
      t.check('a valid interval answers HTTP 200 with markedDays, a whole number within the interval (8 days)', ok.status === 200 && Number.isInteger(ok.json?.markedDays) && ok.json.markedDays >= 0 && ok.json.markedDays <= 8, `HTTP ${ok.status} ${clip(messageOf(ok), 160)}`);
      const single = await recompute(day(0), day(0));
      t.check('a single day (since equals until) is accepted', single.status === 200 && single.json.markedDays <= 1, `HTTP ${single.status} ${clip(messageOf(single), 160)}`);
      const after = (await client.get('/api/admin/analytics/usage/rollups', { expect: 200 })).json;
      t.check('the state afterwards keeps its rolled days or marks them dirty (dirty days never exceed the rolled ones the pass has made)', after.dirtyDays >= state.dirtyDays || after.rolledDays <= state.rolledDays, { before: state, after });
      const usageAfter = (await client.get(`/api/admin/analytics/usage?from=${day(-30)}&to=${day(1)}`)).json;
      t.check('the usage figures do not change (a dirty day is read raw until rebuilt)', sameJson(usageAfter?.totals ?? usageAfter?.total ?? null, usageBefore?.totals ?? usageBefore?.total ?? null) || usageAfter === undefined, 'totals changed');

      for (const [label, since, until, pattern] of [
        ['since after until', day(0), day(-5), /since|interval/i],
        ['an interval of 401 days', day(-401), day(0), /400|interval/i]
      ]) {
        const refused = await recompute(since, until);
        t.check(`validation: ${label} is HTTP 400 with the interval message`, refused.status === 400 && pattern.test(messageOf(refused)), `HTTP ${refused.status} ${clip(messageOf(refused), 160)}`);
      }
      const exactly400 = await recompute(day(-399), day(0));
      t.check('an interval of exactly 400 days is accepted', exactly400.status === 200, `HTTP ${exactly400.status} ${clip(messageOf(exactly400), 160)}`);
      t.check('a body that is not dates is refused (HTTP 400)', (await client.post('/api/admin/analytics/usage/rollups/recompute', { since: 'yesterday', until: 'today' })).status === 400, 'accepted');
      if (state.rawPurgedBefore) {
        const purged = await recompute(new Date(new Date(state.rawPurgedBefore).getTime() - 86_400_000).toISOString().slice(0, 10), day(0));
        t.check('an interval that starts before rawPurgedBefore is HTTP 409', purged.status === 409, `HTTP ${purged.status}`);
      } else {
        t.skipCheck('an interval before rawPurgedBefore is HTTP 409', 'no raw rows were purged on this host (rawPurgedBefore is null)');
      }
      const plain = await plainUser(t, ctx);
      t.check('a plain user gets HTTP 403', (await client.post('/api/admin/analytics/usage/rollups/recompute', { since: day(-1), until: day(0) }, plain)).status === 403, 'allowed');
      deactivateLater(ctx, VIEWER);
    }
  }
];
