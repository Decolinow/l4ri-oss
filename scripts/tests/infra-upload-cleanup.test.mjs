// Source-level checks of the optional cleanup of abandoned multipart uploads in l4ri-infra. Helm is not needed: the assertions
// read the chart template and values. scripts/validate-l4ri-infra.sh asserts the same on the rendered output where Helm exists.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const read = (path) => readFileSync(join(root, path), 'utf8');
const template = read('helm/l4ri-infra/templates/object-storage.yaml');
const validation = read('helm/l4ri-infra/templates/external-provider-validation.yaml');
const values = read('helm/l4ri-infra/values.yaml');

test('the cleanup is off by default and waits 24 hours', () => {
  assert.match(values, /\n {2}uploadCleanup:\n(?: {4}#.*\n)* {4}enabled: false\n {4}schedule: "17 \* \* \* \*"\n {4}olderThan: 24h\n/);
});

test('the CronJob runs s3.clean.uploads against the embedded master and filer', () => {
  assert.match(template, /\{\{- if \.Values\.objectStorage\.uploadCleanup\.enabled \}\}\s*\n---\s*\napiVersion: batch\/v1\s*\nkind: CronJob/);
  assert.match(template, /s3\.clean\.uploads -timeAgo=\{\{ .*olderThan \}\}/);
  assert.match(template, /weed shell -master=\{\{ \$name \}\}-headless:9333 -filer=\{\{ \$name \}\}-headless:8888/);
  assert.match(template, /concurrencyPolicy: Forbid/);
});

// The object storage Services select on app.kubernetes.io/name=object-storage and the headless one publishes unready pods, so a
// job pod with that label would be returned for the name the job itself connects to.
test('the cleanup pods are not endpoints of the object storage Services', () => {
  const cronJob = template.slice(template.indexOf('kind: CronJob'));
  assert.match(cronJob, /app\.kubernetes\.io\/name: object-storage-upload-cleanup/);
  assert.ok(!/template:[\s\S]*app\.kubernetes\.io\/name: object-storage\n/.test(cronJob.replace(/\r/g, '')));
});

test('the external mode and a malformed age are rejected', () => {
  assert.match(validation, /objectStorage\.uploadCleanup\.enabled must be false when objectStorage\.mode=external/);
  assert.match(template, /objectStorage\.uploadCleanup\.olderThan must be a positive duration/);
});
