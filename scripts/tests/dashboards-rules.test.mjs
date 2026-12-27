// The alert rules, the recording rules and how Compose and the chart load them. Node only (no promtool, no helm).
// promtool and helm are not run here: `promtool check rules` and `promtool test rules` are part of the throwaway-stack acceptance.
import assert from 'node:assert/strict';
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { alertDefinitions, alertsFor, alertsFile, checkRuleExpressions, compareFiles, lintAlerts, recordingGroups, renderAlerts, renderMarkdown, renderRecording, rulesFile } from '../observability/dashboards/rules.mjs';
import { loadInventory } from '../observability/dashboards/lib/promql.mjs';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const read = (...parts) => readFileSync(join(root, ...parts), 'utf8').replace(/\r\n/g, '\n');
const inventory = loadInventory();

test('the committed rule files are exactly what the generator writes', () => {
  assert.deepEqual(compareFiles(undefined), []);
});

test('the alert definitions pass the lint and every expression passes the metric and label check', () => {
  assert.deepEqual(lintAlerts(alertDefinitions), []);
  assert.deepEqual(checkRuleExpressions({ inventory }), []);
  assert.equal(alertDefinitions.length, 39, "the spec lists 22 rules in section 6 plus the four access cache rules, the memory graph rules and the memory retrieval rules");
});

test('the lint rejects a rule without a duration, severity, summary or runbook, a duplicate and a name without the prefix', () => {
  const rule = { group: 'g', alert: 'LariOne', severity: 'warning', expr: 'up == 0', for: '5m', summary: 'Something is down', runbook: 'Look at the dashboard and the logs of the component.' };
  assert.deepEqual(lintAlerts([rule]), []);
  assert.deepEqual(lintAlerts([{ ...rule, immediate: true, for: undefined }]), []);
  const has = (rules, text) => assert.ok(lintAlerts(rules).some((error) => error.includes(text)), `${text} in ${JSON.stringify(lintAlerts(rules))}`);
  has([{ ...rule, for: undefined }], 'needs a for duration');
  has([{ ...rule, severity: 'page' }], 'severity');
  has([{ ...rule, summary: '' }], 'summary');
  has([{ ...rule, runbook: 'short' }], 'runbook');
  has([rule, rule], 'duplicate');
  has([{ ...rule, alert: 'Other' }], 'start with Lari');
});

test('gating: an alert is generated only when its metrics exist, and flipping the inventory or enabling a source brings it back', () => {
  // The rule file is built with the dashboard sources, which include the opt-in kubelet and kube-state-metrics: all 39 rules are generated.
  // A build without those two sources drops exactly the two infrastructure rules that read them.
  const { generated, skipped } = alertsFor({ inventory });
  assert.equal(generated.length, 39);
  assert.deepEqual(skipped, []);
  assert.deepEqual(alertsFor({ inventory, sources: inventory.doc.defaultSources.filter((source) => source !== 'kubelet' && source !== 'kube-state-metrics') }).skipped.map((rule) => rule.alert).sort(), ['LariContainerRestarting', 'LariVolumeNearlyFull']);
  assert.ok(generated.some((rule) => rule.alert === 'LariApprovalOrActionStuck'), 'the approval and background action gauge exists');
  assert.ok(generated.some((rule) => rule.alert === 'LariDependencyDown'), 'the dependency gauge exists');
  const unbuilt = loadInventory();
  unbuilt.byName.get('lari_background_actions_oldest_pending_age_seconds').status = 'specced';
  assert.ok(alertsFor({ inventory: unbuilt }).skipped.some((rule) => rule.alert === 'LariApprovalOrActionStuck'), 'a metric that is not built drops its alert');
  const missing = loadInventory();
  missing.byName.get('lari_dependency_up').status = 'missing';
  missing.byName.get('lari_dependency_up').spec = 'dependency-health-metrics';
  assert.ok(alertsFor({ inventory: missing }).skipped.some((rule) => rule.alert === 'LariDependencyDown'), 'a metric that is missing drops its alert');
  missing.byName.get('lari_dependency_up').status = 'exists';
  assert.ok(alertsFor({ inventory: missing }).generated.some((rule) => rule.alert === 'LariDependencyDown'), 'and a flipped entry brings it back');
  const withSources = alertsFor({ inventory, sources: [...inventory.doc.defaultSources, 'kubelet', 'kube-state-metrics'] });
  assert.ok(withSources.generated.some((rule) => rule.alert === 'LariContainerRestarting') && withSources.generated.some((rule) => rule.alert === 'LariVolumeNearlyFull'));
  const text = renderAlerts({ inventory });
  assert.equal((text.match(/- alert: /g) ?? []).length, 39);
  assert.ok(text.includes('LariDependencyDown'));
});

test('the rendered alerts keep the Prometheus label templates, one severity each, and a duration except the documented immediate rules', () => {
  const text = read('helm', 'l4ri-app', 'files', 'observability', 'alerts', 'lari-alerts.yaml');
  assert.ok(text.includes('{{ $labels.service }}'));
  const blocks = text.split('      - alert: ').slice(1);
  assert.equal(blocks.length, 39);
  for (const block of blocks) {
    const name = block.split('\n')[0];
    assert.match(block, /severity: (info|warning|critical)\n/, name);
    assert.match(block, /summary: '/, name);
    assert.match(block, /runbook: '/, name);
    const immediate = alertDefinitions.find((rule) => rule.alert === name).immediate;
    assert.equal(/\n {8}for: \d+[mh]\n/.test(block), !immediate, `${name}: for`);
  }
  assert.deepEqual(alertDefinitions.filter((rule) => rule.immediate).map((rule) => rule.alert).sort(), ['LariAccessCacheInvalidationFailing', 'LariAccessCacheTamper', 'LariBudgetExceededBurst', 'LariBudgetHoldFallbackDurable', 'LariBudgetHoldFallbackLocal', 'LariContainerOomKilled', 'LariContainerRestarting', 'LariLedgerRowLost', 'LariRagIngestFailing', 'LariRedactionFailing']);
});

test('the recording rules are the series the Rightsizing dashboard reads, with the spec names', () => {
  const names = recordingGroups.flatMap((group) => group.rules.map((rule) => rule.record));
  assert.deepEqual(names, ['lari:container_cpu_cores:rate5m', 'lari:container_memory_working_set_bytes:sum', 'lari:container_cpu_limit_cores', 'lari:container_memory_limit_bytes', 'lari:container_cpu_throttled:ratio5m', 'lari:container_cpu_request_cores', 'lari:container_memory_request_bytes']);
  assert.equal(recordingGroups[0].name, 'lari-rightsizing');
  assert.equal(recordingGroups[0].interval, '1m');
  assert.ok(renderRecording().includes('interval: 1m'));
  assert.ok(existsSync(rulesFile) && existsSync(alertsFile));
});

test('the chart: recording rules are always loaded, alert rules only with observability.alerts.enabled, files are read with .Files and never with tpl, Redis alerts stay in the template', () => {
  const rules = read('helm', 'l4ri-app', 'templates', 'obs-alert-rules.yaml');
  const prometheus = read('helm', 'l4ri-app', 'templates', 'obs-prometheus.yaml');
  const template = read('helm', 'l4ri-app', 'templates', '_observability.tpl');
  assert.ok(rules.includes('.Files.Glob "files/observability/rules/*.yaml"'));
  assert.match(rules, /if \.Values\.observability\.alerts\.enabled \}\}\n {2}\{\{- \(\.Files\.Glob "files\/observability\/alerts\/\*\.yaml"\)\.AsConfig/);
  assert.ok(!/\btpl\b/.test(rules.replace(/\{\{-? \/\*[\s\S]*?\*\/ -?\}\}/g, '')), 'the rule files are never templated');
  assert.ok(rules.includes('l4ri-app.obs.redisAlertGroups'));
  assert.equal((template.match(/- alert: /g) ?? []).length, 5, 'the five Redis rules');
  assert.ok(prometheus.includes('rule_files:') && !/if \.Values\.observability\.alerts\.enabled[^\n]*\n\s+rule_files/.test(prometheus), 'rule_files no longer depends on the alerts switch');
  assert.ok(prometheus.includes('mountPath: /etc/prometheus-rules') && prometheus.includes('optional: true'));
  assert.ok(prometheus.includes('checksum/rules'), 'a change of a rule file restarts Prometheus');
  const redisNames = [...template.matchAll(/- alert: (\w+)/g)].map((match) => match[1]);
  for (const rule of alertDefinitions) assert.ok(!redisNames.includes(rule.alert), `${rule.alert} would duplicate a Redis rule`);
});

test('Compose: recording rules are mounted, the alert directory is an empty one unless LARI_ALERT_RULES_DIR is set, and the provider deletes dashboards that left the package', () => {
  const compose = read('Lari', 'Lari.AI.Api', 'compose.observability.yaml');
  const prometheus = read('Lari', 'Lari.AI.Api', 'observability', 'prometheus.yml');
  assert.ok(compose.includes('files/observability/rules:/etc/prometheus-rules:ro'));
  assert.ok(compose.includes('${LARI_ALERT_RULES_DIR:-./observability/alerts-off}:/etc/prometheus-alerts:ro'));
  assert.ok(prometheus.includes('/etc/prometheus-rules/*.yaml') && prometheus.includes('/etc/prometheus-alerts/*.yaml'));
  const off = readdirSync(join(root, 'Lari', 'Lari.AI.Api', 'observability', 'alerts-off'));
  assert.deepEqual(off.filter((name) => name.endsWith('.yaml') || name.endsWith('.yml')), [], 'the default alert directory holds no rule file');
  assert.ok(!compose.includes('files/observability/alerts:/etc/prometheus-rules'), 'the alert files are not mounted into the always-loaded directory');
  const provider = read('helm', 'l4ri-app', 'files', 'observability', 'grafana', 'dashboards.yaml');
  assert.match(provider, /^ {4}disableDeletion: false$/m);
  assert.ok(!/disableDeletion: true/.test(provider));
});

test('docs/operations/alerts.md names every alert definition and the way to switch them on', () => {
  const page = join(root, 'docs', 'operations', 'alerts.md');
  assert.ok(existsSync(page), 'docs/operations/alerts.md exists');
  const text = read('docs', 'operations', 'alerts.md');
  for (const rule of alertDefinitions) assert.ok(text.includes(`\`${rule.alert}\``), `${rule.alert} is documented`);
  for (const word of ['observability.alerts.enabled', 'LARI_ALERT_RULES_DIR', 'Alertmanager']) assert.ok(text.includes(word), word);
  assert.ok(renderMarkdown({ inventory }).includes('LariApiDown'));
});
