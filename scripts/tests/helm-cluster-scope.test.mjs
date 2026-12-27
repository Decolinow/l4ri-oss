// Source-level checks of what the l4ri-app chart may reach and alert on outside its own release. Helm is not needed;
// scripts/validate-l4ri-app.sh renders the same points.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const read = (path) => readFileSync(join(root, path), 'utf8');
const chart = 'helm/l4ri-app';

test('every container and volume alert is limited to the namespace of the release', () => {
  const alerts = read(`${chart}/files/observability/alerts/lari-alerts.yaml`);
  const selectors = [...alerts.matchAll(/\b((?:container|kube_pod|kubelet_volume)_\w+)(\{[^}]*\})?/g)];
  assert.ok(selectors.length >= 8, `${selectors.length} selectors`);
  for (const [, metric, labels] of selectors) assert.match(labels ?? '', /namespace="__RELEASE_NAMESPACE__"/, metric);
  const template = read(`${chart}/templates/obs-alert-rules.yaml`);
  assert.equal((template.match(/replace "__RELEASE_NAMESPACE__" (\$\.|\.)Release\.Namespace/g) ?? []).length, 2, 'ConfigMap and PrometheusRule');
});

test('the Prometheus ClusterRole only reads through the node proxy', () => {
  const template = read(`${chart}/templates/obs-prometheus.yaml`);
  const role = template.slice(template.indexOf('kind: ClusterRole\n'), template.indexOf('kind: ClusterRoleBinding'));
  assert.match(role, /resources: \["nodes"\]\n\s+verbs: \["get", "list", "watch"\]/);
  assert.match(role, /resources: \["nodes\/proxy"\]\n\s+verbs: \["get"\]/);
  assert.ok(!role.includes('nodes/metrics'));
});
