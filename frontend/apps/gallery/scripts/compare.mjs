#!/usr/bin/env node

/**
 * Compares a capture (capture.mjs) with the approved images in baselines/ and exits 1 on an unapproved visual change.
 *
 *   node scripts/compare.mjs <captureDir> [--update]
 *
 * The changed images are left in <captureDir>/changed with the same layout as baselines/: copy them over to approve.
 */
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { checkBaseline } from './visual.mjs';

// Dark mobile repeats what the other three already show.
const variants = ['dark-desktop-1440x900', 'light-desktop-1440x900', 'light-mobile-390x844'];

const update = process.argv.includes('--update');
const capture = process.argv.slice(2).find((argument) => !argument.startsWith('--'));
if (!capture) throw new Error('Usage: node scripts/compare.mjs <captureDir> [--update]');
const shots = { baselines: path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../baselines'), outDir: path.join(capture, 'changed'), update };

const problems = [];
let compared = 0;
for (const variant of variants) {
  const taken = fs.readdirSync(path.join(capture, variant)).filter((file) => file.endsWith('.png'));
  for (const file of taken) {
    const problem = checkBaseline(fs.readFileSync(path.join(capture, variant, file)), `${variant}/${file.slice(0, -4)}`, shots);
    if (problem) problems.push(problem);
    compared += 1;
  }
  const approved = path.join(shots.baselines, variant);
  for (const file of fs.existsSync(approved) ? fs.readdirSync(approved) : []) {
    if (taken.includes(file)) continue;
    if (update) fs.rmSync(path.join(approved, file));
    else problems.push(`visual change not approved (${variant}/${file.slice(0, -4)}): the section is gone but its image remains`);
  }
}
for (const problem of problems) console.error(problem);
console.log(`[visual] ${compared} images compared, ${problems.length} not approved.`);
if (problems.length > 0 || compared === 0) process.exitCode = 1;
