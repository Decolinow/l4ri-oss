import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';

const repositoryRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const wrapperPath = path.join(repositoryRoot, 'package.json');
const sourcePackagePath = path.join(repositoryRoot, 'frontend', 'packages', 'web', 'package.json');
const builtEntry = path.join(repositoryRoot, 'dist', 'app', 'index.js');
const wrapper = JSON.parse(fs.readFileSync(wrapperPath, 'utf8'));

if (!fs.existsSync(sourcePackagePath)) {
  assert.notEqual(wrapper.private, true, 'The beta wrapper must be publishable.');
  assert.deepEqual(wrapper.publishConfig, { access: 'public', tag: 'beta' });
  assert.ok(fs.existsSync(builtEntry), 'The prebuilt package entry must be present when repacking an installed tarball.');
  console.log(`Packed public beta ${wrapper.name}@${wrapper.version}.`);
  process.exit(0);
}

const sourcePackage = JSON.parse(fs.readFileSync(sourcePackagePath, 'utf8'));
assert.equal(sourcePackage.private, true, 'The source package must remain private until publication is explicitly authorized.');

function treeHashes(directory) {
  const entries = new Map();

  function visit(current, relativeDirectory = '') {
    for (const entry of fs.readdirSync(current, { withFileTypes: true }).sort((left, right) => left.name.localeCompare(right.name))) {
      const fullPath = path.join(current, entry.name);
      const relativePath = path.posix.join(relativeDirectory, entry.name);
      if (entry.isSymbolicLink()) throw new Error(`Package payload must not contain symlinks: ${fullPath}`);
      if (entry.isDirectory()) visit(fullPath, relativePath);
      else if (entry.isFile()) entries.set(relativePath, createHash('sha256').update(fs.readFileSync(fullPath)).digest('hex'));
      else throw new Error(`Unsupported package payload entry: ${fullPath}`);
    }
  }

  visit(directory);
  return entries;
}

const expected = {
  name: sourcePackage.name,
  version: sourcePackage.version,
  type: sourcePackage.type,
  license: sourcePackage.license,
  engines: sourcePackage.engines,
  main: sourcePackage.main,
  module: sourcePackage.module,
  types: sourcePackage.types,
  typesVersions: sourcePackage.typesVersions,
  exports: sourcePackage.exports,
  sideEffects: sourcePackage.sideEffects,
  peerDependencies: sourcePackage.peerDependencies,
  dependencies: sourcePackage.dependencies,
  files: [
    'dist/**',
    'src/**',
    'frontend/packages/web/README.md',
    'LICENSE',
    'NOTICE',
    'scripts/prepare-web-package.mjs',
    'scripts/check-web-package-wrapper.mjs',
  ],
};

assert.notEqual(wrapper.private, true, 'The beta wrapper must be publishable.');
assert.deepEqual(wrapper.publishConfig, { access: 'public', tag: 'beta' });
for (const [field, expectedValue] of Object.entries(expected)) {
  assert.deepEqual(wrapper[field], expectedValue, `Root package wrapper field "${field}" must match frontend/packages/web/package.json.`);
}

for (const directory of ['dist', 'src']) {
  const sourcePath = path.join(repositoryRoot, 'frontend', 'packages', 'web', directory);
  const outputPath = path.join(repositoryRoot, directory);
  assert.ok(fs.existsSync(sourcePath), `OSS source ${directory}/ must be built before packing.`);
  assert.ok(fs.existsSync(outputPath), `Generated package ${directory}/ is missing.`);
  assert.deepEqual(treeHashes(outputPath), treeHashes(sourcePath), `Generated package ${directory}/ differs from its OSS source.`);
}

console.log(`Root Git package metadata matches frontend/packages/web for public beta ${wrapper.version}.`);
