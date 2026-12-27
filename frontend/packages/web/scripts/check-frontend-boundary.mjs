#!/usr/bin/env node

/**
 * Static guard for the staged OSS frontend package.
 *
 * This is a repository-boundary audit, not a substitute for a consumer build,
 * visual review, or later migrations. It checks provenance of
 * staged source files, public package entrypoints, local import closure, and
 * accidental imports from code outside the open feature set.
 */
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { builtinModules, createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';
import { findNativeControls } from './native-controls.mjs';

const require = createRequire(import.meta.url);
const ts = require('typescript');
const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const repositoryRoot = path.resolve(packageRoot, '..', '..', '..');
const sourceRoot = path.join(packageRoot, 'src');
const manifestPath = path.join(packageRoot, 'migration', 'source-manifest.csv');
const packageJsonPath = path.join(packageRoot, 'package.json');
const errors = [];

// Allowlist of the feature directories that belong to the open package. A new feature directory must be added here
// deliberately; anything else under src/features is treated as foreign code.
const allowedFeatureDirs = new Set([
  'account-security',
  'admin',
  'admin-access-profiles',
  'admin-agents',
  'admin-budgets',
  'alexa',
  'home',
  'admin-context',
  'admin-integrations',
  'admin-memory-policy',
  'admin-placeholders',
  'admin-prompts',
  'admin-pricing',
  'admin-rag',
  'admin-secrets',
  'admin-security-audit',
  'admin-settings',
  'admin-skills',
  'admin-status',
  'admin-storage',
  'admin-telegram',
  'admin-tenants',
  'admin-usage-analytics',
  'admin-users',
  'admin-voice',
  'admin-whatsapp',
  'approvals',
  'graph-explorer',
  'chat',
  'preferences',
  'spend',
  'plans',
  'tool-arguments',
  'trace',
]);
// Allowlist of the permission identifier domains used by the open package (`lari.<domain>.<action>`).
const allowedPermissionDomains = new Set(['agents', 'anthropic', 'audit', 'billing', 'channels', 'chat', 'integrations', 'knowledge', 'media', 'memories', 'plans', 'platform', 'profiles', 'runs', 'secrets', 'status', 'system', 'tenants', 'tools', 'usage', 'voice']);
const permissionIdentifierPattern = /\blari\.([a-z][a-z0-9-]*)\.[a-z][a-z0-9.]*/gi;

function findUnknownPermissionDomain(text) {
  for (const match of text.matchAll(permissionIdentifierPattern)) {
    if (!allowedPermissionDomains.has(match[1].toLowerCase())) return match[0];
  }
  return undefined;
}
const sourceExtensions = new Set(['.ts', '.tsx', '.js', '.jsx', '.mjs', '.cjs']);
const localExtensions = ['', '.ts', '.tsx', '.js', '.jsx', '.mjs', '.cjs', '.json', '.css', '.svg', '.png', '.jpg', '.jpeg', '.webp', '.woff', '.woff2'];
const builtinNames = new Set([...builtinModules, ...builtinModules.map((name) => `node:${name}`)]);

function fail(message) {
  errors.push(message);
}

function walkFiles(directory) {
  if (!fs.existsSync(directory)) return [];
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const absolutePath = path.join(directory, entry.name);
    return entry.isDirectory() ? walkFiles(absolutePath) : [absolutePath];
  });
}

function isInside(directory, candidate) {
  const relative = path.relative(directory, candidate);
  return relative === '' || (!relative.startsWith(`..${path.sep}`) && relative !== '..' && !path.isAbsolute(relative));
}

function parseCsv(source) {
  const rows = [];
  let row = [];
  let field = '';
  let quoted = false;

  for (let index = 0; index < source.length; index += 1) {
    const character = source[index];
    if (quoted) {
      if (character === '"' && source[index + 1] === '"') {
        field += '"';
        index += 1;
      } else if (character === '"') {
        quoted = false;
      } else {
        field += character;
      }
      continue;
    }
    if (character === '"' && field.length === 0) quoted = true;
    else if (character === ',') {
      row.push(field);
      field = '';
    } else if (character === '\n' || character === '\r') {
      if (character === '\r' && source[index + 1] === '\n') index += 1;
      row.push(field);
      if (row.some((value) => value.length > 0)) rows.push(row);
      row = [];
      field = '';
    } else field += character;
  }

  if (quoted) throw new Error('Unclosed quoted field in source manifest.');
  if (field.length > 0 || row.length > 0) {
    row.push(field);
    rows.push(row);
  }
  return rows;
}

const eolInsensitiveTextExtensions = new Set(['.css', '.svg', '.ts', '.tsx']);

function sha256Candidates(filePath) {
  const content = fs.readFileSync(filePath);
  const hashes = new Set([
    crypto.createHash('sha256').update(content).digest('hex'),
  ]);

  if (eolInsensitiveTextExtensions.has(path.extname(filePath).toLowerCase())) {
    const normalizedLf = content.toString('utf8').replace(/\r\n?/g, '\n');
    const normalizedCrLf = normalizedLf.replace(/\n/g, '\r\n');
    hashes.add(crypto.createHash('sha256').update(Buffer.from(normalizedLf, 'utf8')).digest('hex'));
    hashes.add(crypto.createHash('sha256').update(Buffer.from(normalizedCrLf, 'utf8')).digest('hex'));
  }

  return hashes;
}

function moduleSpecifiers(sourceFile) {
  const found = [];
  function visit(node) {
    if ((ts.isImportDeclaration(node) || ts.isExportDeclaration(node))
      && node.moduleSpecifier && ts.isStringLiteralLike(node.moduleSpecifier)) {
      found.push(node.moduleSpecifier.text);
    } else if (ts.isCallExpression(node) && node.arguments.length > 0
      && ts.isStringLiteralLike(node.arguments[0])) {
      if (node.expression.kind === ts.SyntaxKind.ImportKeyword
        || (ts.isIdentifier(node.expression) && node.expression.text === 'require')) {
        found.push(node.arguments[0].text);
      }
    }
    ts.forEachChild(node, visit);
  }
  visit(sourceFile);
  return found;
}

function isPathLike(specifier) {
  return specifier.startsWith('.') || specifier.startsWith('/') || specifier.startsWith('#')
    || specifier.startsWith('@/') || specifier.startsWith('~/') || specifier.startsWith('src/');
}

function resolveLocalFile(basePath) {
  for (const extension of localExtensions) {
    const candidate = `${basePath}${extension}`;
    if (fs.existsSync(candidate) && fs.statSync(candidate).isFile()) return candidate;
  }
  if (fs.existsSync(basePath) && fs.statSync(basePath).isDirectory()) {
    for (const extension of localExtensions.slice(1)) {
      const candidate = path.join(basePath, `index${extension}`);
      if (fs.existsSync(candidate) && fs.statSync(candidate).isFile()) return candidate;
    }
  }
  return undefined;
}

function packageNameFor(specifier) {
  const parts = specifier.split('/');
  return specifier.startsWith('@') ? parts.slice(0, 2).join('/') : parts[0];
}

function isNodeModulesPath(filePath) {
  return filePath.replaceAll('\\', '/').includes('/node_modules/');
}

const packageJson = JSON.parse(fs.readFileSync(packageJsonPath, 'utf8'));
const expectedExports = {
  '.': { types: './dist/app/index.d.ts', import: './dist/app/index.js', default: './dist/app/index.js' },
  './app': { types: './dist/app/index.d.ts', import: './dist/app/index.js', default: './dist/app/index.js' },
  './sdk': { types: './dist/sdk.d.ts', import: './dist/sdk.js', default: './dist/sdk.js' },
  './auth': { types: './dist/auth.d.ts', import: './dist/auth.js', default: './dist/auth.js' },
  './ui': { types: './dist/ui.d.ts', import: './dist/ui.js', default: './dist/ui.js' },
  './styles.css': './dist/index.css',
};
const applicationEntryPath = path.join(sourceRoot, 'app', 'index.ts');
const expectedApplicationExports = [
  'LariApplication',
  'coreFrontendModules',
  'createCoreFrontendModuleRegistry',
  'adminFrontendModule',
  'coreFrontendModule',
  'LariFrontendModule',
];
const applicationExports = new Set();

if (!fs.existsSync(applicationEntryPath)) {
  fail('Missing public application entrypoint src/app/index.ts.');
} else {
  const applicationEntry = ts.createSourceFile(
    applicationEntryPath,
    fs.readFileSync(applicationEntryPath, 'utf8'),
    ts.ScriptTarget.Latest,
    true,
  );
  for (const statement of applicationEntry.statements) {
    if (!ts.isExportDeclaration(statement) || !statement.exportClause || !ts.isNamedExports(statement.exportClause)) continue;
    for (const element of statement.exportClause.elements) applicationExports.add(element.name.text);
  }
  for (const requiredExport of expectedApplicationExports) {
    if (!applicationExports.has(requiredExport)) {
      fail(`Public application entrypoint is missing ${requiredExport}.`);
    }
  }
}

// `@lari/web/ui` re-exports the layouts barrel. LariAppShell was removed on purpose (nothing used it: the
// application renders FrontendApplicationLayout), so a layout that reappears here needs a reviewed change to this list.
const layoutsEntryPath = path.join(sourceRoot, 'design-system', 'layouts', 'index.ts');
const expectedLayoutModules = ['./LariPageHeader'];
if (!fs.existsSync(layoutsEntryPath)) {
  fail('Missing the layouts barrel src/design-system/layouts/index.ts.');
} else {
  const layoutsEntry = ts.createSourceFile(layoutsEntryPath, fs.readFileSync(layoutsEntryPath, 'utf8'), ts.ScriptTarget.Latest, true);
  const layoutModules = layoutsEntry.statements
    .filter((statement) => ts.isExportDeclaration(statement) && statement.moduleSpecifier && ts.isStringLiteralLike(statement.moduleSpecifier))
    .map((statement) => statement.moduleSpecifier.text)
    .sort();
  if (JSON.stringify(layoutModules) !== JSON.stringify(expectedLayoutModules)) {
    fail(`Layouts barrel differs from the reviewed public surface. Expected: ${expectedLayoutModules.join(', ')}; found: ${layoutModules.join(', ')}.`);
  }
}

if (JSON.stringify(Object.keys(packageJson.exports ?? {}).sort()) !== JSON.stringify(Object.keys(expectedExports).sort())) {
  fail(`Package exports differ from the reviewed public surface. Expected: ${Object.keys(expectedExports).join(', ')}.`);
} else {
  for (const [name, expected] of Object.entries(expectedExports)) {
    if (JSON.stringify(packageJson.exports[name]) !== JSON.stringify(expected)) {
      fail(`Export ${name} does not match the reviewed target: ${JSON.stringify(expected)}.`);
    }
  }
}

if (!Array.isArray(packageJson.files) || !packageJson.files.includes('dist/**')) {
  fail('package.json must include dist/** in the published files list.');
}
for (const peer of ['antd', 'react', 'react-dom']) {
  if (!packageJson.peerDependencies?.[peer]) fail(`Required shared runtime peer is missing: ${peer}.`);
  if (packageJson.dependencies?.[peer]) fail(`${peer} must not be bundled as a package dependency; keep it shared as a peer.`);
}

const configPath = path.join(packageRoot, 'tsconfig.build.json');
const configRead = ts.readConfigFile(configPath, ts.sys.readFile);
if (configRead.error) {
  fail(`Cannot read tsconfig.build.json: ${ts.flattenDiagnosticMessageText(configRead.error.messageText, '\n')}`);
}
const compilerOptions = configRead.error
  ? {}
  : ts.parseJsonConfigFileContent(configRead.config, ts.sys, packageRoot, undefined, configPath).options;

const sourceFiles = walkFiles(sourceRoot);
const manifestRows = new Map();
if (!fs.existsSync(manifestPath)) {
  fail('Missing migration/source-manifest.csv.');
} else {
  try {
    const [header, ...rows] = parseCsv(fs.readFileSync(manifestPath, 'utf8'));
    const headerIndex = new Map(header.map((value, index) => [value, index]));
    for (const required of ['package_path', 'package_sha256']) {
      if (!headerIndex.has(required)) fail(`Source manifest is missing column ${required}.`);
    }
    for (const row of rows) {
      const packagePath = row[headerIndex.get('package_path')];
      const expectedHash = row[headerIndex.get('package_sha256')];
      if (!packagePath) {
        fail('Source manifest contains an empty package_path.');
        continue;
      }
      const absolutePath = path.resolve(repositoryRoot, packagePath);
      if (!isInside(sourceRoot, absolutePath)) {
        fail(`Manifest destination is outside package src/: ${packagePath}`);
        continue;
      }
      if (manifestRows.has(absolutePath)) fail(`Duplicate manifest destination: ${packagePath}`);
      manifestRows.set(absolutePath, { packagePath, expectedHash });
      if (!fs.existsSync(absolutePath)) fail(`Manifest file is missing: ${packagePath}`);
      else if (!/^[a-f0-9]{64}$/i.test(expectedHash ?? '')) fail(`Manifest SHA-256 is missing or malformed: ${packagePath}`);
      else if (!sha256Candidates(absolutePath).has(expectedHash.toLowerCase())) {
        fail(`Manifest SHA-256 differs from staged file, including LF/CRLF forms: ${packagePath}`);
      }
    }
  } catch (error) {
    fail(`Cannot parse source manifest: ${error.message}`);
  }
}

for (const filePath of sourceFiles) {
  if (!manifestRows.has(filePath)) {
    fail(`Untracked package source/asset is absent from source manifest: ${path.relative(repositoryRoot, filePath).replaceAll(path.sep, '/')}`);
  }
  const relativeParts = path.relative(sourceRoot, filePath).split(path.sep).map((part) => part.toLowerCase());
  if (relativeParts[0] === 'features' && relativeParts.length > 2 && !allowedFeatureDirs.has(relativeParts[1])) {
    fail(`Feature directory is not part of the open package allowlist: ${path.relative(sourceRoot, filePath)}`);
  }
  if (sourceExtensions.has(path.extname(filePath).toLowerCase())) {
    const unknownPermission = findUnknownPermissionDomain(fs.readFileSync(filePath, 'utf8'));
    if (unknownPermission) {
      fail(`Permission identifier outside the open package allowlist (${unknownPermission}): ${path.relative(sourceRoot, filePath)}`);
    }
  }
}

const declaredDependencies = new Set([
  ...Object.keys(packageJson.dependencies ?? {}),
  ...Object.keys(packageJson.peerDependencies ?? {}),
  ...Object.keys(packageJson.devDependencies ?? {}),
]);
const tsFiles = sourceFiles.filter((filePath) => sourceExtensions.has(path.extname(filePath).toLowerCase()));
for (const filePath of tsFiles) {
  const relativeFile = path.relative(sourceRoot, filePath).replaceAll(path.sep, '/');
  const source = ts.createSourceFile(filePath, fs.readFileSync(filePath, 'utf8'), ts.ScriptTarget.Latest, true);
  for (const specifier of moduleSpecifiers(source)) {
    const resolved = ts.resolveModuleName(specifier, filePath, compilerOptions, ts.sys).resolvedModule?.resolvedFileName;
    if (resolved && !isNodeModulesPath(resolved)) {
      if (!isInside(sourceRoot, path.resolve(resolved))) {
        fail(`${relativeFile} resolves outside package src/: ${specifier} -> ${resolved}`);
      }
      continue;
    }

    if (isPathLike(specifier)) {
      const fallbackBase = specifier.startsWith('.') || path.isAbsolute(specifier)
        ? path.resolve(path.dirname(filePath), specifier)
        : undefined;
      const fallback = fallbackBase ? resolveLocalFile(fallbackBase) : undefined;
      if (!fallback || !isInside(sourceRoot, fallback)) {
        fail(`${relativeFile} has an unresolved or out-of-package local import: ${specifier}`);
      }
      continue;
    }

    const packageName = packageNameFor(specifier);
    if (!builtinNames.has(specifier) && !declaredDependencies.has(packageName)) {
      fail(`${relativeFile} imports undeclared runtime package ${packageName} (from ${specifier}).`);
    }
  }
}

for (const filePath of tsFiles.filter((candidate) => candidate.endsWith('.tsx'))) {
  const relativeFile = path.relative(sourceRoot, filePath).split(path.sep).join('/');
  for (const offence of findNativeControls(fs.readFileSync(filePath, 'utf8'), filePath)) {
    fail(`${relativeFile}:${offence.line} uses a native ${offence.what}; use the antd Select, DatePicker or RangePicker.`);
  }
}

if (errors.length > 0) {
  console.error(`Frontend boundary audit failed with ${errors.length} issue(s):`);
  for (const error of errors) console.error(`- ${error}`);
  process.exitCode = 1;
} else {
  console.log(JSON.stringify({
    result: 'passed',
    package: packageJson.name,
    sourceFiles: sourceFiles.length,
    importsReviewedIn: tsFiles.length,
    publicExports: Object.keys(expectedExports),
    applicationExports: [...applicationExports].sort(),
    manifestEntries: manifestRows.size,
  }, null, 2));
}
