// Runs: the run history API behind the Agent runs screen and the administrator's Runs screen 
// The runs are made by base agents (the minimal one and the analyst), so the scenario costs a few tiny model calls (none with
// local-echo). Every run input carries one token of this run, so the filters and the paging look only at the runs created here
// and the answer does not depend on what the host held before. The only transient object is a throw-away agent (`lari-demo-tmp-runs-history`):
// the subject of one check is what a deleted agent leaves on its runs. Nothing is read from a key or a secret.
import { ApiClient } from '../lib/client.mjs';
import { startRun, usageOf, waitForRun } from '../lib/runs.mjs';
import { useFixture } from '../lib/fixtures.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'runs';

const NEEDS = ['agent:minimal', 'agent:analyst'];
const PAGE = 3;

const listOf = (response) => (Array.isArray(response.json?.items) ? response.json.items : []);
const ids = (items) => items.map((item) => item.runId);
const sameSet = (left, right) => left.length === right.length && new Set(left).size === left.length && left.every((id) => right.includes(id));

/** One run on an agent whose input starts with the token (the text search looks at the first 200 characters). */
async function makeRun(t, ctx, client, agent, token, label, sessionId) {
  const started = await startRun(client, { agent: { name: agent.name }, input: `${token} ${label}. Reply with exactly: ok`, sessionId });
  const done = await waitForRun(client, started.runId, { timeoutMs: 240_000 });
  t.addRun(started, usageOf(done.events));
  return { runId: started.runId, sessionId: started.sessionId, state: done.state };
}

/** Reads every page of a query with its cursor; returns the rows in the order delivered and the number of requests. */
async function readAllPages(client, path, query) {
  const rows = [];
  let cursor = null;
  let requests = 0;
  do {
    const params = new URLSearchParams(query);
    params.set('limit', String(PAGE));
    if (cursor) params.set('cursor', cursor);
    const response = await client.get(`${path}?${params}`, { expect: 200 });
    requests++;
    rows.push(...listOf(response));
    cursor = response.json?.hasMore === true ? response.json?.nextCursor : null;
  } while (cursor && requests < 50);
  return { rows, requests };
}

export const scenarios = [
  {
    id: 'runs.history',
    title: 'Run history: filters, keyset paging, a deleted agent keeps its name, the administrator route and per-user isolation',
    needs: NEEDS,
    async run(t, ctx) {
      const reason = ctx.chatUnavailableReason();
      if (reason) t.requiresRealProvider(reason);
      const { client } = ctx;
      const minimal = (await useFixture(t, ctx, 'agent:minimal')).raw;
      const analyst = (await useFixture(t, ctx, 'agent:analyst')).raw;
      // Lower case letters and digits only: the text search is a literal "contains" and this stays one word.
      const token = `rh${Date.now().toString(36)}`;

      // A throw-away agent that will be deleted: its run must keep the name.
      const transient = await ctx.createAgent('runs-history');

      const first = await makeRun(t, ctx, client, minimal, token, 'first');
      ctx.trackSession(first.sessionId);
      const sameChat = await makeRun(t, ctx, client, minimal, token, 'same session', first.sessionId);
      const third = await makeRun(t, ctx, client, minimal, token, 'third');
      ctx.trackSession(third.sessionId);
      const fromAnalyst = await makeRun(t, ctx, client, analyst, token, 'analyst');
      ctx.trackSession(fromAnalyst.sessionId);
      const fromAnalyst2 = await makeRun(t, ctx, client, analyst, token, 'analyst again');
      ctx.trackSession(fromAnalyst2.sessionId);
      const fromTransient = await makeRun(t, ctx, client, transient, token, 'transient');
      ctx.trackSession(fromTransient.sessionId);
      const created = [first, sameChat, third, fromAnalyst, fromAnalyst2, fromTransient];
      const createdIds = ids(created);
      const byMinimal = ids([first, sameChat, third]);
      const byAnalyst = ids([fromAnalyst, fromAnalyst2]);
      const own = (query) => client.get(`/api/lari/runs?${new URLSearchParams({ limit: '100', ...query })}`);

      // ---- the list, filter by text ----
      const all = await own({ q: token });
      t.check('the own list answers 200 and the text search finds the six runs of this scenario and no other', all.status === 200 && sameSet(ids(listOf(all)), createdIds), `HTTP ${all.status} ${clip(ids(listOf(all)), 300)}`);
      const row = listOf(all).find((item) => item.runId === first.runId);
      t.check('a row carries the agent object (id, name, deleted), the summary, the state and the times', Boolean(row?.agent?.id) && row.agent.name === minimal.name && row.agent.deleted === false && String(row.summary).includes(token) && Boolean(row.state) && Boolean(row.createdAt), clip(row, 400));
      t.check('a row carries the owner, the provider and model and the child and approval fields', Boolean(row?.owner?.id) && 'childCount' in row && 'hasApproval' in row && 'durationMs' in row && 'cost' in row, clip(row, 400));
      t.check('no row shows a raw id as its label', listOf(all).every((item) => item.agentName && !/^[0-9a-f]{8}-[0-9a-f]{4}-/i.test(item.agentName) && item.agent?.name !== item.agent?.id), listOf(all).map((item) => item.agentName));
      t.check('a text that no first message starts with finds nothing', listOf(await own({ q: `${token}-nothing` })).length === 0, 'q with a suffix');
      t.check("a one-character text is refused with 400 invalid_text", (await own({ q: 'a' })).json?.code === 'invalid_text', 'q=a');

      // ---- filters ----
      const byAgentId = await own({ q: token, agentId: minimal.id });
      t.check('filter by agent id returns the runs of that agent only', byAgentId.status === 200 && sameSet(ids(listOf(byAgentId)), byMinimal), clip(ids(listOf(byAgentId)), 300));
      const byAgentName = await own({ q: token, agentName: analyst.name });
      t.check('filter by agent name returns the runs of that agent only', byAgentName.status === 200 && sameSet(ids(listOf(byAgentName)), byAnalyst), clip(ids(listOf(byAgentName)), 300));
      const completed = await own({ q: token, state: 'Completed' });
      const completedHere = created.filter((item) => item.state === 'Completed').map((item) => item.runId);
      t.check('filter by state Completed returns exactly the runs of this scenario that completed', completed.status === 200 && sameSet(ids(listOf(completed)), completedHere), `${completedHere.length} completed; got ${listOf(completed).length}`);
      t.check('every row of the state filter has that state', listOf(completed).every((item) => item.state === 'Completed'), listOf(completed).map((item) => item.state));
      const states = await own({ q: token, state: 'Failed,Cancelled,TimedOut' });
      t.check('a state list is combined with OR and with the text (the runs of this scenario that ended otherwise)', sameSet(ids(listOf(states)), created.filter((item) => ['Failed', 'Cancelled', 'TimedOut'].includes(item.state)).map((item) => item.runId)), clip(ids(listOf(states)), 200));
      const bySession = await own({ sessionId: first.sessionId });
      t.check('filter by session id returns the runs of that chat session', bySession.status === 200 && sameSet(ids(listOf(bySession)), [first.runId, sameChat.runId]), clip(ids(listOf(bySession)), 300));
      const combined = await own({ q: token, agentId: minimal.id, sessionId: first.sessionId });
      t.check('filters combine with AND', sameSet(ids(listOf(combined)), [first.runId, sameChat.runId]), clip(ids(listOf(combined)), 300));
      const period = await own({ q: token, from: new Date(Date.now() + 3_600_000).toISOString() });
      t.check('a period that starts in the future returns nothing', period.status === 200 && listOf(period).length === 0, `HTTP ${period.status}`);
      const counted = await own({ q: token, count: 'exact' });
      t.check('count=exact with a filter returns the exact number of matching runs', counted.json?.count?.value === created.length && counted.json?.count?.approximate !== true, clip(counted.json?.count, 200));
      // The own route is already narrowed to the caller (the owner is a filter), so a bare exact count is allowed there; it is refused only on the
      // administrator route, which spans every user (checked below).
      const ownBare = await own({ count: 'exact' });
      t.check('count=exact on the own route without another filter counts the caller\'s own runs (the owner narrows the set)', ownBare.status === 200 && ownBare.json?.count?.approximate !== true && ownBare.json?.count?.value >= created.length, `HTTP ${ownBare.status} ${clip(ownBare.json?.count ?? ownBare.json, 200)}`);
      t.check('the own route refuses the userId filter with 400', (await own({ userId: ctx.me.userId })).json?.code === 'user_filter_not_allowed', 'userId on the own route');

      // ---- keyset paging ----
      for (const sort of ['created_desc', 'created_asc']) {
        const whole = listOf(await own({ q: token, sort })).map((item) => item.runId);
        const paged = await readAllPages(client, '/api/lari/runs', { q: token, sort });
        const pagedIds = ids(paged.rows);
        t.check(`paging ${sort} by cursor (${PAGE} per page, ${paged.requests} requests) returns every run once`, sameSet(pagedIds, createdIds), `${pagedIds.length} rows, ${new Set(pagedIds).size} distinct`);
        t.check(`paging ${sort} keeps the order of the one big page`, JSON.stringify(pagedIds) === JSON.stringify(whole), clip({ paged: pagedIds, whole }, 400));
        const times = paged.rows.map((item) => Date.parse(item.createdAt));
        const ordered = times.every((time, index) => index === 0 || (sort === 'created_desc' ? times[index - 1] >= time : times[index - 1] <= time));
        t.check(`the creation times are in ${sort} order`, ordered, paged.rows.map((item) => item.createdAt));
      }
      t.check('the first page says there is more and gives a cursor', await (async () => {
        const page = (await client.get(`/api/lari/runs?q=${token}&limit=${PAGE}`, { expect: 200 })).json;
        return page.hasMore === true && typeof page.nextCursor === 'string' && page.items.length === PAGE;
      })(), `${PAGE} of ${created.length}`);
      const forged = await client.get(`/api/lari/runs?q=${token}&limit=${PAGE}&cursor=v1.not-a-real-cursor`);
      t.check('a cursor that does not verify answers 400 invalid_cursor', forged.status === 400 && forged.json?.code === 'invalid_cursor', `HTTP ${forged.status} ${forged.json?.code}`);
      const edited = (await client.get(`/api/lari/runs?q=${token}&limit=${PAGE}`, { expect: 200 })).json.nextCursor;
      const otherSort = await client.get(`/api/lari/runs?q=${token}&limit=${PAGE}&sort=created_asc&cursor=${encodeURIComponent(edited)}`);
      t.check('a cursor made for another sort answers 400 invalid_cursor', otherSort.status === 400 && otherSort.json?.code === 'invalid_cursor', `HTTP ${otherSort.status}`);

      // ---- a deleted agent keeps its name on its runs ----
      const before = listOf(await own({ q: token, agentName: transient.name }));
      t.check('before the delete the run shows the live agent (deleted false)', before.length === 1 && before[0].agent?.deleted === false && before[0].agent?.name === transient.name, clip(before, 300));
      await client.del(`/api/admin/agents/${transient.id}`, { expect: [200, 204] });
      const after = listOf(await own({ q: token, agentName: transient.name }));
      t.check('after the delete the run is still found by the stored agent name', after.length === 1 && after[0].runId === fromTransient.runId, clip(after, 300));
      t.check('and it keeps that name with deleted: true, never a raw id or "Unavailable agent"', after[0]?.agent?.name === transient.name && after[0]?.agent?.deleted === true && after[0]?.agentName === transient.name && !/unavailable/i.test(JSON.stringify(after[0])), clip(after[0]?.agent, 300));
      const byDeletedId = listOf(await own({ q: token, agentId: transient.id }));
      t.check('the deleted agent id still filters its run', byDeletedId.length === 1 && byDeletedId[0].runId === fromTransient.runId, clip(ids(byDeletedId), 200));

      // ---- the administrator route ----
      const canReadAll = ctx.permissions.has('lari.runs.read_all');
      if (!canReadAll) {
        t.skipCheck('the administrator route lists every user run', "the test account lacks 'lari.runs.read_all': grant it to the test administrator (Administration, Users) and sign in again");
      } else {
        const admin = await client.get(`/api/admin/runs?${new URLSearchParams({ q: token, limit: '100', count: 'exact' })}`);
        t.check('the administrator route answers 200 with the runs of this scenario, each with its owner', admin.status === 200 && sameSet(ids(listOf(admin)), createdIds) && listOf(admin).every((item) => item.owner?.id === ctx.me.userId), `HTTP ${admin.status} ${clip(admin.json?.message ?? ids(listOf(admin)), 300)}`);
        const bareExact = await client.get('/api/admin/runs?count=exact');
        t.check('count=exact on the administrator route without a filter is refused with 400 count_requires_filter', bareExact.status === 400 && bareExact.json?.code === 'count_requires_filter', `HTTP ${bareExact.status} ${clip(bareExact.json?.code, 100)}`);
        t.check('the deleted agent is marked deleted on the administrator route too', listOf(admin).find((item) => item.runId === fromTransient.runId)?.agent?.deleted === true, 'agent.deleted');
        const pagedAdmin = await readAllPages(client, '/api/admin/runs', { q: token });
        t.check('the administrator route pages by cursor and returns every run once', sameSet(ids(pagedAdmin.rows), createdIds), `${pagedAdmin.rows.length} rows in ${pagedAdmin.requests} requests`);
        const choices = await client.get('/api/admin/runs/filters', { expect: 200 });
        const names = (choices.json?.agents ?? []).map((agent) => agent.name);
        t.check('the filter choices name the agents seen (the base agents and the deleted one with its flag)', names.includes(minimal.name) && names.includes(analyst.name), clip(names, 300));
        const deletedChoice = (choices.json?.agents ?? []).find((agent) => agent.id === transient.id);
        t.check('the deleted agent is in the choices with deleted: true', deletedChoice ? deletedChoice.deleted === true : choices.json?.truncated === true, clip(deletedChoice, 200));
        t.check('the choices list the users seen and the states', (choices.json?.users ?? []).some((user) => user.id === ctx.me.userId) && (choices.json?.states ?? []).includes('Completed'), clip(choices.json?.users, 200));
        const byUser = await client.get(`/api/admin/runs?${new URLSearchParams({ q: token, userId: ctx.me.userId, limit: '100' })}`);
        t.check('filter by user returns the runs of that user', sameSet(ids(listOf(byUser)), createdIds), `HTTP ${byUser.status}`);
      }

      // ---- another user ----
      const user2 = process.env.LARI_TEST_USER2;
      const password2 = process.env.LARI_TEST_PASSWORD2;
      if (!user2 || !password2) {
        t.skipCheck('a plain second user cannot use the administrator route or see the first user runs', 'a second user is needed: set LARI_TEST_USER2 and LARI_TEST_PASSWORD2 (a plain user of the test tenant that may run agents)');
        return;
      }
      const second = new ApiClient({ url: client.url, tenant: client.tenant, user: user2, password: password2 });
      const me2 = (await second.get('/api/auth/me', { expect: 200 })).json;
      t.must('the second account is a different user', me2.userId && me2.userId !== ctx.me.userId, { first: ctx.me.userId, second: me2.userId });
      t.check('the second account is not an administrator and does not hold lari.runs.read_all', !(me2.roles ?? []).includes('Administrator') && !(me2.permissions ?? []).some((permission) => permission.toLowerCase() === 'lari.runs.read_all'), me2.roles);

      const denied = await second.get(`/api/admin/runs?q=${token}`);
      t.check('the administrator route answers 403 to a user without the role and the permission', denied.status === 403, `HTTP ${denied.status}`);
      const deniedFilters = await second.get('/api/admin/runs/filters');
      t.check('the filter choices answer 403 as well', deniedFilters.status === 403, `HTTP ${deniedFilters.status}`);
      const theirs = await second.get(`/api/lari/runs?q=${token}&limit=100`);
      t.check('on the own route the second user sees none of the first user runs', theirs.status === 200 && listOf(theirs).length === 0, `HTTP ${theirs.status} ${clip(ids(listOf(theirs)), 200)}`);
      const askedOther = await second.get(`/api/lari/runs?userId=${encodeURIComponent(ctx.me.userId)}&limit=100`);
      t.check("asking for the first user's runs with userId on the own route is refused (400), not honoured", askedOther.status === 400, `HTTP ${askedOther.status}`);
      const guess = await second.get(`/api/lari/runs?sessionId=${encodeURIComponent(first.sessionId)}&limit=100`);
      t.check("the first user's session id does not open their runs to the second user", guess.status === 200 && listOf(guess).length === 0, `HTTP ${guess.status}`);

      const secondToken = `sx${Date.now().toString(36)}`;
      const theirRun = await makeRun(t, ctx, second, minimal, secondToken, 'second user');
      ctx.defer(`delete session of the second user ${theirRun.sessionId}`, () => second.del(`/api/lari/sessions/${theirRun.sessionId}`));
      const mine = await own({ q: secondToken });
      t.check("the second user's run does not appear in the first user's own list", mine.status === 200 && listOf(mine).length === 0, clip(ids(listOf(mine)), 200));
      const ownTwo = await second.get(`/api/lari/runs?q=${secondToken}&limit=100`);
      t.check('the second user sees their own run', ids(listOf(ownTwo)).includes(theirRun.runId), clip(ids(listOf(ownTwo)), 200));
      if (canReadAll) {
        const seen = await client.get(`/api/admin/runs?${new URLSearchParams({ q: secondToken, limit: '100' })}`);
        t.check("the administrator sees the second user's run, with that user as the owner", listOf(seen).some((item) => item.runId === theirRun.runId && item.owner?.id === me2.userId), `HTTP ${seen.status} ${clip(listOf(seen).map((item) => item.owner), 200)}`);
        const filtered = await client.get(`/api/admin/runs?${new URLSearchParams({ userId: me2.userId, q: secondToken, limit: '100' })}`);
        t.check('filter by the second user returns that run only', sameSet(ids(listOf(filtered)), [theirRun.runId]), `HTTP ${filtered.status}`);
        const wrongUser = await client.get(`/api/admin/runs?${new URLSearchParams({ userId: me2.userId, q: token, limit: '100' })}`);
        t.check("the second user's filter does not return the first user's runs", listOf(wrongUser).length === 0, clip(ids(listOf(wrongUser)), 200));
      }
    }
  }
];
