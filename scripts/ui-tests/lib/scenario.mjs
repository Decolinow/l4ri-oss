// The object a UI scenario works with: the assertion API of the API harness (check, must, skip, skipCheck, note, addEvidence) plus the
// browser: `open` starts a signed-in (or anonymous) browser context, `allow` declares noise that is expected, `known` records a known product
// state that is reported but is not a failure, and `finalize` turns whatever the pages logged on their own into checks.
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { Scenario } from '../../real-tests/lib/report.mjs';
import { UiSession, freshToken } from './session.mjs';
import { inlineErrors } from './ui.mjs';

const KINDS = { console: 'console errors', pageErrors: 'uncaught page errors', server: 'HTTP 5xx answers', requestFailures: 'failed requests' };

export class UiScenario extends Scenario {
  constructor(def, ctx) {
    super(def, ctx);
    this.sessions = [];
    this.allowances = [];
    this.knowns = [];
    this.artifacts = [];
    this.pendingShots = [];
    this.defects = [];
  }

  /** A failed check photographs the page at that moment (the screenshot at the end of a scenario shows whatever came after it). */
  check(name, condition, detail) {
    const ok = super.check(name, condition, detail);
    if (!ok && this.session && this.pendingShots.length < 3) {
      const shot = `screenshots/${String(this.def.id).replace(/[^a-z0-9._-]/gi, '_')}-failure-${this.pendingShots.length + 1}.png`;
      this.pendingShots.push({ shot, name, promise: this.session.page.screenshot({ type: 'png' }).catch(() => null) });
    }
    return ok;
  }

  get page() {
    return this.session?.page;
  }

  get session() {
    return this.sessions[this.sessions.length - 1]?.session;
  }

  /** Starts a browser context. Signed in as the harness user unless `token: null` (the sign-in scenarios) or another token is given. */
  async open({ viewport = 'desktop', theme = 'light', locale = this.ctx.uiLocale ?? 'en-US', timezone = 'UTC', token, label } = {}) {
    const { ui } = this.ctx;
    const tokenValue = token === undefined ? await freshToken(ui.client, ui.tenant) : token;
    const session = await UiSession.open({ browser: ui.browser, baseUrl: ui.baseUrl, tenant: ui.tenant, token: tokenValue, viewport, theme, locale, timezone });
    for (const entry of this.allowances) session.collector.allow(entry.kind, entry.rule, entry.reason);
    const name = label ?? `${typeof viewport === 'string' ? viewport : `${viewport.width}x${viewport.height}`}-${theme}`;
    this.sessions.push({ session, name });
    return session;
  }

  /** Declares a console message, uncaught error, 5xx or failed request this scenario expects (and why); it is listed in the report, not failed. */
  allow(kind, rule, reason) {
    this.allowances.push({ kind, rule, reason });
    for (const { session } of this.sessions) session.collector.allow(kind, rule, reason);
  }

  /**
   * A check on behaviour that is a product defect found by these tests and not fixed yet: it passes when the product is right; when it is not, the
   * scenario stays green, the check is recorded with the status `defect` and the report lists it under the product defects (with `--strict-defects` it fails).
   */
  defect(id, name, condition, detail) {
    if (condition) return this.check(name, true);
    const text = `${id}: ${name}${detail === undefined ? '' : ` (${String(detail).slice(0, 300)})`}`;
    if (this.ctx.ui.strictDefects) return this.check(name, false, detail);
    this.checks.push({ name: `DEFECT ${id}: ${name}`, status: 'defect', detail: detail === undefined ? undefined : String(detail).slice(0, 400) });
    this.defects.push(text);
    if (this.session) this.pendingShots.push({ shot: `screenshots/${String(this.def.id).replace(/[^a-z0-9._-]/gi, '_')}-defect-${this.defects.length}.png`, name, promise: this.session.page.screenshot({ type: 'png' }).catch(() => null), always: true });
    return false;
  }

  /** A known state of the product (for example a status card that is red until the next deploy): reported, never a failure. */
  known(text) {
    if (!this.knowns.includes(text)) this.knowns.push(text);
    this.notes.push(`Known: ${text}`);
  }

  /** Fails when the page shows an inline error (alert, toast, field error) right now. */
  async noInlineErrors(label) {
    const errors = await inlineErrors(this.page);
    return this.check(`no inline error is shown${label ? ` (${label})` : ''}`, errors.length === 0, errors.join(' | '));
  }

  /** The checks every scenario gets for free: nothing the pages logged on their own is left over. */
  finalize() {
    for (const { session, name } of this.sessions) {
      const verdict = session.collector.verdict();
      for (const [kind, label] of Object.entries(KINDS)) {
        const failures = verdict.failures[kind];
        this.check(`no ${label} in the browser (${name})`, failures.length === 0, failures.slice(0, 5).map((entry) => `${entry.text}${entry.url ? ` [${entry.url}]` : ''}`).join(' | '));
        for (const entry of verdict.expected[kind]) this.notes.push(`Expected ${label} (${name}): ${String(entry.text).slice(0, 160)}`);
      }
    }
  }

  /** Writes the screenshot of every open page and closes the browser contexts; a failed scenario also keeps its trace. */
  async closeAll({ failed, dir, id }) {
    const safe = String(id).replace(/[^a-z0-9._-]/gi, '_');
    for (const entry of this.pendingShots) {
      const buffer = await entry.promise;
      if (!buffer || !(failed || entry.always)) continue;
      mkdirSync(join(dir, 'screenshots'), { recursive: true });
      writeFileSync(join(dir, entry.shot), buffer);
      this.artifacts.push(entry.shot);
    }
    this.pendingShots = [];
    for (const [index, { session, name }] of this.sessions.entries()) {
      const stem = `${safe}${this.sessions.length > 1 ? `-${index + 1}-${name}` : ''}`;
      const traceFile = failed ? join(dir, 'traces', `${stem}.zip`) : null;
      if (failed) { await session.screenshot(join(dir, 'screenshots', `${stem}.png`)); this.artifacts.push(`screenshots/${stem}.png`); }
      await session.close({ traceFile });
      if (traceFile) this.artifacts.push(`traces/${stem}.zip`);
    }
    this.sessions = [];
  }

  result(status, reason) {
    return { ...super.result(status, reason), known: this.knowns, defects: this.defects, artifacts: this.artifacts };
  }
}
