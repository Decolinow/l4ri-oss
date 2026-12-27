#!/usr/bin/env node

/**
 * Install the generated tarball into an isolated consumer tree and check the
 * public package entrypoints from the consumer's point of view. The consumer
 * lives outside this repository so Node and TypeScript cannot resolve
 * dependencies from the package's own node_modules.
 */
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const fixtureRoot = path.join(packageRoot, 'scripts', 'consumer-fixture');
const tempParent = path.resolve(os.tmpdir());
const tempRoot = fs.mkdtempSync(path.join(tempParent, 'lari-web-consumer-'));
const npmCommand = process.platform === 'win32' ? 'npm.cmd' : 'npm';
const npmExecutable = process.env.npm_execpath ? process.execPath : npmCommand;
const npmArguments = process.env.npm_execpath ? [process.env.npm_execpath] : [];

function readInstalledVersion(packageName) {
  const packageJsonPath = path.join(packageRoot, 'node_modules', ...packageName.split('/'), 'package.json');
  return JSON.parse(fs.readFileSync(packageJsonPath, 'utf8')).version;
}

function run(command, args, cwd, label, { capture = false, ...spawnOptions } = {}) {
  const result = spawnSync(command, args, {
    cwd,
    encoding: 'utf8',
    shell: process.platform === 'win32' && command === npmCommand,
    ...spawnOptions,
  });

  if (result.stdout && !capture) process.stdout.write(result.stdout);
  if (result.stderr) process.stderr.write(result.stderr);
  if (result.error) throw new Error(`${label} could not start: ${result.error.message}`);
  if (result.status !== 0) throw new Error(`${label} exited with status ${result.status}.`);
  return result.stdout ?? '';
}

try {
  const packOutput = run(
    npmExecutable,
    [...npmArguments, 'pack', '--pack-destination', tempRoot, '--json'],
    packageRoot,
    'npm pack',
    { capture: true }
  );
  const packed = JSON.parse(packOutput);
  assert.equal(packed.length, 1, 'npm pack should produce exactly one package tarball');

  const tarballPath = path.join(tempRoot, packed[0].filename);
  const consumerDependencies = Object.fromEntries(
    Object.keys(JSON.parse(fs.readFileSync(path.join(packageRoot, 'package.json'), 'utf8')).peerDependencies)
      .map((packageName) => [packageName, readInstalledVersion(packageName)])
  );
  const consumerPackage = {
    name: 'lari-web-consumer-fixture',
    version: '1.0.0',
    private: true,
    type: 'module',
    dependencies: {
      '@lari/web': `file:./${packed[0].filename}`,
      ...consumerDependencies,
    },
    devDependencies: {
      '@types/react': readInstalledVersion('@types/react'),
      '@types/react-dom': readInstalledVersion('@types/react-dom'),
      typescript: readInstalledVersion('typescript'),
    },
  };
  fs.writeFileSync(path.join(tempRoot, 'package.json'), `${JSON.stringify(consumerPackage, null, 2)}\n`);
  run(npmExecutable, [
    ...npmArguments,
    'install',
    '--ignore-scripts',
    '--no-audit',
    '--no-fund',
    '--package-lock=false',
  ], tempRoot, 'isolated consumer install');

  const consumerTypeFixture = path.join(tempRoot, 'consumer-smoke.tsx');
  const consumerRuntimeFixture = path.join(tempRoot, 'consumer-smoke.mjs');
  const consumerApiUrlFixture = path.join(tempRoot, 'consumer-api-url.mjs');
  fs.copyFileSync(path.join(fixtureRoot, 'consumer-smoke.tsx'), consumerTypeFixture);
  fs.copyFileSync(path.join(fixtureRoot, 'consumer-smoke.mjs'), consumerRuntimeFixture);
  fs.copyFileSync(path.join(fixtureRoot, 'consumer-api-url.mjs'), consumerApiUrlFixture);
  fs.copyFileSync(path.join(fixtureRoot, 'css-stub.mjs'), path.join(tempRoot, 'css-stub.mjs'));
  const loadStyles = ['--import', './css-stub.mjs'];

  const typeScriptCompiler = path.join(tempRoot, 'node_modules', 'typescript', 'bin', 'tsc');
  run(process.execPath, [
    typeScriptCompiler,
    '--noEmit',
    '--strict',
    '--skipLibCheck',
    '--target', 'ES2020',
    '--module', 'ESNext',
    '--moduleResolution', 'Bundler',
    '--jsx', 'react-jsx',
    '--esModuleInterop',
    '--allowSyntheticDefaultImports',
    '--forceConsistentCasingInFileNames',
    consumerTypeFixture,
  ], tempRoot, 'consumer TypeScript compilation');

  run(process.execPath, [...loadStyles, consumerRuntimeFixture], tempRoot, 'consumer runtime composition');
  for (const scenario of ['runtime-precedence', 'build-environment', 'default-fallback']) {
    run(process.execPath, [...loadStyles, consumerApiUrlFixture, scenario], tempRoot, `API URL ${scenario}`);
  }

  const dependencyPaths = run(
    npmExecutable,
    [...npmArguments, 'ls', '--all', '--parseable', 'react', 'react-dom', 'antd', '@lari/web'],
    tempRoot,
    'consumer dependency tree',
    { capture: true }
  ).split(/\r?\n/).filter(Boolean).map((dependencyPath) => path.resolve(dependencyPath));
  for (const packageName of ['react', 'react-dom', 'antd']) {
    const instances = dependencyPaths.filter((dependencyPath) => path.basename(dependencyPath) === packageName);
    assert.equal(instances.length, 1, `the isolated consumer should install exactly one ${packageName}: ${JSON.stringify(instances)}`);
    const installedVersion = JSON.parse(fs.readFileSync(path.join(instances[0], 'package.json'), 'utf8')).version;
    assert.equal(installedVersion, consumerDependencies[packageName], `${packageName} should match the package lock's peer version`);
  }
  const packageInstances = dependencyPaths.filter((dependencyPath) =>
    dependencyPath.replaceAll('\\', '/').endsWith('/node_modules/@lari/web'));
  assert.equal(packageInstances.length, 1, 'the isolated consumer should install one @lari/web tarball');

  const requireFromConsumer = createRequire(path.join(tempRoot, 'package.json'));
  const cssEntrypoint = requireFromConsumer.resolve('@lari/web/styles.css');
  assert.ok(fs.statSync(cssEntrypoint).isFile(), 'the styles.css export should resolve to a packed file');

  process.stdout.write(`Isolated consumer type/runtime/API URL checks passed for ${packed[0].filename}.\n`);
} finally {
  const absoluteTempRoot = path.resolve(tempRoot);
  const relativeToTempParent = path.relative(tempParent, absoluteTempRoot);
  if (relativeToTempParent.startsWith('..')
    || path.isAbsolute(relativeToTempParent)
    || !path.basename(absoluteTempRoot).startsWith('lari-web-consumer-')) {
    throw new Error(`Refusing to remove unexpected temporary path: ${absoluteTempRoot}`);
  }
  fs.rmSync(absoluteTempRoot, { recursive: true, force: true });
}
