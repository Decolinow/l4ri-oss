// Collects what a page does behind the user's back: console errors, uncaught page errors, failed requests and 5xx answers. A scenario ends
// as failed when any of them is left after the scenario's own `allow` rules (see checks.mjs) were applied.
import { isNoise, partitionEntries } from './checks.mjs';

export class Collector {
  constructor() {
    this.console = [];
    this.pageErrors = [];
    this.server = [];
    this.requestFailures = [];
    this.rules = { console: [], server: [], pageErrors: [], requestFailures: [] };
    this.reasons = [];
  }

  attach(page) {
    page.on('console', (message) => {
      if (message.type() !== 'error') return;
      const text = message.text();
      if (!isNoise(text)) this.console.push({ text, url: message.location()?.url ?? '', page: page.url() });
    });
    page.on('pageerror', (error) => this.pageErrors.push({ text: String(error?.stack ?? error).slice(0, 600), url: page.url() }));
    page.on('response', (response) => {
      if (response.status() >= 500) this.server.push({ text: `${response.request().method()} ${response.status()}`, status: response.status(), url: response.url(), page: page.url() });
    });
    page.on('requestfailed', (request) => {
      const failure = request.failure()?.errorText ?? '';
      if (!isNoise(failure) && !/websocket/i.test(request.resourceType())) this.requestFailures.push({ text: `${request.method()} ${failure}`, url: request.url(), page: page.url() });
    });
  }

  /** Declares an expected message (a wrong password answers 401 and the browser logs it). `kind` is console, server, pageErrors or requestFailures. */
  allow(kind, rule, reason) {
    this.rules[kind].push(rule);
    this.reasons.push({ kind, rule: String(rule instanceof RegExp ? rule : JSON.stringify(rule, (_key, value) => (value instanceof RegExp ? String(value) : value))), reason });
  }

  /** Everything left over, by kind, plus what was expected. */
  verdict() {
    const result = { failures: {}, expected: {} };
    for (const kind of ['console', 'pageErrors', 'server', 'requestFailures']) {
      const { failures, expected } = partitionEntries(this[kind], this.rules[kind]);
      result.failures[kind] = failures;
      result.expected[kind] = expected;
    }
    return result;
  }

  /** Forgets what was seen so far (between the steps of a scenario that expects noise in one of them). */
  reset() {
    this.console = [];
    this.pageErrors = [];
    this.server = [];
    this.requestFailures = [];
  }
}
