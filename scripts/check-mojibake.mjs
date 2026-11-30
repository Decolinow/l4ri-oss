#!/usr/bin/env node

/**
 * Fails when source text contains mojibake: UTF-8 text that was decoded as Windows-1252 and saved again, which turns
 * an ellipsis, a dash or a middle dot into two or three unrelated characters.
 *
 *   node scripts/check-mojibake.mjs [--fix] [root ...]
 *
 * Default roots are the frontend and Lari folders. With --fix every damaged run is decoded back to the intended
 * character (only when the bytes form valid UTF-8) and the files are rewritten in place, keeping their line endings.
 * Test projects are skipped because some tests keep a mojibake string on purpose. The patterns use unicode escapes so
 * this file does not contain the sequences it looks for.
 */
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const repositoryRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const textExtensions = new Set(['.ts', '.tsx', '.css', '.cs', '.md', '.json', '.html']);
const skippedDirectories = new Set(['node_modules', 'bin', 'obj', 'dist', 'build', '.git', 'graphify-out']);
// A lead character 0xC2/0xC3 followed by a continuation, or 0xE2 followed by a euro sign or a continuation.
const mojibake = /[ÂÃ][\u0080-¿]|â[€\u0080-¿‘-›]/;
// A whole damaged run: a lead byte shown as a letter, then one to three continuation bytes shown as Windows-1252 text.
const damagedRun = /[Â-ô][\u0080-¿ŒœŠšŸŽžƒˆ˜–-›€™]{1,3}/g;
const fix = process.argv.includes('--fix');

// Windows-1252 byte for each character in the 0x80-0x9f block that differs from Latin-1.
const windows1252 = new Map();
{
  const decoder = new TextDecoder('windows-1252');
  for (let byte = 0x80; byte <= 0x9f; byte += 1) windows1252.set(decoder.decode(Uint8Array.of(byte)), byte);
}

function repairRun(run) {
  const bytes = [];
  for (const character of run) {
    const code = character.codePointAt(0);
    if (windows1252.has(character)) bytes.push(windows1252.get(character));
    else if (code <= 0xff) bytes.push(code);
    else return run;
  }
  try {
    const decoded = new TextDecoder('utf-8', { fatal: true }).decode(Uint8Array.from(bytes));
    return decoded.length < run.length ? decoded : run;
  } catch {
    return run;
  }
}

function* walk(directory) {
  for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
    if (skippedDirectories.has(entry.name)) continue;
    const full = path.join(directory, entry.name);
    if (entry.isDirectory()) {
      if (/\.Tests?$/.test(entry.name) || entry.name === 'tests') continue;
      yield* walk(full);
    } else if (textExtensions.has(path.extname(entry.name).toLowerCase())) {
      yield full;
    }
  }
}

const args = process.argv.slice(2).filter((argument) => !argument.startsWith('--'));
const roots = args.length > 0
  ? args.map((root) => path.resolve(root))
  : [path.join(repositoryRoot, 'frontend'), path.join(repositoryRoot, 'Lari')].filter((root) => fs.existsSync(root));

const findings = [];
let repaired = 0;
for (const root of roots) {
  for (const file of walk(root)) {
    const text = fs.readFileSync(file, 'utf8');
    if (!mojibake.test(text)) continue;
    const relative = path.relative(repositoryRoot, file).split(path.sep).join('/');
    if (fix) {
      const next = text.replace(damagedRun, repairRun);
      if (next !== text) {
        fs.writeFileSync(file, next, 'utf8');
        repaired += 1;
      }
      next.split('\n').forEach((line, index) => { if (mojibake.test(line)) findings.push(relative + ':' + (index + 1)); });
    } else {
      text.split('\n').forEach((line, index) => { if (mojibake.test(line)) findings.push(relative + ':' + (index + 1)); });
    }
  }
}

if (fix) console.log('Repaired ' + repaired + ' files.');
if (findings.length > 0) {
  console.error('Mojibake found (' + findings.length + ' lines)' + (fix ? ' that could not be repaired automatically' : ' (run with --fix to repair)') + ':');
  for (const finding of findings) console.error('  ' + finding);
  process.exit(1);
}
console.log('No mojibake found.');
