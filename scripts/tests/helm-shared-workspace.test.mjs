// Source-level checks of the shared workspace volume of the l4ri-app chart. Helm is not needed: the assertions read
// the templates, the values, the examples and the validation script. scripts/validate-l4ri-app.sh asserts the same on the rendered output
// where Helm exists; nothing here renders a template.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const read = (path) => readFileSync(join(root, path), 'utf8');
const chart = 'helm/l4ri-app';
const values = read(`${chart}/values.yaml`);
const guard = read(`${chart}/templates/api-contract-validation.yaml`);
const configMap = read(`${chart}/templates/api-configmap.yaml`);
const deployment = read(`${chart}/templates/api-deployment.yaml`);
const claim = read(`${chart}/templates/api-pvc.yaml`);
const script = read('scripts/validate-l4ri-app.sh');

// The block of a values file under a key path ("api.workspace.persistence"), by indentation.
function block(text, path) {
  const keys = path.split('.');
  const lines = text.split(/\r?\n/);
  let depth = 0;
  let start = -1;
  let indent = -1;
  for (let index = 0; index < lines.length; index++) {
    const line = lines[index];
    if (!line.trim() || line.trimStart().startsWith('#')) continue;
    const lineIndent = line.length - line.trimStart().length;
    if (start >= 0 && lineIndent <= indent) return lines.slice(start, index).join('\n');
    if (start < 0 && lineIndent === depth * 2 && line.trim().startsWith(`${keys[depth]}:`)) {
      depth++;
      if (depth === keys.length) {
        start = index + 1;
        indent = lineIndent;
      }
    }
  }
  return start >= 0 ? lines.slice(start).join('\n') : null;
}

// Every {{ if|with|range|define|block }} of a template has its {{ end }} (an "else if" opens nothing).
function balanced(template) {
  let open = 0;
  for (const action of template.matchAll(/\{\{-?\s*(if|with|range|define|block|end)\b/g)) {
    const prefix = template.slice(Math.max(0, action.index - 0), action.index + action[0].length);
    if (/else\s+(if|with)/.test(prefix)) continue;
    open += action[1] === 'end' ? -1 : 1;
    assert.ok(open >= 0, 'an {{ end }} without an opening action');
  }
  return open === 0;
}

// "else if" and "else with" are matched as one token so they do not count as an opening action.
const withoutElse = (template) => template.replace(/\{\{-?\s*else\s+(if|with)\b/g, '{{- else');

test('the templates this package edits have balanced actions', () => {
  for (const [name, template] of Object.entries({ guard, configMap, deployment, claim })) {
    assert.ok(balanced(withoutElse(template)), `${name}: every if, with and range has its end`);
  }
});

test('the workspace volume values: the declared names and the single-replica defaults', () => {
  const persistence = block(values, 'api.workspace.persistence');
  assert.ok(persistence, 'api.workspace.persistence exists');
  assert.match(persistence, /^ {6}enabled: true$/m);
  assert.match(persistence, /^ {6}existingClaim: ""$/m);
  assert.match(persistence, /^ {6}existingClaimAccessMode: ""$/m, 'an existing claim must declare its mode (no default that passes)');
  assert.match(persistence, /^ {6}storageClassName: ""$/m);
  assert.match(persistence, /^ {6}accessModes:\n {8}- ReadWriteOnce$/m, 'the single-replica default stays ReadWriteOnce');
  assert.match(persistence, /^ {6}subPath: ""$/m);
  assert.match(persistence, /^ {6}singleNodeCluster: false$/m);
  assert.match(values, /^ {4}workspacePath: \/var\/lib\/lari\/workspace$/m, 'the mount path keeps the name api.config.workspacePath');
  assert.ok(!/^ {6}mountPath:/m.test(persistence), 'no second name for the mount path');
});

test('the chat quota store and the CLI agent roots are values of api.config', () => {
  assert.match(block(values, 'api.config.chat') ?? '', /^ {6}quotaStore: auto$/m);
  const cli = block(values, 'api.config.cliAgents') ?? '';
  assert.match(cli, /^ {6}enabled: false$/m);
  assert.match(cli, /^ {6}workspaceRoot: \/var\/lib\/lari\/cli$/m);
  assert.match(cli, /^ {6}sessionsRoot: ""$/m);
});

test('the guard requires a shared workspace volume when replicated, and reports both volumes together', () => {
  assert.match(guard, /\$volumeProblems := list/);
  assert.match(guard, /fail \(join "; " \$volumeProblems\)/);
  // The failure names the keys to set.
  for (const key of [
    'api.workspace.persistence.accessModes',
    'api.workspace.persistence.existingClaimAccessMode',
    'api.workspace.persistence.singleNodeCluster',
    'api.workspace.persistence.enabled=false',
    'api.storage.persistence.accessModes',
  ]) {
    assert.ok(guard.includes(key), `the guard names ${key}`);
  }
  assert.match(guard, /has "ReadWriteMany" \$workspaceVolume\.accessModes/);
  assert.match(guard, /eq \(\$workspaceVolume\.existingClaimAccessMode \| default "" \| toString\) "ReadWriteMany"/);
  assert.match(guard, /lookup "v1" "PersistentVolumeClaim" \.Release\.Namespace \$workspaceClaimName/);
  // Object storage never replaces the workspace: no objectStorageOnly escape in the workspace rules.
  const workspaceRules = guard.slice(guard.indexOf('$workspaceVolume :='), guard.indexOf('fail (join "; " $volumeProblems)'));
  assert.ok(!workspaceRules.includes('objectStorageOnly'));
});

test('the guard keeps the path rules, the claim mode check and the CLI roots', () => {
  assert.match(guard, /api\.config\.workspacePath and api\.config\.storageRootPath must not overlap/);
  assert.match(guard, /existingClaimAccessMode must be empty, ReadWriteMany, ReadWriteOnce, ReadOnlyMany or ReadWriteOncePod/);
  assert.match(guard, /existingClaimAccessMode needs api\.workspace\.persistence\.existingClaim/);
  assert.match(guard, /subPath must be a relative path without/);
  assert.match(guard, /api\.config\.cliAgents\.sessionsRoot must be inside api\.config\.workspacePath/);
  assert.match(guard, /api\.config\.cliAgents\.workspaceRoot must not overlap/);
  assert.match(guard, /api\.config\.chat\.quotaStore=local/);
});

test('the quota store values accepted by the chart are the modes of the host', () => {
  const host = read('Lari/Lari.AI.Runtime/Conversations/LargeInput/ChatInputOptions.cs');
  const modes = [...(/enum LargeInputQuotaStoreMode\s*\{([\s\S]*?)\n\}/.exec(host)?.[1] ?? '').matchAll(/^\s+(Auto|Local|Durable)\b/gm)].map((match) => match[1].toLowerCase());
  assert.deepEqual(modes.sort(), ['auto', 'durable', 'local']);
  assert.match(guard, /list "auto" "local" "durable"/);
});

test('the ConfigMap renders the key ring on the workspace volume and the optional keys only when set', () => {
  assert.match(configMap, /Lari__DataProtection__KeysPath: \{\{ printf "%s\/\.dataprotection" \(\.Values\.api\.config\.workspacePath \| trimSuffix "\/"\) \| quote \}\}/);
  assert.ok(!configMap.includes('storageRootPath | trimSuffix'), 'the key ring is no longer under the storage root');
  assert.match(configMap, /if ne \(\.Values\.api\.config\.chat\.quotaStore \| toString \| lower\) "auto"/);
  assert.match(configMap, /Lari__Chat__QuotaStore:/);
  assert.match(configMap, /\{\{- if \.Values\.api\.config\.cliAgents\.enabled \}\}\s+Runtime__CliAgents__Enabled: "true"/);
  assert.match(configMap, /Runtime__CliAgents__WorkspaceRoot:/);
  assert.match(configMap, /Runtime__CliAgents__SessionsRoot: \{\{ default \(printf "%s\/cli-sessions"/);
});

test('the Deployment mounts the workspace volume with its optional subPath and a per-pod emptyDir for CLI attempts', () => {
  assert.match(deployment, /- name: workspace\s+mountPath: \{\{ \.Values\.api\.config\.workspacePath \| quote \}\}\s+\{\{- with \.Values\.api\.workspace\.persistence\.subPath \}\}\s+subPath: \{\{ \. \| quote \}\}/);
  assert.match(deployment, /\{\{- if \.Values\.api\.config\.cliAgents\.enabled \}\}\s+- name: cli-workspace\s+mountPath: \{\{ \.Values\.api\.config\.cliAgents\.workspaceRoot \| quote \}\}/);
  assert.match(deployment, /- name: cli-workspace\s+emptyDir: \{\}/);
  // The claim of an existing claim is mounted and none is generated.
  assert.match(deployment, /claimName: \{\{ \.Values\.api\.workspace\.persistence\.existingClaim \| default/);
  assert.match(claim, /\.Values\.api\.workspace\.persistence\.enabled \(not \.Values\.api\.workspace\.persistence\.existingClaim\)/);
  assert.match(claim, /toYaml \.Values\.api\.workspace\.persistence\.accessModes/);
});

test('the replicated and EKS EFS examples mount the workspace as ReadWriteMany and carry placeholder image tags', () => {
  for (const file of ['replicated.yaml', 'eks-efs.yaml']) {
    const text = read(`${chart}/values-examples/${file}`);
    assert.match(text, /^replicaCount: 2$/m, `${file}: two replicas`);
    assert.match(text, /^ {4}tag: replace-with-an-immutable-api-tag$/m, `${file}: placeholder API tag`);
    assert.match(text, /^ {4}tag: replace-with-an-immutable-web-tag$/m, `${file}: placeholder web tag`);
    assert.match(block(text, 'api.workspace.persistence') ?? '', /accessModes:\n\s+- ReadWriteMany/, `${file}: the workspace claim is ReadWriteMany`);
  }
  const efs = read(`${chart}/values-examples/eks-efs.yaml`);
  assert.match(block(efs, 'api.workspace.persistence') ?? '', /^ {6}storageClassName: efs-sc$/m);
  // objectStorageOnly with the storage volume off: with the volume on, the storage claim would need ReadWriteMany too.
  assert.match(block(efs, 'api.storage') ?? '', /^ {4}objectStorageOnly: true( #.*)?$/m);
  assert.match(block(efs, 'api.storage.persistence') ?? '', /^ {6}enabled: false$/m);
  assert.ok(/EFS CSI|efs\.csi\.aws\.com/.test(efs) && /Not run on EKS/.test(efs), 'the example says it was not run on EKS');
});

test('every example with several replicas puts the workspace on a ReadWriteMany claim', () => {
  for (const file of ['replicated.yaml', 'eks-efs.yaml', 'k3d-verification.yaml']) {
    const text = read(`${chart}/values-examples/${file}`);
    const replicas = Number(/^replicaCount: (\d+)/m.exec(text)?.[1] ?? 1);
    if (replicas < 2) continue;
    const workspace = block(text, 'api.workspace.persistence') ?? '';
    assert.ok(/ReadWriteMany/.test(workspace) || /singleNodeCluster: true/.test(workspace), `${file}: a shared workspace volume`);
  }
});

test('validate-l4ri-app.sh carries a case for each named chart test of the package', () => {
  for (const name of [
    'workspace_default_is_outside_the_storage_root',
    'workspace_generated_claim_has_the_declared_access_modes',
    'existingClaim_creates_no_pvc_and_mounts_it',
    'replicated_workspace_rwo_fails',
    'replicated_existingClaim_without_declared_mode_fails',
    'mountPath_under_storageRoot_fails',
    'eks_efs_example_passes',
    'cliAgents_enabled_renders_an_emptyDir_workspace_and_a_shared_sessions_root',
  ]) {
    assert.ok(script.includes(name), `the validation script has a case named ${name}`);
  }
  assert.match(script, /helm lint "\$\{CHART\}" --values "\$\{EXAMPLES\}\/eks-efs\.yaml"/);
  assert.match(script, /Lari__DataProtection__KeysPath: "\/var\/lib\/lari\/workspace\/\.dataprotection"/);
  assert.match(script, /--set api\.workspace\.persistence\.singleNodeCluster=true/, 'the one-node acknowledgement covers the workspace volume too');
});
