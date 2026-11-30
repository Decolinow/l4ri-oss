#!/usr/bin/env node

import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const appRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const frontendRoot = path.resolve(appRoot, '..', '..');
const packageRoot = path.join(frontendRoot, 'packages', 'web');
const npmCommand = process.platform === 'win32' ? 'npm.cmd' : 'npm';
const npmExecutable = process.env.npm_execpath ? process.execPath : npmCommand;
const npmArguments = process.env.npm_execpath ? [process.env.npm_execpath] : [];

function runNpm(args, label) {
  const result = spawnSync(npmExecutable, [...npmArguments, ...args], {
    cwd: packageRoot,
    encoding: 'utf8',
    shell: process.platform === 'win32' && npmExecutable === npmCommand,
    stdio: 'inherit',
  });
  if (result.error) throw new Error(`${label} could not start: ${result.error.message}`);
  if (result.status !== 0) throw new Error(`${label} exited with status ${result.status}.`);
}

if (!fs.existsSync(path.join(packageRoot, 'node_modules', 'typescript', 'bin', 'tsc'))) {
  runNpm(['ci'], 'Core frontend dependency install');
}
runNpm(['run', 'build'], 'Core frontend package build');
