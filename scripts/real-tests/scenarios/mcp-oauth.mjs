// The OAuth admin routes of remote MCP servers (docs/api/index.md, MCP Servers) WITHOUT a live authorization server:
// what the routes answer when the operator switch (`Lari:Runtime:Mcp:OAuth:Enabled`) is off, and, when it is on, the shape and the refusals that
// need no sign-in (an unknown server, a callback with a state nobody issued, the exclusive `authentication` block, a stdio server, a plain
// server that never signed in). The full sign-in against the local fake (`lib/fake-oauth-mcp.mjs`) stays in `integrations.mcp-oauth-local-fake`:
// the API of this host runs in a container, so the fake on the Windows loopback is out of its reach; that scenario skips with the exact settings.
// The only object is a disabled transient server (`lari_demo_tmp_mcp_oauth_admin`) that is deleted at the end; nothing is discovered or called.
import { tmpIdent } from '../lib/fixtures.mjs';
import { MCP_URL } from '../fixtures/manifest.mjs';
import { clip } from '../lib/util.mjs';

export const suite = 'mcp-oauth';

const GHOST = '00000000-0000-0000-0000-000000000001';
const messageOf = (response) => response.json?.message ?? response.json?.detail ?? response.text ?? '';
const SECRET_LIKE = /(access_token|refresh_token|client_secret|code_verifier|bearer\s+\S{12,})/i;

export const scenarios = [
  {
    id: 'mcp-oauth.admin-routes',
    title: 'MCP OAuth admin routes without an authorization server: all six answer 404 with the operator switch off; with it on, unknown servers 404, foreign callbacks 400, exclusive blocks 400, a never-connected server reads NotConnected, no token in any answer',
    needs: [],
    async run(t, ctx) {
      const { client } = ctx;
      const name = tmpIdent('mcp-oauth-admin');
      for (const leftover of ((await client.get('/api/admin/integrations/mcp-servers')).json ?? []).filter((server) => server.name === name)) await client.del(`/api/admin/integrations/mcp-servers/${leftover.id}`);

      // A plain, disabled remote server: it is only a row to ask the routes about.
      const saved = await client.post('/api/admin/integrations/mcp-servers', { name, transport: 'http', url: MCP_URL, command: '', isEnabled: false });
      if (saved.status === 400 && /AllowedHosts|not enabled on this host/i.test(saved.text)) t.skip(`the host does not allow ${new URL(MCP_URL).host} for remote MCP servers (Lari:Runtime:Mcp:AllowedHosts): ${clip(saved.text, 160)}`);
      t.must('the transient server is saved (HTTP 201)', saved.status === 201, `HTTP ${saved.status} ${clip(saved.text, 200)}`);
      const server = saved.json;
      ctx.defer(`delete MCP server ${name}`, () => client.del(`/api/admin/integrations/mcp-servers/${server.id}`), { scenario: true });
      t.addEvidence('mcpServerId', server.id);

      // Is the operator switch on? The status answer says so (platform permission); otherwise the route tells.
      const probe = await client.get(`/api/admin/integrations/mcp-servers/${server.id}/oauth`);
      const enabled = probe.status !== 404;
      t.note(`the OAuth switch is ${enabled ? 'ON' : 'OFF'} on this host`);

      const routes = (id) => [
        ['GET .../oauth', () => client.get(`/api/admin/integrations/mcp-servers/${id}/oauth`)],
        ['POST .../oauth/preview', () => client.post(`/api/admin/integrations/mcp-servers/${id}/oauth/preview`, {})],
        ['POST .../oauth/authorize', () => client.post(`/api/admin/integrations/mcp-servers/${id}/oauth/authorize`, {})],
        ['POST .../oauth/callback (with the server)', () => client.post(`/api/admin/integrations/mcp-servers/${id}/oauth/callback`, { code: 'lari-demo-tmp-code', state: 'lari-demo-tmp-state' })],
        ['POST .../oauth/disconnect', () => client.post(`/api/admin/integrations/mcp-servers/${id}/oauth/disconnect`, {})]
      ];
      const seen = [];

      if (!enabled) {
        for (const [label, call] of routes(server.id)) {
          const response = await call();
          seen.push(response.text);
          t.check(`switch off: ${label} answers HTTP 404`, response.status === 404, `HTTP ${response.status} ${clip(messageOf(response), 120)}`);
        }
        const callback = await client.post(`/api/admin/integrations/mcp-servers/oauth/callback`, { code: 'lari-demo-tmp-code', state: 'lari-demo-tmp-state' });
        seen.push(callback.text);
        t.check('switch off: the server-less POST .../oauth/callback answers HTTP 404', callback.status === 404, `HTTP ${callback.status} ${clip(messageOf(callback), 120)}`);
        t.check('switch off: the server definition carries no oauthStatus', server.oauthStatus === undefined || server.oauthStatus === null, server.oauthStatus);
        const withBlock = await client.post('/api/admin/integrations/mcp-servers', { name: tmpIdent('mcp-oauth-admin-block'), transport: 'http', url: MCP_URL, command: '', isEnabled: false, oauth: { scopes: 'docs:read' } });
        if (withBlock.status === 201) await client.del(`/api/admin/integrations/mcp-servers/${withBlock.json.id}`);
        t.check('switch off: a server with an oauth block is refused (HTTP 400) and nothing is stored', withBlock.status === 400 && !((await client.get('/api/admin/integrations/mcp-servers')).json ?? []).some((row) => row.name === tmpIdent('mcp-oauth-admin-block')), `HTTP ${withBlock.status} ${clip(messageOf(withBlock), 160)}`);
        t.check('switch off: an unknown server is HTTP 404 too (no difference to a known one: the routes do not exist)', (await client.get(`/api/admin/integrations/mcp-servers/${GHOST}/oauth`)).status === 404, 'not 404');
        t.skipCheck('the sign-in routes with the switch on', 'set Lari:Runtime:Mcp:OAuth:Enabled, AllowedAuthorizationServerHosts, AllowDynamicRegistration and PublicBaseUrl (a local host only) to see them; the end-to-end sign-in is integrations.mcp-oauth-local-fake');
      } else {
        // An unknown server is 404 on every route.
        for (const [label, call] of routes(GHOST)) {
          const response = await call();
          seen.push(response.text);
          t.check(`an unknown server: ${label} answers HTTP 404`, response.status === 404, `HTTP ${response.status} ${clip(messageOf(response), 120)}`);
        }
        // A plain server that never signed in.
        const status = await client.get(`/api/admin/integrations/mcp-servers/${server.id}/oauth`);
        seen.push(status.text);
        t.check('a server without an oauth block reads NotConnected (or the documented 404 for a server that takes no sign-in) and never a token', (status.status === 200 && /notconnected/i.test(String(status.json?.status ?? status.json?.oauthStatus?.status))) || status.status === 404 || status.status === 400, `HTTP ${status.status} ${clip(status.text, 200)}`);
        // Callbacks nobody issued: refused with 400 and a message, on both routes, with the code form and the error form.
        for (const [label, path, body] of [
          ['the server-less callback with a code and a state nobody issued', `/api/admin/integrations/mcp-servers/oauth/callback`, { code: 'lari-demo-tmp-code', state: 'lari-demo-tmp-state' }],
          ['the callback of the server with a state nobody issued', `/api/admin/integrations/mcp-servers/${server.id}/oauth/callback`, { code: 'lari-demo-tmp-code', state: 'lari-demo-tmp-state' }],
          ['an error callback (access_denied) with a state nobody issued', `/api/admin/integrations/mcp-servers/oauth/callback`, { error: 'access_denied', errorDescription: 'harness', state: 'lari-demo-tmp-state' }],
          ['a callback with no state', `/api/admin/integrations/mcp-servers/oauth/callback`, { code: 'lari-demo-tmp-code' }]
        ]) {
          const response = await client.post(path, body);
          seen.push(response.text);
          t.check(`${label} is HTTP 400 with a message`, response.status === 400 && messageOf(response) !== '', `HTTP ${response.status} ${clip(messageOf(response), 140)}`);
        }
        const disconnect = await client.post(`/api/admin/integrations/mcp-servers/${server.id}/oauth/disconnect`, {});
        seen.push(disconnect.text);
        t.check('disconnect of a server that never signed in is harmless (HTTP 200 NotConnected, or the documented 404/400)', [200, 400, 404].includes(disconnect.status) && (disconnect.status !== 200 || /notconnected/i.test(String(disconnect.json?.status))), `HTTP ${disconnect.status} ${clip(disconnect.text, 160)}`);
        // The exclusive blocks.
        const both = await client.post('/api/admin/integrations/mcp-servers', { name: tmpIdent('mcp-oauth-admin-both'), transport: 'http', url: MCP_URL, command: '', isEnabled: false, oauth: { scopes: 'docs:read' }, authentication: { type: 'Bearer', secretKey: 'lari-demo-tmp-no-secret' } });
        if (both.status === 201) await client.del(`/api/admin/integrations/mcp-servers/${both.json.id}`);
        t.check('oauth and authentication together are refused (HTTP 400)', both.status === 400, `HTTP ${both.status} ${clip(messageOf(both), 160)}`);
        const stdio = await client.post('/api/admin/integrations/mcp-servers', { name: tmpIdent('mcp-oauth-admin-stdio'), transport: 'stdio', url: '', command: 'lari-demo-tmp-no-such-command', isEnabled: false, oauth: { scopes: 'docs:read' } });
        if (stdio.status === 201) await client.del(`/api/admin/integrations/mcp-servers/${stdio.json.id}`);
        t.check('a stdio server with an oauth block is refused (HTTP 400)', stdio.status === 400, `HTTP ${stdio.status} ${clip(messageOf(stdio), 160)}`);
        const noClientSecret = await client.post('/api/admin/integrations/mcp-servers', { name: tmpIdent('mcp-oauth-admin-secret'), transport: 'http', url: MCP_URL, command: '', isEnabled: false, oauth: { clientId: 'lari-demo-tmp-client', clientSecretKey: 'lari-demo-tmp-no-such-secret', scopes: 'docs:read' } });
        if (noClientSecret.status === 201) await client.del(`/api/admin/integrations/mcp-servers/${noClientSecret.json.id}`);
        t.check('an oauth block that names a client secret key that does not exist is refused (HTTP 400) or stored without echoing the secret', noClientSecret.status === 400 || (noClientSecret.status === 201 && !SECRET_LIKE.test(noClientSecret.text)), `HTTP ${noClientSecret.status} ${clip(messageOf(noClientSecret), 160)}`);
        t.skipCheck('the sign-in itself (preview, authorize, callback, discovery with the token, disconnect with revocation)', 'needs an authorization server the host can reach: integrations.mcp-oauth-local-fake (the API in a container cannot reach the fake on the Windows loopback)');
      }
      t.check('no answer above carries a token, a code verifier or a client secret', !seen.some((text) => SECRET_LIKE.test(text ?? '')), 'secret-like text');
      t.check('the transient server is still there and unchanged after all the refusals', ((await client.get('/api/admin/integrations/mcp-servers', { expect: 200 })).json ?? []).filter((row) => row.name === name).length === 1, 'missing or duplicated');
    }
  }
];
