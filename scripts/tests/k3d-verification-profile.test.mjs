// Source-level checks of the k3d verification values profile without Helm: every key of the profile exists in the chart
// values, the ConfigMap templates read the keys that matter, and the profile asks for what the spec says. scripts/validate-l4ri-app.sh renders
// the same profile where Helm exists.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const chart = join(dirname(fileURLToPath(import.meta.url)), '..', '..', 'helm', 'l4ri-app');
const read = (path) => readFileSync(join(chart, path), 'utf8');

// Key paths and scalar values of a block-mapping values file (comments and list items ignored).
function parse(text) {
  const paths = new Map();
  const stack = [];
  for (const line of text.split(/\r?\n/)) {
    const match = /^(\s*)([A-Za-z0-9_.-]+):(?:\s+(.*?))?\s*$/.exec(line);
    if (!match || line.trimStart().startsWith('#')) continue;
    const indent = match[1].length;
    while (stack.length && stack[stack.length - 1].indent >= indent) stack.pop();
    stack.push({ indent, key: match[2] });
    paths.set(stack.map((entry) => entry.key).join('.'), (match[3] ?? '').replace(/\s+#.*$/, ''));
  }
  return paths;
}

const profile = parse(read('values-examples/k3d-verification.yaml'));
const values = parse(read('values.yaml'));
const configMap = read('templates/api-configmap.yaml');

test('every key of the profile exists in values.yaml', () => {
  const unknown = [...profile.keys()].filter((path) => !values.has(path));
  assert.deepEqual(unknown, [], `keys of the profile that values.yaml does not define: ${unknown.join(', ')}`);
});

test('the profile asks for the settings of the spec', () => {
  assert.equal(profile.get('api.config.rateLimiting.runs.permitPerMinute'), '600');
  assert.equal(profile.get('api.config.defaultAgent.localEchoEnabled'), 'true');
  assert.equal(profile.get('api.config.defaultAgent.chatClientName'), '""');
  assert.equal(profile.get('api.config.rag.defaultEmbeddingModule'), 'google-gemini');
  assert.equal(profile.get('api.config.rag.embeddingDimensions'), '1536');
  assert.equal(profile.get('networkPolicy.enabled'), 'true');
  assert.equal(profile.get('web.config.apiUrl'), 'http://localhost:8080');
});

test('the API ConfigMap turns those keys into the variables the host reads', () => {
  assert.match(configMap, /Lari__Providers__LocalEcho__Enabled: \{\{ \.Values\.api\.config\.defaultAgent\.localEchoEnabled \| quote \}\}/);
  assert.match(configMap, /Lari__RateLimiting__Runs__PermitPerMinute: \{\{ \.Values\.api\.config\.rateLimiting\.runs\.permitPerMinute \| quote \}\}/);
  assert.match(configMap, /Rag__DefaultEmbeddingModule: \{\{ \.Values\.api\.config\.rag\.defaultEmbeddingModule \| quote \}\}/);
  assert.match(configMap, /DefaultAgent__ChatClientName: \{\{ \.Values\.api\.config\.defaultAgent\.chatClientName \| quote \}\}/);
});

test('the profile does not carry a key or a secret', () => {
  const text = read('values-examples/k3d-verification.yaml');
  assert.ok(!/apiKey|password|secret|sk-/i.test(text.replace(/^#.*$/gm, '')), 'no credential value in the profile');
});

test('validate-l4ri-app.sh renders the profile with the layers of the recipe', () => {
  const validate = readFileSync(join(chart, '..', '..', 'scripts', 'validate-l4ri-app.sh'), 'utf8');
  for (const layer of ['defaults', 'k3d-verification', 'observability', 'mongodb-backup']) {
    assert.ok(validate.includes(`\${EXAMPLES}/${layer}.yaml`), `validate-l4ri-app.sh does not use ${layer}.yaml`);
  }
  assert.match(validate, /K3D_RENDER/);
});
