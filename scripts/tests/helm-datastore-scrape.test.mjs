// Source-level checks of the datastore scrape sources of the l4ri-app chart and of the Compose overlay (no Helm and no Docker needed; Helm
// renders the chart for real in scripts/validate-l4ri-app.sh, which has not run where this was written): the Qdrant job and how the API key
// reaches Prometheus (a mounted file, never a value), the optional MongoDB exporter and its monitoring user, the values, the validation,
// the template structure, and the Compose equivalents.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const read = (path) => readFileSync(join(root, path), 'utf8').replace(/\r\n/g, '\n');

const values = read('helm/l4ri-app/values.yaml');
const prometheus = read('helm/l4ri-app/templates/obs-prometheus.yaml');
const exporters = read('helm/l4ri-app/templates/obs-exporters.yaml');
const storesPolicy = read('helm/l4ri-app/templates/stores-networkpolicy.yaml');
const mongodb = read('helm/l4ri-app/templates/stores-mongodb.yaml');
const apiDeployment = read('helm/l4ri-app/templates/api-deployment.yaml');
const helpers = read('helm/l4ri-app/templates/_observability.tpl');
const validation = read('helm/l4ri-app/templates/api-contract-validation.yaml');
const chartInit = read('helm/l4ri-app/files/mongodb-init-users.js');
const composeInit = read('Lari/Lari.AI.Api/mongo/init-users.js');
const composeObservability = read('Lari/Lari.AI.Api/compose.observability.yaml');
const prometheusConfig = read('Lari/Lari.AI.Api/observability/prometheus.yml');

/** Template blocks must close: every if, range, with and define has an end (comments and strings are removed first). */
function blocksBalance(text) {
  const stripped = text.replace(/\{\{-?\s*\/\*[\s\S]*?\*\/\s*-?\}\}/g, '');
  let depth = 0;
  for (const action of stripped.matchAll(/\{\{-?\s*([a-z]+)\b(?:"[^"]*"|[^}"])*?-?\}\}/g)) {
    if (['if', 'range', 'with', 'define'].includes(action[1])) depth += 1;
    else if (action[1] === 'end') depth -= 1;
    assert.ok(depth >= 0, 'an end without a block');
  }
  return depth;
}

test('the changed templates have balanced blocks', () => {
  for (const [name, text] of Object.entries({ prometheus, exporters, storesPolicy, mongodb, apiDeployment, helpers, validation })) {
    assert.equal(blocksBalance(text), 0, `${name}: unbalanced template blocks`);
  }
});

test('Qdrant: the job reads the API key from a file that is one item of the existing Secret, never a value', () => {
  assert.match(prometheus, /- job_name: qdrant\n\s+metrics_path: \/metrics\n/);
  assert.match(prometheus, /http_headers:\n\s+api-key:\n\s+files:\n\s+- \/etc\/prometheus-qdrant\/api-key/);
  assert.match(prometheus, /secretName: \{\{ include "l4ri-app\.qdrant\.authSecretName" \. \}\}/);
  assert.match(prometheus, /items:\n\s+- key: \{\{ \.Values\.qdrant\.auth\.apiKeyKey \| quote \}\}\n\s+path: api-key/);
  assert.doesNotMatch(prometheus, /b64dec|randAlphaNum|lookup/, 'the template reads no secret value');
  assert.match(prometheus, /\$qdrantAuth := and \$qdrant \(include "l4ri-app\.qdrant\.authEnabled" \.\)/, 'the key is wired only when Qdrant requires one');
  assert.match(helpers, /define "l4ri-app\.obs\.qdrantScrape\.enabled"[\s\S]*?qdrantScrape\.enabled \(include "l4ri-app\.qdrant\.internal" \.\)/, 'only the bundled Qdrant is scraped');
});

test('Qdrant: the NetworkPolicy admits Prometheus on 6333 only with the scrape, next to the API on 6334', () => {
  const qdrant = storesPolicy.slice(0, storesPolicy.indexOf('{{- if include "l4ri-app.neo4j.internal" . }}'));
  assert.match(qdrant, /port: 6334/);
  assert.match(qdrant, /\{\{- if include "l4ri-app\.obs\.qdrantScrape\.enabled" \. \}\}[\s\S]*?"component" "prometheus"[\s\S]*?port: 6333[\s\S]*?\{\{- end \}\}/);
});

test('MongoDB exporter: off by default, pinned image, one pod, hardened, the password from the Secret and not on the command line', () => {
  assert.match(values, /\n {2}exporters:\n(?: {4}#.*\n)* {4}mongodb:\n {6}enabled: false\n/);
  assert.match(values, /repository: percona\/mongodb_exporter\n\s+tag: 0\.43\.1\n/);
  assert.match(exporters, /replicas: 1/);
  assert.match(exporters, /readOnlyRootFilesystem|containerSecurityContext/);
  assert.match(exporters, /- name: MONGO_MONITOR_PASSWORD\n\s+valueFrom:\n\s+secretKeyRef:/);
  assert.match(exporters, /- name: MONGODB_URI\n\s+value: "mongodb:\/\/lari_monitor:\$\(MONGO_MONITOR_PASSWORD\)@/);
  assert.doesNotMatch(exporters, /--mongodb\.uri/, 'the URI (with the password) is an environment variable, not an argument');
  assert.match(exporters, /--collector\.diagnosticdata/);
  assert.match(exporters, /tlsCAFile=\{\{ include "l4ri-app\.mongodb\.caPath" \. \}\}/, 'over TLS with the CA only');
  assert.match(prometheus, /job_name: mongodb-exporter[\s\S]*?:9216/);
  assert.match(storesPolicy, /obs\.mongoExporter\.enabled[\s\S]*?"component" "mongodb-exporter"/, 'the MongoDB policy admits the exporter');
});

test('MongoDB exporter: the monitoring user exists only with the exporter, from the same Secret and the same init script', () => {
  assert.match(values, /monitorPasswordKey: monitor-password/);
  assert.match(mongodb, /\$withMonitor := or \(include "l4ri-app\.obs\.mongoExporter\.enabled" \.\)/);
  assert.match(mongodb, /\{\{- if \$withMonitor \}\}\n\s+\{\{ \.Values\.mongodb\.auth\.monitorPasswordKey \}\}:/);
  assert.match(apiDeployment, /- name: MONGO_MONITOR_PASSWORD[\s\S]*?optional: true/, 'the init container tolerates a Secret without the key');
  for (const [name, text] of [['chart', chartInit], ['compose', composeInit]]) {
    assert.match(text, /if \(env\.MONGO_MONITOR_PASSWORD\) \{\n\s+ensureUser\("admin", monitorUser, env\.MONGO_MONITOR_PASSWORD, \[\{ role: "clusterMonitor", db: "admin" \}\]\);\n\}/, `${name} init script`);
    assert.doesNotMatch(text, /required\("MONGO_MONITOR_PASSWORD"\)/, `${name}: the monitoring user is optional`);
  }
  assert.equal(chartInit, composeInit, 'the chart and Compose share one init script');
});

test('MongoDB exporter: the render fails without Prometheus, without the bundled MongoDB, or with a moving tag', () => {
  for (const message of [/mongodb\.enabled needs the bundled Prometheus/, /mongodb\.enabled needs the bundled MongoDB/, /mongodb\.image\.tag must be a pinned version tag/]) {
    assert.match(validation, message);
  }
});

test('Compose: Prometheus scrapes Qdrant on the internal stores network and the exporter is an opt-in profile', () => {
  assert.match(prometheusConfig, /- job_name: qdrant\n\s+metrics_path: \/metrics\n\s+dns_sd_configs:\n\s+- names: \[qdrant\]\n\s+type: A\n\s+port: 6333/);
  assert.match(prometheusConfig, /- job_name: mongodb-exporter\n\s+dns_sd_configs:\n\s+- names: \[mongo-exporter\]\n\s+type: A\n\s+port: 9216/);
  assert.match(composeObservability, /\n {2}prometheus:\n[\s\S]*?networks:\n {6}- default\n(?: {6}#.*\n)? {6}- stores\n/, 'Prometheus joins the internal stores network');
  assert.match(composeObservability, /\n {2}mongo-exporter:\n[\s\S]*?profiles:\n {6}- mongo-exporter\n/);
  assert.match(composeObservability, /MONGODB_URI: mongodb:\/\/lari_monitor:\$\{MONGO_MONITOR_PASSWORD:-\}@mongo:27017/, 'the password comes from the environment, optional so inactive profiles interpolate');
  assert.doesNotMatch(composeObservability, /lari_monitor:[A-Za-z0-9]{8,}/, 'no literal password');
  assert.match(read('Lari/Lari.AI.Api/compose.yaml'), /MONGO_MONITOR_PASSWORD: \$\{MONGO_MONITOR_PASSWORD:-\}/, 'mongo-init creates the user only with a password');
});
