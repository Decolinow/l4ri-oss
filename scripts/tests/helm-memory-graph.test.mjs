// Source-level checks of the memory graph settings in the l4ri-app chart and the Compose file: the feature is off by default, every
// value the ConfigMap reads exists in values.yaml, and each setting reaches the host under the key the API binds (Memory:Graph:*).
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const repo = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const chart = join(repo, 'helm', 'l4ri-app');
const values = readFileSync(join(chart, 'values.yaml'), 'utf8');
const configMap = readFileSync(join(chart, 'templates', 'api-configmap.yaml'), 'utf8');
const readme = readFileSync(join(chart, 'README.md'), 'utf8');
const compose = readFileSync(join(repo, 'Lari', 'Lari.AI.Api', 'compose.yaml'), 'utf8');

const keys = [
  ['Memory__Graph__Enabled', 'enabled'],
  ['Memory__Graph__Extraction__ChatClient', 'extractionChatClient'],
  ['Memory__Graph__Extraction__Model', 'extractionModel'],
  ['Memory__Graph__Verification__ChatClient', 'verificationChatClient'],
  ['Memory__Graph__Verification__Model', 'verificationModel'],
  ['Memory__Graph__Extraction__MinConfidence', 'minConfidence'],
  ['Memory__Graph__Verification__Mode', 'verificationMode'],
  ['Memory__Graph__Recall__Enabled', 'recallEnabled'],
  ['Memory__Graph__Recall__MaxAdded', 'recallMaxAdded'],
  ['Memory__Graph__Retention__FailedJobDays', 'failedJobRetentionDays']
];

function block() {
  const start = values.indexOf('    memoryGraph:');
  assert.ok(start > 0, 'values.yaml has the api.config.memoryGraph block');
  const rest = values.slice(start + 1);
  const end = rest.search(/\n {4}[A-Za-z#]/);
  return values.slice(start, start + 1 + (end < 0 ? rest.length : end));
}

test('the memory graph is off by default in the chart and in Compose', () => {
  assert.match(block(), /\n {6}enabled: false/);
  assert.match(block(), /\n {6}recallEnabled: false/);
  assert.match(compose, /Memory__Graph__Enabled: \$\{Memory__Graph__Enabled:-false\}/);
  assert.match(compose, /Memory__Graph__Recall__Enabled: \$\{Memory__Graph__Recall__Enabled:-false\}/);
});

test('every memory graph setting the ConfigMap reads is defined in values.yaml and documented', () => {
  const body = block();
  for (const [env, value] of keys) {
    assert.ok(configMap.includes(`${env}: {{ .Values.api.config.memoryGraph.${value}`), `${env} is rendered from api.config.memoryGraph.${value}`);
    assert.match(body, new RegExp(`\\n {6}${value}:`), `values.yaml defines ${value}`);
    assert.ok(readme.includes(env.replace(/^Memory__Graph__/, '')) || readme.includes(env), `the README names ${env}`);
  }
});

test('the verification mode default is one the host accepts', () => {
  assert.match(block(), /verificationMode: (Off|Relations|All)\b/);
  assert.match(compose, /Memory__Graph__Verification__Mode: \$\{Memory__Graph__Verification__Mode:-(Off|Relations|All)\}/);
});

test('the retention default is seven days and the minimum confidence is a fraction', () => {
  assert.match(block(), /failedJobRetentionDays: 7\b/);
  const confidence = /minConfidence: ([0-9.]+)/.exec(block());
  assert.ok(confidence && Number(confidence[1]) > 0 && Number(confidence[1]) <= 1);
});
