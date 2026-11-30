// Source-level checks of the l4ri-infra Redis password. Helm is not needed: the assertions read the chart
// template, the values and the scripts. scripts/validate-l4ri-infra.sh asserts the same on the rendered output where Helm exists.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const read = (path) => readFileSync(join(root, path), 'utf8');
const template = read('helm/l4ri-infra/templates/local-redis.yaml');
const values = read('helm/l4ri-infra/values.yaml');
const smoke = read('scripts/smoke-l4ri-infra-cluster.sh');

test('the Redis template has no unauthenticated branch', () => {
  assert.ok(!/\$auth\b/.test(template), 'the optional $auth switch must be gone');
  assert.ok(!/if\s+\.Values\.redis\.auth\.password\s*}}\s*\n\s*apiVersion/.test(template), 'the Secret must not depend on a fixed password');
  assert.ok(!/redis-cli\s*\n\s*-\s*ping/.test(template), 'the plain redis-cli ping probe must be gone');
});

test('redis-server always starts with --requirepass read from the Secret', () => {
  assert.match(template, /exec redis-server .*--requirepass "\$REDIS_PASSWORD"/);
  assert.match(template, /secretKeyRef:\s*\n\s*name: \{\{ \$authSecret \}\}\s*\n\s*key: \{\{ \$passwordKey \}\}/);
  // The password is expanded by the shell inside the container, not substituted into the pod spec.
  assert.ok(!template.includes('$(REDIS_PASSWORD)'));
  assert.match(template, /REDISCLI_AUTH="\$REDIS_PASSWORD" redis-cli ping \| grep -q PONG/);
});

test('the Secret is generated once, kept across upgrades by lookup, and skipped for an existing Secret', () => {
  assert.match(template, /randAlphaNum 32/);
  assert.match(template, /lookup "v1" "Secret" \.Release\.Namespace \$authSecret/);
  assert.match(template, /\{\{- if not \.Values\.redis\.auth\.existingSecret \}\}/);
  assert.match(template, /default \(printf "%s-auth" \$name\) \.Values\.redis\.auth\.existingSecret/);
});

test('values.yaml exposes password, existingSecret and passwordKey (default password)', () => {
  const block = /redis:[\s\S]*?\n {2}auth:\n([\s\S]*?)\n {2}# Initial sizing/.exec(values);
  assert.ok(block, 'the redis.auth block exists');
  assert.match(block[1], /^ {4}password: ""$/m);
  assert.match(block[1], /^ {4}existingSecret: ""$/m);
  assert.match(block[1], /^ {4}passwordKey: password$/m);
});

test('the smoke reads the Secret, expects NOAUTH without the password and PONG with it', () => {
  assert.match(smoke, /kubectl get secret l4ri-redis-auth -o jsonpath='\{\.data\.password\}' \| base64 -d/);
  assert.match(smoke, /REDISCLI_AUTH=/);
  assert.match(smoke, /NOAUTH/);
  assert.match(smoke, /echo "Redis PONG"/);
});
