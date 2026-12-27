// HTTP client of the harness: login with a cached token, one re-login on 401, pacing of the rate-limited routes
// (login 10/min per IP, POST /api/lari/runs 30/min per user) and back-off on 429. Built-ins only.
import { freshCode } from './totp.mjs';
import { redactor, sleep } from './util.mjs';

export class ApiError extends Error {
  constructor(message, response) {
    super(message);
    this.name = 'ApiError';
    this.response = response;
  }
}

export class ApiClient {
  /**
   * @param {{ url: string, tenant: string, user: string, password: string }} options
   */
  constructor({ url, tenant, user, password }) {
    this.url = url.replace(/\/+$/, '');
    this.tenant = tenant;
    this.user = user;
    this.password = password;
    redactor.add(password);
    this.tokens = new Map();
    this.loginTimes = [];
    this.lastRunCreate = 0;
    this.requests = 0;
  }

  /** Logs in (or returns the cached token) for a tenant; the account is the harness user unless given. */
  async login(tenantId = this.tenant, { user = this.user, password = this.password, force = false } = {}) {
    const key = `${tenantId}|${user}`;
    if (!force && this.tokens.has(key)) return this.tokens.get(key);
    // 10 logins per minute per address: wait for room in the sliding window instead of tripping the limiter.
    const now = Date.now();
    this.loginTimes = this.loginTimes.filter((time) => now - time < 60_000);
    if (this.loginTimes.length >= 8) await sleep(60_000 - (now - this.loginTimes[0]) + 250);
    this.loginTimes.push(Date.now());
    let response;
    // Another process on the same address may use the limit too: back off on 429 like every other route.
    for (let attempt = 0; attempt < 6; attempt++) {
      response = await this.#fetch('POST', '/api/auth/login', { body: { tenantId, identifier: user, password } }, null);
      if (response.status !== 429) break;
      await sleep(Math.min((Number(response.headers.get('retry-after')) || 12) * 1000 + 250, 65_000));
    }
    // A test administrator with a second factor: answer the challenge with its own enrolled secret, harness user only.
    const secret = process.env.LARI_TEST_TOTP_SECRET;
    if (response.json?.mfaRequired === true && secret && user === this.user) {
      redactor.add(secret);
      const code = await freshCode(secret);
      response = await this.#fetch('POST', '/api/auth/mfa/verify', { body: { mfaChallengeCode: response.json.mfaChallengeCode, code } }, null);
    }
    if (response.status !== 200 || !response.json?.accessToken) {
      throw new ApiError(`Login as '${user}' in tenant '${tenantId}' failed with HTTP ${response.status}: ${summarize(response)}`, response);
    }
    redactor.add(response.json.accessToken);
    this.tokens.set(key, response.json.accessToken);
    return response.json.accessToken;
  }

  async #fetch(method, path, { body, form, headers = {}, timeoutMs = 120_000 } = {}, token = null) {
    const init = { method, headers: { Accept: 'application/json', ...headers }, signal: AbortSignal.timeout(timeoutMs) };
    if (token) init.headers.Authorization = `Bearer ${token}`;
    if (form) {
      init.body = form;
    } else if (body !== undefined) {
      init.headers['Content-Type'] = 'application/json';
      init.body = typeof body === 'string' ? body : JSON.stringify(body);
    }
    this.requests++;
    const started = Date.now();
    let res;
    try {
      res = await fetch(this.url + path, init);
    } catch (error) {
      throw new ApiError(`${method} ${path} could not be sent: ${error.cause?.code ?? error.message}`, { status: 0 });
    }
    const text = await res.text();
    let json;
    try {
      json = text ? JSON.parse(text) : undefined;
    } catch {
      json = undefined;
    }
    return { status: res.status, ok: res.ok, json, text, headers: res.headers, ms: Date.now() - started };
  }

  /**
   * Sends a request as the harness user (or `as`, a tenant token key) and returns { status, ok, json, text }.
   * `expect` (a status or an array of statuses) turns any other status into an ApiError.
   */
  async request(method, path, options = {}) {
    const { expect, token: explicitToken, tenant = this.tenant, auth = true } = options;
    if (method === 'POST' && path.startsWith('/api/lari/runs') && !path.includes('/approvals')) await this.#paceRuns();
    let token = auth ? (explicitToken ?? (await this.login(tenant))) : null;
    let response;
    for (let attempt = 0; attempt < 6; attempt++) {
      response = await this.#fetch(method, path, options, token);
      if (response.status === 401 && auth && !explicitToken && attempt === 0) {
        token = await this.login(tenant, { force: true });
        continue;
      }
      if (response.status === 429 && options.retry429 !== false) {
        const wait = Number(response.headers.get('retry-after')) * 1000 || 2_000 * (attempt + 1);
        await sleep(Math.min(wait + 250, 65_000));
        continue;
      }
      break;
    }
    if (expect !== undefined) {
      const allowed = Array.isArray(expect) ? expect : [expect];
      if (!allowed.includes(response.status)) {
        throw new ApiError(`${method} ${path} answered HTTP ${response.status} (expected ${allowed.join(' or ')}): ${summarize(response)}`, response);
      }
    }
    return response;
  }

  get = (path, options) => this.request('GET', path, options);
  post = (path, body, options) => this.request('POST', path, { ...options, body });
  put = (path, body, options) => this.request('PUT', path, { ...options, body });
  patch = (path, body, options) => this.request('PATCH', path, { ...options, body });
  del = (path, options) => this.request('DELETE', path, options);

  /** POST /api/lari/runs is limited to 30 per minute per user: keep at least 2.2 seconds between two. */
  async #paceRuns() {
    const wait = this.lastRunCreate + 2_200 - Date.now();
    this.lastRunCreate = Date.now() + Math.max(0, wait);
    if (wait > 0) await sleep(wait);
  }
}

function summarize(response) {
  const body = response.json?.message ?? response.json?.detail ?? response.json?.title ?? response.text ?? '';
  return String(body).slice(0, 300);
}
