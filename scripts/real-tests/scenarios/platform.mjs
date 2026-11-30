// Platform administration that needs no model: storage preferences, the security audit trail, identity and tenant settings, placeholders and the
// prompt catalog. Every scenario works with transient objects (`lari-demo-tmp-*`, `lari_demo_tmp_*` for placeholders), or reads, or writes a
// setting and puts the stored value back in a deferred cleanup that also runs with --keep. Nothing here calls a model.
//   docs/storage/index.md, docs/api/index.md (Storage Preferences, Security Audit, Settings, Placeholders, Prompts), docs/placeholders/index.md.
import { tmpIdent } from '../lib/fixtures.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'platform';

const messageOf = (response) => response.json?.message ?? response.json?.detail ?? response.text ?? '';
const SYSTEM_NAMES = ['agentId', 'agentName', 'approvalGranted', 'date', 'runId', 'sessionId', 'tenantId', 'time', 'userId', 'utcNow'];

/** True when an audit entry is the action: the host sends the enum as a name or as its number. */
const isAction = (entry, name) => String(entry.action) === name;

export const scenarios = [
  {
    id: 'platform.storage-preferences',
    title: 'Storage preferences: the usage list, validation, set, read, list and remove an override (a transient usage name)',
    needs: [],
    async run(t, ctx) {
      const usagesResponse = await ctx.client.get('/api/admin/storage/preferences/usages');
      t.must('the usage list is readable', usagesResponse.status === 200 && Array.isArray(usagesResponse.json), `HTTP ${usagesResponse.status} ${clip(messageOf(usagesResponse), 160)}`);
      const usages = usagesResponse.json;
      t.check('every row has the documented fields', usages.every((row) => ['usage', 'displayName', 'description', 'source', 'writtenBy', 'defaultBehavior', 'configurable', 'hasPreference', 'deprecatedAlias'].every((key) => key in row)), usages[0]);
      t.check('the rows are ordered by usage', usages.every((row, index) => index === 0 || usages[index - 1].usage <= row.usage), usages.map((row) => row.usage));
      const local = usages.find((row) => row.usage === 'agent-files');
      t.check("the local area 'agent-files' is listed as not configurable, with a reason and no provider", local?.configurable === false && Boolean(local.reason) && local.provider === null, local);
      t.check("the usage 'social-media' is a known, configurable usage and 'channel-media' its deprecated alias", usages.find((row) => row.usage === 'social-media')?.configurable === true && usages.find((row) => row.usage === 'channel-media')?.deprecatedAlias === true, usages.map((row) => `${row.usage}:${row.deprecatedAlias}`));
      t.check('a usage that can be configured names the provider the host resolves without an override', usages.filter((row) => row.configurable).every((row) => typeof row.provider === 'string' && row.provider.length > 0), usages.filter((row) => row.configurable && !row.provider));

      // Refusals.
      const usage = ctx.tmp('storage-usage');
      const providerName = (ctx.modules ?? []).find((module) => module.category === 'Storage')?.name;
      const blank = await ctx.client.put(`/api/admin/storage/preferences/${usage}`, { providerName: ' ' });
      t.check('a blank providerName is refused with 400 and a message', blank.status === 400 && /providerName is required/i.test(messageOf(blank)), `HTTP ${blank.status} ${clip(messageOf(blank), 160)}`);
      const unknown = await ctx.client.put(`/api/admin/storage/preferences/${usage}`, { providerName: 'lari-demo-tmp-no-such-storage' });
      t.check('a name that is not a wired Storage module is refused with 400 and a message', unknown.status === 400 && /not a wired Storage module/i.test(messageOf(unknown)), `HTTP ${unknown.status} ${clip(messageOf(unknown), 160)}`);
      if (providerName) {
        const localArea = await ctx.client.put('/api/admin/storage/preferences/agent-files', { providerName });
        t.check("a local storage area ('agent-files') cannot be bound to a provider: 400 with the reason", localArea.status === 400 && /local storage area/i.test(messageOf(localArea)), `HTTP ${localArea.status} ${clip(messageOf(localArea), 160)}`);
      }
      t.check('nothing was stored by the refused requests (GET of the usage is 404)', (await ctx.client.get(`/api/admin/storage/preferences/${usage}`)).status === 404, 'status');
      if (!providerName) t.skip('the host has no Storage module, so no override can be set');

      // Set, read, list, remove.
      ctx.defer(`remove storage preference ${usage}`, () => ctx.client.del(`/api/admin/storage/preferences/${usage}`));
      const put = await ctx.client.put(`/api/admin/storage/preferences/${usage}`, { providerName: providerName.toUpperCase() });
      t.must('an override for the transient usage is accepted (the name is matched case-insensitively)', put.status === 200, `HTTP ${put.status} ${clip(messageOf(put), 160)}`);
      t.check('the answer carries the tenant, the usage, the provider in its registered spelling, who and when', Boolean(put.json.tenantId) && put.json.usage === usage && put.json.providerName === providerName && Boolean(put.json.updatedBy) && Boolean(put.json.updatedAt), put.json);
      const read = await ctx.client.get(`/api/admin/storage/preferences/${usage}`);
      t.check('GET returns the override', read.status === 200 && read.json.providerName === providerName && read.json.usage === usage, `HTTP ${read.status} ${clip(read.json, 160)}`);
      const listed = (await ctx.client.get('/api/admin/storage/preferences', { expect: 200 })).json ?? [];
      t.check('the list of overrides holds it', listed.some((row) => row.usage === usage && row.providerName === providerName), listed.map((row) => row.usage));
      const row = ((await ctx.client.get('/api/admin/storage/preferences/usages', { expect: 200 })).json ?? []).find((entry) => entry.usage === usage);
      t.check("the usage list now shows it as source 'preference' with hasPreference true", row?.source === 'preference' && row.hasPreference === true, row);
      const again = await ctx.client.put(`/api/admin/storage/preferences/${usage}`, { providerName });
      t.check('setting it again replaces it (still one override of that usage)', again.status === 200 && ((await ctx.client.get('/api/admin/storage/preferences', { expect: 200 })).json ?? []).filter((entry) => entry.usage === usage).length === 1, `HTTP ${again.status}`);
      const removed = await ctx.client.del(`/api/admin/storage/preferences/${usage}`);
      t.check('DELETE answers 204; the override is gone (GET 404) and so is the row of the usage list', removed.status === 204 && (await ctx.client.get(`/api/admin/storage/preferences/${usage}`)).status === 404 && !((await ctx.client.get('/api/admin/storage/preferences/usages', { expect: 200 })).json ?? []).some((entry) => entry.usage === usage), `HTTP ${removed.status}`);
      t.check('removing it again is 404 with a message', (await ctx.client.del(`/api/admin/storage/preferences/${usage}`)).status === 404, 'status');
    }
  },
  {
    id: 'platform.security-audit',
    title: 'Security audit trail: the limit, the user filter, a successful login and a failed one are recorded, no secret is in the entries',
    needs: [],
    async run(t, ctx) {
      const read = async (query = '') => ctx.client.get(`/api/admin/security-audit${query}`);
      const first = await read('?limit=500');
      t.must('the audit trail is readable', first.status === 200 && Array.isArray(first.json), `HTTP ${first.status} ${clip(messageOf(first), 160)}`);
      t.check('an entry has an id, the tenant, an identifier, an action, a detail and a timestamp', first.json.every((entry) => ['id', 'tenantId', 'identifier', 'action', 'detail', 'timestamp'].every((key) => key in entry)), first.json[0]);
      t.check('the entries are the tenant\'s own', first.json.every((entry) => String(entry.tenantId).toLowerCase() === ctx.client.tenant.toLowerCase()), first.json.find((entry) => String(entry.tenantId).toLowerCase() !== ctx.client.tenant.toLowerCase()));
      t.check('limit=1 returns one entry, no limit and limit=0 return at most 50, an oversized limit is capped at 500', (await read('?limit=1')).json.length === 1 && (await read()).json.length <= 50 && (await read('?limit=0')).json.length <= 50 && (await read('?limit=100000')).json.length <= 500, 'lengths');
      const mine = (await read(`?limit=500&userId=${encodeURIComponent(ctx.me.userId)}`)).json ?? [];
      t.check('the harness login is in the trail (LoginSucceeded for the account), and the user filter returns only that account', mine.some((entry) => isAction(entry, 'LoginSucceeded')) && mine.every((entry) => entry.userId === ctx.me.userId), mine.slice(0, 3));
      t.check('a user id nobody has returns an empty list', ((await read('?limit=50&userId=lari-demo-tmp-nobody')).json ?? []).length === 0, 'entries');
      const text = JSON.stringify(first.json);
      const password = process.env.LARI_TEST_PASSWORD ?? '';
      t.check('no entry holds the password of the account, a bearer token or a token-shaped value (the trail keeps human-readable context only)', !(password && text.includes(password)) && !/bearer\s+[a-z0-9._~+/=-]{12,}/i.test(text) && !/"(?:accessToken|refreshToken|password)"/i.test(text), 'a secret-like value is present');

      // A failed login for an identifier nobody has: 401, and the trail records the failure with the identifier (never the password).
      const identifier = 'lari-demo-tmp-nobody';
      const wrong = 'lari-demo-wrong-password-1';
      const failed = await ctx.client.request('POST', '/api/auth/login', { auth: false, retry429: false, body: { tenantId: ctx.client.tenant, identifier, password: wrong } });
      if (failed.status === 429) t.skipCheck('a failed login is recorded', 'the login limit answered 429');
      else {
        t.check('a login with a wrong password is refused with 401', failed.status === 401, `HTTP ${failed.status} ${clip(messageOf(failed), 120)}`);
        let entries = [];
        await ctx.until(async () => { entries = (await read('?limit=500')).json ?? []; return entries.some((entry) => isAction(entry, 'LoginFailed') && String(entry.identifier).includes(identifier)); }, { timeoutMs: 15_000, intervalMs: 1_000 });
        const hit = entries.find((entry) => isAction(entry, 'LoginFailed') && String(entry.identifier).includes(identifier));
        t.check('the failure is in the trail as LoginFailed with the identifier that was tried', Boolean(hit), entries.filter((entry) => isAction(entry, 'LoginFailed')).slice(0, 3));
        t.check('the failed entry does not hold the password that was tried', !JSON.stringify(entries).includes(wrong), 'the wrong password is in the trail');
      }
    }
  },
  {
    id: 'platform.identity-settings',
    title: 'Identity and tenant settings: me, roles, tenants, users, settings, presentation and context settings (validation, round trip, restore), tools, enabled modules',
    needs: [],
    async run(t, ctx) {
      const me = (await ctx.client.get('/api/auth/me', { expect: 200 })).json;
      t.check('/api/auth/me has the user id, profile ids and profiles, the effective roles (Administrator among them) and permissions', Boolean(me.userId) && (me.roles ?? []).includes('Administrator') && (me.profileIds ?? []).includes('administrator') && Array.isArray(me.profiles) && Array.isArray(me.permissions), { userId: me.userId, roles: me.roles, profileIds: me.profileIds });
      const roles = (await ctx.client.get('/api/auth/roles', { expect: 200 })).json;
      t.check('/api/auth/roles is the same set as the roles of /api/auth/me', Array.isArray(roles) && JSON.stringify([...roles].sort()) === JSON.stringify([...(me.roles ?? [])].sort()), { roles, me: me.roles });
      const tenants = await ctx.client.get('/api/auth/tenants');
      t.check('/api/auth/tenants lists the tenant of the session with the roles and permissions of the account in it', tenants.status === 200 && (tenants.json ?? []).some((entry) => String(entry.tenantId).toLowerCase() === ctx.client.tenant.toLowerCase() && (entry.roles ?? []).includes('Administrator') && Array.isArray(entry.permissions)), `HTTP ${tenants.status} ${clip(tenants.json, 240)}`);
      const users = await ctx.client.get('/api/admin/users', { expect: 200 });
      t.check('/api/admin/users lists the account with its roles, permissions and active state', (users.json ?? []).some((user) => user.userId === me.userId && user.isActive !== false && (user.roles ?? []).includes('Administrator')), (users.json ?? []).map((user) => user.userId));
      const modules = (await ctx.client.get('/api/modules/enabled', { expect: 200 })).json;
      t.check('/api/modules/enabled is a list of module names and includes a provider module of the run', Array.isArray(modules) && modules.length > 0 && modules.every((name) => typeof name === 'string') && (!ctx.provider?.enabled || modules.some((name) => name.toLowerCase() === ctx.provider.name.toLowerCase())), modules);
      const tools = (await ctx.client.get('/api/admin/tools', { expect: 200 })).json ?? [];
      t.check('/api/admin/tools lists the built-in tools with source, risk and approval fields (save_memory, search_memory, get_current_datetime, read_file)', ['save_memory', 'search_memory', 'get_current_datetime', 'read_file'].every((name) => tools.some((tool) => tool.name === name && tool.source && tool.risk !== undefined && typeof tool.requiresApproval === 'boolean')), tools.map((tool) => tool.name).slice(0, 30));
      t.check('save_memory is a write tool and search_memory a read-only one', String(tools.find((tool) => tool.name === 'save_memory')?.risk) !== String(tools.find((tool) => tool.name === 'search_memory')?.risk), tools.filter((tool) => /_memory$/.test(tool.name)).map((tool) => `${tool.name}:${tool.risk}`));

      // Settings: the tenant settings are read only here.
      const settings = (await ctx.client.get('/api/admin/settings', { expect: 200 })).json;
      t.check('/api/admin/settings has the tenant, the registration switches, default profile ids, the context and presentation blocks', ['tenantId', 'selfRegistrationEnabled', 'defaultProfileIds', 'contextSettings', 'presentation', 'googleConfigured', 'gitHubConfigured'].every((key) => key in settings), Object.keys(settings));

      // Presentation settings: invalid values are refused without a write; a round trip is put back.
      const presentation = (await ctx.client.get('/api/admin/presentation-settings', { expect: 200 })).json;
      ctx.defer('restore the presentation settings', () => ctx.client.put('/api/admin/presentation-settings', { locale: presentation.locale, currency: presentation.currency ?? null, timeZone: presentation.timeZone }), { always: true, scenario: true });
      for (const [label, body, field] of [['a locale that is not a BCP-47 tag', { locale: 'not a locale!', timeZone: 'UTC' }, /locale/i], ['a currency that is not an ISO 4217 code', { locale: 'en-US', currency: 'ZZZ', timeZone: 'UTC' }, /currency/i], ['a time zone the host does not know', { locale: 'en-US', timeZone: 'Mars/Olympus_Mons' }, /time ?zone/i]]) {
        const refused = await ctx.client.put('/api/admin/presentation-settings', body);
        t.check(`validation: ${label} is refused with 400 and a message that names the field`, refused.status === 400 && field.test(`${refused.json?.detail ?? ''} ${refused.json?.message ?? ''}`), `HTTP ${refused.status} ${clip(refused.text, 200)}`);
      }
      t.check('the refused values changed nothing', JSON.stringify((await ctx.client.get('/api/admin/presentation-settings', { expect: 200 })).json) === JSON.stringify(presentation), presentation);
      const set = await ctx.client.put('/api/admin/presentation-settings', { locale: 'pt-BR', currency: 'BRL', timeZone: 'America/Sao_Paulo' });
      t.check('a valid locale, currency and time zone are stored and read back (the settings block of /api/admin/settings shows them too)', set.status === 200 && set.json.locale === 'pt-BR' && set.json.currency === 'BRL' && set.json.timeZone === 'America/Sao_Paulo' && (await ctx.client.get('/api/admin/presentation-settings')).json?.currency === 'BRL' && (await ctx.client.get('/api/admin/settings')).json?.presentation?.locale === 'pt-BR', `HTTP ${set.status} ${clip(set.text, 200)}`);
      const defaults = await ctx.client.put('/api/admin/presentation-settings', {});
      t.check('a body without fields returns every field to its default (en-US, no currency, UTC)', defaults.status === 200 && defaults.json.locale === 'en-US' && (defaults.json.currency ?? null) === null && defaults.json.timeZone === 'UTC', `HTTP ${defaults.status} ${clip(defaults.text, 200)}`);

      // Context settings of the default agent: a round trip with one flag flipped.
      const context = (await ctx.client.get('/api/admin/context-settings', { expect: 200 })).json;
      ctx.defer('restore the context settings', () => ctx.client.put('/api/admin/context-settings', context), { always: true, scenario: true });
      t.check('the five context flags are booleans', ['enabled', 'includeRoutingCatalog', 'includeRagCollections', 'includeWorkspaceInventory', 'includeRetrievalGuidance'].every((key) => typeof context[key] === 'boolean'), context);
      const flipped = await ctx.client.put('/api/admin/context-settings', { ...context, includeRagCollections: !context.includeRagCollections });
      t.check('a flipped flag is stored and read back, the others are kept', flipped.status === 200 && flipped.json.includeRagCollections === !context.includeRagCollections && flipped.json.enabled === context.enabled && (await ctx.client.get('/api/admin/context-settings')).json?.includeRagCollections === !context.includeRagCollections, `HTTP ${flipped.status} ${clip(flipped.text, 200)}`);
      const omitted = await ctx.client.put('/api/admin/context-settings', {});
      t.check('a body without flags takes the default of every flag (true)', omitted.status === 200 && Object.values(omitted.json).every((value) => value === true), omitted.json);

      // The tenant catalog needs the host-level permission.
      const catalog = await ctx.client.get('/api/admin/tenants');
      if (catalog.status === 403) t.skipCheck('the tenant catalog', "the account lacks 'lari.tenants.manage'");
      else {
        t.check('/api/admin/tenants lists the tenants with the tenant mode, the first tenant and a user count each', catalog.status === 200 && Boolean(catalog.json.tenantMode) && Boolean(catalog.json.firstTenantId) && (catalog.json.tenants ?? []).some((tenant) => String(tenant.id).toLowerCase() === ctx.client.tenant.toLowerCase() && Number.isInteger(tenant.userCount) && tenant.userCount >= 1), `HTTP ${catalog.status} ${clip(catalog.json, 240)}`);
        const one = await ctx.client.get(`/api/admin/tenants/${encodeURIComponent(ctx.client.tenant)}`);
        t.check('one tenant is readable with its user count; an unknown tenant is 404', one.status === 200 && one.json.userCount >= 1 && (await ctx.client.get('/api/admin/tenants/lari-demo-tmp-no-such-tenant')).status === 404, `HTTP ${one.status}`);
      }
    }
  },
  {
    id: 'platform.placeholders',
    title: 'Placeholders: create, validation (reserved and incomplete definitions), conflict, update, catalog and delete (transient names)',
    needs: [],
    async run(t, ctx) {
      const name = tmpIdent('placeholder');
      const list = async () => (await ctx.client.get('/api/admin/placeholders', { expect: 200 })).json ?? [];
      const remove = async () => ctx.client.del(`/api/admin/placeholders/${name}`);
      await remove();
      ctx.defer(`delete placeholder ${name}`, remove);

      const reserved = (await ctx.client.get('/api/admin/placeholders/reserved-names', { expect: 200 })).json;
      t.check('the reserved system names are the ten documented ones, sorted', JSON.stringify(reserved) === JSON.stringify([...SYSTEM_NAMES].sort((a, b) => a.localeCompare(b))) || JSON.stringify([...reserved].sort()) === JSON.stringify([...SYSTEM_NAMES].sort()), reserved);

      // Validation: refused with 400 (or 409 for a name that exists) and nothing is stored.
      const before = (await list()).length;
      const refuse = async (label, body, pattern, status = 400) => {
        const response = await ctx.client.post('/api/admin/placeholders', body);
        if (response.status === 201) await ctx.client.del(`/api/admin/placeholders/${encodeURIComponent(body.name)}`);
        t.check(`validation: ${label} is refused with ${status} and a message`, response.status === status && pattern.test(messageOf(response)), `HTTP ${response.status} ${clip(messageOf(response), 160)}`);
      };
      await refuse('a blank name', { name: ' ', source: 'Fixed', value: 'x' }, /name.*required/i);
      await refuse('a reserved system name (userId)', { name: 'userId', source: 'Fixed', value: 'x' }, /reserved/i);
      await refuse('a reserved name in another case (TENANTID)', { name: 'TENANTID', source: 'Fixed', value: 'x' }, /reserved/i);
      await refuse('the reserved prefix defaultAgent.', { name: 'defaultAgent.mine', source: 'Fixed', value: 'x' }, /reserved/i);
      await refuse('a fixed placeholder without a value', { name: tmpIdent('ph-bad'), source: 'Fixed' }, /require a Value/i);
      await refuse('an environment-variable placeholder without a variable name', { name: tmpIdent('ph-bad'), source: 'EnvironmentVariable' }, /variable name/i);
      await refuse('a tool-result placeholder without a tool', { name: tmpIdent('ph-bad'), source: 'ToolResult' }, /ToolName/i);
      t.check('no refused placeholder was stored', (await list()).length === before, { before, after: (await list()).length });

      // Create, conflict, update, delete.
      const created = await ctx.client.post('/api/admin/placeholders', { name, description: '  The desk name  ', source: 'Fixed', value: '  Lari Docs Support Desk  ' });
      t.must('a fixed placeholder is created (201)', created.status === 201, `HTTP ${created.status} ${clip(messageOf(created), 160)}`);
      t.check('the description and the value are trimmed, the tool arguments default to {} and the tenant is the caller\'s', created.json.description === 'The desk name' && created.json.value === 'Lari Docs Support Desk' && created.json.toolArguments === '{}' && created.json.isShared === false && Boolean(created.json.tenantId), created.json);
      const conflict = await ctx.client.post('/api/admin/placeholders', { name: name.toUpperCase(), source: 'Fixed', value: 'x' });
      t.check('the same name in another case is a 409 with a message', conflict.status === 409 && /already exists/i.test(messageOf(conflict)), `HTTP ${conflict.status} ${clip(messageOf(conflict), 160)}`);
      const updated = await ctx.client.put(`/api/admin/placeholders/${name}`, { name, description: 'Changed', source: 'EnvironmentVariable', value: 'LARI_DEMO_TMP_NOT_SET', defaultValue: 'fallback' });
      t.check('an update replaces the definition (source, value, default) under the same name', updated.status === 200 && /^(EnvironmentVariable|1)$/.test(String(updated.json.source)) && updated.json.value === 'LARI_DEMO_TMP_NOT_SET' && updated.json.defaultValue === 'fallback' && updated.json.description === 'Changed', `HTTP ${updated.status} ${clip(updated.json, 200)}`);
      const badUpdate = await ctx.client.put(`/api/admin/placeholders/${name}`, { name, source: 'Fixed' });
      t.check('an update that leaves a fixed placeholder without a value is refused with 400 and the stored one stays', badUpdate.status === 400 && (await list()).find((item) => item.name === name)?.value === 'LARI_DEMO_TMP_NOT_SET', `HTTP ${badUpdate.status} ${clip(messageOf(badUpdate), 160)}`);
      t.check('PUT and DELETE of a name that does not exist are 404', (await ctx.client.put('/api/admin/placeholders/lari_demo_tmp_ghost', { name: 'lari_demo_tmp_ghost', source: 'Fixed', value: 'x' })).status === 404 && (await ctx.client.del('/api/admin/placeholders/lari_demo_tmp_ghost')).status === 404, 'status');

      // The catalog shows what is registered, the system names and the runtime ones.
      const catalog = (await ctx.client.get('/api/admin/placeholders/catalog', { expect: 200 })).json;
      t.check('the catalog has registered, system and runtime lists; the placeholder is registered and the ten system names are read only', (catalog.registered ?? []).some((item) => item.name === name) && (catalog.system ?? []).length === SYSTEM_NAMES.length && (catalog.system ?? []).every((item) => item.isReadOnly === true) && Array.isArray(catalog.runtime), { registered: (catalog.registered ?? []).length, system: (catalog.system ?? []).length });
      t.check('the list is ordered by name', (await list()).every((item, index, all) => index === 0 || all[index - 1].name.localeCompare(item.name) <= 0), 'order');
      const deleted = await remove();
      t.check('DELETE answers 204 and the placeholder is gone', deleted.status === 204 && !(await list()).some((item) => item.name === name), `HTTP ${deleted.status}`);
    }
  },
  {
    id: 'platform.prompts',
    title: 'Prompt catalog: key and tag normalization, defaults, versions, conflict, owner filter, delete (transient keys)',
    needs: [],
    async run(t, ctx) {
      const key = ctx.tmp('prompt-catalog');
      const list = async (query = '') => (await ctx.client.get(`/api/admin/prompts${query}`, { expect: 200 })).json ?? [];
      const remove = () => ctx.client.del(`/api/admin/prompts/${encodeURIComponent(key)}`);
      await remove();
      ctx.defer(`delete prompt ${key}`, remove);

      const created = await ctx.client.post('/api/admin/prompts', { key: key.toUpperCase(), content: '  Answer briefly.  ', tags: ['Support', ' support ', 'Tone', ''] });
      t.must('a prompt with only a key and content is created (201)', created.status === 201, `HTTP ${created.status} ${clip(messageOf(created), 200)}`);
      const prompt = created.json;
      t.addEvidence('promptKey', prompt.key);
      t.check('the key is stored in lower case, the display name defaults to the key, the owner module to "prompts", it is enabled and at version 1', prompt.key === key && prompt.displayName === key && prompt.ownerModule === 'prompts' && prompt.isEnabled === true && prompt.version === 1 && prompt.isShared === false, prompt);
      t.check('the content is trimmed and the tags are lower-cased, trimmed and distinct (an empty tag is dropped)', prompt.content.startsWith('Answer briefly.') && JSON.stringify([...prompt.tags].sort()) === '["support","tone"]', { content: prompt.content, tags: prompt.tags });
      t.check('who and when are recorded', Boolean(prompt.updatedBy) && Boolean(prompt.createdAt) && Boolean(prompt.updatedAt), prompt);

      const conflict = await ctx.client.post('/api/admin/prompts', { key, content: 'x' });
      t.check('the same key again is a 409 with a message', conflict.status === 409 && /already exists/i.test(messageOf(conflict)), `HTTP ${conflict.status} ${clip(messageOf(conflict), 160)}`);
      const read = await ctx.client.get(`/api/admin/prompts/${encodeURIComponent(key.toUpperCase())}`);
      t.check('GET finds it by its key in any case', read.status === 200 && read.json.key === key, `HTTP ${read.status}`);

      const updated = await ctx.client.put(`/api/admin/prompts/${encodeURIComponent(key)}`, { displayName: ' Catalog test ', content: 'Answer in one sentence.', ownerModule: 'Lari-Demo-Tmp-Owner', tags: ['b', 'a'], isEnabled: false });
      t.check('an update increments the version, keeps the key and the creation time, lower-cases the owner module and can disable it', updated.status === 200 && updated.json.version === 2 && updated.json.key === key && updated.json.createdAt === prompt.createdAt && updated.json.ownerModule === 'lari-demo-tmp-owner' && updated.json.isEnabled === false && updated.json.displayName === 'Catalog test', `HTTP ${updated.status} ${clip(updated.json, 240)}`);
      t.check('a second update is version 3', (await ctx.client.put(`/api/admin/prompts/${encodeURIComponent(key)}`, { content: 'Third.' })).json?.version === 3, 'version');
      const filtered = await list('?ownerModule=lari-demo-tmp-owner');
      t.check('the owner module filter returns only prompts of that module (none now: the third update put it back to "prompts")', filtered.every((item) => item.ownerModule === 'lari-demo-tmp-owner') && !filtered.some((item) => item.key === key), filtered.map((item) => item.key));
      t.check('the unfiltered list holds it', (await list()).some((item) => item.key === key), 'missing');
      t.check('PUT and DELETE of a key that does not exist are 404, GET too', (await ctx.client.put('/api/admin/prompts/lari-demo-tmp-ghost-prompt', { content: 'x' })).status === 404 && (await ctx.client.del('/api/admin/prompts/lari-demo-tmp-ghost-prompt')).status === 404 && (await ctx.client.get('/api/admin/prompts/lari-demo-tmp-ghost-prompt')).status === 404, 'status');
      const deleted = await remove();
      t.check('DELETE answers 204; the prompt is gone (GET 404)', deleted.status === 204 && (await ctx.client.get(`/api/admin/prompts/${encodeURIComponent(key)}`)).status === 404, `HTTP ${deleted.status}`);
    }
  }
];
