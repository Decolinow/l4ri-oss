// Source-level checks of the optional tail-sampling collector of the l4ri-app chart (no Helm needed; Helm renders it for real in
// scripts/validate-l4ri-app.sh): off by default, the pinned image, the collector configuration and its Helm placeholders, the wiring of
// the API to the collector, the NetworkPolicy rules, the validation messages, and the documentation. The sampling itself is proven on a
// cluster.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const read = (path) => readFileSync(join(root, path), 'utf8').replace(/\r\n/g, '\n');

const values = read('helm/l4ri-app/values.yaml');
const config = read('helm/l4ri-app/files/observability/otel-collector.yaml');
const template = read('helm/l4ri-app/templates/obs-collector.yaml');
const policies = read('helm/l4ri-app/templates/obs-networkpolicy.yaml');
const helpers = read('helm/l4ri-app/templates/_observability.tpl');
const apiConfig = read('helm/l4ri-app/templates/api-configmap.yaml');
const validation = read('helm/l4ri-app/templates/api-contract-validation.yaml');
const validateScript = read('scripts/validate-l4ri-app.sh');
const readme = read('helm/l4ri-app/README.md');
const guide = read('docs/observability/index.md');

// The collector block of values.yaml: from "    collector:" to the next key of the stack's own level or the end of the stack.
const collectorValues = (() => {
  const start = values.indexOf('\n    collector:\n');
  assert.ok(start >= 0, 'values.yaml has observability.stack.collector');
  const rest = values.slice(start + 1);
  const end = rest.search(/\n {2}[A-Za-z]/);
  return rest.slice(0, end);
})();
const scalar = (key) => new RegExp(`^ {6}${key}: (.*?)\\s*(?:#.*)?$`, 'm').exec(collectorValues)?.[1];

// Renders the Helm placeholders of the configuration the way obs-collector.yaml does (tpl with a dict), for the default values.
function renderConfig({ decisionWaitSeconds = 10, maxTraces = 50000, slowThresholdMs = 30000, keepRatio = 0.1, release = 'lari' } = {}) {
  const dict = {
    decisionWaitSeconds,
    maxTraces,
    slowThresholdMs,
    // printf "%.6g" (mulf keepRatio 100)
    samplingPercentage: String(Number((keepRatio * 100).toPrecision(6))),
    tempoEndpoint: `${release}-tempo:4317`
  };
  return config.replace(/\{\{\s*\.(\w+)\s*\}\}/g, (_, name) => {
    assert.ok(name in dict, `the configuration uses an unknown placeholder .${name}`);
    return String(dict[name]);
  });
}

test('the collector is off by default and its image tag is a pinned version', () => {
  assert.equal(scalar('enabled'), 'false');
  const tag = /^ {8}tag: (\S+)/m.exec(collectorValues)?.[1];
  assert.match(tag ?? '', /^\d+\.\d+\.\d+$/, 'the image tag is a version number');
  assert.notEqual(tag, 'latest');
  assert.match(collectorValues, /repository: otel\/opentelemetry-collector-contrib/);
});

test('the default numbers are the specified ones and inside the validated ranges', () => {
  assert.equal(scalar('decisionWaitSeconds'), '10');
  assert.equal(scalar('maxTraces'), '50000');
  assert.equal(scalar('slowThresholdMs'), '30000');
  assert.equal(scalar('keepRatio'), '0.1');
  assert.ok(Number(scalar('decisionWaitSeconds')) >= 1 && Number(scalar('decisionWaitSeconds')) <= 120);
  assert.ok(Number(scalar('maxTraces')) >= 1000 && Number(scalar('maxTraces')) <= 1_000_000);
  assert.ok(Number(scalar('keepRatio')) >= 0 && Number(scalar('keepRatio')) <= 1);
  assert.match(collectorValues, /requests:\n\s+cpu: 50m\n\s+memory: 192Mi\n\s+limits:\n\s+cpu: 500m\n\s+memory: 768Mi/);
});

test('the configuration keeps error traces, slow traces and a fraction of the rest, in the order of the specification', () => {
  const rendered = renderConfig();
  assert.ok(!rendered.includes('{{'), 'every placeholder is filled');
  assert.match(rendered, /tail_sampling:\n\s+decision_wait: 10s\n\s+num_traces: 50000\n\s+policies:/);
  assert.match(rendered, /name: errors\n\s+type: status_code\n\s+status_code:\n\s+status_codes: \[ERROR\]/);
  assert.match(rendered, /name: slow\n\s+type: latency\n\s+latency:\n\s+threshold_ms: 30000/);
  assert.match(rendered, /name: sample\n\s+type: probabilistic\n\s+probabilistic:\n\s+sampling_percentage: 10\n/);
  assert.match(rendered, /memory_limiter:\n\s+check_interval: 1s\n\s+limit_percentage: 80\n\s+spike_limit_percentage: 20/);
  assert.match(rendered, /processors: \[memory_limiter, tail_sampling, batch\]/);
  assert.match(rendered, /receivers: \[otlp\]/);
  assert.match(rendered, /exporters:\n\s+otlp:\n\s+endpoint: lari-tempo:4317\n\s+tls:\n\s+insecure: true/);
  assert.match(rendered, /grpc:\n\s+endpoint: 0\.0\.0\.0:4317\n\s+http:\n\s+endpoint: 0\.0\.0\.0:4318/);
  // The three policies are in the order errors, slow, sample (an error trace is decided before the fraction is drawn).
  assert.ok(rendered.indexOf('name: errors') < rendered.indexOf('name: slow') && rendered.indexOf('name: slow') < rendered.indexOf('name: sample'));
});

test('the numbers of the configuration follow the values', () => {
  const rendered = renderConfig({ decisionWaitSeconds: 20, maxTraces: 100000, slowThresholdMs: 5000, keepRatio: 0.25, release: 'demo' });
  assert.match(rendered, /decision_wait: 20s/);
  assert.match(rendered, /num_traces: 100000/);
  assert.match(rendered, /threshold_ms: 5000/);
  assert.match(rendered, /sampling_percentage: 25\n/);
  assert.match(rendered, /endpoint: demo-tempo:4317/);
  // The floating point product keeps no noise: 0.1 * 100 is 10.000000000000002 before the format.
  assert.match(renderConfig({ keepRatio: 0.1 }), /sampling_percentage: 10\n/);
  assert.match(renderConfig({ keepRatio: 0.333 }), /sampling_percentage: 33\.3\n/);
});

test('the template renders a ConfigMap, a Service, one Deployment replica that is recreated, and probes that need no shell', () => {
  assert.match(template, /^\{\{- \/\*[\s\S]*?\*\/ -\}\}\n\{\{- if include "l4ri-app\.obs\.collector\.enabled" \. \}\}/);
  assert.match(template, /kind: ConfigMap/);
  assert.match(template, /kind: Service/);
  assert.match(template, /kind: Deployment/);
  assert.match(template, /replicas: 1\n/);
  assert.match(template, /strategy:\n\s+type: Recreate/);
  assert.match(template, /\.Files\.Get "files\/observability\/otel-collector\.yaml"/);
  assert.match(template, /checksum\/config/);
  assert.match(template, /port: 4317[\s\S]*port: 4318/);
  assert.match(template, /httpGet:\n\s+path: \/\n\s+port: health/g);
  assert.ok(!/\bexec:/.test(template), 'the image is built from scratch, so no exec probe');
  assert.match(template, /readOnlyRootFilesystem|containerSecurityContext/);
  assert.match(template, /resources:\n\s+\{\{- toYaml \$cfg\.resources/);
  assert.match(config, /health_check:\n\s+endpoint: 0\.0\.0\.0:13133/);
  assert.match(template, /containerPort: 13133/);
});

test('every collector value the templates read exists in values.yaml', () => {
  const read = [...new Set([...(template + validation + helpers + apiConfig + policies).matchAll(/\$cfg\.([A-Za-z.]+)|\$collector\.([A-Za-z.]+)/g)].map((m) => m[1] ?? m[2]))];
  assert.ok(read.length >= 8, 'the templates read the collector values');
  const keys = new Set();
  const stack = [];
  for (const line of collectorValues.split('\n')) {
    const m = /^(\s*)([A-Za-z0-9_.-]+):(\s|$)/.exec(line);
    if (!m || line.trimStart().startsWith('#')) continue;
    while (stack.length && stack[stack.length - 1].indent >= m[1].length) stack.pop();
    stack.push({ indent: m[1].length, key: m[2] });
    keys.add(stack.slice(1).map((e) => e.key).join('.'));
  }
  for (const path of read) {
    assert.ok(keys.has(path) || [...keys].some((k) => k.startsWith(`${path}.`)), `the templates read collector.${path}, which values.yaml does not define`);
  }
});

test('the API sends its traces to the collector at ratio 1 while it is on, and to Tempo otherwise', () => {
  assert.match(helpers, /define "l4ri-app\.obs\.collector\.enabled"[\s\S]*?stack\.enabled[\s\S]*?tempo\.enabled[\s\S]*?collector\.enabled/);
  assert.match(helpers, /define "l4ri-app\.obs\.collector\.fullname"[\s\S]*?-collector/);
  const endpoint = helpers.slice(helpers.indexOf('define "l4ri-app.obs.tracesEndpoint"'));
  assert.ok(endpoint.indexOf('obs.collector.enabled') > 0 && endpoint.indexOf('obs.collector.enabled') < endpoint.indexOf('obs.tempo.enabled'), 'the collector comes before Tempo');
  assert.match(endpoint, /obs\.collector\.fullname" \. \}\}:4317/);
  // The collector does not depend on the shared endpoint: with the collector on it wins for traces (an explicit traces endpoint is refused).
  const collectorBranch = endpoint.slice(endpoint.indexOf('else if include "l4ri-app.obs.collector.enabled"'), endpoint.indexOf('obs.tempo.enabled'));
  assert.ok(collectorBranch.length > 0 && !collectorBranch.includes('endpointSecretRef') && !collectorBranch.includes('$o.endpoint'), 'the collector branch ignores the shared endpoint');
  assert.match(apiConfig, /if include "l4ri-app\.obs\.collector\.enabled" \$ \}\}\n\s+Lari__Observability__Traces__SamplingRatio: "1"/);
});

test('the template passes .Template to tpl, which Helm before 3.12 requires in its context', () => {
  assert.match(template, /"Template" \$\.Template/);
});

test('NetworkPolicy: the API reaches the collector on 4317 and 4318, and Tempo admits the collector', () => {
  const collectorPolicy = policies.slice(policies.indexOf('name: {{ include "l4ri-app.obs.collector.fullname" . }}'));
  assert.match(collectorPolicy, /component" "api"/);
  assert.match(collectorPolicy, /port: 4317[\s\S]*?port: 4318/);
  assert.match(collectorPolicy, /policyTypes:\n\s+- Ingress/);
  const tempoPolicy = policies.slice(policies.indexOf('name: {{ include "l4ri-app.obs.tempo.fullname" . }}'), policies.indexOf('name: {{ include "l4ri-app.obs.collector.fullname" . }}'));
  assert.match(tempoPolicy, /if include "l4ri-app\.obs\.collector\.enabled" \.[\s\S]*?component" "collector"/);
});

test('the validation refuses what the specification lists', () => {
  for (const fragment of [
    'observability.stack.collector.enabled needs observability.stack.enabled and observability.stack.tempo.enabled',
    'collector.image.tag must be a pinned version tag',
    'collector.keepRatio must be a number from 0 to 1',
    'decisionWaitSeconds must be a whole number from 1 to 120',
    'maxTraces must be a whole number from 1000 to 1000000',
    'the collector decides which traces to keep, so leave samplingRatio empty or 1',
    'otlp.tracesEndpoint must be empty while observability.stack.collector.enabled is true'
  ]) {
    assert.ok(validation.includes(fragment), `the validation has the message: ${fragment}`);
  }
  assert.match(validation, /lt \$decisionWait 1\) \(gt \$decisionWait 120/);
  assert.match(validation, /lt \$maxTraces 1000\) \(gt \$maxTraces 1000000/);
  assert.match(validation, /ne \(float64 \$ratio\) 1\.0/);
});

test('scripts/validate-l4ri-app.sh renders the default without a collector and the collector with it, and refuses each invalid value', () => {
  assert.match(validateScript, /for absent in [^\n]*'component: collector' 'tail_sampling'/);
  assert.match(validateScript, /COLLECTOR_RENDER="\$\(render_example/);
  for (const invalid of [
    "'observability.stack.collector.enabled=true'",
    'tempo.enabled=false,observability.stack.collector.enabled=true',
    'traces.samplingRatio=0.5',
    'otlp.tracesEndpoint=http://external.example.invalid:4317',
    'collector.keepRatio=2',
    'collector.decisionWaitSeconds=0',
    'collector.maxTraces=999',
    'collector.image.tag=latest'
  ]) {
    assert.ok(validateScript.includes(invalid), `validate-l4ri-app.sh covers ${invalid}`);
  }
  assert.match(validateScript, /Lari__Observability__Otlp__Traces__Endpoint: "http:\/\/lari-collector:4317"/);
});

test('the chart README and the observability guide document the collector', () => {
  for (const key of ['stack.collector', 'decisionWaitSeconds', 'maxTraces', 'slowThresholdMs', 'keepRatio']) {
    assert.ok(readme.includes(key), `the chart README mentions ${key}`);
  }
  assert.match(readme, /otel\/opentelemetry-collector-contrib:0\.\d+\.\d+/);
  assert.ok(guide.includes('## Tail sampling collector') || guide.includes('### Tail sampling collector'), 'the guide has a tail sampling collector section');
  assert.match(guide, /maxTraces/);
  assert.match(guide, /restart/i);
});
