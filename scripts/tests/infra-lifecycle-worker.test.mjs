import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { dirname, resolve } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const chart = resolve(dirname(fileURLToPath(import.meta.url)), '../../helm/l4ri-infra');
const read = async (path) => (await readFile(resolve(chart, path), 'utf8')).replaceAll('\r\n', '\n');

const values = await read('values.yaml');
const template = await read('templates/object-storage.yaml');
const validation = await read('templates/external-provider-validation.yaml');

test('the lifecycle worker is off by default', () => {
  assert.match(values, /\n {2}lifecycleWorker:\n {4}enabled: false\n {4}interval: 1h\n {4}passTimeout: 10m\n/);
});

test('the sidecar renders only when enabled and reaches the store over loopback', () => {
  const start = template.indexOf('{{- if .Values.objectStorage.lifecycleWorker.enabled }}');
  const container = template.indexOf('- name: lifecycle-worker');
  assert.ok(start > 0 && container > start);
  const sidecar = template.slice(start, template.indexOf('{{- if not .Values.objectStorage.persistence.enabled }}'));
  assert.match(sidecar, /s3\.lifecycle\.run-shard -shards 0-15 -s3 localhost:\{\{ add \.Values\.objectStorage\.service\.api\.port 10000 \}\}/);
  assert.match(sidecar, /-runtime \{\{ \$worker\.passTimeout \}\}/);
  assert.match(sidecar, /weed shell -master=localhost:9333 -filer=localhost:8888/);
  assert.match(sidecar, /sleep \{\{ \$worker\.interval \}\}/);
});

test('invalid durations and an external store are refused', () => {
  assert.match(template, /objectStorage\.lifecycleWorker\.interval must be a positive duration/);
  assert.match(template, /objectStorage\.lifecycleWorker\.passTimeout must be a positive duration/);
  assert.match(validation, /objectStorage\.lifecycleWorker\.enabled must be false when objectStorage\.mode=external/);
});
