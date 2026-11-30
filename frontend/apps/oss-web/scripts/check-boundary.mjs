#!/usr/bin/env node

import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import ts from 'typescript';
import { fileURLToPath } from 'node:url';

const appRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const sourceRoot = path.join(appRoot, 'src');
const packageJson = JSON.parse(fs.readFileSync(path.join(appRoot, 'package.json'), 'utf8'));
const errors = [];
const declaredPackages = new Set([
  ...Object.keys(packageJson.dependencies ?? {}),
  ...Object.keys(packageJson.devDependencies ?? {}),
]);

// Allowlist rule: a specifier may only resolve to this app, to a package declared in its own package.json, or to a
// Node.js built-in. Anything else is code outside the open frontend.
function boundaryViolation(specifier, filePath) {
  if (specifier.startsWith('.')) {
    const target = path.resolve(path.dirname(filePath), specifier);
    const relative = path.relative(appRoot, target);
    return relative.startsWith('..') || path.isAbsolute(relative) ? 'resolves outside this app' : undefined;
  }
  if (path.isAbsolute(specifier)) return 'is an absolute path';
  if (specifier.startsWith('node:')) return undefined;
  const segments = specifier.split('/');
  const packageName = specifier.startsWith('@') ? segments.slice(0, 2).join('/') : segments[0];
  return declaredPackages.has(packageName) ? undefined : 'is not a package declared in this app\'s package.json';
}

function walk(directory) {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const entryPath = path.join(directory, entry.name);
    return entry.isDirectory() ? walk(entryPath) : [entryPath];
  });
}

function visitSpecifiers(sourceFile, found) {
  function visit(node) {
    if ((ts.isImportDeclaration(node) || ts.isExportDeclaration(node))
      && node.moduleSpecifier && ts.isStringLiteralLike(node.moduleSpecifier)) {
      found.push(node.moduleSpecifier.text);
    } else if (ts.isCallExpression(node) && node.arguments.length > 0
      && ts.isStringLiteralLike(node.arguments[0]) && node.expression.kind === ts.SyntaxKind.ImportKeyword) {
      found.push(node.arguments[0].text);
    }
    ts.forEachChild(node, visit);
  }
  visit(sourceFile);
}

const sourceFiles = walk(sourceRoot).filter((filePath) => /\.(ts|tsx|js|jsx|mjs|cjs)$/.test(filePath));
if (packageJson.dependencies?.['@lari/web'] !== 'file:../../packages/web') {
  errors.push('The OSS host must consume the framework package from this repository at file:../../packages/web.');
}

const entrySpecifiers = new Set();
for (const filePath of sourceFiles) {
  const sourceFile = ts.createSourceFile(filePath, fs.readFileSync(filePath, 'utf8'), ts.ScriptTarget.Latest, true);
  const specifiers = [];
  visitSpecifiers(sourceFile, specifiers);
  if (path.basename(filePath) === 'main.tsx') specifiers.forEach((specifier) => entrySpecifiers.add(specifier));
  for (const specifier of specifiers) {
    const violation = boundaryViolation(specifier, filePath);
    if (violation) {
      errors.push(`${path.relative(appRoot, filePath)} imports ${specifier}, which ${violation}.`);
    }
    if (specifier.startsWith('@lari/web/')
      && !['@lari/web/app', '@lari/web/styles.css'].includes(specifier)) {
      errors.push(`${path.relative(appRoot, filePath)} imports a non-public framework subpath: ${specifier}`);
    }
  }
}

assert(entrySpecifiers.has('@lari/web/app'), 'The host entrypoint must compose the public application API.');
assert(entrySpecifiers.has('@lari/web/styles.css'), 'The host entrypoint must load the public framework stylesheet.');
if (errors.length > 0) {
  process.stderr.write(`${errors.join('\n')}\n`);
  process.exit(1);
}

console.log(JSON.stringify({ result: 'passed', appSourceFiles: sourceFiles.length, publicFrameworkImports: [...entrySpecifiers].filter((name) => name.startsWith('@lari/web/')) }, null, 2));
