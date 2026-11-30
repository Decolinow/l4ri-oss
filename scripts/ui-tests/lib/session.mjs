// A browser context for one scenario: viewport, colour scheme, locale, a signed-in token (the app keeps it in sessionStorage, so it is set before
// the first script runs; no login form and no login rate-limit cost), the collector of console and network noise, and the trace.
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { Collector } from './collector.mjs';
import { VIEWPORTS } from './checks.mjs';

export const TOKEN_KEY = 'lari.access_token';
export const TENANT_KEY = 'lari.tenant';
export const THEME_KEY = 'lari.theme-mode';

/** The expiry (ms since the epoch) of a JWT, or 0 when it cannot be read. */
export function tokenExpiry(token) {
  try {
    const payload = JSON.parse(Buffer.from(String(token).split('.')[1], 'base64url').toString('utf8'));
    return Number(payload.exp) * 1000 || 0;
  } catch {
    return 0;
  }
}

/** A token that is still good for at least a minute: the one the client holds, or a fresh login. */
export async function freshToken(client, tenant) {
  let token = await client.login(tenant);
  if (tokenExpiry(token) - Date.now() < 60_000) token = await client.login(tenant, { force: true });
  return token;
}

export class UiSession {
  /**
   * @param {{ browser: object, baseUrl: string, tenant: string, token?: string|null, viewport?: string|{width:number,height:number}, theme?: 'light'|'dark', locale?: string, timezone?: string, traceDir?: string }} options
   */
  static async open(options) {
    const { browser, baseUrl, tenant, token = null, viewport = 'desktop', theme = 'light', locale = 'en-US', timezone = 'UTC' } = options;
    const size = typeof viewport === 'string' ? VIEWPORTS[viewport] : viewport;
    const context = await browser.newContext({ viewport: size, colorScheme: theme, locale, timezoneId: timezone, deviceScaleFactor: 1, hasTouch: size.width < 768, acceptDownloads: false });
    context.setDefaultTimeout(15_000);
    // The theme is an explicit setting of the app: pin it so a run does not depend on the system scheme of the machine.
    await context.addInitScript(([themeKey, value]) => { try { localStorage.setItem(themeKey, value); } catch { /* storage may be blocked */ } }, [THEME_KEY, theme]);
    if (token) await context.addInitScript(([tokenKey, tenantKey, tokenValue, tenantValue]) => { try { sessionStorage.setItem(tokenKey, tokenValue); sessionStorage.setItem(tenantKey, tenantValue); } catch { /* storage may be blocked */ } }, [TOKEN_KEY, TENANT_KEY, token, tenant]);
    await context.tracing.start({ screenshots: true, snapshots: true, sources: false });
    const page = await context.newPage();
    const collector = new Collector();
    collector.attach(page);
    const session = new UiSession(context, page, collector, baseUrl);
    context.on('page', (extra) => { collector.attach(extra); });
    return session;
  }

  constructor(context, page, collector, baseUrl) {
    this.context = context;
    this.page = page;
    this.collector = collector;
    this.baseUrl = baseUrl.replace(/\/+$/, '');
  }

  url(path = '/') {
    return `${this.baseUrl}${path.startsWith('/') ? path : `/${path}`}`;
  }

  async screenshot(file) {
    mkdirSync(join(file, '..'), { recursive: true });
    await this.page.screenshot({ path: file, fullPage: false }).catch(() => {});
    return file;
  }

  /** Stops the trace: written to `file` when given (a failed scenario), dropped otherwise. */
  async close({ traceFile = null } = {}) {
    try {
      if (traceFile) {
        mkdirSync(join(traceFile, '..'), { recursive: true });
        await this.context.tracing.stop({ path: traceFile });
      } else {
        await this.context.tracing.stop();
      }
    } catch { /* the context may already be closed */ }
    await this.context.close().catch(() => {});
  }
}
