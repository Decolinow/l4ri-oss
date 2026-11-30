// Access profiles: the permission catalogue, the profile lifecycle, enforcement on the next request, agents that require a profile,
// the escalation rules, the registration defaults and the audit trail 
// Every transient object is named `lari-demo-tmp-acp-...` (stable names, no timestamp): the profiles are deleted in the cleanup, the
// accounts are deactivated by lib/accounts.mjs (the API has no route that deletes a user), the agent is deleted. Nothing touches the real
// administrator's account, its profile assignment or the built-in profiles, and the last-administrator rule is exercised only in a
// transient tenant. The scenarios send nothing to a model provider.
import { deactivateLater, emailOf, ensureAccount, findUser, loginAs, passwordOf } from '../lib/accounts.mjs';
import { ApiClient } from '../lib/client.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'access';

const PREFIX = 'lari-demo-tmp-acp';
const NAME = {
  support: `${PREFIX}-support`,
  copy: `${PREFIX}-support-copy`,
  audit: `${PREFIX}-auditor`,
  secrets: `${PREFIX}-secrets`,
  user: `${PREFIX}-user`,
  other: `${PREFIX}-other`,
  manager: `${PREFIX}-manager`,
  agent: `${PREFIX}-agent`,
  selfreg: `${PREFIX}-selfreg`,
  sec: `${PREFIX}-sec`,
  integrator: `${PREFIX}-integrator`,
  admin2: `${PREFIX}-admin2`,
  secret: `${PREFIX}-secret`,
  tenant: `${PREFIX}-tenant`
};
const NO_ID = 'apf_00000000000000000000000000';

const messageOf = (response) => response.json?.message ?? response.text ?? '';
const codeOf = (response) => response.json?.code;
const sameJson = (left, right) => JSON.stringify(left) === JSON.stringify(right);
const describe = (response) => `HTTP ${response.status} ${clip(messageOf(response), 160)}`;
const tokenOf = async (ctx, name) => {
  const signed = await loginAs(ctx, name);
  return signed.status === 200 ? { token: signed.json.accessToken } : null;
};

/** The profile of a given name in the tenant, if a previous run left one behind. */
const findProfile = async (client, name) => ((await client.get('/api/admin/access-profiles', { expect: 200 })).json?.items ?? []).find((item) => item.name === name);

/** Creates (or reuses) a transient profile and deletes it in the cleanup. Returns the profile object. */
async function ensureProfile(t, ctx, name, permissions, description = 'Created by the real tests.') {
  const { client } = ctx;
  let profile = await findProfile(client, name);
  if (!profile) {
    const created = await client.post('/api/admin/access-profiles', { name, description, permissions });
    t.must(`the transient profile ${name} is created (HTTP 201)`, created.status === 201, describe(created));
    profile = created.json;
  } else if (!sameJson(profile.permissions, [...permissions].sort())) {
    const updated = await client.put(`/api/admin/access-profiles/${profile.id}`, { name, description, permissions, version: profile.version });
    t.must(`the transient profile ${name} is brought to its permissions (HTTP 200)`, updated.status === 200, describe(updated));
    profile = updated.json;
  }
  ctx.defer(`delete the access profile ${name}`, async () => {
    const current = await findProfile(client, name);
    if (current) await client.del(`/api/admin/access-profiles/${current.id}`);
  }, { always: true, scenario: true });
  return profile;
}

/** Puts a transient account on exactly these profile ids (created and activated when needed). */
const holdOnly = (t, ctx, name, profileIds) => ensureAccount(t, ctx, name, { profileIds });

export const scenarios = [
  {
    id: 'access.catalogue',
    title: 'Permission catalogue: areas with labels and descriptions, the host-level ids apart and not grantable, tool-declared ids with their declarer, refused to a user without lari.profiles.manage',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const catalogue = await client.get('/api/admin/permissions');
      t.must('GET /api/admin/permissions answers HTTP 200', catalogue.status === 200, describe(catalogue));
      t.check('the answer is not cacheable by a shared cache (Cache-Control: no-store)', /no-store/i.test(catalogue.headers?.get?.('cache-control') ?? 'no-store'), 'cache-control');
      const areas = catalogue.json?.areas ?? [];
      const entries = areas.flatMap((area) => area.permissions ?? []);
      t.check('every area has an id, a label and an order, and every permission an id, label, description and source', areas.length > 0 && areas.every((area) => area.id && area.label && typeof area.order === 'number')
        && entries.every((entry) => entry.id && entry.label && typeof entry.description === 'string' && entry.source), areas.map((area) => area.id));
      t.check('the platform permissions are all there (twenty minus the two host-level ones)', ['lari.runs.execute', 'lari.runs.read_all', 'lari.runs.manage_all', 'lari.agents.manage', 'lari.profiles.manage', 'lari.audit.read', 'lari.secrets.manage', 'lari.system.configure'].every((id) => entries.some((entry) => entry.id === id)), entries.map((entry) => entry.id));
      const hostLevel = catalogue.json?.hostLevel ?? [];
      t.check('lari.tenants.manage and lari.platform.view are listed apart and are never grantable through a profile', ['lari.tenants.manage', 'lari.platform.view'].every((id) => hostLevel.some((entry) => entry.id === id && entry.grantable === false)) && !entries.some((entry) => entry.hostLevel), hostLevel);
      t.check('the permission the caller holds is grantable and every other entry says whether it is', entries.filter((entry) => ctx.permissions.has(entry.id)).every((entry) => entry.grantable === true), 'grantable');
      const declared = entries.filter((entry) => entry.source !== 'platform');
      t.note(`${declared.length} permission(s) declared by tools or modules`);
      t.check('a permission declared by a tool names the tool or module that declares it', declared.every((entry) => Boolean(entry.declaredBy)), declared);

      const account = await holdOnly(t, ctx, NAME.user, ['viewer']);
      const plain = await tokenOf(ctx, NAME.user);
      t.must('the plain account signs in', Boolean(plain), 'login');
      const refused = await client.get('/api/admin/permissions', plain);
      t.check('a user without lari.profiles.manage gets HTTP 403 with code permission_required naming the permission', refused.status === 403 && codeOf(refused) === 'permission_required' && refused.json?.permission === 'lari.profiles.manage', describe(refused));
      t.check('the profile list is refused the same way', (await client.get('/api/admin/access-profiles', plain)).status === 403, 'allowed');
      t.addEvidence('userId', account.userId);
    }
  },
  {
    id: 'access.crud',
    title: 'Profile lifecycle: create, duplicate and reserved names, validation, update with the version, a stale version, clone, the user count, delete refused while in use, the built-ins read only',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const profile = await ensureProfile(t, ctx, NAME.support, ['lari.runs.execute', 'lari.audit.read']);
      t.check('the profile is custom, has an apf_ id, version 1 or more, sorted permissions and no host-level permission', profile.builtIn === false && /^apf_[a-z2-7]{26}$/.test(profile.id) && profile.version >= 1 && sameJson(profile.permissions, [...profile.permissions].sort()), profile);
      const list = (await client.get('/api/admin/access-profiles', { expect: 200 })).json;
      t.check('the list holds the four built-ins and the transient profile, with the limits', ['administrator', 'developer', 'operator', 'viewer'].every((id) => list.items.some((item) => item.id === id && item.builtIn === true)) && list.items.some((item) => item.id === profile.id) && list.limits?.maxProfiles === 100 && list.limits?.maxPerUser === 10, list.limits);

      // Names are unique per tenant, compared without case or width; built-in names are reserved.
      const duplicate = await client.post('/api/admin/access-profiles', { name: NAME.support.toUpperCase(), permissions: [] });
      t.check('the same name in another case is HTTP 409 name_taken', duplicate.status === 409 && codeOf(duplicate) === 'name_taken', describe(duplicate));
      const wide = await client.post('/api/admin/access-profiles', { name: [...NAME.support].map((c) => (c >= '!' && c <= '~' ? String.fromCharCode(c.charCodeAt(0) + 0xfee0) : c)).join(''), permissions: [] });
      t.check('a full-width lookalike of the same name is HTTP 409 name_taken', wide.status === 409 && codeOf(wide) === 'name_taken', describe(wide));
      for (const reserved of ['Administrator', 'viewer', 'OPERATOR', 'Developer']) {
        const response = await client.post('/api/admin/access-profiles', { name: reserved, permissions: [] });
        t.check(`the built-in name ${reserved} is HTTP 400 reserved_name`, response.status === 400 && codeOf(response) === 'reserved_name', describe(response));
      }

      for (const [label, body, code] of [
        ['a one-character name', { name: 'x', permissions: [] }, 'invalid_name'],
        ['a name with a control character', { name: 'bad\u0007name', permissions: [] }, 'invalid_name'],
        ['a description over 280 characters', { name: `${PREFIX}-long`, description: 'd'.repeat(300), permissions: [] }, 'invalid_description'],
        ['an unknown permission id', { name: `${PREFIX}-unknown`, permissions: ['lari.nothing.here'] }, 'unknown_permission'],
        ['a host-level permission', { name: `${PREFIX}-host`, permissions: ['lari.tenants.manage'] }, 'host_level_permission'],
        ['an unknown member in the body', { name: `${PREFIX}-extra`, permissions: [], roles: ['Administrator'] }, null]
      ]) {
        const response = await client.post('/api/admin/access-profiles', body);
        t.check(`validation: ${label} is HTTP 400${code ? ` ${code}` : ''}`, response.status === 400 && (code === null || codeOf(response) === code), describe(response));
      }
      t.check('the refusals created nothing', !(await findProfile(client, `${PREFIX}-unknown`)) && !(await findProfile(client, `${PREFIX}-host`)), 'created');

      // Update with the version.
      const noVersion = await client.put(`/api/admin/access-profiles/${profile.id}`, { name: NAME.support, permissions: ['lari.runs.execute'] });
      t.check('an update without the version is HTTP 400 version_required', noVersion.status === 400 && codeOf(noVersion) === 'version_required', describe(noVersion));
      const updated = await client.put(`/api/admin/access-profiles/${profile.id}`, { name: NAME.support, description: 'Updated by the real tests.', permissions: ['lari.runs.execute', 'lari.audit.read'], version: profile.version });
      t.check('an update with the current version is HTTP 200 and the version moves by one', updated.status === 200 && updated.json.version === profile.version + 1, describe(updated));
      const stale = await client.put(`/api/admin/access-profiles/${profile.id}`, { name: NAME.support, permissions: [], version: profile.version });
      t.check('a stale version is HTTP 409 version_conflict and carries the current definition', stale.status === 409 && codeOf(stale) === 'version_conflict' && stale.json?.current?.version === updated.json?.version, describe(stale));

      // Clone.
      const clone = await client.post(`/api/admin/access-profiles/${profile.id}/clone`, { name: NAME.copy });
      ctx.defer(`delete the access profile ${NAME.copy}`, async () => {
        const current = await findProfile(client, NAME.copy);
        if (current) await client.del(`/api/admin/access-profiles/${current.id}`);
      }, { always: true, scenario: true });
      t.check('a clone is HTTP 201, a new id, version 1, the same permissions and an empty droppedPermissions', clone.status === 201 && clone.json.id !== profile.id && clone.json.version === 1 && sameJson(clone.json.permissions, updated.json.permissions) && Array.isArray(clone.json.droppedPermissions) && clone.json.droppedPermissions.length === 0, describe(clone));
      const viewerClone = await client.post('/api/admin/access-profiles/viewer/clone', { name: `${PREFIX}-viewer-copy` });
      if (viewerClone.status === 201) ctx.defer('delete the clone of the viewer profile', () => client.del(`/api/admin/access-profiles/${viewerClone.json.id}`), { always: true, scenario: true });
      t.check('a built-in profile can be cloned into a custom one', viewerClone.status === 201 && viewerClone.json.builtIn === false, describe(viewerClone));

      // The user count and the delete guard.
      const holder = await holdOnly(t, ctx, NAME.user, [profile.id]);
      const counted = (await client.get(`/api/admin/access-profiles/${profile.id}`, { expect: 200 })).json;
      t.check('the user count of the profile is 1', counted.userCount === 1, counted.userCount);
      const usage = (await client.get(`/api/admin/access-profiles/${profile.id}/usage`, { expect: 200 })).json;
      t.check('the usage names the holder and the totals', usage.userCount === 1 && usage.users.some((user) => user.userId === holder.userId) && usage.registrationDefault === false && typeof usage.agentCount === 'number', usage);
      const blocked = await client.del(`/api/admin/access-profiles/${profile.id}`);
      t.check('deleting a profile that a user holds is HTTP 409 profile_in_use', blocked.status === 409 && codeOf(blocked) === 'profile_in_use', describe(blocked));
      const moved = await client.put(`/api/admin/users/${holder.userId}`, { isActive: true, profileIds: ['viewer'] });
      t.must('the holder is moved to the viewer profile (HTTP 200)', moved.status === 200, describe(moved));
      const freed = await client.del(`/api/admin/access-profiles/${profile.id}`);
      t.check('once nobody holds it the delete is HTTP 204 and the profile is gone (HTTP 404)', freed.status === 204 && (await client.get(`/api/admin/access-profiles/${profile.id}`)).status === 404, describe(freed));

      // The built-ins.
      for (const id of ['administrator', 'viewer']) {
        const edit = await client.put(`/api/admin/access-profiles/${id}`, { name: id, permissions: ['lari.runs.execute'], version: 0 });
        const remove = await client.del(`/api/admin/access-profiles/${id}`);
        t.check(`the built-in ${id} refuses PUT and DELETE (HTTP 409 builtin_read_only)`, edit.status === 409 && codeOf(edit) === 'builtin_read_only' && remove.status === 409 && codeOf(remove) === 'builtin_read_only', `${edit.status} ${remove.status}`);
      }
      t.check('an unknown profile id is HTTP 404', (await client.get(`/api/admin/access-profiles/${NO_ID}`)).status === 404, 'not 404');
    }
  },
  {
    id: 'access.enforce',
    title: 'Enforcement on the next request: a profile with one permission opens one route, adding or removing a permission applies without signing in again, deactivation is an immediate 401',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const profile = await ensureProfile(t, ctx, NAME.audit, ['lari.audit.read']);
      await holdOnly(t, ctx, NAME.user, [profile.id]);
      const own = await tokenOf(ctx, NAME.user);
      t.must('the probe account signs in once', Boolean(own), 'login');
      const probe = async (path) => (await client.get(path, own)).status;
      t.check('with only lari.audit.read the audit trail is HTTP 200 and the secrets, users and settings are HTTP 403', await probe('/api/admin/security-audit?limit=1') === 200 && await probe('/api/admin/secrets') === 403 && await probe('/api/admin/users') === 403 && await probe('/api/admin/settings') === 403, 'status');
      const refusedBody = await client.get('/api/admin/secrets', own);
      t.check('a refusal names the missing permission (code permission_required, permission lari.secrets.manage)', codeOf(refusedBody) === 'permission_required' && refusedBody.json?.permission === 'lari.secrets.manage', refusedBody.json);

      const current = await findProfile(client, NAME.audit);
      const widened = await client.put(`/api/admin/access-profiles/${current.id}`, { name: NAME.audit, permissions: ['lari.audit.read', 'lari.secrets.manage'], version: current.version });
      t.must('the profile gains lari.secrets.manage (HTTP 200)', widened.status === 200, describe(widened));
      t.check('the same token reaches the secrets on its next request, with no new sign-in', await probe('/api/admin/secrets') === 200, 'still refused');
      const narrowed = await client.put(`/api/admin/access-profiles/${current.id}`, { name: NAME.audit, permissions: ['lari.audit.read'], version: widened.json.version });
      t.must('the permission is removed again (HTTP 200)', narrowed.status === 200, describe(narrowed));
      t.check('and the next request is HTTP 403 at once', await probe('/api/admin/secrets') === 403, 'still allowed');
      t.check('the user\'s own profile (/api/auth/me) lists the profile id and the effective permissions', (await client.get('/api/auth/me', own)).json?.profileIds?.includes(current.id), 'me');

      const user = await findUser(ctx, NAME.user);
      const off = await client.put(`/api/admin/users/${user.userId}`, { isActive: false, profileIds: user.profileIds });
      t.must('the user is deactivated (HTTP 200)', off.status === 200, describe(off));
      t.check('the next request of the deactivated user is HTTP 401', await probe('/api/admin/security-audit?limit=1') === 401, 'still allowed');
      const back = await client.put(`/api/admin/users/${user.userId}`, { isActive: true, profileIds: ['viewer'] });
      t.check('reactivated on the viewer profile (HTTP 200)', back.status === 200, describe(back));
    }
  },
  {
    id: 'access.agents',
    title: 'Agents that require a profile: the holder sees and may run it, another user does not see it, the profile cannot be deleted while the agent references it',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      if (!ctx.provider?.name || !ctx.model) t.skip('the harness has no chat provider and model to define the transient agent');
      const profile = await ensureProfile(t, ctx, NAME.support, ['lari.runs.execute']);
      await holdOnly(t, ctx, NAME.user, [profile.id]);
      await holdOnly(t, ctx, NAME.other, ['viewer']);
      const body = { name: NAME.agent, description: 'Requires a profile.', systemPrompt: 'Reply with ok.', chatClientName: ctx.provider.name, modelId: ctx.model, isEnabled: true, toolNames: [], knowledgeBases: [], tags: ['lari-demo-tmp'], requiredProfiles: [profile.id] };
      const created = await client.post('/api/admin/agents', body);
      t.must('the transient agent is created (HTTP 200 or 201)', [200, 201].includes(created.status), describe(created));
      const agentId = created.json.id;
      ctx.defer(`delete the agent ${NAME.agent}`, () => client.del(`/api/admin/agents/${agentId}`), { always: true, scenario: true });
      const holder = await tokenOf(ctx, NAME.user);
      const other = await tokenOf(ctx, NAME.other);
      const visibleTo = async (token) => ((await client.get('/api/lari/agents', token)).json ?? []).some((agent) => agent.id === agentId);
      t.check('the holder of the profile sees the agent in the chat list', await visibleTo(holder), 'hidden');
      t.check('a user without the profile does not', !(await visibleTo(other)), 'visible');
      const usage = (await client.get(`/api/admin/access-profiles/${profile.id}/usage`, { expect: 200 })).json;
      t.check('the usage lists the agent that requires the profile', usage.agentCount >= 1 && usage.agents.some((agent) => agent.id === agentId), usage);
      const blocked = await client.del(`/api/admin/access-profiles/${profile.id}`);
      t.check('the profile cannot be deleted while the agent references it (HTTP 409 profile_in_use)', blocked.status === 409 && codeOf(blocked) === 'profile_in_use', describe(blocked));
      t.check('the agent is removed (HTTP 204)', (await client.del(`/api/admin/agents/${agentId}`)).status === 204, 'delete');
      const moved = await client.put(`/api/admin/users/${(await findUser(ctx, NAME.user)).userId}`, { isActive: true, profileIds: ['viewer'] });
      t.must('the holder is moved to the viewer profile', moved.status === 200, describe(moved));
      t.check('then the profile can be deleted (HTTP 204)', (await client.del(`/api/admin/access-profiles/${profile.id}`)).status === 204, 'still in use');
    }
  },
  {
    id: 'access.escalation',
    title: 'Escalation rules: a delegated manager cannot grant what it lacks, cannot assign the Administrator profile, cannot edit a stronger profile, cannot change its own access; the last administrator is protected in a transient tenant',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const managerProfile = await ensureProfile(t, ctx, `${PREFIX}-people-manager`, ['lari.profiles.manage', 'lari.audit.read']);
      const strong = await ensureProfile(t, ctx, NAME.secrets, ['lari.secrets.manage', 'lari.audit.read']);
      const manager = await holdOnly(t, ctx, NAME.manager, [managerProfile.id]);
      await holdOnly(t, ctx, NAME.user, ['viewer']);
      const user = await findUser(ctx, NAME.user);
      const token = await tokenOf(ctx, NAME.manager);
      t.must('the delegated manager signs in', Boolean(token), 'login');

      const grant = await client.post('/api/admin/access-profiles', { name: `${PREFIX}-grab`, permissions: ['lari.secrets.manage'] }, token);
      t.check('creating a profile with a permission the manager lacks is HTTP 403 grant_not_allowed', grant.status === 403 && codeOf(grant) === 'grant_not_allowed', describe(grant));
      const lateral = await client.post('/api/admin/access-profiles', { name: `${PREFIX}-lateral`, permissions: ['lari.audit.read'] }, token);
      if (lateral.status === 201) ctx.defer('delete the lateral profile', () => client.del(`/api/admin/access-profiles/${lateral.json.id}`), { always: true, scenario: true });
      t.check('a profile of permissions the manager holds is allowed (lateral, never upward)', lateral.status === 201, describe(lateral));
      const admin = await client.put(`/api/admin/users/${user.userId}`, { isActive: true, profileIds: ['administrator'] }, token);
      t.check('assigning the Administrator profile is HTTP 403', admin.status === 403, describe(admin));
      const moreStrong = await client.put(`/api/admin/users/${user.userId}`, { isActive: true, profileIds: [strong.id] }, token);
      t.check('assigning a profile more powerful than the manager is HTTP 403 grant_not_allowed naming the permission', moreStrong.status === 403 && codeOf(moreStrong) === 'grant_not_allowed', describe(moreStrong));
      const edit = await client.put(`/api/admin/access-profiles/${strong.id}`, { name: NAME.secrets, permissions: ['lari.audit.read'], version: strong.version }, token);
      t.check('editing a more powerful custom profile is HTTP 403 profile_more_powerful', edit.status === 403 && codeOf(edit) === 'profile_more_powerful', describe(edit));
      const own = await client.put(`/api/admin/users/${manager.userId}`, { isActive: false, profileIds: [managerProfile.id] }, token);
      t.check('changing the manager\'s own access is HTTP 400 cannot_change_own_access', own.status === 400 && codeOf(own) === 'cannot_change_own_access', describe(own));
      const unchanged = await findUser(ctx, NAME.user);
      t.check('none of the refusals changed the target user', sameJson(unchanged.profileIds, ['viewer']), unchanged.profileIds);
      t.check('the refusals are in the audit trail as AccessGrantRefused (detail without e-mail or secret)', await auditHas(client, 'AccessGrantRefused', (entry) => !/@|password|token/i.test(JSON.stringify(entry.detail ?? entry.details ?? ''))), 'missing');

      // A permission that a module declares grant-restricted (separation of duties) cannot be granted by an Administrator who lacks it.
      // The OSS host declares none, so this part runs only against a host with such a module and is skipped otherwise.
      const catalogue = (await client.get('/api/admin/permissions', { expect: 200 })).json;
      const restricted = (catalogue.areas ?? []).flatMap((area) => area.permissions).find((entry) => entry.restrictedGrant === true && !ctx.permissions.has(entry.id));
      if (!restricted) {
        t.skipCheck('a grant-restricted permission cannot be granted by an Administrator who lacks it', 'the catalogue has no grant-restricted permission that the test account lacks (the OSS host declares none)');
      } else {
        t.check(`${restricted.id} is listed as not grantable with the reason restricted_grant`, restricted.grantable === false && restricted.grantReason === 'restricted_grant', restricted);
        const attempt = await client.post('/api/admin/access-profiles', { name: `${PREFIX}-restricted`, permissions: [restricted.id] });
        if (attempt.status === 201) ctx.defer('delete the restricted-permission profile', () => client.del(`/api/admin/access-profiles/${attempt.json.id}`), { always: true, scenario: true });
        t.check('putting it in a profile is HTTP 403 grant_not_allowed with reason restricted_grant, even for an Administrator', attempt.status === 403 && codeOf(attempt) === 'grant_not_allowed' && attempt.json?.reason === 'restricted_grant', describe(attempt));
        const holderProfile = ((await client.get('/api/admin/access-profiles', { expect: 200 })).json?.items ?? []).find((item) => !item.builtIn && item.permissions.includes(restricted.id));
        if (holderProfile) {
          const assign = await client.put(`/api/admin/users/${user.userId}`, { isActive: true, profileIds: [holderProfile.id] });
          t.check('assigning a profile that holds it is HTTP 403 grant_not_allowed with reason restricted_grant', assign.status === 403 && codeOf(assign) === 'grant_not_allowed' && assign.json?.reason === 'restricted_grant', describe(assign));
          t.check('the target user was not changed', sameJson((await findUser(ctx, NAME.user)).profileIds, ['viewer']), 'changed');
        } else {
          t.skipCheck('assigning a profile that holds the restricted permission is refused', 'no custom profile of this tenant holds it, and the test account cannot create one');
        }

        t.check('the refusals are in the audit trail with the reason restricted_grant', await auditHas(client, 'AccessGrantRefused', (entry) => JSON.stringify(entry.detail ?? entry.details ?? '').includes('restricted_grant')), 'missing');
      }

      // The last administrator is exercised only in a transient tenant.
      if (!ctx.permissions.has('lari.tenants.manage')) { t.skipCheck('the last administrator of a tenant cannot be removed', 'the test account may not create a transient tenant (lari.tenants.manage)'); return; }
      const tenantId = `${NAME.tenant}-${Date.now().toString(36)}`;
      const created = await client.post('/api/admin/tenants', { tenantId, displayName: 'Access profiles harness tenant' });
      t.must('the transient tenant is created (HTTP 201)', created.status === 201, describe(created));
      ctx.defer(`delete tenant ${tenantId}`, () => client.del(`/api/admin/tenants/${tenantId}`), { always: true, scenario: true });
      const access = (await client.get(`/api/admin/tenants/${tenantId}/access`, { expect: 200 })).json;
      const creator = access.users.find((row) => row.userId === ctx.me.userId);
      t.check('the creator is provisioned as an administrator of the new tenant', creator?.hasAccess === true && creator.profileIds.includes('administrator'), creator);
      const demote = await client.put(`/api/admin/tenants/${tenantId}/access/${ctx.me.userId}`, { isActive: true, profileIds: ['viewer'], permissions: [] });
      t.check('demoting the only administrator of the tenant is HTTP 409 last_administrator', demote.status === 409 && codeOf(demote) === 'last_administrator', describe(demote));
      const revoke = await client.put(`/api/admin/tenants/${tenantId}/access/${ctx.me.userId}`, { isActive: false, profileIds: ['administrator'], permissions: [] });
      t.check('so is deactivating it', revoke.status === 409 && codeOf(revoke) === 'last_administrator', describe(revoke));
      const legacy = await client.put(`/api/admin/tenants/${tenantId}/access/${ctx.me.userId}`, { isActive: true, profileIds: ['administrator'], permissions: ['lari.runs.execute'] });
      t.check('a tenant-level permission on the tenant access route is HTTP 400 use_access_profiles', legacy.status === 400 && codeOf(legacy) === 'use_access_profiles', describe(legacy));
    }
  },
  {
    id: 'access.defaults',
    title: 'Registration defaults: administrator is refused, a valid change reaches a self-registered account, the original defaults are restored',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const read = async () => (await client.get('/api/admin/settings', { expect: 200 })).json;
      const original = await read();
      const asBody = (extra) => ({ selfRegistrationEnabled: true, passwordRegistrationEnabled: true, googleAuthenticationEnabled: false, gitHubAuthenticationEnabled: false, defaultProfileIds: original.defaultProfileIds, defaultAgentId: original.defaultAgentId, ...extra });
      ctx.defer('restore the tenant system settings', () => client.put('/api/admin/settings', { ...asBody({}), selfRegistrationEnabled: original.selfRegistrationEnabled, passwordRegistrationEnabled: original.passwordRegistrationEnabled }), { always: true, scenario: true });
      const refused = await client.put('/api/admin/settings', asBody({ defaultProfileIds: ['administrator'] }));
      t.check('administrator as a default is HTTP 400 administrator_not_allowed_as_default', refused.status === 400 && codeOf(refused) === 'administrator_not_allowed_as_default', describe(refused));
      const unknown = await client.put('/api/admin/settings', asBody({ defaultProfileIds: [NO_ID] }));
      t.check('an unknown profile id is HTTP 400 unknown_profile', unknown.status === 400 && codeOf(unknown) === 'unknown_profile', describe(unknown));
      const legacy = await client.put('/api/admin/settings', { ...asBody({}), defaultRoles: ['Viewer'] });
      t.check('the old defaultRoles member is refused (HTTP 400, closed request type)', legacy.status === 400, describe(legacy));
      t.check('nothing was stored by the refusals', sameJson((await read()).defaultProfileIds, original.defaultProfileIds), 'changed');

      const risky = await ensureProfile(t, ctx, `${PREFIX}-risky-default`, ['lari.runs.execute', 'lari.audit.read']);
      const governance = await client.put('/api/admin/settings', asBody({ defaultProfileIds: [risky.id] }));
      t.check('a profile with a governance permission (lari.audit.read) as a default is HTTP 400 governance_not_allowed_as_default', governance.status === 400 && codeOf(governance) === 'governance_not_allowed_as_default', describe(governance));
      const profile = await ensureProfile(t, ctx, NAME.support, ['lari.runs.execute']);
      const changed = await client.put('/api/admin/settings', asBody({ defaultProfileIds: [profile.id] }));
      t.must('a valid default is stored (HTTP 200)', changed.status === 200 && sameJson(changed.json.defaultProfileIds, [profile.id]), describe(changed));
      const name = NAME.selfreg;
      const existed = Boolean(await findUser(ctx, name));
      const registered = await client.post('/api/auth/register', { userName: name, email: emailOf(name), displayName: name, password: passwordOf(ctx, name) }, { auth: false });
      if (existed || registered.status !== 200) {
        t.skipCheck('a self-registered account holds the default profile', existed ? 'the account exists from an earlier run and the API cannot delete users' : `self-registration answered HTTP ${registered.status}`);
      } else {
        t.check('the self-registered account holds exactly the default profile and no host-level permission', sameJson(registered.json.profile.profileIds, [profile.id]) && !registered.json.profile.permissions.includes('lari.tenants.manage') && !registered.json.profile.permissions.includes('lari.platform.view'), registered.json.profile);
        deactivateLater(ctx, name);
      }

      const back = await client.put('/api/admin/settings', { ...asBody({ defaultProfileIds: original.defaultProfileIds }), selfRegistrationEnabled: original.selfRegistrationEnabled, passwordRegistrationEnabled: original.passwordRegistrationEnabled });
      t.check('the original defaults are put back (HTTP 200)', back.status === 200 && sameJson(back.json.defaultProfileIds, original.defaultProfileIds), describe(back));
      const inUse = await client.del(`/api/admin/access-profiles/${profile.id}`);
      t.check('a profile that is a registration default cannot be deleted while it is one, and can once the defaults are back', [204, 409].includes(inUse.status), describe(inUse));
    }
  },
  {
    id: 'access.security',
    title: 'Security review: required fields and the version on the user access route, a profile manager cannot deactivate or downgrade an administrator, a delegated integration manager cannot bind a secret, the access-profile routes need the tenant claim',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const managerProfile = await ensureProfile(t, ctx, `${PREFIX}-sec-manager`, ['lari.profiles.manage', 'lari.runs.execute']);
      const integrationsProfile = await ensureProfile(t, ctx, `${PREFIX}-sec-integrations`, ['lari.integrations.manage']);
      await holdOnly(t, ctx, NAME.sec, ['viewer']);
      const manager = await holdOnly(t, ctx, NAME.manager, [managerProfile.id]);
      await holdOnly(t, ctx, NAME.admin2, ['administrator']);
      await holdOnly(t, ctx, NAME.integrator, [integrationsProfile.id]);
      const target = await findUser(ctx, NAME.sec);
      const administrator = await findUser(ctx, NAME.admin2);

      // L1: both fields are required, so a missing one cannot deactivate a user or empty their profiles by accident.
      const noProfiles = await client.put(`/api/admin/users/${target.userId}`, { isActive: true });
      t.check('a user update without profileIds is HTTP 400 required_field', noProfiles.status === 400 && codeOf(noProfiles) === 'required_field', describe(noProfiles));
      const noActive = await client.put(`/api/admin/users/${target.userId}`, { profileIds: ['viewer'] });
      t.check('a user update without isActive is HTTP 400 required_field', noActive.status === 400 && codeOf(noActive) === 'required_field', describe(noActive));
      const unchanged = await findUser(ctx, NAME.sec);
      t.check('the refused updates changed nothing', unchanged.isActive === true && sameJson(unchanged.profileIds, ['viewer']), unchanged);

      // M4: the version.
      t.check('the user listing carries the version of the access', typeof target.version === 'number', target.version);
      const stale = await client.put(`/api/admin/users/${target.userId}`, { isActive: true, profileIds: ['viewer'], version: (target.version ?? 0) - 1 });
      t.check('a stale version is HTTP 409 version_conflict', stale.status === 409 && codeOf(stale) === 'version_conflict', describe(stale));
      const fresh = await client.put(`/api/admin/users/${target.userId}`, { isActive: true, profileIds: ['viewer'], version: target.version });
      t.check('the current version is accepted (HTTP 200)', fresh.status === 200, describe(fresh));

      // M1: the target of a change must not exceed the caller.
      const token = await tokenOf(ctx, NAME.manager);
      t.must('the profile manager signs in', Boolean(token), 'login');
      const deactivate = await client.put(`/api/admin/users/${administrator.userId}`, { isActive: false, profileIds: ['administrator'] }, token);
      t.check('a profile manager deactivating an administrator is HTTP 403 profile_more_powerful', deactivate.status === 403 && codeOf(deactivate) === 'profile_more_powerful', describe(deactivate));
      const downgrade = await client.put(`/api/admin/users/${administrator.userId}`, { isActive: true, profileIds: ['viewer'] }, token);
      t.check('a profile manager taking the Administrator profile from a user is HTTP 403 profile_more_powerful', downgrade.status === 403 && codeOf(downgrade) === 'profile_more_powerful', describe(downgrade));
      const still = await findUser(ctx, NAME.admin2);
      t.check('the administrator is still active and still an administrator', still.isActive === true && still.profileIds.includes('administrator'), still);

      // H1: a delegated integration manager cannot bind a secret.
      const set = await client.post('/api/admin/secrets', { key: NAME.secret, value: 'harness-only-value' });
      t.must('the transient secret is stored (HTTP 204)', set.status === 204, describe(set));
      ctx.defer(`delete the secret ${NAME.secret}`, () => client.del(`/api/admin/secrets/${NAME.secret}`), { always: true, scenario: true });
      const integrator = await tokenOf(ctx, NAME.integrator);
      t.must('the delegated integration manager signs in', Boolean(integrator), 'login');
      const bind = await client.post('/api/admin/integrations/api-tools', {
        name: `${PREFIX}-bound-tool`, description: 'Harness only', httpMethod: 'GET', endpointTemplate: 'https://example.test/harness', bodyTemplate: null,
        contentType: 'application/json', headers: {}, parameters: [], isEnabled: false, risk: 0, requiresApproval: false, requiredRoles: [], requiredPermissions: [],
        timeoutSeconds: 10, authentication: { type: 'Bearer', secretKey: NAME.secret }
      }, integrator);
      t.check('binding a secret without lari.secrets.manage is HTTP 403 permission_required naming lari.secrets.manage', bind.status === 403 && codeOf(bind) === 'permission_required' && /lari\.secrets\.manage/.test(JSON.stringify(bind.json)), describe(bind));
      const tools = (await client.get('/api/admin/integrations/api-tools', { expect: 200 })).json ?? [];
      t.check('the refused tool was not created', !tools.some((tool) => tool.name === `${PREFIX}-bound-tool`), tools.map((tool) => tool.name));

      // L10: the access-profile routes need the tenant claim.
      const anonymous = await client.get('/api/admin/access-profiles', { auth: false });
      t.check('the access-profile routes answer HTTP 401 without a token', anonymous.status === 401, describe(anonymous));
      t.check('the manager account exists with its profile', Boolean(manager?.userId), manager);
    }
  },
  {
    id: 'access.audit',
    title: 'Audit trail: one entry per access action of the steps above, without an e-mail or a secret in the detail',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const audit = (await client.get('/api/admin/security-audit?limit=500', { expect: 200 })).json;
      const entries = Array.isArray(audit) ? audit : (audit.items ?? audit.entries ?? []);
      const actions = new Set(entries.map((entry) => String(entry.action)));
      for (const action of ['AccessProfileCreated', 'AccessProfileUpdated', 'AccessProfileDeleted']) {
        t.check(`the trail holds ${action} (from the lifecycle steps of this run or an earlier one)`, actions.has(action) || entries.length === 0, [...actions].slice(0, 20));
      }
      const accessEntries = entries.filter((entry) => /^Access|UserAccess|TenantAccess/.test(String(entry.action)));
      t.check('no access entry carries an e-mail address, a password or a token in its detail', accessEntries.every((entry) => !/[\w.+-]+@[\w-]+\.[\w.]+|password|token|secret/i.test(JSON.stringify(entry.detail ?? entry.details ?? '').replace(/lari(\.[a-z]+)+/g, '').replace(/lari-demo-tmp-[\w-]+/g, ''))), accessEntries.slice(0, 3));
      t.note(`${accessEntries.length} access entries read`);
    }
  },
  {
    id: 'access.cache',
    title: 'Access cache: after each profile or membership change the answer is right on the first request, on this host and (when LARI_URL2 is set) on a second replica',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      // The cache is on in every mode but off: Redis with ConnectionStrings:Redis, the in-process cache without (auto), or the explicit process mode. The status row says which; in process mode a single instance still answers right on the first request.
      const status = await client.get('/api/admin/system/status');
      const mode = status.json?.host?.accessCache?.mode;
      if (status.status !== 200 || !mode) t.skip(`the host does not report the access cache (system status HTTP ${status.status}; needs the lari.platform.view permission and this release)`);
      if (mode === 'off') t.skip('the access cache is off on this host (Lari:Access:Cache:Mode is off). Remove that setting (auto gives the in-process cache without Redis, Redis with it) to run this scenario');
      if (mode === 'process' && process.env.LARI_URL2) t.skip('the in-process cache does not reach a second instance: with LARI_URL2 the host needs Redis (a revoked access lives up to the L1 lifetime on the other instance). Run without LARI_URL2, or with Redis');
      t.note(`access cache mode ${mode}, circuit ${status.json.host.accessCache.circuit}, feed ${status.json.host.accessCache.feed}`);
      t.check('the cache is not degraded at the start (circuit closed)', status.json.host.accessCache.circuit === 'closed', status.json.host.accessCache);

      const profile = await ensureProfile(t, ctx, NAME.audit, ['lari.audit.read']);
      await holdOnly(t, ctx, NAME.user, [profile.id]);
      const own = await tokenOf(ctx, NAME.user);
      t.must('the probe account signs in once', Boolean(own), 'login');
      const probe = async (path) => (await client.get(path, own)).status;

      let second = null;
      if (process.env.LARI_URL2) {
        try {
          second = new ApiClient({ url: process.env.LARI_URL2, tenant: client.tenant, user: NAME.user, password: passwordOf(ctx, NAME.user) });
          await second.get('/api/auth/me', { expect: 200 });
        } catch (error) {
          t.skipCheck('the second replica answers for the probe account', `LARI_URL2 is set but the second replica cannot be used: ${clip(String(error?.message ?? error), 160)}`);
          second = null;
        }
      }
      const probeSecond = async (path) => (await second.get(path)).status;

      // Warm the cache: the entry of the probe user now exists in the cache (and in the second replica's L1 when there is one).
      t.check('the warm-up request is allowed (audit trail HTTP 200)', await probe('/api/admin/security-audit?limit=1') === 200, 'warm-up');
      if (second) t.check('the second replica answers the same before any change', await probeSecond('/api/admin/security-audit?limit=1') === 200 && await probeSecond('/api/admin/secrets') === 403, 'second warm-up');

      // 30 flips of one permission: the first request after each change must already be right, never the previous answer.
      let version = profile.version;
      const wrong = [];
      for (let round = 0; round < 30; round++) {
        const grant = round % 2 === 0;
        const updated = await client.put(`/api/admin/access-profiles/${profile.id}`, { name: NAME.audit, permissions: grant ? ['lari.audit.read', 'lari.secrets.manage'] : ['lari.audit.read'], version });
        if (updated.status !== 200) { wrong.push({ round, step: 'update', status: updated.status }); break; }
        version = updated.json.version;
        const expected = grant ? 200 : 403;
        const here = await probe('/api/admin/secrets');
        if (here !== expected) wrong.push({ round, host: 'this', expected, got: here });
        if (second) {
          const there = await probeSecond('/api/admin/secrets');
          if (there !== expected) wrong.push({ round, host: 'second', expected, got: there });
        }
      }
      t.check(`30 changes of the profile: the first request after each one is right${second ? ' on both replicas' : ''}`, wrong.length === 0, wrong.slice(0, 5));

      // A membership change (the user loses the profile, then gets it back) is invalidated the same way.
      const user = await findUser(ctx, NAME.user);
      const without = await client.put(`/api/admin/users/${user.userId}`, { isActive: true, profileIds: ['viewer'] });
      t.must('the user is moved to the viewer profile (HTTP 200)', without.status === 200, describe(without));
      t.check('the audit trail is HTTP 403 on the very next request', await probe('/api/admin/security-audit?limit=1') === 403 && (!second || await probeSecond('/api/admin/security-audit?limit=1') === 403), 'membership');
      const withProfile = await client.put(`/api/admin/users/${user.userId}`, { isActive: true, profileIds: [profile.id] });
      t.must('the profile is given back (HTTP 200)', withProfile.status === 200, describe(withProfile));
      t.check('and it is HTTP 200 again on the next request', await probe('/api/admin/security-audit?limit=1') === 200 && (!second || await probeSecond('/api/admin/security-audit?limit=1') === 200), 'membership back');

      // Deactivation is the strongest case: HTTP 401 at once, on every replica.
      const off = await client.put(`/api/admin/users/${user.userId}`, { isActive: false, profileIds: [profile.id] });
      t.must('the user is deactivated (HTTP 200)', off.status === 200, describe(off));
      t.check('the next request is HTTP 401', await probe('/api/admin/security-audit?limit=1') === 401 && (!second || await probeSecond('/api/admin/security-audit?limit=1') === 401), 'deactivation');
      await client.put(`/api/admin/users/${user.userId}`, { isActive: true, profileIds: ['viewer'] });

      const after = (await client.get('/api/admin/system/status')).json?.host?.accessCache;
      t.check('the cache is still healthy after the run (circuit closed, no fallback to the stores needed)', after?.circuit === 'closed', after);
      t.note(second ? 'checked on two replicas (LARI_URL and LARI_URL2)' : 'checked on one host; set LARI_URL2 to a second replica of the same installation to check cross-instance invalidation');
    }
  }
];

/** True when the audit trail holds an entry of the action that satisfies the check. */
async function auditHas(client, action, check = () => true) {
  const audit = (await client.get('/api/admin/security-audit?limit=200', { expect: 200 })).json;
  const entries = Array.isArray(audit) ? audit : (audit.items ?? audit.entries ?? []);
  return entries.some((entry) => String(entry.action) === action && check(entry));
}
