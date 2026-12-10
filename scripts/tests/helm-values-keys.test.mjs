// Static render check of the l4ri-app chart without Helm: every `.Values.api.config.*` key that the API ConfigMap template
// reads must exist in values.yaml at the same path. A key that moved under another parent (a block inserted between a map and
// its last keys) renders as an empty value with `quote`, which is how `providerPreference` and `localEchoEnabled` were lost.
import assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const chart = join(dirname(fileURLToPath(import.meta.url)), '..', '..', 'helm', 'l4ri-app');

// Key paths of a values file by indentation (block mappings only; comments and list items are ignored).
function keyPaths(text) {
  const paths = new Set();
  const stack = [];
  for (const line of text.split(/\r?\n/)) {
    const match = /^(\s*)([A-Za-z0-9_.-]+):(\s|$)/.exec(line);
    if (!match || line.trimStart().startsWith('#')) continue;
    const indent = match[1].length;
    while (stack.length && stack[stack.length - 1].indent >= indent) stack.pop();
    stack.push({ indent, key: match[2] });
    paths.add(stack.map((entry) => entry.key).join('.'));
  }
  return paths;
}

const values = keyPaths(readFileSync(join(chart, 'values.yaml'), 'utf8'));
const configMap = readFileSync(join(chart, 'templates', 'api-configmap.yaml'), 'utf8');

test('values.yaml defines every api.config key that the API ConfigMap reads', () => {
  const referenced = [...configMap.matchAll(/\.Values\.(api\.config(?:\.[A-Za-z0-9_]+)+)/g)].map((match) => match[1]);
  assert.ok(referenced.length > 10, 'the template should reference many api.config keys');
  const missing = [...new Set(referenced)].filter((path) => !values.has(path));
  assert.deepEqual(missing, [], `keys read by the template but absent from values.yaml: ${missing.join(', ')}`);
});

test('the provider preference and the local echo switch sit under defaultAgent, where the template reads them', () => {
  assert.ok(values.has('api.config.defaultAgent.providerPreference'));
  assert.ok(values.has('api.config.defaultAgent.localEchoEnabled'));
  assert.ok(!values.has('api.config.rateLimiting.providerPreference'));
  assert.ok(!values.has('api.config.rateLimiting.localEchoEnabled'));
});

test('the consumer extension keys exist with default-neutral values and are read by the API Deployment', () => {
  const deployment = readFileSync(join(chart, 'templates', 'api-deployment.yaml'), 'utf8');
  const text = readFileSync(join(chart, 'values.yaml'), 'utf8');
  for (const path of ['api.strategy', 'api.tmp.sizeLimit', 'api.workspace.sizeLimit', 'api.secrets.injectAllKeys', 'api.secrets.allowedKeys']) {
    assert.ok(values.has(path), `${path} is defined in values.yaml`);
    assert.ok(deployment.includes(`.Values.${path}`), `${path} is read by the API Deployment template`);
  }
  assert.match(text, /^ {4}injectAllKeys: true$/m, 'the whole Secret stays injected by default');
  assert.match(text, /^ {4}sizeLimit: 64Mi$/m, 'the /tmp limit keeps its default');
  for (const path of ['api.extraEnvFrom', 'api.extraVolumes', 'api.podAnnotations']) {
    assert.ok(deployment.includes(`tpl (toYaml .) $`) && values.has(path), `${path} is rendered through tpl`);
  }
});

test('api.secrets.existingSecret goes through one tpl helper that every consumer of the name uses', () => {
  const templates = join(chart, 'templates');
  const helpers = readFileSync(join(templates, '_helpers.tpl'), 'utf8');
  assert.match(helpers, /define "l4ri-app\.api\.existingSecret"[\s\S]*?tpl \(\.Values\.api\.secrets\.existingSecret/, 'the helper renders the value with tpl');
  for (const name of readdirSync(templates)) {
    if (name === '_helpers.tpl') continue;
    const lines = readFileSync(join(templates, name), 'utf8').split('\n');
    const direct = lines.filter((line) => /\.Values\.api\.secrets\.existingSecret/.test(line) && !/fail|printf|^\s*\{\{-?\s*\/\*|^\s*\/\*/.test(line));
    assert.deepEqual(direct, [], `${name} reads api.secrets.existingSecret without the tpl helper`);
  }
  for (const name of ['api-deployment.yaml', 'api-secret.yaml', 'api-contract-validation.yaml', '_stores.tpl']) {
    assert.ok(readFileSync(join(templates, name), 'utf8').includes('l4ri-app.api.existingSecret'), `${name} uses the helper`);
  }
});
