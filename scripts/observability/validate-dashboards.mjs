#!/usr/bin/env node
// Runs every Prometheus query of the shipped Grafana dashboards against a Prometheus and reports the ones that fail.
//
//   node scripts/observability/validate-dashboards.mjs --url http://127.0.0.1:9090 [--dir helm/l4ri-app/files/observability/grafana/dashboards] [--require-data]
//
// A query "runs" when Prometheus answers status "success" (an empty result is fine: the stack may not have seen that signal yet);
// with --require-data an empty result is reported as a warning so a run that should have produced the metric can be checked.
// Grafana variables are replaced by a fixed value ($__rate_interval, $__interval and the step variable $interval by 1m, $__range and the
// rightsizing window $window by 1h, every other $variable and ${variable:raw} by ".*"). Loki and Tempo targets are skipped. Exit code 1 when any query fails. No dependencies; Node 20 or later.
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const args = process.argv.slice(2);
const option = (name, fallback) => {
  const index = args.indexOf(name);
  return index >= 0 ? args[index + 1] : fallback;
};
const url = (option('--url', 'http://127.0.0.1:9090')).replace(/\/$/, '');
const dir = option('--dir', fileURLToPath(new URL('../../helm/l4ri-app/files/observability/grafana/dashboards', import.meta.url)));
const requireData = args.includes('--require-data');

const substitute = (expr) => expr
  .replaceAll('$__rate_interval', '1m')
  .replaceAll('$__interval', '1m')
  .replaceAll('$__range', '1h')
  .replaceAll('$interval', '1m')
  .replaceAll('$window', '1h')
  .replace(/\$\{[A-Za-z_][A-Za-z0-9_]*(?::[a-z]+)?\}/g, '.*')
  .replace(/\$[A-Za-z_][A-Za-z0-9_]*/g, '.*');

const isPrometheus = (panel, target) => {
  const source = target.datasource ?? panel.datasource;
  return source?.type === 'prometheus' && typeof target.expr === 'string';
};

let total = 0;
let failed = 0;
let empty = 0;
for (const file of readdirSync(dir).filter((name) => name.endsWith('.json')).sort()) {
  const dashboard = JSON.parse(readFileSync(join(dir, file), 'utf8'));
  const panels = (dashboard.panels ?? []).flatMap((panel) => [panel, ...(panel.panels ?? [])]);
  for (const panel of panels) {
    for (const target of panel.targets ?? []) {
      if (!isPrometheus(panel, target)) continue;
      total++;
      const query = substitute(target.expr);
      let verdict = 'ok';
      let detail = '';
      try {
        const response = await fetch(`${url}/api/v1/query?${new URLSearchParams({ query })}`);
        const body = await response.json();
        if (body.status !== 'success') {
          verdict = 'FAIL';
          detail = `${body.errorType ?? response.status}: ${body.error ?? ''}`;
        } else if (requireData && (body.data?.result?.length ?? 0) === 0) {
          verdict = 'empty';
        }
      } catch (error) {
        verdict = 'FAIL';
        detail = String(error?.message ?? error);
      }
      if (verdict === 'FAIL') failed++;
      if (verdict === 'empty') empty++;
      if (verdict !== 'ok') console.log(`${verdict.padEnd(5)} ${file} #${panel.id} "${panel.title}" ${detail}\n      ${query}`);
    }
  }
}

console.log(`${total} Prometheus queries, ${failed} failed${requireData ? `, ${empty} without data` : ''}.`);
process.exit(failed > 0 ? 1 : 0);
