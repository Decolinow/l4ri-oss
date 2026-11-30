#!/usr/bin/env node

/**
 * TypeScript preserves extensionless relative imports when emitting ES modules.
 * Node ESM and webpack 5 reject those imports when this package declares
 * `type: module`. Add an explicit output extension only when the corresponding
 * emitted file exists. CSS and other asset imports keep their source extension.
 */
import fs from 'node:fs';
import { createRequire } from 'node:module';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
const ts = require('typescript');
const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const distributionRoot = path.join(packageRoot, 'dist');
const sourceExtensions = ['.js', '.mjs', '.cjs', '.json', '.css'];
const codeExtensions = new Set(['.js', '.d.ts']);
let rewrittenSpecifierCount = 0;

function walk(directory) {
  if (!fs.existsSync(directory)) return [];
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const absolutePath = path.join(directory, entry.name);
    return entry.isDirectory() ? walk(absolutePath) : [absolutePath];
  });
}

function emittedTarget(fromFile, specifier) {
  const unresolvedPath = path.resolve(path.dirname(fromFile), specifier);
  if (!unresolvedPath.startsWith(`${distributionRoot}${path.sep}`)) return undefined;

  if (path.extname(unresolvedPath)) {
    return fs.existsSync(unresolvedPath) ? specifier : undefined;
  }

  for (const extension of sourceExtensions) {
    const candidate = `${unresolvedPath}${extension}`;
    if (fs.existsSync(candidate)) return `${specifier}${extension}`;
  }

  for (const extension of sourceExtensions) {
    const candidate = path.join(unresolvedPath, `index${extension}`);
    if (fs.existsSync(candidate)) return `${specifier}/index${extension}`;
  }

  return undefined;
}

function normalizeSpecifier(fromFile, specifier) {
  if (!specifier.startsWith('./') && !specifier.startsWith('../')) return specifier;
  return emittedTarget(fromFile, specifier) ?? specifier;
}

function normalizeFile(filePath) {
  const extension = filePath.endsWith('.d.ts') ? '.d.ts' : path.extname(filePath);
  if (!codeExtensions.has(extension)) return;

  const original = fs.readFileSync(filePath, 'utf8');
  const sourceFile = ts.createSourceFile(
    filePath,
    original,
    ts.ScriptTarget.Latest,
    true,
    extension === '.d.ts' ? ts.ScriptKind.TS : ts.ScriptKind.JS
  );
  const replacements = [];

  function collectSpecifier(literal) {
    if (!ts.isStringLiteral(literal)) return;
    const normalized = normalizeSpecifier(filePath, literal.text);
    if (normalized === literal.text) return;
    replacements.push({ start: literal.getStart(sourceFile) + 1, end: literal.end - 1, normalized });
  }

  function visit(node) {
    if ((ts.isImportDeclaration(node) || ts.isExportDeclaration(node)) && node.moduleSpecifier) {
      collectSpecifier(node.moduleSpecifier);
    } else if (ts.isCallExpression(node) && node.expression.kind === ts.SyntaxKind.ImportKeyword && node.arguments.length === 1) {
      collectSpecifier(node.arguments[0]);
    } else if (ts.isImportTypeNode(node) && ts.isLiteralTypeNode(node.argument)) {
      collectSpecifier(node.argument.literal);
    }
    ts.forEachChild(node, visit);
  }

  visit(sourceFile);
  let rewritten = original;
  for (const replacement of replacements.sort((left, right) => right.start - left.start)) {
    rewritten = `${rewritten.slice(0, replacement.start)}${replacement.normalized}${rewritten.slice(replacement.end)}`;
  }
  rewrittenSpecifierCount += replacements.length;

  if (rewritten !== original) fs.writeFileSync(filePath, rewritten);
}

if (!fs.existsSync(distributionRoot)) {
  throw new Error(`Package output does not exist: ${distributionRoot}`);
}

for (const filePath of walk(distributionRoot)) normalizeFile(filePath);

console.error(`Normalized ${rewrittenSpecifierCount} relative ESM import specifiers in ${distributionRoot}.`);
