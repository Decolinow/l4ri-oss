#!/usr/bin/env node

import fs from 'node:fs';
import path from 'node:path';
import ts from 'typescript';
import { fileURLToPath } from 'node:url';

const appRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const sourceRoot = path.join(appRoot, 'src');
const packageJson = JSON.parse(fs.readFileSync(path.join(appRoot, 'package.json'), 'utf8'));
const webPackageJson = JSON.parse(fs.readFileSync(path.join(appRoot, '..', '..', 'packages', 'web', 'package.json'), 'utf8'));
const errors = [];
// Strings that must not appear in demo data: the gallery is public and uses neutral synthetic content only.
const forbiddenContent = [new RegExp(['media', 'studio'].join('-'), 'i'), new RegExp(`\\b${['mar', 'i'].join('')}\\b`, 'i'),/[A-Z]:\\Users\\/, /\/Users\/[a-z]/i, /\b\d{3}[.-]\d{2}[.-]\d{4}\b/];
// Package entry points the gallery may import. `@lari-internal/*` is the package build output addressed by path; it is
// allowed only for the pieces that the public entry points do not export.
const publicEntries = new Set(Object.keys(webPackageJson.exports ?? {}).map((key) => `@lari/web${key.slice(1)}`.replace(/\/$/, '')));
const internalAllowed = [
  '@lari-internal/app/App.css',
  '@lari-internal/app/frontend/FrontendApplicationLayout',
  '@lari-internal/app/frontend/frontendHostContext',
  '@lari-internal/app/frontend/frontendModuleRegistry',
  '@lari-internal/features/chat/ToolCallView',
  '@lari-internal/pages/ChatPage/LariChat',
  '@lari-internal/design-system/theme',
  '@lari-internal/design-system/tokens/tokens',
];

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
  if (specifier.startsWith('node:') || specifier.startsWith('@lari-internal/')) return undefined;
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

function specifiersOf(sourceFile) {
  const found = [];
  (function visit(node) {
    if ((ts.isImportDeclaration(node) || ts.isExportDeclaration(node)) && node.moduleSpecifier && ts.isStringLiteralLike(node.moduleSpecifier)) {
      found.push(node.moduleSpecifier.text);
    }
    ts.forEachChild(node, visit);
  })(sourceFile);
  return found;
}

if (packageJson.dependencies?.['@lari/web'] !== 'file:../../packages/web') {
  errors.push('The gallery must consume the framework package from this repository at file:../../packages/web.');
}

for (const filePath of walk(sourceRoot).filter((file) => /\.(ts|tsx)$/.test(file))) {
  const text = fs.readFileSync(filePath, 'utf8');
  const relative = path.relative(appRoot, filePath);
  for (const pattern of forbiddenContent) {
    if (pattern.test(text)) errors.push(`${relative} contains content that must not appear in the public gallery: ${pattern}`);
  }
  const sourceFile = ts.createSourceFile(filePath, text, ts.ScriptTarget.Latest, true);
  for (const specifier of specifiersOf(sourceFile)) {
    const violation = boundaryViolation(specifier, filePath);
    if (violation) {
      errors.push(`${relative} imports ${specifier}, which ${violation}.`);
    } else if (specifier.startsWith('@lari/web') && !publicEntries.has(specifier)) {
      errors.push(`${relative} imports ${specifier}, which is not a public @lari/web entry point.`);
    } else if (specifier.startsWith('@lari-internal/') && !internalAllowed.includes(specifier)) {
      errors.push(`${relative} imports ${specifier}; add it to the reviewed internal list only when no public entry point exports it.`);
    } else if (specifier.startsWith('.') && /packages[\\/]web/.test(specifier)) {
      errors.push(`${relative} reaches into the package by relative path: ${specifier}`);
    }
  }
}

if (errors.length > 0) {
  for (const error of errors) console.error(error);
  process.exit(1);
}
console.log('Gallery boundary check passed.');
