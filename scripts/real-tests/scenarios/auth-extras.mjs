// Accounts and sessions that need no model and no identity provider: the administrator's profile list and account creation, the user
// update (roles, permissions, active state, always put back), self-registration, switch-tenant, logout, TOTP multi-factor sign-in and the
// refusals of the public routes (bootstrap on a host that is already set up, the external one-time code, an unconfigured provider), and
// the self-service routes of the signed-in user (change the display name; change the password, its lockout and the session revocation;
// the display preferences stored per user).
// The API has no route that deletes a user, so the transient accounts have stable names (`lari-demo-tmp-auth-*`, no timestamp) and are
// DEACTIVATED at the end of each scenario (a deactivated account cannot sign in); the next run finds them and reuses them. Their password
// is derived from the harness password (never printed, never stored), so no value of it is written anywhere.
//   docs/api/index.md (Authentication, Multi-Factor Authentication, External Authentication, Admin - System Settings and Users).
import { deactivateLater, emailOf, ensureAccount, findUser, loginAs, passwordOf } from '../lib/accounts.mjs';
import { freshCode, totp } from '../lib/totp.mjs';
import { clip, redactor } from '../lib/util.mjs';

const sameJson = (left, right) => JSON.stringify(left) === JSON.stringify(right);

export const suite = 'auth';

const messageOf = (response) => response.json?.message ?? response.json?.detail ?? response.text ?? '';

/**
 * Signs in an account that has multi-factor sign-in on: the code is computed (waiting for the next time step when needed) BEFORE the login
 * challenge is requested, so the challenge is verified right after it is issued and never ages while the harness waits. A 401 at verify is
 * unexpected (the code and the challenge are fresh): the challenge is issued again once with a code of a later step, and the answer of the
 * first attempt is returned in `failures` so the report says which step failed. `afterChallenge(challenge)` runs once, on the first
 * challenge, between its issue and its verify (the negative checks of the scenario); it must be quick.
 * Returns { verified, challenge, failures }; `verified` has the answer of the last verify, `challenge` is the login answer whose code was verified.
 */
async function signInWithSecondFactor(ctx, name, secret, { afterChallenge } = {}) {
  const failures = [];
  let verified;
  let challenge;
  for (let attempt = 1; attempt <= 2; attempt++) {
    const waits = [];
    const code = await freshCode(secret, { onWait: ({ reason, ms }) => waits.push(`${Math.round(ms / 1000)} s: ${reason}`) });
    challenge = await loginAs(ctx, name);
    if (challenge.json?.mfaRequired !== true || !challenge.json?.mfaChallengeCode) return { verified: undefined, challenge, failures: [...failures, `attempt ${attempt}: step "login" gave no MFA challenge (HTTP ${challenge.status} ${clip(messageOf(challenge), 120)})`] };
    if (attempt === 1 && afterChallenge) await afterChallenge(challenge);
    verified = await ctx.client.post('/api/auth/mfa/verify', { mfaChallengeCode: challenge.json.mfaChallengeCode, code }, { auth: false });
    if (verified.status !== 401) break;
    failures.push(`attempt ${attempt}: step "verify" with a fresh code and a fresh challenge was HTTP 401 ${clip(messageOf(verified), 120)} (waited before the login: ${waits.join('; ') || 'no'})`);
  }
  return { verified, challenge, failures };
}

const NAME = { account: 'lari-demo-tmp-auth-account', registered: 'lari-demo-tmp-auth-selfreg', mfa: 'lari-demo-tmp-auth-mfa', profile: 'lari-demo-tmp-auth-profile', password: 'lari-demo-tmp-auth-password', lock: 'lari-demo-tmp-auth-pwdlock', prefs: 'lari-demo-tmp-auth-prefs', prefsOther: 'lari-demo-tmp-auth-prefs-other' };

/** The security audit entries of one user (newest first, as the host answers), whatever the list is wrapped in. */
async function auditOf(ctx, userId) {
  const body = (await ctx.client.get(`/api/admin/security-audit?userId=${encodeURIComponent(userId)}&limit=500`, { expect: 200 })).json;
  return Array.isArray(body) ? body : (body?.items ?? body?.entries ?? []);
}
const actionOf = (entry, action) => String(entry.action) === action;
export const scenarios = [
  {
    id: 'auth.account-lifecycle',
    title: 'Admin-created account: profile list, duplicate and weak-password refusals, sign-in, user update that is put back, self-protection, deactivation',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const name = NAME.account;
      const user = await ensureAccount(t, ctx, name);
      t.addEvidence('userId', user.userId);

      const profiles = await client.get('/api/auth/profiles');
      t.check('GET /api/auth/profiles lists the tenant\'s profiles (HTTP 200) including the account with its profile ids, roles and permissions', profiles.status === 200 && Array.isArray(profiles.json)
        && profiles.json.some((profile) => profile.userId === user.userId && profile.profileIds.includes('viewer') && profile.roles.includes('Viewer') && profile.permissions.includes('lari.runs.execute')), `HTTP ${profiles.status}`);
      const sameIds = (left, right) => JSON.stringify(left.map((p) => p.userId).sort()) === JSON.stringify(right.map((p) => p.userId).sort());
      t.check('the profile list and the user list hold the same people', sameIds(profiles.json ?? [], (await client.get('/api/admin/users')).json ?? []), 'differs');
      t.check('a profile carries the documented fields and no password hash', ['userId', 'tenantId', 'email', 'displayName', 'profileIds', 'profiles', 'roles', 'permissions', 'isActive', 'userName', 'authenticationProviders'].every((key) => key in user)
        && !Object.keys(user).some((key) => /password|hash|secret/i.test(key)), Object.keys(user));

      const duplicate = await client.post('/api/auth/profiles', { userName: name, email: emailOf(name), displayName: name, password: passwordOf(ctx, name), profileIds: ['viewer'] });
      t.check('the same email again is refused (HTTP 400) with a message', duplicate.status === 400 && /already exists/i.test(messageOf(duplicate)), `HTTP ${duplicate.status} ${clip(messageOf(duplicate), 160)}`);
      const weak = await client.post('/api/auth/profiles', { userName: `${name}-weak`, email: emailOf(`${name}-weak`), displayName: 'weak', password: 'short', profileIds: ['viewer'] });
      t.check('a password under 8 characters is refused (HTTP 400) and nothing is created', weak.status === 400 && /8 characters/i.test(messageOf(weak)) && !(await findUser(ctx, `${name}-weak`)), `HTTP ${weak.status} ${clip(messageOf(weak), 160)}`);

      // The account signs in; as a Viewer it cannot use the administrator routes.
      const signedIn = await loginAs(ctx, name);
      t.must('the account signs in with its password (HTTP 200, a token and its profile)', signedIn.status === 200 && Boolean(signedIn.json?.accessToken) && signedIn.json?.profile?.userName === name, `HTTP ${signedIn.status} ${clip(messageOf(signedIn), 160)}`);
      const own = { token: signedIn.json.accessToken };
      t.check('GET /api/auth/profiles is refused to a non-administrator (HTTP 403)', (await client.get('/api/auth/profiles', own)).status === 403, 'not 403');
      t.check('PUT /api/admin/users/{id} is refused to a non-administrator (HTTP 403)', (await client.put(`/api/admin/users/${user.userId}`, { isActive: true, profileIds: ['administrator'] }, own)).status === 403, 'not 403');
      t.check('/api/auth/roles answers the account\'s own roles', JSON.stringify((await client.get('/api/auth/roles', own)).json) === '["Viewer"]', 'roles');

      // Update: change the profiles, read back, put back.
      const before = { isActive: user.isActive, profileIds: user.profileIds };
      const changed = await client.put(`/api/admin/users/${user.userId}`, { isActive: true, profileIds: ['developer'] });
      t.check('PUT /api/admin/users/{id} replaces the profiles (HTTP 200, the effective roles and permissions follow)', changed.status === 200 && sameJson(changed.json.profileIds, ['developer']) && changed.json.roles.includes('Developer') && changed.json.permissions.includes('lari.tools.files.write'), `HTTP ${changed.status} ${clip(messageOf(changed), 200)}`);
      t.check('the user list shows the change', JSON.stringify((await findUser(ctx, name))?.roles) === '["Developer"]', (await findUser(ctx, name))?.roles);
      const restored = await client.put(`/api/admin/users/${user.userId}`, before);
      t.check('the change is put back exactly (profile ids, active state)', restored.status === 200 && JSON.stringify(restored.json.profileIds) === JSON.stringify(before.profileIds) && restored.json.isActive === true, restored.json);

      // Self-protection and unknown ids.
      const me = ctx.me;
      const selfOff = await client.put(`/api/admin/users/${me.userId}`, { isActive: false, profileIds: me.profileIds });
      t.check('an administrator cannot deactivate themselves (HTTP 400, the message says so)', selfOff.status === 400 && /cannot deactivate yourself/i.test(messageOf(selfOff)), `HTTP ${selfOff.status} ${clip(messageOf(selfOff), 160)}`);
      const selfDemote = await client.put(`/api/admin/users/${me.userId}`, { isActive: true, profileIds: ['viewer'] });
      t.check('nor drop their own Administrator profile (HTTP 400, cannot_change_own_access)', selfDemote.status === 400 && selfDemote.json?.code === 'cannot_change_own_access', `HTTP ${selfDemote.status}`);
      const mine = await findUser(ctx, me.userName);
      t.check('the administrator is unchanged after both refusals', JSON.stringify(mine?.profileIds) === JSON.stringify(me.profileIds) && mine?.isActive === true, mine);
      t.check('an unknown user id is HTTP 404', (await client.put('/api/admin/users/00000000-0000-0000-0000-000000000001', { isActive: true, profileIds: ['viewer'] })).status === 404, 'not 404');

      // Deactivation: the account cannot sign in, and signs in again once reactivated.
      const off = await client.put(`/api/admin/users/${user.userId}`, { isActive: false, profileIds: before.profileIds });
      t.check('an administrator can deactivate the account (HTTP 200, isActive false)', off.status === 200 && off.json.isActive === false, `HTTP ${off.status}`);
      const refused = await loginAs(ctx, name);
      t.check('a deactivated account cannot sign in (HTTP 401, no token)', refused.status === 401 && !refused.json?.accessToken, `HTTP ${refused.status}`);
      const on = await client.put(`/api/admin/users/${user.userId}`, { isActive: true, profileIds: before.profileIds });
      t.check('reactivated, it signs in again', on.status === 200 && (await loginAs(ctx, name)).status === 200, `HTTP ${on.status}`);
    }
  },
  {
    id: 'auth.self-registration',
    title: 'Self-registration: a new account gets the default profiles and a session, the same name again is refused, and the status route reports the setting',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const name = NAME.registered;
      const status = (await client.get('/api/auth/status', { auth: false, expect: 200 })).json;
      t.check('GET /api/auth/status (anonymous) reports bootstrap done and the registration settings', status.requiresBootstrap === false && typeof status.registrationEnabled === 'boolean' && typeof status.passwordRegistrationEnabled === 'boolean' && Boolean(status.tenantMode), status);
      const settings = (await client.get('/api/admin/settings', { expect: 200 })).json;
      t.check('the anonymous status agrees with the administrator settings (self-registration, password registration)', status.registrationEnabled === settings.selfRegistrationEnabled && status.passwordRegistrationEnabled === settings.passwordRegistrationEnabled, { status, settings: [settings.selfRegistrationEnabled, settings.passwordRegistrationEnabled] });
      const body = { tenantId: client.tenant, userName: name, email: emailOf(name), displayName: name, password: passwordOf(ctx, name) };
      deactivateLater(ctx, name);

      if (!(status.registrationEnabled && status.passwordRegistrationEnabled)) {
        const refused = await client.post('/api/auth/register', body, { auth: false });
        t.check('with self-registration off the route answers HTTP 403', refused.status === 403, `HTTP ${refused.status} ${clip(messageOf(refused), 160)}`);
        t.check('and no account was created', !(await findUser(ctx, name)), 'created');
        return;
      }
      const existed = Boolean(await findUser(ctx, name));
      const first = await client.post('/api/auth/register', body, { auth: false });
      if (existed) {
        t.note(`the account ${name} exists from an earlier run (the API cannot delete users), so the first registration is checked as a refusal`);
        t.check('registering a name that exists is refused (HTTP 400 or 409) with a message', [400, 409].includes(first.status) && messageOf(first) !== '', `HTTP ${first.status} ${clip(messageOf(first), 160)}`);
      } else {
        t.must('a new account registers (HTTP 200)', first.status === 200, `HTTP ${first.status} ${clip(messageOf(first), 200)}`);
        t.check('the answer is a session: a token, an expiry and the profile with the default profile ids', Boolean(first.json.accessToken) && Boolean(first.json.expiresAt) && first.json.profile?.userName === name
          && JSON.stringify(first.json.profile.profileIds) === JSON.stringify(settings.defaultProfileIds) && !first.json.profile.permissions.includes('lari.tenants.manage'), first.json?.profile);
        t.check('the new session works', (await client.get('/api/auth/me', { token: first.json.accessToken })).json?.userName === name, 'me');
        t.check('the new account is in the administrator\'s user list, active', (await findUser(ctx, name))?.isActive === true, 'missing');
        const again = await client.post('/api/auth/register', body, { auth: false });
        t.check('the same registration again is refused (HTTP 400 or 409)', [400, 409].includes(again.status), `HTTP ${again.status} ${clip(messageOf(again), 160)}`);
      }
      const bad = await client.post('/api/auth/register', { ...body, userName: `${name}-bad`, email: emailOf(`${name}-bad`), password: 'short' }, { auth: false });
      t.check('a password under 8 characters is refused (HTTP 400) and nothing is created', bad.status === 400 && !(await findUser(ctx, `${name}-bad`)), `HTTP ${bad.status} ${clip(messageOf(bad), 160)}`);
    }
  },
  {
    id: 'auth.session',
    title: 'Session routes: switch-tenant issues a session for a member tenant and refuses an unknown one, logout revokes the token',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const name = NAME.account;
      await ensureAccount(t, ctx, name);
      const first = await loginAs(ctx, name);
      t.must('the transient account signs in', first.status === 200, `HTTP ${first.status}`);
      const token = first.json.accessToken;
      const tenants = (await client.get('/api/auth/tenants', { token, expect: 200 })).json;
      t.must('the account has a membership to switch to', tenants.length > 0, tenants);
      const target = tenants.find((tenant) => tenant.tenantId === client.tenant) ?? tenants[0];

      const switched = await client.post('/api/auth/switch-tenant', { tenantId: target.tenantId }, { token });
      t.check('switch-tenant to a tenant the account belongs to answers a session (HTTP 200, a token, the profile of that tenant)', switched.status === 200 && Boolean(switched.json?.accessToken) && switched.json.profile?.tenantId === target.tenantId, `HTTP ${switched.status} ${clip(messageOf(switched), 160)}`);
      const ghost = await client.post('/api/auth/switch-tenant', { tenantId: 'lari-demo-tmp-no-such-tenant' }, { token });
      t.check('an unknown tenant is refused (HTTP 401 invalid tenant, or 403 without a membership) and no session is issued', [401, 403].includes(ghost.status) && !ghost.json?.accessToken, `HTTP ${ghost.status} ${clip(messageOf(ghost), 160)}`);
      const missing = await client.post('/api/auth/switch-tenant', {}, { token });
      t.check('a request without a tenant id is refused (HTTP 4xx)', missing.status >= 400 && missing.status < 500, `HTTP ${missing.status}`);
      t.check('without a token switch-tenant is HTTP 401', (await client.post('/api/auth/switch-tenant', { tenantId: target.tenantId }, { auth: false })).status === 401, 'not 401');
      const fresh = switched.json?.accessToken ? { token: switched.json.accessToken } : { token };
      t.check('the new token works (me answers the same account)', (await client.get('/api/auth/me', fresh)).json?.userName === name, 'me');

      const out = await client.post('/api/auth/logout', {}, fresh);
      t.check('logout answers HTTP 204', out.status === 204, `HTTP ${out.status}`);
      t.check('the token is revoked: me answers HTTP 401 afterwards', (await client.get('/api/auth/me', fresh)).status === 401, 'still valid');
      t.check('logout without a token is HTTP 401', (await client.post('/api/auth/logout', {}, { auth: false })).status === 401, 'not 401');
      t.check('the harness administrator is not affected (its own session still works)', (await client.get('/api/auth/me')).status === 200, 'admin session ended');
    }
  },
  {
    id: 'auth.mfa',
    title: 'Multi-factor sign-in: enroll, wrong and right code, recovery codes, a login that needs the second step, verify, disable (transient account, own TOTP code)',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const name = NAME.mfa;
      const user = await ensureAccount(t, ctx, name);
      const first = await loginAs(ctx, name);
      if (first.json?.mfaRequired) t.skip(`the transient account ${name} still has multi-factor sign-in on from a stopped run and its secret is not known: disable it in the console`);
      t.must('the account signs in without a second factor at first', first.status === 200 && Boolean(first.json?.accessToken), `HTTP ${first.status} ${clip(messageOf(first), 160)}`);
      const own = { token: first.json.accessToken };
      // From here on the account must end with MFA off, even when a check fails.
      let secret = null;
      ctx.defer(`disable multi-factor sign-in of ${name}`, async () => {
        if (!secret) return;
        const { verified } = await signInWithSecondFactor(ctx, name, secret);
        if (verified?.json?.accessToken) await client.post('/api/auth/mfa/disable', { code: await freshCode(secret) }, { token: verified.json.accessToken });
      }, { always: true, scenario: true });

      t.check('without a token enroll is HTTP 401', (await client.post('/api/auth/mfa/enroll', {}, { auth: false })).status === 401, 'not 401');
      t.check('confirming without a pending enrollment is refused (HTTP 400)', (await client.post('/api/auth/mfa/enroll/confirm', { code: '000000' }, own)).status === 400, 'not 400');
      const enroll = await client.post('/api/auth/mfa/enroll', {}, own);
      t.must('enroll answers a TOTP secret and an otpauth address (HTTP 200)', enroll.status === 200 && /^[A-Z2-7]{16,}$/.test(enroll.json?.secret ?? '') && /^otpauth:\/\/totp\//.test(enroll.json?.otpAuthUri ?? ''), `HTTP ${enroll.status}`);
      secret = enroll.json.secret;
      redactor.add(secret);
      t.check('the otpauth address names the account and the same secret, 6 digits and a 30 second period', enroll.json.otpAuthUri.includes(`secret=${secret}`) && /digits=6/.test(enroll.json.otpAuthUri) && /period=30/.test(enroll.json.otpAuthUri) && decodeURIComponent(enroll.json.otpAuthUri).includes(emailOf(name)), 'uri');

      const bad = await client.post('/api/auth/mfa/enroll/confirm', { code: '000000' }, own);
      t.check('a wrong code does not confirm (HTTP 400, message)', bad.status === 400 && /invalid code/i.test(messageOf(bad)), `HTTP ${bad.status} ${clip(messageOf(bad), 120)}`);
      const confirm = await client.post('/api/auth/mfa/enroll/confirm', { code: await freshCode(secret) }, own);
      t.must('the right code confirms (HTTP 200)', confirm.status === 200, `HTTP ${confirm.status} ${clip(messageOf(confirm), 160)}`);
      const codes = confirm.json?.recoveryCodes ?? [];
      for (const code of codes) redactor.add(code);
      t.check('eight one-time recovery codes are issued, all different', codes.length === 8 && new Set(codes).size === 8, codes.length);

      // The login now stops at the challenge. The code of the second step is computed first (waiting for the next time step after the one that
      // confirmed the enrollment), so the challenge is verified right after it is issued; the negative checks run in between and take milliseconds.
      let issued;
      const { verified, challenge, failures } = await signInWithSecondFactor(ctx, name, secret, {
        afterChallenge: async (challenge) => {
          issued = challenge;
          t.check('sign-in answers an MFA challenge and no token', challenge.status === 200 && challenge.json?.mfaRequired === true && Boolean(challenge.json?.mfaChallengeCode) && !challenge.json?.accessToken, `HTTP ${challenge.status} ${clip(JSON.stringify(Object.keys(challenge.json ?? {})), 120)}`);
          const wrong = await client.post('/api/auth/mfa/verify', { mfaChallengeCode: challenge.json.mfaChallengeCode, code: '000000' }, { auth: false });
          t.check('a wrong code at verify is HTTP 401 and gives no token', wrong.status === 401 && !wrong.json?.accessToken, `HTTP ${wrong.status}`);
          t.check('an unknown challenge is HTTP 401 too', (await client.post('/api/auth/mfa/verify', { mfaChallengeCode: 'lari-demo-tmp-no-such-challenge', code: totp(secret) }, { auth: false })).status === 401, 'not 401');
        }
      });
      t.must('a challenge code was issued', Boolean(issued?.json?.mfaChallengeCode), challenge?.text);
      for (const failure of failures) t.note(`unexpected 401 on the first try, the challenge was issued again once: ${failure}`);
      t.check('the right code completes the sign-in: a session of the same account (HTTP 200)', verified?.status === 200 && Boolean(verified.json?.accessToken) && verified.json.profile?.userId === user.userId, `HTTP ${verified?.status} ${clip(messageOf(verified ?? {}), 120)} ${failures.join(' | ')}`);
      t.must('a session was issued', Boolean(verified?.json?.accessToken), `${verified?.text ?? challenge?.text} ${failures.join(' | ')}`);
      const session = { token: verified.json.accessToken };
      t.check('the challenge is single use: the same one again is refused', (await client.post('/api/auth/mfa/verify', { mfaChallengeCode: challenge.json.mfaChallengeCode, code: totp(secret) }, { auth: false })).status === 401, 'reused');

      // Disable.
      const wrongOff = await client.post('/api/auth/mfa/disable', { code: '000000' }, session);
      t.check('disable with a wrong code is HTTP 400', wrongOff.status === 400, `HTTP ${wrongOff.status}`);
      const off = await client.post('/api/auth/mfa/disable', { code: await freshCode(secret) }, session);
      t.check('disable with the current code answers HTTP 204', off.status === 204, `HTTP ${off.status} ${clip(messageOf(off), 120)}`);
      t.check('afterwards the account signs in with the password alone again', Boolean((await loginAs(ctx, name)).json?.accessToken), 'still asks for a code');
      secret = null;
    }
  },
  {
    id: 'auth.profile-name',
    title: 'PATCH /api/auth/me: the signed-in user changes only the display name (trimmed, limits, control characters), ProfileUpdated is audited, the name is put back',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const name = NAME.profile;
      const user = await ensureAccount(t, ctx, name);
      const first = await loginAs(ctx, name);
      t.must('the transient account signs in', first.status === 200 && Boolean(first.json?.accessToken), `HTTP ${first.status} ${clip(messageOf(first), 160)}`);
      const own = { token: first.json.accessToken };
      // Whatever happens below, the name is put back (the account is reused by the next run).
      let current = user.displayName;
      ctx.defer(`put the display name of ${name} back`, async () => {
        if (current === name) return;
        const signed = await loginAs(ctx, name);
        if (signed.json?.accessToken) await client.patch('/api/auth/me', { displayName: name }, { token: signed.json.accessToken });
      }, { always: true, scenario: true });
      const auditBefore = new Set((await auditOf(ctx, user.userId)).map((entry) => entry.id));

      t.check('without a token PATCH /api/auth/me is HTTP 401', (await client.patch('/api/auth/me', { displayName: 'No Token' }, { auth: false })).status === 401, 'not 401');
      const renamed = await client.patch('/api/auth/me', { displayName: '  Ana Souza (tmp)  ' }, own);
      t.must('a valid name answers HTTP 200 with the profile', renamed.status === 200 && Boolean(renamed.json?.userId), `HTTP ${renamed.status} ${clip(messageOf(renamed), 160)}`);
      current = renamed.json.displayName;
      t.check('the name is trimmed and the profile keeps everything else (user id, user name, e-mail, profile ids, tenant)', renamed.json.displayName === 'Ana Souza (tmp)' && renamed.json.userId === user.userId && renamed.json.userName === name && renamed.json.email === emailOf(name)
        && JSON.stringify(renamed.json.profileIds) === JSON.stringify(user.profileIds) && renamed.json.tenantId === user.tenantId, renamed.json);
      t.check('GET /api/auth/me shows the new name', (await client.get('/api/auth/me', own)).json?.displayName === 'Ana Souza (tmp)', 'me');
      const listed = await findUser(ctx, name);
      t.check('the administrator\'s user list shows it too', listed?.displayName === 'Ana Souza (tmp)', listed?.displayName);
      t.check('the existing session still works after the change (a name change revokes nothing)', (await client.get('/api/auth/roles', own)).status === 200, 'revoked');

      // Only the name is editable: other fields in the body change nothing.
      const sneaky = await client.patch('/api/auth/me', { displayName: 'Ana Souza', profileIds: ['administrator'], permissions: ['lari.tenants.manage'], email: 'someone-else@example.test', userName: 'lari-demo-tmp-auth-other' }, own);
      t.check('profile ids, permissions, e-mail and user name in the body are ignored (HTTP 200, unchanged)', sneaky.status === 200 && sneaky.json.displayName === 'Ana Souza' && JSON.stringify(sneaky.json.profileIds) === JSON.stringify(user.profileIds) && sneaky.json.email === emailOf(name) && sneaky.json.userName === name, sneaky.json);
      current = 'Ana Souza';
      const stored = await findUser(ctx, name);
      t.check('the stored account has the same profile ids, e-mail and user name', JSON.stringify(stored?.profileIds) === JSON.stringify(user.profileIds) && stored?.email === emailOf(name) && stored?.userName === name, stored);

      // Limits: 1 to 80 characters after trimming, no control characters.
      const refusals = [
        ['an empty name', ''], ['a name of spaces only', '   '], ['81 characters', 'x'.repeat(81)], ['a bell character inside', 'Ana\u0007Souza'], ['a line break inside', 'Ana\nSouza'], ['a null character inside', 'Ana\u0000Souza']
      ];
      for (const [label, displayName] of refusals) {
        const response = await client.patch('/api/auth/me', { displayName }, own);
        t.check(`${label} is refused (HTTP 400, a message)`, response.status === 400 && messageOf(response) !== '', `HTTP ${response.status} ${clip(messageOf(response), 120)}`);
      }
      const noBody = await client.patch('/api/auth/me', {}, own);
      t.check('a body without displayName is refused (HTTP 400)', noBody.status === 400, `HTTP ${noBody.status}`);
      t.check('after the refusals the name is unchanged', (await client.get('/api/auth/me', own)).json?.displayName === 'Ana Souza', 'changed');
      const longest = await client.patch('/api/auth/me', { displayName: 'y'.repeat(80) }, own);
      t.check('exactly 80 characters is accepted', longest.status === 200 && longest.json.displayName.length === 80, `HTTP ${longest.status}`);
      if (longest.status === 200) current = longest.json.displayName;
      const unicode = await client.patch('/api/auth/me', { displayName: 'Ana Sousa Ção 日本' }, own);
      t.check('a name with accents and non-Latin characters is accepted and returned as sent', unicode.status === 200 && unicode.json.displayName === 'Ana Sousa Ção 日本', `HTTP ${unicode.status}`);
      if (unicode.status === 200) current = unicode.json.displayName;

      const back = await client.patch('/api/auth/me', { displayName: name }, own);
      t.check('the name is put back (HTTP 200)', back.status === 200 && back.json.displayName === name, `HTTP ${back.status}`);
      if (back.status === 200) current = name;

      // Audit: one ProfileUpdated per successful change, none for a refusal, no secret in the entry.
      const fresh = (await auditOf(ctx, user.userId)).filter((entry) => !auditBefore.has(entry.id));
      const updated = fresh.filter((entry) => actionOf(entry, 'ProfileUpdated'));
      t.check('GET /api/admin/security-audit holds one ProfileUpdated entry per successful change (5), none for the refusals', updated.length === 5, { updated: updated.length, all: fresh.map((entry) => entry.action) });
      t.check('a ProfileUpdated entry names the user, the old and the new name', updated.some((entry) => entry.userId === user.userId && /Ana Souza \(tmp\)/.test(entry.detail) && /Ana Souza/.test(entry.detail)), updated.map((entry) => clip(entry.detail, 100)));
      t.check('the audit entries carry no token and no password', !JSON.stringify(fresh).includes(first.json.accessToken) && !JSON.stringify(fresh).includes(passwordOf(ctx, name)), 'secret in audit');
    }
  },
  {
    id: 'auth.password-change',
    title: 'POST /api/auth/me/password: wrong current password, policy refusals, success revokes every other session and returns a fresh one, audit without secrets, password put back',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const name = NAME.password;
      const user = await ensureAccount(t, ctx, name);
      const original = passwordOf(ctx, name);
      const alt = passwordOf(ctx, `${name}-alt`);
      const wrong = 'lari-demo-wrong-password-1';
      redactor.add(wrong);
      // The account must end with its derived password (it is reused by the next run), even when a check fails half way.
      let current = original;
      ctx.defer(`put the password of ${name} back`, async () => {
        if (current === original) return;
        const signed = await loginAs(ctx, name, current);
        if (signed.json?.accessToken) await client.post('/api/auth/me/password', { currentPassword: current, newPassword: original }, { token: signed.json.accessToken });
      }, { always: true, scenario: true });

      const one = await loginAs(ctx, name);
      const two = await loginAs(ctx, name);
      t.must('the account signs in twice (two sessions)', one.status === 200 && two.status === 200 && one.json.accessToken !== two.json.accessToken, `HTTP ${one.status}/${two.status}`);
      const caller = { token: one.json.accessToken };
      const other = { token: two.json.accessToken };
      const auditBefore = new Set((await auditOf(ctx, user.userId)).map((entry) => entry.id));
      const change = (currentPassword, newPassword, options = caller) => client.post('/api/auth/me/password', { currentPassword, newPassword }, options);
      const codeOf = (response) => response.json?.code;

      t.check('without a token the route is HTTP 401', (await client.post('/api/auth/me/password', { currentPassword: original, newPassword: alt }, { auth: false })).status === 401, 'not 401');
      const refusedWrong = await change(wrong, alt);
      t.check('a wrong current password is HTTP 403 with code invalid_current_password and no session', refusedWrong.status === 403 && codeOf(refusedWrong) === 'invalid_current_password' && !refusedWrong.json?.accessToken, `HTTP ${refusedWrong.status} ${clip(refusedWrong.text, 160)}`);
      t.check('the answer repeats neither password', ![wrong, alt, original].some((secret) => refusedWrong.text.includes(secret)), 'secret in answer');
      const tooShort = await change(original, 'short');
      t.check('a new password under 8 characters is HTTP 400 with code password_policy and the rule in the message', tooShort.status === 400 && codeOf(tooShort) === 'password_policy' && /8 characters/i.test(messageOf(tooShort)) && !tooShort.json?.accessToken, `HTTP ${tooShort.status} ${clip(tooShort.text, 160)}`);
      const same = await change(original, original);
      t.check('a new password equal to the current one is HTTP 400 with code password_policy', same.status === 400 && codeOf(same) === 'password_policy' && /different/i.test(messageOf(same)), `HTTP ${same.status} ${clip(same.text, 160)}`);
      const empty = await change(original, '');
      t.check('an empty new password is HTTP 400 with code password_policy', empty.status === 400 && codeOf(empty) === 'password_policy', `HTTP ${empty.status} ${clip(empty.text, 160)}`);
      t.check('after the refusals both sessions still work (nothing changed)', (await client.get('/api/auth/me', caller)).status === 200 && (await client.get('/api/auth/me', other)).status === 200, 'revoked');

      const changed = await change(original, alt);
      t.must('the right current password and a valid new one answer HTTP 200 with a session', changed.status === 200 && Boolean(changed.json?.accessToken) && Boolean(changed.json?.expiresAt), `HTTP ${changed.status} ${clip(changed.text, 160)}`);
      current = alt;
      redactor.add(changed.json.accessToken);
      t.check('the session is a fresh one of the same account and tenant (a new token, the profile)', changed.json.accessToken !== one.json.accessToken && changed.json.accessToken !== two.json.accessToken && changed.json.profile?.userId === user.userId && changed.json.profile?.tenantId === user.tenantId, changed.json?.profile);
      t.check('the answer holds neither password and no hash or salt field', ![wrong, alt, original].some((secret) => changed.text.includes(secret)) && !/password|hash|salt/i.test(JSON.stringify(Object.keys(changed.json)) + JSON.stringify(Object.keys(changed.json.profile ?? {}))), Object.keys(changed.json));
      const fresh = { token: changed.json.accessToken };
      t.check('the fresh session works (the caller stays signed in)', (await client.get('/api/auth/me', fresh)).json?.userName === name, 'fresh session refused');
      t.check('the session the caller used before the change is revoked (HTTP 401)', (await client.get('/api/auth/me', caller)).status === 401, 'still valid');
      t.check('the other session of the same user is revoked (HTTP 401)', (await client.get('/api/auth/me', other)).status === 401, 'still valid');
      t.check('the harness administrator\'s own session is not affected', (await client.get('/api/auth/me')).status === 200, 'admin session ended');
      const old = await loginAs(ctx, name, original);
      t.check('the old password no longer signs in (HTTP 401)', old.status === 401 && !old.json?.accessToken, `HTTP ${old.status}`);
      t.check('the new password signs in (HTTP 200)', (await loginAs(ctx, name, alt)).status === 200, 'refused');
      const replay = await change(original, alt, fresh);
      t.check('the old password is now a wrong current password (HTTP 403)', replay.status === 403 && codeOf(replay) === 'invalid_current_password', `HTTP ${replay.status}`);

      // Put the password back; the same route does it, with the new password as the current one.
      const back = await change(alt, original, fresh);
      t.check('the password is put back (HTTP 200, a session)', back.status === 200 && Boolean(back.json?.accessToken), `HTTP ${back.status} ${clip(back.text, 160)}`);
      if (back.status === 200) current = original;
      t.check('the derived password signs in again', (await loginAs(ctx, name)).status === 200, 'refused');

      // Audit: entries of this run, no secret in any of them.
      const entries = (await auditOf(ctx, user.userId)).filter((entry) => !auditBefore.has(entry.id));
      const failed = entries.filter((entry) => actionOf(entry, 'PasswordChangeFailed'));
      const done = entries.filter((entry) => actionOf(entry, 'PasswordChanged'));
      t.check('the audit trail has PasswordChanged for each success (2), for this user', done.length === 2 && done.every((entry) => entry.userId === user.userId), { done: done.length });
      t.check('and PasswordChangeFailed for the wrong current password and for the short new password (at least 2)', failed.length >= 2 && failed.some((entry) => /wrong/i.test(entry.detail)) && failed.some((entry) => /policy/i.test(entry.detail)), failed.map((entry) => clip(entry.detail, 80)));
      t.check('no audit entry holds a password, a token or a hash', ![wrong, alt, original, one.json.accessToken, two.json.accessToken, changed.json.accessToken].some((secret) => JSON.stringify(entries).includes(secret)) && !/hash|salt/i.test(JSON.stringify(entries)), 'secret in audit');
    }
  },
  {
    id: 'auth.password-lockout',
    title: 'POST /api/auth/me/password lockout: five wrong current passwords lock the change under its own counter, the right one is refused while locked, sign-in is not locked, nothing changes',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const name = NAME.lock;
      const user = await ensureAccount(t, ctx, name);
      const original = passwordOf(ctx, name);
      const wrong = 'lari-demo-wrong-password-2';
      redactor.add(wrong);
      const signed = await loginAs(ctx, name);
      t.must('the transient account signs in', signed.status === 200 && Boolean(signed.json?.accessToken), `HTTP ${signed.status}`);
      const own = { token: signed.json.accessToken };
      const attempt = (currentPassword) => client.post('/api/auth/me/password', { currentPassword, newPassword: `${original}-new` }, own);
      // The lock lasts 15 minutes and no route resets it: a run that follows another within that time finds the change locked already.
      const probe = await attempt(wrong);
      if (probe.status === 403 && /too many/i.test(messageOf(probe))) t.skip(`the password change of ${name} is still locked from an earlier run (15 minutes); run this scenario again later`);
      t.check('the first wrong current password is HTTP 403 "not correct", not a lock', probe.status === 403 && probe.json?.code === 'invalid_current_password' && !/too many/i.test(messageOf(probe)), `HTTP ${probe.status} ${clip(messageOf(probe), 120)}`);
      const messages = [messageOf(probe)];
      for (let i = 2; i <= 5; i++) {
        const response = await attempt(wrong);
        t.check(`wrong attempt ${i} is HTTP 403`, response.status === 403 && response.json?.code === 'invalid_current_password', `HTTP ${response.status}`);
        messages.push(messageOf(response));
      }
      t.check('the fifth wrong attempt reports the lock ("too many wrong attempts"), the first four do not', /too many/i.test(messages[4]) && messages.slice(0, 4).every((message) => !/too many/i.test(message)), messages.map((message) => clip(message, 60)));
      const locked = await attempt(original);
      t.check('while locked even the right current password is refused (HTTP 403, the lock message)', locked.status === 403 && /too many/i.test(messageOf(locked)) && !locked.json?.accessToken, `HTTP ${locked.status} ${clip(messageOf(locked), 120)}`);
      t.check('nothing changed: the session still works (no revocation) and the password still signs in', (await client.get('/api/auth/me', own)).status === 200 && (await loginAs(ctx, name)).status === 200, 'changed');
      const again = await loginAs(ctx, name);
      t.check('the lock is on the password change only: sign-in is not locked (the counter has its own key)', again.status === 200 && Boolean(again.json?.accessToken), `HTTP ${again.status}`);
      const entries = (await auditOf(ctx, user.userId)).filter((entry) => actionOf(entry, 'PasswordChangeFailed'));
      t.check('the audit trail holds the failed changes (at least 5) with no password in them', entries.length >= 5 && ![wrong, original, `${original}-new`, signed.json.accessToken].some((secret) => JSON.stringify(entries).includes(secret)), entries.length);
      t.note(`the change is locked for ${name} for 15 minutes after this scenario (there is no route to reset it); the account itself still signs in`);
    }
  },
  {
    id: 'auth.preferences',
    title: 'GET and PUT /api/auth/me/preferences: round trip, whitelist refusals, size limit, last write wins, isolation between two transient users, no secret stored',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const read = (options) => client.get('/api/auth/me/preferences', options);
      const write = (body, options) => client.put('/api/auth/me/preferences', body, options);
      const name = NAME.prefs;
      const otherName = NAME.prefsOther;
      await ensureAccount(t, ctx, name);
      const otherUser = await ensureAccount(t, ctx, otherName);
      const signed = await loginAs(ctx, name);
      const otherSigned = await loginAs(ctx, otherName);
      t.must('the two transient accounts sign in', signed.status === 200 && otherSigned.status === 200 && Boolean(signed.json?.accessToken) && Boolean(otherSigned.json?.accessToken), `HTTP ${signed.status}/${otherSigned.status}`);
      const own = { token: signed.json.accessToken };
      const other = { token: otherSigned.json.accessToken };
      const probe = await read(own);
      if ([404, 405, 501].includes(probe.status)) t.skip(`this host answers HTTP ${probe.status} on /api/auth/me/preferences: it does not store user preferences (needs a build that stores user preferences)`);
      // The accounts are reused by the next run: leave their documents empty whatever happens below.
      ctx.defer(`empty the preferences of ${name} and ${otherName}`, async () => {
        await write({ preferences: {} }, own);
        await write({ preferences: {} }, other);
      }, { always: true, scenario: true });
      const preferencesOf = (response) => response.json?.preferences ?? null;
      const sameDocument = (left, right) => JSON.stringify(Object.entries(left ?? {}).sort()) === JSON.stringify(Object.entries(right ?? {}).sort());

      t.check('without a token both routes are HTTP 401', (await read({ auth: false })).status === 401 && (await write({ preferences: { theme: 'dark' } }, { auth: false })).status === 401, 'not 401');
      await write({ preferences: {} }, own);
      await write({ preferences: {} }, other);
      const empty = await read(own);
      t.check('an account with nothing saved gets an empty document, never 404 (HTTP 200, preferences {})', empty.status === 200 && sameDocument(preferencesOf(empty), {}), `HTTP ${empty.status} ${clip(empty.text, 160)}`);

      // Round trip of every key.
      const full = { theme: 'dark', density: 'compact', chatDisplayMode: 'debug', messageTextSize: 'large', motion: 'on', sendMode: 'modifier', locale: 'pt-BR', timeZone: 'browser' };
      const saved = await write({ preferences: full }, own);
      t.must('PUT with every documented key answers HTTP 200 with the stored document and updatedAt', saved.status === 200 && sameDocument(preferencesOf(saved), full) && Boolean(saved.json?.updatedAt), `HTTP ${saved.status} ${clip(saved.text, 200)}`);
      const loaded = await read(own);
      t.check('GET returns exactly what was saved', loaded.status === 200 && sameDocument(preferencesOf(loaded), full), loaded.json);
      const second = await loginAs(ctx, name);
      t.check('a second sign-in of the same account (another browser) reads the same document', sameDocument(preferencesOf(await read({ token: second.json?.accessToken })), full), 'differs');

      // Last write wins and the document is replaced as a whole.
      const replaced = await write({ preferences: { sendMode: 'enter' } }, own);
      t.check('a second PUT replaces the whole document (the other keys are gone)', replaced.status === 200 && sameDocument(preferencesOf(await read(own)), { sendMode: 'enter' }), `HTTP ${replaced.status}`);
      t.check('updatedAt does not go back', Date.parse(replaced.json?.updatedAt) >= Date.parse(saved.json.updatedAt), [saved.json.updatedAt, replaced.json?.updatedAt]);

      // Refusals keep the stored document.
      const refusals = [
        ['an unknown key', { favouriteColour: 'red' }], ['a value outside the list', { theme: 'purple' }], ['a locale outside the list', { locale: 'xx-XX' }],
        ['a key that looks like a secret', { password: 'not-a-real-secret' }], ['a null value', { theme: null }], ['a number instead of text', { density: 3 }], ['one bad key next to good ones', { theme: 'light', density: 'huge' }]
      ];
      for (const [label, preferences] of refusals) {
        const response = await write({ preferences }, own);
        t.check(`${label} is refused (HTTP 400) and nothing of it is stored`, response.status === 400, `HTTP ${response.status} ${clip(response.text, 120)}`);
        if (label === 'a key that looks like a secret') t.check('the refusal does not echo the secret-looking value', !response.text.includes('not-a-real-secret'), 'echoed');
      }
      t.check('a body without a preferences object is refused (HTTP 400)', (await write({}, own)).status === 400, 'accepted');
      t.check('after the refusals the stored document is unchanged', sameDocument(preferencesOf(await read(own)), { sendMode: 'enter' }), 'changed');
      const oversized = await write({ preferences: { theme: 'x'.repeat(5000) } }, own);
      t.check('a body over 4 KB is refused (HTTP 413 or 400)', [400, 413].includes(oversized.status), `HTTP ${oversized.status}`);

      // Isolation between two users of the same tenant.
      t.check('the other account still has an empty document', sameDocument(preferencesOf(await read(other)), {}), 'sees another user document');
      const otherSaved = await write({ preferences: { theme: 'light', density: 'comfortable' } }, other);
      t.check('the other account saves its own document (HTTP 200)', otherSaved.status === 200 && sameDocument(preferencesOf(otherSaved), { theme: 'light', density: 'comfortable' }), `HTTP ${otherSaved.status}`);
      t.check('the first account document is untouched by it', sameDocument(preferencesOf(await read(own)), { sendMode: 'enter' }), 'overwritten');
      // There is no way to name another user: a user id in the query or in the body changes nothing.
      const viaQuery = await client.get(`/api/auth/me/preferences?userId=${encodeURIComponent(otherUser.userId)}`, own);
      const viaBody = await write({ userId: otherUser.userId, preferences: { sendMode: 'enter' } }, own);
      t.check('a userId in the query or in the body is ignored: the caller keeps its own document and the other one is untouched', sameDocument(preferencesOf(viaQuery), { sendMode: 'enter' }) && viaBody.status === 200
        && sameDocument(preferencesOf(await read(other)), { theme: 'light', density: 'comfortable' }), 'crossed');

      // Nothing secret in what the host returns.
      const everything = JSON.stringify([saved.json, loaded.json, replaced.json, otherSaved.json]);
      t.check('no answer holds a token or a password', ![signed.json.accessToken, otherSigned.json.accessToken, passwordOf(ctx, name), passwordOf(ctx, otherName)].some((secret) => everything.includes(secret)), 'secret in answer');
    }
  },
  {
    id: 'auth.public-refusals',
    title: 'Public routes that must refuse here: bootstrap on a host that is set up, a bogus external one-time code, an unconfigured external provider',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const usersBefore = ((await client.get('/api/admin/users', { expect: 200 })).json ?? []).length;
      const tenantsBefore = ((await client.get('/api/admin/tenants', { expect: 200 })).json ?? []).length;
      // The first tenant already has its administrator: bootstrap is refused before any write (409) and creates nobody.
      const bootstrap = await client.post('/api/auth/bootstrap', { tenantId: client.tenant, userName: 'lari-demo-tmp-auth-boot', email: emailOf('lari-demo-tmp-auth-boot'), displayName: 'boot', password: passwordOf(ctx, 'lari-demo-tmp-auth-boot') }, { auth: false });
      t.check('POST /api/auth/bootstrap on a tenant that has its administrator is HTTP 409 with a message', bootstrap.status === 409 && /already been registered/i.test(messageOf(bootstrap)), `HTTP ${bootstrap.status} ${clip(messageOf(bootstrap), 160)}`);
      t.check('the refusal wrote nothing: same users, same tenants, no such account', ((await client.get('/api/admin/users')).json ?? []).length === usersBefore && ((await client.get('/api/admin/tenants')).json ?? []).length === tenantsBefore && !(await findUser(ctx, 'lari-demo-tmp-auth-boot')), 'changed');
      const status = (await client.get(`/api/auth/status?tenantId=${encodeURIComponent(client.tenant)}`, { auth: false, expect: 200 })).json;
      t.check('the anonymous status says no bootstrap is needed', status.requiresBootstrap === false, status);

      const exchange = await client.post('/api/auth/external/exchange', { code: 'lari-demo-tmp-bogus-code' }, { auth: false });
      t.check('POST /api/auth/external/exchange with a code the host never issued is HTTP 401 (expired or already used)', exchange.status === 401 && /expired|already/i.test(messageOf(exchange)) && !exchange.json?.accessToken, `HTTP ${exchange.status} ${clip(messageOf(exchange), 160)}`);
      t.check('and an empty body gives no token either (HTTP 400 or 401)', [400, 401].includes((await client.post('/api/auth/external/exchange', {}, { auth: false })).status), 'accepted');

      for (const provider of ['google', 'github']) {
        const configured = provider === 'google' ? status.googleConfigured : status.gitHubConfigured;
        if (configured) {
          t.note(`${provider} is configured on this host: not started (it would redirect to the real identity provider)`);
          continue;
        }
        const response = await fetch(`${client.url}/api/auth/external/${provider}?tenantId=${encodeURIComponent(client.tenant)}`, { redirect: 'manual' });
        t.check(`GET /api/auth/external/${provider} without a client id and secret on the host is HTTP 404 "not configured", not a redirect`, response.status === 404 && /not configured/i.test(await response.text()), `HTTP ${response.status}`);
      }
      const unknown = await fetch(`${client.url}/api/auth/external/lari-demo-tmp-no-such-provider`, { redirect: 'manual' });
      t.check('an unknown provider name is HTTP 404 too', unknown.status === 404, `HTTP ${unknown.status}`);
      // The callback route needs the cookie the middleware sets while a real sign-in runs: without it nothing is issued.
      const complete = await fetch(`${client.url}/api/auth/external/complete/google`, { redirect: 'manual' });
      const location = complete.headers.get('location') ?? '';
      t.check('GET /api/auth/external/complete/{provider} without the external cookie issues no one-time code', complete.status !== 200 && !/oauthCode=/i.test(location), `HTTP ${complete.status} ${clip(location, 160)}`);
    }
  }
];
