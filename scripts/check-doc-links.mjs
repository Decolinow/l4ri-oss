#!/usr/bin/env node
// Validates relative Markdown links and heading anchors across the repository documentation.
// Usage: node scripts/check-doc-links.mjs [root]   (exit code 1 when a link is broken; root defaults to the repository)
import { readdirSync, readFileSync, statSync, existsSync } from 'node:fs';
import { dirname, join, relative, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = process.argv[2] ? resolve(process.argv[2]) : resolve(dirname(fileURLToPath(import.meta.url)), '..');
const skipDirs = new Set(['.git', 'node_modules', 'bin', 'obj', 'dist', 'TestResults', 'graphify-out', '.claude', 'src', '.vitest']);

function* walk(dir) {
  for (const name of readdirSync(dir)) {
    if (skipDirs.has(name)) continue;
    const full = join(dir, name);
    const stat = statSync(full);
    if (stat.isDirectory()) yield* walk(full);
    else if (name.toLowerCase().endsWith('.md')) yield full;
  }
}

function slug(heading) {
  return heading
    .trim()
    .toLowerCase()
    .replace(/<[^>]+>/g, '')
    .replace(/[`*_~]/g, '')
    .replace(/\[([^\]]*)\]\([^)]*\)/g, '$1')
    .replace(/[^\p{L}\p{N}\s-]/gu, '')
    .replace(/\s/g, '-');
}

const anchorCache = new Map();
function anchorsOf(file) {
  if (anchorCache.has(file)) return anchorCache.get(file);
  const seen = new Map();
  const anchors = new Set();
  let inFence = false;
  for (const line of readFileSync(file, 'utf8').split(/\r?\n/)) {
    if (/^\s*(```|~~~)/.test(line)) inFence = !inFence;
    if (inFence) continue;
    const match = /^#{1,6}\s+(.*?)\s*#*\s*$/.exec(line);
    if (!match) continue;
    const base = slug(match[1]);
    const count = seen.get(base) ?? 0;
    seen.set(base, count + 1);
    anchors.add(count === 0 ? base : `${base}-${count}`);
  }
  anchorCache.set(file, anchors);
  return anchors;
}

const problems = [];
let linkCount = 0;
const linkPattern = /(?<!!)\[[^\]]*\]\(([^)\s]+)(?:\s+"[^"]*")?\)/g;
const imagePattern = /!\[[^\]]*\]\(([^)\s]+)(?:\s+"[^"]*")?\)/g;

for (const file of walk(root)) {
  const text = readFileSync(file, 'utf8');
  const lines = text.split(/\r?\n/);
  let inFence = false;
  lines.forEach((line, index) => {
    if (/^\s*(```|~~~)/.test(line)) inFence = !inFence;
    if (inFence) return;
    const stripped = line.replace(/`[^`]*`/g, '');
    for (const pattern of [linkPattern, imagePattern]) {
      pattern.lastIndex = 0;
      let match;
      while ((match = pattern.exec(stripped))) {
        const target = match[1];
        if (/^(https?:|mailto:|tel:|#?$)/i.test(target) && !target.startsWith('#')) continue;
        linkCount++;
        const [pathPart, anchor] = target.split('#');
        const targetFile = pathPart ? resolve(dirname(file), decodeURIComponent(pathPart)) : file;
        const where = `${relative(root, file).split(sep).join('/')}:${index + 1}`;
        if (!existsSync(targetFile)) {
          problems.push(`${where}: missing target ${target}`);
          continue;
        }
        if (anchor && statSync(targetFile).isFile() && targetFile.toLowerCase().endsWith('.md')) {
          if (!anchorsOf(targetFile).has(decodeURIComponent(anchor).toLowerCase())) {
            problems.push(`${where}: missing anchor #${anchor} in ${relative(root, targetFile).split(sep).join('/')}`);
          }
        }
      }
    }
  });
}

if (problems.length > 0) {
  console.error(problems.join('\n'));
  console.error(`\n${problems.length} broken link(s) out of ${linkCount} checked.`);
  process.exit(1);
}
console.log(`All ${linkCount} relative Markdown links and anchors resolve.`);
