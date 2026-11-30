// The chat API around a run, as the chat screen uses it: the agent selector, the composer limits, sessions created before the first message, the
// replay of a session's events, cancellation, the files of a run and the approval resume route. The sessions, the account that plays "another
// user" and the agents are transient (`lari-demo-tmp-chat-*`); the model scenarios use a transient agent on the chat provider of the run and a
// handful of tiny prompts (no base agent is touched, so a run on another provider does not re-register the base data).
//   docs/api/index.md (Agents, Runs, Sessions, Approvals), docs/runtime/long-chat-input.md (limits).
import { callToolPrompt, useEchoTool } from '../lib/helpers.mjs';
import { deactivateLater, ensureAccount, loginAs } from '../lib/accounts.mjs';
import { eventsOfType, startRun, usageOf, waitForRun } from '../lib/runs.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'chat';

const GHOST = '00000000-0000-0000-0000-000000000009';
const messageOf = (response) => response.json?.message ?? response.json?.detail ?? response.text ?? '';
const VIEWER = 'lari-demo-tmp-chat-viewer';
const NOPERM = 'lari-demo-tmp-chat-noperm';

/** A signed-in second account (a plain user that may run agents): { token } for the client options. */
async function otherUser(t, ctx) {
  await ensureAccount(t, ctx, VIEWER);
  const signed = await loginAs(ctx, VIEWER);
  t.must('the account that plays another user signs in', signed.status === 200 && Boolean(signed.json?.accessToken), `HTTP ${signed.status}`);
  return { token: signed.json.accessToken, userId: signed.json.profile.userId };
}

const sessionIdOf = (json) => json?.id ?? json?.sessionId;

export const scenarios = [
  {
    id: 'chat.agents-and-limits',
    title: 'Agent selector and composer limits: the enabled agents the caller may run, the default one with its resolved provider, a disabled agent hidden, a caller without the permission refused, the chat limits',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const reason = ctx.chatUnavailableReason();
      if (reason) t.skip(`a transient agent needs a configured chat provider: ${reason}`);

      const listed = await client.get('/api/lari/agents');
      t.must('GET /api/lari/agents answers a list (HTTP 200)', listed.status === 200 && Array.isArray(listed.json), `HTTP ${listed.status}`);
      const rows = listed.json;
      t.check('every row has id, name, description, versionId, isDefault and resolvedProvider', rows.every((row) => ['id', 'name', 'description', 'versionId', 'isDefault', 'resolvedProvider'].every((key) => key in row)), rows[0]);
      const ordinal = rows.every((row, index) => index === 0 || rows[index - 1].name <= row.name);
      const culture = rows.every((row, index) => index === 0 || rows[index - 1].name.localeCompare(row.name, 'en', { sensitivity: 'base' }) <= 0);
      t.check('the list is ordered by name', ordinal || culture, rows.map((row) => row.name));
      const defaults = rows.filter((row) => row.isDefault);
      t.check('exactly one agent is the default', defaults.length === 1, defaults.map((row) => row.name));
      const resolved = defaults[0]?.resolvedProvider;
      t.check('only the default agent carries resolvedProvider, with a source of automatic, pinned or none', rows.filter((row) => !row.isDefault).every((row) => row.resolvedProvider === null) && ['automatic', 'pinned', 'none'].includes(resolved?.source), resolved);
      if (resolved?.source !== 'none') t.check('the resolved provider names a provider and a model that exist on this host', ctx.providers.some((provider) => provider.name === resolved.provider && provider.configured) && Boolean(resolved.model) && Boolean(resolved.displayName), resolved);
      else t.check('no provider resolved: the default agent says so with null provider, display name and model', resolved.provider === null && resolved.displayName === null && resolved.model === null, resolved);

      // The same list agrees with the administrator's: every row is an enabled agent of the tenant.
      const admin = (await client.get('/api/admin/agents', { expect: 200 })).json ?? [];
      t.check('every listed agent is an enabled agent of the administrator list', rows.every((row) => admin.some((agent) => agent.id === row.id && agent.isEnabled !== false)), rows.filter((row) => !admin.some((agent) => agent.id === row.id)).map((row) => row.name));
      const enabledAdmin = admin.filter((agent) => agent.isEnabled !== false && agent.origin !== 'host');
      t.check('every enabled tenant agent is listed (the administrator may run all of them)', enabledAdmin.every((agent) => rows.some((row) => row.id === agent.id)), enabledAdmin.filter((agent) => !rows.some((row) => row.id === agent.id)).map((agent) => agent.name));

      // A disabled agent is hidden, an enabled one shows up; both are transient.
      const hidden = await ctx.createAgent('chat-agents', { body: { isEnabled: false } });
      const after = (await client.get('/api/lari/agents', { expect: 200 })).json;
      t.check('a disabled agent is not offered', !after.some((row) => row.id === hidden.id), hidden.name);
      const enabled = await client.put(`/api/admin/agents/${hidden.id}`, { ...hidden, isEnabled: true, toolNames: hidden.toolNames ?? [], knowledgeBases: hidden.knowledgeBases ?? [] });
      t.check('enabling it (PUT) puts it on the list with its description and a new version id', enabled.status === 200 && (await client.get('/api/lari/agents', { expect: 200 })).json.some((row) => row.id === hidden.id && row.description === hidden.description && row.isDefault === false && row.versionId !== hidden.versionId), `HTTP ${enabled.status} ${clip(messageOf(enabled), 160)}`);

      // A caller without the run permission is refused.
      await ensureAccount(t, ctx, NOPERM, { profileIds: [] });
      const signed = await loginAs(ctx, NOPERM);
      if (signed.status === 200) {
        const refused = await client.get('/api/lari/agents', { token: signed.json.accessToken });
        t.check('a signed-in account with no role and no permission is refused (HTTP 403)', refused.status === 403, `HTTP ${refused.status}`);
        t.check('the limits route needs only a signed-in user (HTTP 200 for that account too)', (await client.get('/api/lari/chat/limits', { token: signed.json.accessToken })).status === 200, 'not 200');
      } else {
        t.skipCheck('a caller without the run permission is refused', `an account without profiles could not be created or signed in on this host (HTTP ${signed.status})`);
      }
      t.check('without a token the agent list is HTTP 401', (await client.get('/api/lari/agents', { auth: false })).status === 401, 'not 401');

      // The limits of one chat message.
      const limits = await client.get('/api/lari/chat/limits');
      t.check('GET /api/lari/chat/limits answers inlineInputCharacters, maxInputCharacters and previewCharacters as positive integers', limits.status === 200
        && ['inlineInputCharacters', 'maxInputCharacters', 'previewCharacters'].every((key) => Number.isInteger(limits.json?.[key]) && limits.json[key] > 0), limits.json);
      t.check('the inline limit is not above the maximum and the preview is not above the inline limit', limits.json.inlineInputCharacters <= limits.json.maxInputCharacters && limits.json.previewCharacters <= limits.json.inlineInputCharacters, limits.json);
      t.check('the values are the same for another user (nothing is about the caller)', JSON.stringify((await client.get('/api/lari/chat/limits', { token: (await otherUser(t, ctx)).token })).json) === JSON.stringify(limits.json), 'differs');
      t.check('without a token the limits are HTTP 401', (await client.get('/api/lari/chat/limits', { auth: false })).status === 401, 'not 401');
      t.addEvidence('agentId', hidden.id);
    }
  },
  {
    id: 'chat.sessions',
    title: 'Sessions: create before the first message (with and without title and agent), list, empty history and events, limit validation, rename (validated, owner only), another user cannot see, rename or delete it, delete',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const agents = (await client.get('/api/lari/agents', { expect: 200 })).json;
      t.must('the host offers at least one agent to attach', agents.length > 0, agents);
      const agent = agents.find((row) => !row.isDefault) ?? agents[0];
      const title = ctx.tmp('chat-session');

      const created = await client.post('/api/lari/sessions', { title, agentId: agent.id });
      t.must('POST /api/lari/sessions creates a session (HTTP 200)', created.status === 200 && Boolean(sessionIdOf(created.json)), `HTTP ${created.status} ${clip(messageOf(created), 160)}`);
      const session = created.json;
      const id = sessionIdOf(session);
      ctx.trackSession(id);
      t.addEvidence('sessionId', id);
      t.check('the session carries the title, the caller\'s tenant and user, the default agent and zero usage and cost', session.title === title && session.tenantId === client.tenant && session.userId === ctx.me.userId
        && (session.defaultAgentId?.value ?? session.defaultAgentId) === agent.id && session.totalUsage?.totalTokens === 0 && session.totalCost === 0, session);

      const bare = await client.post('/api/lari/sessions', {});
      t.check('title and agent are optional: an empty body creates a session without them', bare.status === 200 && Boolean(sessionIdOf(bare.json)) && bare.json.title === null && (bare.json.defaultAgentId ?? null) === null, `HTTP ${bare.status} ${clip(bare.text, 160)}`);
      if (sessionIdOf(bare.json)) ctx.trackSession(sessionIdOf(bare.json));
      const foreignTenant = await client.post('/api/lari/sessions', { title: `${title}-tenant`, tenantId: 'lari-demo-tmp-other-tenant' });
      t.check('a tenantId in the body is ignored: the session is the caller\'s tenant', foreignTenant.status === 200 && foreignTenant.json.tenantId === client.tenant, `HTTP ${foreignTenant.status} ${foreignTenant.json?.tenantId}`);
      if (sessionIdOf(foreignTenant.json)) ctx.trackSession(sessionIdOf(foreignTenant.json));
      const malformed = await client.post('/api/lari/sessions', { agentId: 'not-a-guid' });
      t.check('an agent id that is not a guid is refused (HTTP 400)', malformed.status === 400, `HTTP ${malformed.status}`);
      t.check('without a token creating a session is HTTP 401', (await client.post('/api/lari/sessions', {}, { auth: false })).status === 401, 'not 401');

      const list = (await client.get('/api/lari/sessions', { expect: 200 })).json;
      const row = list.find((item) => sessionIdOf(item) === id);
      t.check('GET /api/lari/sessions lists the new session', Boolean(row) && row.title === title, list.length);
      t.check('the list holds only the caller\'s sessions', list.every((item) => item.userId === ctx.me.userId), list.filter((item) => item.userId !== ctx.me.userId).length);

      const history = await client.get(`/api/lari/sessions/${id}/history`);
      t.check('the history of an empty session is an empty list (HTTP 200)', history.status === 200 && Array.isArray(history.json) && history.json.length === 0, `HTTP ${history.status} ${clip(history.text, 120)}`);
      const events = await client.get(`/api/lari/sessions/${id}/history/events`);
      t.check('the events of an empty session are an empty list (HTTP 200)', events.status === 200 && Array.isArray(events.json) && events.json.length === 0, `HTTP ${events.status}`);
      for (const limit of ['0', '-1', '5001']) {
        const bad = await client.get(`/api/lari/sessions/${id}/history/events?limit=${limit}`);
        t.check(`limit=${limit} is refused (HTTP 400) with the range in the message`, bad.status === 400 && /between 1 and 5000/i.test(messageOf(bad)), `HTTP ${bad.status} ${clip(messageOf(bad), 120)}`);
      }
      for (const limit of ['1', '5000']) t.check(`limit=${limit} is accepted`, (await client.get(`/api/lari/sessions/${id}/history/events?limit=${limit}`)).status === 200, 'refused');
      t.check('limit that is not a number is refused (HTTP 400)', (await client.get(`/api/lari/sessions/${id}/history/events?limit=abc`)).status === 400, 'accepted');

      // Another user of the tenant sees nothing of it.
      const other = await otherUser(t, ctx);
      t.check('another user gets HTTP 404 for its history and its events', (await client.get(`/api/lari/sessions/${id}/history`, other)).status === 404 && (await client.get(`/api/lari/sessions/${id}/history/events`, other)).status === 404, 'visible');
      t.check('another user cannot delete it (HTTP 404) and does not list it', (await client.del(`/api/lari/sessions/${id}`, other)).status === 404 && !((await client.get('/api/lari/sessions', other)).json ?? []).some((item) => sessionIdOf(item) === id), 'deleted or listed');
      t.check('an unknown session is HTTP 404 on history, events and delete', (await client.get(`/api/lari/sessions/${GHOST}/history`)).status === 404 && (await client.get(`/api/lari/sessions/${GHOST}/history/events`)).status === 404 && (await client.del(`/api/lari/sessions/${GHOST}`)).status === 404, 'not 404');
      // Rename: PATCH the title, validated, owner only.
      const renamedTitle = ctx.tmp('chat-session-renamed');
      const renamed = await client.patch(`/api/lari/sessions/${id}`, { title: `  ${renamedTitle}  ` });
      t.check('PATCH renames the session: HTTP 200 with the trimmed title, the list shows it and the agent is kept', renamed.status === 200 && renamed.json?.title === renamedTitle
        && ((await client.get('/api/lari/sessions', { expect: 200 })).json.find((item) => sessionIdOf(item) === id)?.title === renamedTitle)
        && (renamed.json.defaultAgentId?.value ?? renamed.json.defaultAgentId) === agent.id, `HTTP ${renamed.status} ${clip(renamed.text, 160)}`);
      for (const [label, value] of [['blank', '   '], ['empty', ''], ['over 120 characters', 'x'.repeat(121)]]) {
        const bad = await client.patch(`/api/lari/sessions/${id}`, { title: value });
        t.check(`a ${label} name is refused (HTTP 400) with a message`, bad.status === 400 && messageOf(bad).length > 0, `HTTP ${bad.status} ${clip(bad.text, 120)}`);
      }
      t.check('a body without a title is refused (HTTP 400)', (await client.patch(`/api/lari/sessions/${id}`, {})).status === 400, 'accepted');
      t.check('a refused rename keeps the name', ((await client.get('/api/lari/sessions', { expect: 200 })).json.find((item) => sessionIdOf(item) === id)?.title) === renamedTitle, 'changed');
      t.check('without a token renaming is HTTP 401', (await client.patch(`/api/lari/sessions/${id}`, { title: 'x' }, { auth: false })).status === 401, 'not 401');
      t.check('another user cannot rename it (HTTP 404) and the name is unchanged', (await client.patch(`/api/lari/sessions/${id}`, { title: 'hijacked' }, other)).status === 404
        && ((await client.get('/api/lari/sessions', { expect: 200 })).json.find((item) => sessionIdOf(item) === id)?.title) === renamedTitle, 'renamed');
      t.check('an unknown session is HTTP 404 on rename', (await client.patch(`/api/lari/sessions/${GHOST}`, { title: 'ghost' })).status === 404, 'not 404');
      t.check('a run cannot be started in another user\'s session (HTTP 403 or 404)', [403, 404].includes((await client.post('/api/lari/runs', { agentId: agent.id, input: 'x', sessionId: id }, other)).status), 'accepted');

      const removed = await client.del(`/api/lari/sessions/${id}`);
      t.check('DELETE answers HTTP 204; the session is gone from the list and its history is HTTP 404', removed.status === 204 && !((await client.get('/api/lari/sessions')).json ?? []).some((item) => sessionIdOf(item) === id) && (await client.get(`/api/lari/sessions/${id}/history`)).status === 404, `HTTP ${removed.status}`);
      t.check('a second DELETE is HTTP 404', (await client.del(`/api/lari/sessions/${id}`)).status === 404, 'not 404');
      deactivateLater(ctx, VIEWER);
    }
  },
  {
    id: 'chat.run-lifecycle',
    title: 'A run in a pre-created session: history, the replay of the session events, artifacts of a run with none, cancel of a finished run, cancel of a run in flight, other users refused',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const reason = ctx.chatUnavailableReason();
      if (reason) t.requiresRealProvider(reason);
      const agent = await ctx.createAgent('chat-run');
      const other = await otherUser(t, ctx);

      const session = (await client.post('/api/lari/sessions', { title: ctx.tmp('chat-run'), agentId: agent.id }, { expect: 200 })).json;
      const sessionId = sessionIdOf(session);
      ctx.trackSession(sessionId);
      const started = await startRun(client, { agent: { id: agent.id }, input: 'Reply with exactly the word: pong', sessionId });
      t.check('the run joins the session that was created first (the same session id)', started.sessionId === sessionId, { sent: sessionId, got: started.sessionId });
      const done = await waitForRun(client, started.runId, { timeoutMs: 180_000 });
      t.addRun(started, usageOf(done.events));
      t.must('the run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);

      const history = (await client.get(`/api/lari/sessions/${sessionId}/history`, { expect: 200 })).json;
      t.check('the history has the user turn and the assistant turn of this run', history.length === 2 && history[0].role === 'user' && history[1].role === 'assistant' && history.every((turn) => turn.runId === started.runId) && /pong/i.test(history[1].content), history);
      const replay = (await client.get(`/api/lari/sessions/${sessionId}/history/events`, { expect: 200 })).json;
      const own = (await client.get(`/api/lari/runs/${started.runId}/events`, { expect: 200 })).json;
      t.check('the session replay holds the events of the run: RunStarted first, RunCompleted last, all with the session id and in sequence order', replay.length > 1 && replay[0].type === 'RunStarted' && replay.at(-1).type === 'RunCompleted' && replay.every((event) => event.sessionId === sessionId) && replay.every((event, index) => index === 0 || replay[index - 1].sequence < event.sequence), replay.map((event) => event.type));
      t.check('it is the same history as the run\'s own events route (same event ids)', JSON.stringify(replay.map((event) => event.eventId)) === JSON.stringify(own.map((event) => event.eventId)), { replay: replay.length, own: own.length });
      t.check('RunStarted carries the input and RunCompleted the output in data (camelCase)', replay[0].data?.input?.includes('pong') && /pong/i.test(replay.at(-1).data?.output ?? ''), [replay[0].data, replay.at(-1).data]);
      const limited = (await client.get(`/api/lari/sessions/${sessionId}/history/events?limit=1`, { expect: 200 })).json;
      t.check('limit=1 returns one event', limited.length === 1, limited.length);
      t.check('another user cannot read the run events or the session replay (HTTP 404)', (await client.get(`/api/lari/runs/${started.runId}/events`, other)).status === 404 && (await client.get(`/api/lari/sessions/${sessionId}/history/events`, other)).status === 404, 'readable');

      // Artifacts: a model run hands no files back.
      const artifacts = await client.get(`/api/lari/runs/${started.runId}/artifacts`);
      t.check('GET .../artifacts of a run that produced none is HTTP 200 with an empty list (or 404 on a host without an artifact store)', (artifacts.status === 200 && Array.isArray(artifacts.json) && artifacts.json.length === 0) || artifacts.status === 404, `HTTP ${artifacts.status} ${clip(artifacts.text, 120)}`);
      const file = await client.get(`/api/lari/runs/${started.runId}/artifacts/0123456789abcdef0123456789abcdef`);
      t.check('GET .../artifacts/{fileId} of a file this run never recorded is HTTP 404', file.status === 404, `HTTP ${file.status}`);
      t.check('another user gets HTTP 404 for the artifact list too', (await client.get(`/api/lari/runs/${started.runId}/artifacts`, other)).status === 404, 'visible');
      t.check('an unknown run is HTTP 404 for artifacts', (await client.get(`/api/lari/runs/${GHOST}/artifacts`)).status === 404, 'not 404');

      // Cancel: finished run, foreign run, unknown run.
      const late = await client.post(`/api/lari/runs/${started.runId}/cancel`, {});
      t.check('cancelling a finished run is HTTP 409', late.status === 409, `HTTP ${late.status} ${clip(messageOf(late), 120)}`);
      t.check('another user cannot cancel it (HTTP 404)', (await client.post(`/api/lari/runs/${started.runId}/cancel`, {}, other)).status === 404, 'accepted');
      t.check('an unknown run is HTTP 404 for cancel', (await client.post(`/api/lari/runs/${GHOST}/cancel`, {})).status === 404, 'not 404');
      t.check('resuming a run that is not waiting for approval is HTTP 409 "not waiting for approval"', await (async () => {
        const resume = await client.post(`/api/lari/runs/${started.runId}/approvals/resume`, {});
        return resume.status === 409 && /not waiting for approval/i.test(messageOf(resume));
      })(), 'resume of a completed run');
      t.check('resume of an unknown run is HTTP 404', (await client.post(`/api/lari/runs/${GHOST}/approvals/resume`, {})).status === 404, 'not 404');

      // Cancel a run in flight: a long answer, cancelled at once. A fast model may finish first (HTTP 409): that is recorded, not failed.
      const long = await startRun(client, { agent: { id: agent.id }, input: 'Count from 1 to 400, one number per line, with a short comment after each number. Do not stop early.' });
      ctx.trackSession(long.sessionId);
      const cancel = await client.post(`/api/lari/runs/${long.runId}/cancel`, {});
      if (cancel.status === 202) {
        t.check('cancel of a running run answers HTTP 202 "Cancellation requested."', /cancellation requested/i.test(messageOf(cancel)), cancel.json);
        const ended = await waitForRun(client, long.runId, { timeoutMs: 120_000 });
        t.addRun(long, usageOf(ended.events));
        // Documented: the owning orchestrator stops the run and emits RunCancelled. A run that ends as RunFailed ("The operation was canceled.") is a product defect.
        t.check('the run ends as cancelled: a RunCancelled terminal event, not RunFailed', ended.state === 'Cancelled' || (ended.state === 'Completed' && eventsOfType(ended.events, 'RunCancelled').length === 0), `${ended.state}: ${ended.terminal?.message ?? ''}`);
        const state = ((await client.get('/api/lari/runs?limit=20', { expect: 200 })).json.items ?? []).find((item) => item.runId === long.runId)?.state;
        t.check('the run list shows it as Cancelled', /cancel/i.test(String(state)) || ended.state === 'Completed', state);
        t.check('cancelling it again is HTTP 409 (already terminal)', (await client.post(`/api/lari/runs/${long.runId}/cancel`, {})).status === 409, 'not 409');
      } else {
        t.skipCheck('cancel of a run in flight', `the run was already finished when the cancel arrived (HTTP ${cancel.status}); a slower model shows the HTTP 202 path`);
        const ended = await waitForRun(client, long.runId, { timeoutMs: 120_000 });
        t.addRun(long, usageOf(ended.events));
      }
    }
  },
  {
    id: 'chat.cli-approvals',
    title: 'CLI agent approvals without a CLI run: the list is a list (or 404 when no store is registered), unknown ids are 404 for every decision, an anonymous caller is 401, a member sees only their own requests, and nothing changes',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const anonymous = await client.get('/api/lari/cli-approvals', { auth: false });
      t.check('GET /api/lari/cli-approvals without a token is HTTP 401', anonymous.status === 401, `HTTP ${anonymous.status}`);
      const listed = await client.get('/api/lari/cli-approvals');
      if (listed.status === 404) {
        t.note('no ICliApprovalStore on this host: every decision route is documented to answer 404 too');
        t.check('a decision on an id is HTTP 404 as well when no store is registered', (await client.post(`/api/lari/cli-approvals/${GHOST}/approve`, {})).status === 404, 'not 404');
        return;
      }
      t.must('GET /api/lari/cli-approvals answers a list (HTTP 200)', listed.status === 200 && Array.isArray(listed.json), `HTTP ${listed.status}`);
      const states = ['pending', 'approved', 'rejected', 'revoked', 'expired', 'consumed'];
      const rows = listed.json;
      t.check('every request has id, operation, summary, a documented state, userId and createdAt', rows.every((row) => ['id', 'operation', 'summary', 'state', 'userId', 'createdAt'].every((key) => key in row) && states.includes(row.state)), rows[0]);
      t.check('no request carries arguments, only a short summary', rows.every((row) => !('arguments' in row) && !('args' in row) && String(row.summary ?? '').length <= 400), rows.find((row) => 'arguments' in row || 'args' in row));
      t.check('the list is newest first', rows.every((row, index) => index === 0 || Date.parse(rows[index - 1].createdAt) >= Date.parse(row.createdAt)), rows.map((row) => row.createdAt));

      // A member sees only their own requests, so their list is part of the administrator's.
      const viewer = await otherUser(t, ctx);
      const own = await client.get('/api/lari/cli-approvals', { token: viewer.token });
      t.must('the member list is HTTP 200', own.status === 200 && Array.isArray(own.json), `HTTP ${own.status}`);
      t.check('every request of the member is theirs and is also in the administrator list', own.json.every((row) => row.userId === viewer.userId && rows.some((admin) => admin.id === row.id)), own.json[0]);

      // Decisions on an id that does not exist for the caller are 404 and write nothing; an id that is not a GUID matches no route.
      for (const action of ['approve', 'reject', 'revoke']) {
        const unknown = await client.post(`/api/lari/cli-approvals/${GHOST}/${action}`, {});
        t.check(`POST /api/lari/cli-approvals/{id}/${action} with an unknown id is HTTP 404`, unknown.status === 404, `HTTP ${unknown.status} ${clip(messageOf(unknown), 120)}`);
      }
      t.check('the approve of an unknown id by a member is HTTP 404 too', (await client.post(`/api/lari/cli-approvals/${GHOST}/approve`, {}, { token: viewer.token })).status === 404, 'not 404');
      t.check('an id that is not a GUID matches no route (HTTP 404)', (await client.post('/api/lari/cli-approvals/lari-demo-tmp-not-a-guid/approve', {})).status === 404, 'not 404');
      t.check('the approve without a token is HTTP 401', (await client.post(`/api/lari/cli-approvals/${GHOST}/approve`, {}, { auth: false })).status === 401, 'not 401');
      const after = await client.get('/api/lari/cli-approvals', { expect: 200 });
      t.check('the refusals changed nothing: the same requests in the same states', JSON.stringify(after.json.map((row) => [row.id, row.state])) === JSON.stringify(rows.map((row) => [row.id, row.state])), { before: rows.length, after: after.json.length });
    }
  },
  {
    id: 'chat.approval-cancel',
    title: 'A run waiting for approval: cancelled at once (HTTP 200), nothing left in the inbox, no tool ran, resume afterwards is HTTP 409',
    needs: ['tool:echo-approval'],
    async run(t, ctx) {
      const { client } = ctx;
      const reason = ctx.chatUnavailableReason();
      if (reason) t.requiresRealProvider(reason);
      if (ctx.offline) t.requiresRealProvider('the offline provider has no tool call to pause on a plain prompt');
      const { exposedName } = await useEchoTool(t, ctx, 'approval');
      const agent = await ctx.createAgent('chat-approval', { body: { toolNames: [exposedName], systemPrompt: 'You are a test assistant. When asked to call a tool, call it exactly once and report its result.' } });
      const started = await startRun(client, { agent: { id: agent.id }, input: callToolPrompt(ctx, exposedName) });
      ctx.trackSession(started.sessionId);
      const paused = await waitForRun(client, started.runId, { stopAtApproval: true, timeoutMs: 120_000 });
      t.addRun(started, usageOf(paused.events));
      if (!paused.paused) t.skip(`the model did not call the approval tool (${paused.state}): nothing to cancel`);
      const request = eventsOfType(paused.events, 'ApprovalRequested')[0];
      t.check('the pause names the tool call', Boolean(request.data?.toolCallId) && request.data.toolName === exposedName, request.data);

      const cancel = await client.post(`/api/lari/runs/${started.runId}/cancel`, {});
      t.check('cancelling a run that waits for approval is HTTP 200 "Run cancelled." (the runtime ends it directly)', cancel.status === 200 && /run cancelled/i.test(messageOf(cancel)), `HTTP ${cancel.status} ${clip(messageOf(cancel), 160)}`);
      const ended = await waitForRun(client, started.runId, { timeoutMs: 60_000 });
      t.check('the run is Cancelled and the tool never ran', ended.state === 'Cancelled' && eventsOfType(ended.events, 'ToolCallStarted').length === 0, `${ended.state}`);
      const pending = (await client.get('/api/lari/approvals/pending?limit=100', { expect: 200 })).json;
      t.check('the approval is no longer pending in the inbox', !(pending.items ?? []).some((item) => item.runId === started.runId), pending.total);
      const resume = await client.post(`/api/lari/runs/${started.runId}/approvals/resume`, {});
      t.check('resume of the cancelled run is HTTP 409 "Run is not waiting for approval."', resume.status === 409 && /not waiting for approval/i.test(messageOf(resume)), `HTTP ${resume.status} ${clip(messageOf(resume), 120)}`);
      const again = await client.post(`/api/lari/runs/${started.runId}/cancel`, {});
      t.check('cancelling it again is HTTP 409', again.status === 409, `HTTP ${again.status}`);
    }
  }
];
