#!/usr/bin/env node
// Checks the public documentation against the code and the repository policy.
// Usage: node scripts/check-doc-claims.mjs [--identifiers]
//
// Always runs the policy checks (exit code 1 on a violation):
//   * public docs must not link to the maintainer-only folders listed in scripts/internal/doc-check-excludes.txt;
//   * public docs must not carry AI authoring traces (attribution trailers, tool configuration files); the CLI agent
//     feature may of course name the CLIs it drives.
// Links to Decolinow/l4ri-oss are expected in this tree: the public export rewrites them to Decolinow/l4ri-oss.
// With --identifiers it also extracts backticked identifiers from the public docs (source paths, Lari:* configuration
// keys, environment variables, CLI flags, HTTP routes and PascalCase type names) and prints every one that cannot be
// found in the source tree. That list is advisory (exit code 0): review each entry, some are intentional examples.
// Relative links and anchors are checked by scripts/check-doc-links.mjs.
import { readdirSync, readFileSync, statSync, existsSync } from 'node:fs';
import { dirname, join, relative, resolve, sep, extname, basename } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const withIdentifiers = process.argv.includes('--identifiers');
const skipDirs = new Set(['.git', 'node_modules', 'bin', 'obj', 'dist', 'TestResults', 'graphify-out', '.claude', '.vitest', 'coverage']);
// Maintainer-only folders, one prefix per line. The list lives in the maintainer tooling folder, which the public
// export omits; without it (in the exported tree) nothing is excluded and nothing needs to be.
const excludesFile = join(root, 'scripts', 'internal', 'doc-check-excludes.txt');
const internalPrefixes = existsSync(excludesFile) ? readFileSync(excludesFile, 'utf8').split(/\r?\n/).map((l) => l.trim()).filter(Boolean) : [];
const sourceExtensions = new Set(['.cs', '.csproj', '.props', '.targets', '.json', '.yaml', '.yml', '.sh', '.ps1', '.mjs', '.js', '.ts', '.tsx', '.tpl', '.txt', '.slnx', '.proto', '.html', '.css', '.conf', '.toml', '.xml']);

const rel = (file) => relative(root, file).split(sep).join('/');

function* walk(dir) {
  for (const name of readdirSync(dir)) {
    if (skipDirs.has(name)) continue;
    const full = join(dir, name);
    const stat = statSync(full);
    if (stat.isDirectory()) yield* walk(full);
    else yield full;
  }
}

const allFiles = [...walk(root)];
const publicDocs = allFiles.filter((f) => f.toLowerCase().endsWith('.md') && !internalPrefixes.some((p) => rel(f).startsWith(p)));
const problems = [];

// ---- policy checks ---------------------------------------------------------------------------------------------
const aiTools = /[Cc]o-[Aa]uthored-[Bb]y|[Gg]enerated with|(written|authored|generated|drafted) (by|with) (an? )?(AI|Claude|ChatGPT|Copilot|LLM)\b|graphify-out|vibe[- ]cod/;
// Product name: prose says "Lari.AI". The only allowlisted line is the one that defines the acronym (README and banner).
// Code spans, fenced blocks, link targets, URLs and identifiers such as LARI_ENCRYPTION_KEY are not prose.
// Timeless-documentation rules (the CHANGELOG is the only page that may carry history). Docs describe what the product does and how to
// run it on a generic Linux/macOS host: no WSL (one platform note in README.md is allowed), no machine-specific run logs or dated
// verification claims, no project-status wording and no internal ticket ids.
const wslMention = /\bWSL\b|\.wslconfig|wsl\.exe/i;
const runDiary = /\b(passed|ran|run|verified|measured|taken|retaken|added|changed|removed) (in|on|at|with|over)\b[^|`]{0,60}\b20\d\d-\d\d-\d\d\b|\bon 20\d\d-\d\d-\d\d\b[^|`]{0,40}\b(pass|passed|ran|run|verified|measured)\b|\bnot (been )?run (yet|here)\b|\bhas not run\b|\bnever run\b|\bnot yet (run|done|verified|taken)\b|\bto be run\b/i;
const internalIds = /\b(?:F|H|M|P|U|S|T)-\d{2}\b|\bADR[- ]?\d{2,}\b|\bPW-\d+\b/;
const acronymDefinition = /Lifecycle for Agent Reasoning/;
const proseProductName = (line) => line.split(/(`[^`]*`|\]\([^)]*\)|https?:\/\/\S+)/).some((part, i) => i % 2 === 0 && /(?<![A-Za-z0-9_\-/.])LARI(?![A-Za-z0-9_\-])/.test(part));
for (const file of publicDocs) {
  const lines = readFileSync(file, 'utf8').split(/\r?\n/);
  let inFence = false;
  lines.forEach((line, index) => {
    const fenceLine = /^\s*(```|~~~)/.test(line);
    if (fenceLine) inFence = !inFence;
    const where = `${rel(file)}:${index + 1}`;
    for (const match of line.matchAll(/\]\(([^)\s]+)/g)) {
      const target = match[1];
      if (/^https?:/i.test(target)) continue;
      const resolved = rel(resolve(dirname(file), target.split('#')[0]));
      if (internalPrefixes.some((p) => (resolved + '/').startsWith(p) || resolved.startsWith(p))) problems.push(`${where}: public doc links to a maintainer-only path (${target})`);
    }
    if (aiTools.test(line)) problems.push(`${where}: mentions an AI coding tool`);
    if (rel(file) !== 'CHANGELOG.md') {
      if (rel(file) !== 'README.md' && wslMention.test(line)) problems.push(`${where}: mentions WSL (write generic Linux/macOS instructions; the README carries the only platform note)`);
      if (runDiary.test(line)) problems.push(`${where}: reads as a run log or status note (dated verification, "not run yet")`);
      if (internalIds.test(line)) problems.push(`${where}: carries an internal item id`);
    }
    if (!inFence && !fenceLine && !acronymDefinition.test(line) && proseProductName(line)) problems.push(`${where}: prose says "LARI"; the product name is "Lari.AI" ("LARI" stays only in the acronym definition, LARI_* names, code and URLs)`);
  });
}

if (!withIdentifiers) {
  report();
}

// ---- identifier checks -----------------------------------------------------------------------------------------
const corpusFiles = allFiles.filter((f) => sourceExtensions.has(extname(f).toLowerCase()) && !f.endsWith('package-lock.json') && !internalPrefixes.some((p) => rel(f).startsWith(p)));
let corpus = '';
const words = new Set();
for (const file of corpusFiles) {
  const text = readFileSync(file, 'utf8');
  corpus += text + '\n';
  for (const match of text.matchAll(/[A-Za-z_][A-Za-z0-9_]*/g)) words.add(match[0]);
}
const lowerWords = new Set([...words].map((w) => w.toLowerCase()));
const corpusLower = corpus.toLowerCase();
const relPaths = allFiles.map(rel);
const relPathsLower = relPaths.map((p) => p.toLowerCase());

const misses = new Map();
const note = (file, line, kind, token) => {
  const key = rel(file);
  if (!misses.has(key)) misses.set(key, []);
  misses.get(key).push(`${line}: [${kind}] ${token}`);
};

function pathExists(file, token) {
  const clean = token.replace(/^\.\//, '').replace(/[#:?].*$/, '').replace(/\/+$/, '');
  if (!clean) return true;
  if (clean.includes('*') || clean.includes('{') || clean.includes('<') || clean.includes('$')) return true;
  const fromRoot = resolve(root, clean);
  const fromDoc = resolve(dirname(file), clean);
  if (existsSync(fromRoot) || existsSync(fromDoc)) return true;
  const lower = clean.toLowerCase();
  return relPathsLower.some((p) => p === lower || p.endsWith('/' + lower) || p.includes('/' + lower + '/') || p.startsWith(lower + '/'));
}

const pathLike = /^[\w@.\-]+(\/[\w@.\-{}*<>$]+)+\/?$|^[\w\-]+\.(cs|csproj|json|ya?ml|sh|ps1|mjs|ts|tsx|md|props|slnx|proto|txt)$/;
const routeLike = /^\/(api|health|metrics|hubs|v1|ready|live)(\/[\w\-{}:.*?=&<>]*)*$/i;

for (const file of publicDocs) {
  if (rel(file) === 'CHANGELOG.md') continue;
  const lines = readFileSync(file, 'utf8').split(/\r?\n/);
  lines.forEach((line, index) => {
    for (const match of line.matchAll(/`([^`\n]+)`/g)) {
      const token = match[1].trim();
      const at = index + 1;
      if (/^Lari(\.AI)?:[\w:]+$/.test(token)) {
        const segments = token.split(':');
        const last = segments[segments.length - 1].toLowerCase();
        if (!corpusLower.includes(token.toLowerCase()) && !lowerWords.has(last)) note(file, at, 'config', token);
        continue;
      }
      if (/^[A-Z][A-Za-z0-9]+(:[A-Za-z0-9_\-]+)+$/.test(token) && !/^(Lari|Modules)\b.*:\d+$/.test(token)) {
        // A configuration key without the Lari prefix (Runtime:Tools:..., Authentication:..., Modules:openrouter:...).
        const segments = token.split(':').filter((s) => !/^\d+$/.test(s));
        if (!corpusLower.includes(token.toLowerCase()) && !segments.every((s) => lowerWords.has(s.toLowerCase()) || corpusLower.includes(':' + s.toLowerCase()) || corpusLower.includes(s.toLowerCase() + ':'))) note(file, at, 'config', token);
        continue;
      }
      if (/^I[A-Z][A-Za-z0-9]+(\(\))?$|^(Add|Map|Use)[A-Z][A-Za-z0-9]+(\(\))?$/.test(token)) {
        if (!words.has(token.replace(/\(\)$/, ''))) note(file, at, 'type', token);
        continue;
      }
      if (/^[A-Z][A-Z0-9]*(_[A-Z0-9]+)+$|^Lari(_[A-Z0-9a-z]+)*(__\w+)+$/.test(token)) {
        const alt = token.replace(/__/g, ':').toLowerCase();
        if (!words.has(token) && !corpusLower.includes(alt)) note(file, at, 'env', token);
        continue;
      }
      if (/^--[a-z][a-z0-9-]+$/.test(token)) {
        if (!corpus.includes(token)) note(file, at, 'flag', token);
        continue;
      }
      if (routeLike.test(token)) {
        const stem = token.replace(/\?.*$/, '');
        const fixed = stem.split('/').filter((s) => s && !/^[{:<]/.test(s) && !s.includes('{')).join('/');
        if (!corpusLower.includes(fixed.toLowerCase())) note(file, at, 'route', token);
        continue;
      }
      if (pathLike.test(token) && !/^https?:/.test(token)) {
        if (!pathExists(file, token)) note(file, at, 'path', token);
        continue;
      }
      if (/^[A-Z][A-Za-z0-9]{3,}(\.[A-Z][A-Za-z0-9]+)*(\(\))?$/.test(token) && /[a-z]/.test(token) && /[A-Z].*[A-Z]|\(\)$|\./.test(token)) {
        const name = token.replace(/\(\)$/, '');
        const parts = name.split('.');
        if (!parts.every((p) => words.has(p)) && !/^[A-Z][a-z]+(\.[A-Za-z]+)+$/.test(name)) note(file, at, 'type', token);
      }
    }
  });
}

if (withIdentifiers) {
  let total = 0;
  for (const [file, entries] of [...misses.entries()].sort()) {
    console.log(`\n${file}`);
    for (const entry of entries) console.log(`  ${entry}`);
    total += entries.length;
  }
  console.log(`\n${total} identifier(s) not found in the source tree across ${misses.size} file(s). Review each one: some are intentional examples.`);
}
report();

function report() {
  if (problems.length > 0) {
    console.error(problems.join('\n'));
    console.error(`\n${problems.length} documentation policy violation(s).`);
    process.exit(1);
  }
  if (!withIdentifiers) console.log(`Documentation policy checks passed for ${publicDocs.length} public Markdown files.`);
  else console.log('Documentation policy checks passed.');
  if (!withIdentifiers) process.exit(0);
}
