#!/usr/bin/env node

/**
 * Regenerates migration/source-manifest.csv from the files under src/.
 *
 * The boundary guard (check-frontend-boundary.mjs) requires one SHA-256 row for every file under src/. Run this after
 * adding, removing or editing source files instead of editing the CSV by hand:
 *
 *   node scripts/update-source-manifest.mjs           rewrite the manifest
 *   node scripts/update-source-manifest.mjs --check   exit 1 if the manifest is out of date (writes nothing)
 *
 * Existing rows keep their order and note and are only rehashed when the file changed (a stored hash that the guard still
 * accepts, in raw, LF or CRLF form, is kept). New files are appended with the note "added"; rows of deleted files are
 * dropped. Text files the guard treats as end-of-line insensitive (.css, .svg, .ts, .tsx) get the LF-form hash.
 */
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const repositoryRoot = path.resolve(packageRoot, '..', '..', '..');
const sourceRoot = path.join(packageRoot, 'src');
const manifestPath = path.join(packageRoot, 'migration', 'source-manifest.csv');
const eolInsensitiveTextExtensions = new Set(['.css', '.svg', '.ts', '.tsx']);
const checkOnly = process.argv.includes('--check');
const CR = String.fromCharCode(13);
const LF = String.fromCharCode(10);

function walkFiles(directory) {
  if (!fs.existsSync(directory)) return [];
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const absolutePath = path.join(directory, entry.name);
    return entry.isDirectory() ? walkFiles(absolutePath) : [absolutePath];
  });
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
    } else if (character === LF || character === CR) {
      if (character === CR && source[index + 1] === LF) index += 1;
      row.push(field);
      if (row.some((value) => value.length > 0)) rows.push(row);
      row = [];
      field = '';
    } else field += character;
  }
  if (field.length > 0 || row.length > 0) {
    row.push(field);
    rows.push(row);
  }
  return rows;
}

const sha = (buffer) => crypto.createHash('sha256').update(buffer).digest('hex');

function hashCandidates(filePath) {
  const content = fs.readFileSync(filePath);
  const accepted = new Set([sha(content)]);
  let primary = sha(content);
  if (eolInsensitiveTextExtensions.has(path.extname(filePath).toLowerCase())) {
    const lf = content.toString('utf8').split(CR + LF).join(LF).split(CR).join(LF);
    primary = sha(Buffer.from(lf, 'utf8'));
    accepted.add(primary);
    accepted.add(sha(Buffer.from(lf.split(LF).join(CR + LF), 'utf8')));
  }
  return { primary, accepted };
}

const quote = (value) => '"' + String(value).split('"').join('""') + '"';

const existingRows = [];
if (fs.existsSync(manifestPath)) {
  const [header, ...rows] = parseCsv(fs.readFileSync(manifestPath, 'utf8'));
  const pathIndex = header.indexOf('package_path');
  const hashIndex = header.indexOf('package_sha256');
  const noteIndex = header.indexOf('note');
  for (const row of rows) {
    existingRows.push({ packagePath: row[pathIndex], hash: row[hashIndex], note: noteIndex >= 0 ? row[noteIndex] ?? '' : '' });
  }
}

const files = new Map(walkFiles(sourceRoot).map((filePath) => [path.relative(repositoryRoot, filePath).split(path.sep).join('/'), filePath]));
const lines = ['"package_path","package_sha256","note"'];
const added = [];
const updated = [];
const seen = new Set();
for (const row of existingRows) {
  const filePath = files.get(row.packagePath);
  if (!filePath) continue;
  seen.add(row.packagePath);
  const candidates = hashCandidates(filePath);
  const hash = candidates.accepted.has(String(row.hash).toLowerCase()) ? row.hash : candidates.primary;
  if (hash !== row.hash) updated.push(row.packagePath);
  lines.push([quote(row.packagePath), quote(hash), quote(row.note)].join(','));
}
for (const packagePath of [...files.keys()].filter((key) => !seen.has(key)).sort()) {
  added.push(packagePath);
  lines.push([quote(packagePath), quote(hashCandidates(files.get(packagePath)).primary), quote('added')].join(','));
}
const removed = existingRows.filter((row) => !files.has(row.packagePath)).map((row) => row.packagePath);
const next = lines.join(LF) + LF;

const current = fs.existsSync(manifestPath) ? fs.readFileSync(manifestPath, 'utf8').split(CR + LF).join(LF) : '';
const changed = current !== next;

if (checkOnly) {
  if (changed) {
    console.error('source-manifest.csv is out of date. Run: node scripts/update-source-manifest.mjs');
    process.exit(1);
  }
  console.log('source-manifest.csv is up to date.');
} else {
  if (changed) fs.writeFileSync(manifestPath, next, 'utf8');
  console.log((changed ? 'Updated' : 'Unchanged') + ' source-manifest.csv: ' + files.size + ' rows, ' + added.length + ' added, ' + updated.length + ' rehashed, ' + removed.length + ' removed.');
}
