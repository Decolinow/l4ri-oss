// Source-level check of the API shutdown window of the l4ri-app chart: the pod grace period must cover a whole turn and the host
// must wait for in-flight work for the same time. Helm is not needed; nothing here renders a template.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const read = (path) => readFileSync(join(root, path), 'utf8');
const chart = 'helm/l4ri-app';

test('the API pod has a grace period longer than the default 5 minute turn limit', () => {
  const values = read(`${chart}/values.yaml`);
  const seconds = Number(/^ {2}terminationGracePeriodSeconds:\s*(\d+)/m.exec(values)?.[1]);
  assert.ok(seconds >= 300 + 15, `terminationGracePeriodSeconds is ${seconds}`);
  assert.match(read(`${chart}/templates/api-deployment.yaml`), /terminationGracePeriodSeconds: \{\{ int \. \}\}/);
});

test('the host shutdown wait is derived from the pod grace period', () => {
  const configMap = read(`${chart}/templates/api-configmap.yaml`);
  assert.match(configMap, /DOTNET_SHUTDOWNTIMEOUTSECONDS: .*\.Values\.api\.terminationGracePeriodSeconds|with \.Values\.api\.terminationGracePeriodSeconds[\s\S]*DOTNET_SHUTDOWNTIMEOUTSECONDS/);
  assert.match(configMap, /sub \(int \.\) 15/);
});
