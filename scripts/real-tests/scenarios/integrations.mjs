// Integrations against public services: a managed API tool that calls a public API with arguments (Open-Meteo, no key) and a
// remote MCP server (Microsoft Learn by default, no key): connection test, tool discovery, the review defaults, a run that calls
// an MCP tool after an approval, and the refusal of a host the operator did not allow. The weather tool, the MCP server (with its tool
// reviewed: enabled, read-only, with approval) and the ops assistant that carries them are base data (lari_demo_weather,
// lari_demo_mcp_learn, lari-demo-ops-assistant); the discovery scenario works on a transient server (lari_demo_tmp_mcp).
// The MCP scenarios need the host to list the MCP host in Lari:Runtime:Mcp:AllowedHosts (Compose: LARI_MCP_ALLOWED_HOSTS in the
// state file, Helm: api.config.mcp.allowedHosts) and skip, with that instruction, when it does not.
import { MCP_TOOL, MCP_URL } from '../fixtures/manifest.mjs';
import { tmpIdent, useFixture } from '../lib/fixtures.mjs';
import { eventsOfType, outputText, startRun, toolCalls, usageOf, waitForRun } from '../lib/runs.mjs';
import { startFakeOAuthMcp } from '../lib/fake-oauth-mcp.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'integrations';

const needChat = (t, ctx) => {
  const reason = ctx.chatUnavailableReason();
  if (reason) t.requiresRealProvider(reason);
};

async function createMcpServer(t, ctx, suffix, url = MCP_URL) {
  const response = await ctx.client.post('/api/admin/integrations/mcp-servers', {
    name: tmpIdent(suffix),
    transport: 'http',
    url,
    command: '',
    isEnabled: true
  });
  if (response.status === 400 && /AllowedHosts|not enabled on this host/i.test(response.text)) {
    t.skip(`the host does not allow ${new URL(url).host} for remote MCP servers: add it to Lari:Runtime:Mcp:AllowedHosts (Compose: LARI_MCP_ALLOWED_HOSTS in the state file, then update): ${clip(response.text, 160)}`);
  }
  t.check(`the MCP server was saved (HTTP 201)`, response.status === 201, `HTTP ${response.status}: ${clip(response.text, 200)}`);
  const server = response.json;
  ctx.defer(`delete MCP server ${server.name}`, () => ctx.client.del(`/api/admin/integrations/mcp-servers/${server.id}`), { scenario: true });
  return server;
}

export const scenarios = [
  {
    id: 'integrations.api-tool-public',
    title: 'Managed API tool with arguments against a public API (Open-Meteo, no key): the model fills the arguments and quotes the answer',
    needs: ['tool:weather', 'agent:ops-assistant'],
    async run(t, ctx) {
      needChat(t, ctx);
      const tool = await useFixture(t, ctx, 'tool:weather');
      t.check('the API tool is registered (base data: HTTP GET with a latitude and a longitude)', tool.raw.isEnabled === true && tool.raw.executionMode === 'Inline' && (tool.raw.parameters ?? []).length === 2, tool.raw);
      const probe = await ctx.client.post(`/api/admin/integrations/api-tools/${tool.id}/test`, { arguments: JSON.stringify({ latitude: -23.55, longitude: -46.63 }) });
      t.check('the connection test reaches the public API and returns the current temperature', probe.status === 200 && /temperature_2m/.test(probe.text), `HTTP ${probe.status}: ${clip(probe.text, 240)}`);
      if (probe.status !== 200) t.skip('the public API is not reachable through the host');

      const agent = await useFixture(t, ctx, 'agent:ops-assistant');
      const started = await startRun(ctx.client, { agent: { name: agent.name }, input: 'What is the current temperature in São Paulo, Brazil (latitude -23.55, longitude -46.63)? Use the tool.' });
      const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000 });
      t.addRun(started, usageOf(done.events));
      t.check('the run completed', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      const calls = toolCalls(done.events).filter((call) => call.name === tool.exposedName);
      t.check('the tool was called with numeric latitude and longitude and succeeded', calls.length > 0 && calls.every((call) => call.isError === false) && Number.isFinite(Number(calls[0].args?.latitude)) && Number.isFinite(Number(calls[0].args?.longitude)), calls.map((call) => ({ args: call.args, isError: call.isError })));
      // The body arrives as an escaped JSON string (a quote is written "): accept both forms.
      const reading = String(calls[0]?.result ?? '').match(/temperature_2m(?:\\u0022|")\s*:\s*(-?\d+(?:\.\d+)?)/);
      t.check('the tool result carries a temperature', Boolean(reading), clip(String(calls[0]?.result ?? ''), 160));
      t.realCheck('the answer quotes the temperature of the tool result', Boolean(reading) && new RegExp('(^|[^0-9])' + String(Math.trunc(Number(reading?.[1]))) + '([^0-9]|$)').test(outputText(done.events, started.runId)), clip(outputText(done.events, started.runId), 200));
      t.check('every tool call carries its activity label with the arguments filled in', calls.every((call) => call.annotation && !String(call.annotationText ?? '').includes('${')), calls.map((call) => ({ annotation: call.annotation, text: call.annotationText })));
    }
  },
  {
    id: 'integrations.mcp-connect-discover',
    title: 'Remote MCP server: connection test, discovered tools stay disabled, privileged and approval-required until reviewed; a host the operator did not allow is refused',
    needs: [],
    async run(t, ctx) {
      const server = await createMcpServer(t, ctx, 'mcp-discover');
      const discovered = await ctx.client.post(`/api/admin/integrations/mcp-servers/${server.id}/discover`, {});
      t.check('the connection test and tool discovery succeeded (HTTP 200)', discovered.status === 200, `HTTP ${discovered.status}: ${clip(discovered.text, 240)}`);
      const tools = discovered.json?.tools ?? [];
      t.metric('mcpTools', tools.map((tool) => tool.name ?? tool.exposedName));
      t.check('the server lists at least one tool', tools.length > 0, discovered.json);
      t.check('every discovered tool is disabled, privileged and requires approval until an administrator reviews it', tools.every((tool) => tool.isEnabled === false && /privileged|3/i.test(String(tool.risk)) && tool.requiresApproval === true), tools.map((tool) => ({ name: tool.sourceName, isEnabled: tool.isEnabled, risk: tool.risk, requiresApproval: tool.requiresApproval })));
      t.check(`the tool ${MCP_TOOL} is among them`, tools.some((tool) => (tool.sourceName ?? '') === MCP_TOOL || String(tool.exposedName ?? '').includes(MCP_TOOL)), tools.map((tool) => tool.sourceName));

      // A host the operator did not list is refused when the server is saved.
      const refused = await ctx.client.post('/api/admin/integrations/mcp-servers', { name: tmpIdent('mcp-blocked'), transport: 'http', url: 'https://example.org/mcp', command: '', isEnabled: true });
      t.check('a host that is not in the allowed list is refused with a clear message (HTTP 400)', refused.status === 400 && /AllowedHosts|not allowed|not in/i.test(refused.text), `HTTP ${refused.status}: ${clip(refused.text, 200)}`);
      if (refused.status === 201 && refused.json?.id) await ctx.client.del(`/api/admin/integrations/mcp-servers/${refused.json.id}`);

      // A path that is not an MCP endpoint fails the connection test with an error, not a crash.
      const bad = await ctx.client.post('/api/admin/integrations/mcp-servers', { name: tmpIdent('mcp-bad'), transport: 'http', url: new URL('/api/not-an-mcp-endpoint', MCP_URL).toString(), command: '', isEnabled: true });
      if (bad.status === 201) {
        ctx.defer(`delete MCP server ${bad.json.name}`, () => ctx.client.del(`/api/admin/integrations/mcp-servers/${bad.json.id}`), { scenario: true });
        const attempt = await ctx.client.post(`/api/admin/integrations/mcp-servers/${bad.json.id}/discover`, {});
        t.check('discovery against a URL that is not an MCP endpoint answers an error message (4xx), not a server fault', attempt.status >= 400 && attempt.status < 500, `HTTP ${attempt.status}: ${clip(attempt.text, 200)}`);
      }
    }
  },
  {
    id: 'integrations.mcp-agent-call',
    title: 'An agent calls an MCP tool after review: enable the tool, the run pauses for approval, the approval resumes it and the answer uses the result',
    needs: ['mcp:learn', 'agent:ops-assistant'],
    async run(t, ctx) {
      needChat(t, ctx);
      const server = await useFixture(t, ctx, 'mcp:learn');
      // The base data may have been saved while the host was allowed; if the operator no longer lists it the run can only fail, so skip.
      const probe = await ctx.client.post(`/api/admin/integrations/mcp-servers/${server.raw.id}/discover`, {});
      if (probe.status >= 400 && /AllowedHosts|not enabled on this host/i.test(probe.text)) {
        t.skip(`the host does not allow ${new URL(MCP_URL).host} for remote MCP servers: add it to Lari:Runtime:Mcp:AllowedHosts (Compose: LARI_MCP_ALLOWED_HOSTS in the state file, then update): ${clip(probe.text, 160)}`);
      }
      const reviewedTool = (server.raw.tools ?? []).find((entry) => entry.exposedName === server.toolExposedName);
      t.must(`the tool ${MCP_TOOL} of the base MCP server was discovered`, Boolean(reviewedTool), (server.raw.tools ?? []).map((entry) => entry.sourceName));
      const tool = reviewedTool;
      t.check('the tool is reviewed: enabled, read-only, with approval (the base data keeps it that way)', tool.isEnabled === true && /^(readonly|0)$/i.test(String(tool.risk)) && tool.requiresApproval === true, { isEnabled: tool.isEnabled, risk: tool.risk, requiresApproval: tool.requiresApproval });

      const agent = await useFixture(t, ctx, 'agent:ops-assistant');
      t.check('the ops assistant carries the MCP tool', (agent.raw.toolNames ?? []).includes(tool.exposedName), agent.raw.toolNames);
      const started = await startRun(ctx.client, { agent: { name: agent.name }, input: 'Search the documentation: what is Azure Blob Storage? Use the tool, then answer in one sentence.' });
      const paused = await waitForRun(ctx.client, started.runId, { stopAtApproval: true, timeoutMs: 120_000 });
      t.check('the run paused for the approval of the MCP tool', paused.paused, `${paused.state}: ${paused.terminal?.message ?? ''}`);
      t.must('the run paused', paused.paused, paused.state);
      const request = eventsOfType(paused.events, 'ApprovalRequested')[0];
      const toolCallId = request?.data?.toolCallId;
      t.check('the approval request names the MCP tool and its risk', Boolean(toolCallId) && request.data.toolName === tool.exposedName, request?.data);
      await ctx.client.post(`/api/lari/runs/${started.runId}/approvals/${encodeURIComponent(toolCallId)}/approve`, {}, { expect: 200 });
      const done = await waitForRun(ctx.client, started.runId, { timeoutMs: 180_000 });
      t.addRun(started, usageOf(done.events));
      t.check('the run completed after the approval', done.state === 'Completed', `${done.state}: ${done.terminal?.message ?? ''}`);
      const calls = toolCalls(done.events).filter((call) => call.name === tool.exposedName);
      t.check('the MCP tool ran once and succeeded with a non-empty result', calls.length === 1 && calls[0].isError === false && String(calls[0].result ?? '').length > 50, calls.map((call) => ({ isError: call.isError, length: String(call.result ?? '').length })));
      t.realCheck('the answer mentions blob or object storage', /blob|object storage|unstructured/i.test(outputText(done.events, started.runId)), clip(outputText(done.events, started.runId), 200));
    }
  },
  {
    id: 'integrations.mcp-oauth-local-fake',
    title: 'OAuth sign-in of a remote MCP server against a local fake authorization server: review, authorize, callback, tool discovery with the bearer token, disconnect with revocation (no token in any response)',
    needs: [],
    async run(t, ctx) {
      // The fake listens on 127.0.0.1 of the machine that runs this script, so the host under test must share that loopback (a
      // local Compose or process host; not a cluster) and the operator must switch the sign-in on. Otherwise the scenario skips.
      const fake = await startFakeOAuthMcp();
      ctx.defer('stop the local fake OAuth server', () => fake.close(), { scenario: true });
      const saved = await ctx.client.post('/api/admin/integrations/mcp-servers', { name: tmpIdent('mcp-oauth'), transport: 'http', url: fake.mcpUrl, command: '', isEnabled: true, oauth: { scopes: 'mcp:tools' } });
      if (saved.status === 400) {
        t.skip(`the host does not allow this check: set Lari:Runtime:Mcp:AllowedHosts to ${fake.host}, Lari:Runtime:Mcp:AllowInsecureLoopback to true, Lari:Runtime:Mcp:OAuth:Enabled to true, Lari:Runtime:Mcp:OAuth:AllowedAuthorizationServerHosts to ${fake.host}, Lari:Runtime:Mcp:OAuth:AllowDynamicRegistration to true and Lari:Runtime:Mcp:OAuth:PublicBaseUrl to the console address (a local host only): ${clip(saved.text, 160)}`);
      }
      t.check('the OAuth server was saved (HTTP 201)', saved.status === 201, `HTTP ${saved.status}: ${clip(saved.text, 200)}`);
      const server = saved.json;
      ctx.defer(`delete MCP server ${server.name}`, () => ctx.client.del(`/api/admin/integrations/mcp-servers/${server.id}`), { scenario: true });
      t.check('the definition shows the sign-in settings and no connection yet', server.oauth?.registration === 'auto' && /notconnected/i.test(String(server.oauthStatus?.status)), { oauth: server.oauth, status: server.oauthStatus });

      const preview = await ctx.client.post(`/api/admin/integrations/mcp-servers/${server.id}/oauth/preview`, {});
      t.check('the review step discovers the authorization server and registers nothing (HTTP 200)', preview.status === 200 && fake.count('/register') === 0, `HTTP ${preview.status}: ${clip(preview.text, 240)}`);
      if (preview.status !== 200) t.skip('the host cannot reach the local fake server (it must share this machine\'s loopback)');

      const authorize = await ctx.client.post(`/api/admin/integrations/mcp-servers/${server.id}/oauth/authorize`, {});
      t.check('authorize answers the address of the authorization server (HTTP 200)', authorize.status === 200 && Boolean(authorize.json?.authorizationUrl), `HTTP ${authorize.status}: ${clip(authorize.text, 200)}`);
      t.must('an authorization address was returned', Boolean(authorize.json?.authorizationUrl), authorize.text);
      // The browser step: open the address without following redirects and read where the authorization server sends the user back.
      const browser = await fetch(authorize.json.authorizationUrl, { redirect: 'manual' });
      const back = new URL(browser.headers.get('location') ?? 'http://invalid.local/');
      t.check('the authorization server redirects back with a code and the state', Boolean(back.searchParams.get('code')) && Boolean(back.searchParams.get('state')), back.search);

      const callback = await ctx.client.post(`/api/admin/integrations/mcp-servers/oauth/callback`, { code: back.searchParams.get('code'), state: back.searchParams.get('state') });
      t.check('the callback connects the server (HTTP 200, status connected)', callback.status === 200 && /^connected$/i.test(String(callback.json?.status)), `HTTP ${callback.status}: ${clip(callback.text, 200)}`);
      const replay = await ctx.client.post(`/api/admin/integrations/mcp-servers/oauth/callback`, { code: back.searchParams.get('code'), state: back.searchParams.get('state') });
      t.check('the same callback twice is refused (HTTP 400)', replay.status === 400, `HTTP ${replay.status}`);

      const discovered = await ctx.client.post(`/api/admin/integrations/mcp-servers/${server.id}/discover`, {});
      t.check('tool discovery works with the stored token (HTTP 200, the echo tool)', discovered.status === 200 && (discovered.json?.tools ?? []).some((tool) => tool.sourceName === 'echo'), `HTTP ${discovered.status}: ${clip(discovered.text, 240)}`);
      t.check('the fake server saw the bearer token on the MCP calls', fake.log.some((entry) => entry.path === '/mcp' && entry.authorization === `Bearer ${fake.state.lastAccessToken}`), fake.log.length);

      const secrets = await ctx.client.get('/api/admin/secrets');
      const seen = [authorize.text, callback.text, discovered.text, secrets.text].join('\n');
      t.check('no token and no code appears in any response or in the secret list', ![fake.state.lastAccessToken, fake.state.lastRefreshToken, back.searchParams.get('code')].some((value) => value && seen.includes(value)) && !/mcp-oauth/i.test(secrets.text), clip(secrets.text, 120));

      const disconnect = await ctx.client.post(`/api/admin/integrations/mcp-servers/${server.id}/oauth/disconnect`, {});
      t.check('disconnect answers not connected and the token was revoked at the authorization server (best effort)', disconnect.status === 200 && /notconnected/i.test(String(disconnect.json?.status)) && fake.count('/revoke') >= 1, `HTTP ${disconnect.status}: ${clip(disconnect.text, 200)}; revoke calls: ${fake.count('/revoke')}`);
    }
  }
];
