// A local fake of an OAuth-protected MCP server for the real-test scenario of the OAuth sign-in: one origin that is the
// authorization server (RFC 8414 metadata, RFC 7591 registration, authorization code with PKCE S256, refresh, RFC 7009 revoke)
// and the MCP resource server (RFC 9728 metadata, Streamable HTTP at /mcp). By default it listens on 127.0.0.1 only, so the host under
// test must share its loopback (a process host, or the same network namespace as the API container). Node built-ins only. The tokens
// it issues are random and local. Environment: LARI_FAKE_OAUTH_BIND (address to listen on, default 127.0.0.1), LARI_FAKE_OAUTH_HOST
// (host name put into every advertised URL and listed in the operator allow lists, default 127.0.0.1) and LARI_FAKE_OAUTH_PORT
// (default: a free port). Note: the API refuses private addresses, so a name that resolves to a non-loopback address is refused.
import { createHash, randomBytes } from 'node:crypto';
import { createServer } from 'node:http';

const rand = () => randomBytes(16).toString('hex');
const b64url = (buffer) => buffer.toString('base64').replace(/=+$/, '').replace(/\+/g, '-').replace(/\//g, '_');

export async function startFakeOAuthMcp({ bind = process.env.LARI_FAKE_OAUTH_BIND || '127.0.0.1', host = process.env.LARI_FAKE_OAUTH_HOST || '127.0.0.1', port = Number(process.env.LARI_FAKE_OAUTH_PORT) || 0 } = {}) {
  const codes = new Map();
  const access = new Map();
  const refresh = new Map();
  const clients = new Set();
  const log = [];
  const state = { lastAccessToken: null, lastRefreshToken: null };
  let origin = '';

  const send = (res, status, body, headers = {}) => {
    const text = body === undefined ? '' : JSON.stringify(body);
    res.writeHead(status, { 'content-type': 'application/json', ...headers });
    res.end(text);
  };
  const readBody = (req) => new Promise((resolve) => {
    const chunks = [];
    req.on('data', (chunk) => chunks.push(chunk));
    req.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
  });
  const issue = (clientId, scope, resource) => {
    const at = 'at-' + rand();
    const rt = 'rt-' + rand();
    access.set(at, { expiresAt: Date.now() + 3600_000, revoked: false });
    refresh.set(rt, { clientId, scope, resource, used: false });
    state.lastAccessToken = at;
    state.lastRefreshToken = rt;
    return { access_token: at, token_type: 'Bearer', expires_in: 3600, refresh_token: rt, scope };
  };

  const server = createServer(async (req, res) => {
    const url = new URL(req.url, origin || 'http://127.0.0.1');
    const body = await readBody(req);
    log.push({ method: req.method, path: url.pathname, authorization: req.headers.authorization ?? null });
    const form = req.headers['content-type']?.startsWith('application/x-www-form-urlencoded') ? Object.fromEntries(new URLSearchParams(body)) : {};

    if (url.pathname.startsWith('/.well-known/oauth-protected-resource')) {
      return send(res, 200, { resource: `${origin}/mcp`, authorization_servers: [origin], bearer_methods_supported: ['header'] });
    }
    if (url.pathname === '/.well-known/oauth-authorization-server' || url.pathname === '/.well-known/openid-configuration') {
      return send(res, 200, {
        issuer: origin,
        authorization_endpoint: `${origin}/authorize`,
        token_endpoint: `${origin}/token`,
        registration_endpoint: `${origin}/register`,
        revocation_endpoint: `${origin}/revoke`,
        response_types_supported: ['code'],
        grant_types_supported: ['authorization_code', 'refresh_token'],
        code_challenge_methods_supported: ['S256'],
        token_endpoint_auth_methods_supported: ['none']
      });
    }
    if (url.pathname === '/register') {
      const id = 'dyn-' + rand();
      clients.add(id);
      return send(res, 201, { client_id: id, token_endpoint_auth_method: 'none' });
    }
    if (url.pathname === '/authorize') {
      const q = url.searchParams;
      if (!clients.has(q.get('client_id')) || q.get('code_challenge_method') !== 'S256' || !q.get('code_challenge')) {
        return send(res, 400, { error: 'invalid_request' });
      }
      const code = 'code-' + rand();
      codes.set(code, { challenge: q.get('code_challenge'), redirect: q.get('redirect_uri'), clientId: q.get('client_id'), resource: q.get('resource'), scope: q.get('scope') });
      const back = new URL(q.get('redirect_uri'));
      back.searchParams.set('code', code);
      back.searchParams.set('state', q.get('state'));
      res.writeHead(302, { location: back.toString() });
      return res.end();
    }
    if (url.pathname === '/token') {
      if (form.grant_type === 'authorization_code') {
        const issued = codes.get(form.code);
        codes.delete(form.code);
        const verified = issued && b64url(createHash('sha256').update(form.code_verifier ?? '').digest()) === issued.challenge
          && form.redirect_uri === issued.redirect && form.client_id === issued.clientId && form.resource === issued.resource;
        return verified ? send(res, 200, issue(issued.clientId, issued.scope, issued.resource)) : send(res, 400, { error: 'invalid_grant' });
      }
      if (form.grant_type === 'refresh_token') {
        const grant = refresh.get(form.refresh_token);
        if (!grant || grant.used) return send(res, 400, { error: 'invalid_grant' });
        grant.used = true;
        return send(res, 200, issue(grant.clientId, grant.scope, grant.resource));
      }
      return send(res, 400, { error: 'unsupported_grant_type' });
    }
    if (url.pathname === '/revoke') {
      for (const map of [access, refresh]) {
        const entry = map.get(form.token);
        if (entry) entry.revoked = true;
      }
      res.writeHead(200);
      return res.end();
    }
    if (url.pathname === '/mcp') {
      const token = (req.headers.authorization ?? '').replace(/^Bearer /i, '');
      const issued = access.get(token);
      if (!issued || issued.revoked || issued.expiresAt <= Date.now()) {
        return send(res, 401, undefined, { 'www-authenticate': `Bearer resource_metadata="${origin}/.well-known/oauth-protected-resource/mcp"` });
      }
      const rpc = body ? JSON.parse(body) : null;
      const ok = (result) => send(res, 200, { jsonrpc: '2.0', id: rpc.id, result });
      if (!rpc || rpc.id === undefined) { res.writeHead(202); return res.end(); }
      if (rpc.method === 'initialize') return ok({ protocolVersion: '2025-06-18', capabilities: {}, serverInfo: { name: 'fake-oauth-mcp', version: '1' } });
      if (rpc.method === 'tools/list') return ok({ tools: [{ name: 'echo', description: 'Echoes', inputSchema: { type: 'object' } }] });
      if (rpc.method === 'tools/call') return ok({ content: [{ type: 'text', text: `echo:${rpc.params?.arguments?.text ?? ''}` }], isError: false });
      return ok({});
    }
    return send(res, 404, { error: 'not_found' });
  });

  await new Promise((resolve) => server.listen(port, bind, resolve));
  origin = `http://${host.includes(':') ? `[${host}]` : host}:${server.address().port}`;
  return {
    origin,
    mcpUrl: `${origin}/mcp`,
    host,
    log,
    state,
    count: (path) => log.filter((entry) => entry.path === path).length,
    close: () => new Promise((resolve) => server.close(resolve))
  };
}
