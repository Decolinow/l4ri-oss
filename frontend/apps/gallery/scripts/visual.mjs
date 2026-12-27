// Compares a screenshot with its approved baseline, a PNG committed to the repository. No dependencies: it reads the
// 8-bit, non-interlaced RGB and RGBA files that Chromium writes.
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { inflateSync } from 'node:zlib';

export function decodePng(file) {
  let width = 0, height = 0, bytes = 0;
  const data = [];
  for (let at = 8; at < file.length; at += 12 + file.readUInt32BE(at)) {
    const type = file.toString('latin1', at + 4, at + 8);
    const chunk = file.subarray(at + 8, at + 8 + file.readUInt32BE(at));
    if (type === 'IHDR') {
      width = chunk.readUInt32BE(0);
      height = chunk.readUInt32BE(4);
      bytes = { 2: 3, 6: 4 }[chunk[9]];
      if (chunk[8] !== 8 || !bytes || chunk[12] !== 0) throw new Error('unsupported PNG format');
    } else if (type === 'IDAT') data.push(chunk);
  }
  const raw = inflateSync(Buffer.concat(data));
  const line = width * bytes;
  const pixels = Buffer.alloc(line * height);
  for (let y = 0; y < height; y += 1) {
    const filter = raw[y * (line + 1)];
    for (let x = 0; x < line; x += 1) {
      const out = y * line + x;
      const a = x >= bytes ? pixels[out - bytes] : 0;
      const b = y ? pixels[out - line] : 0;
      const c = y && x >= bytes ? pixels[out - line - bytes] : 0;
      const p = a + b - c;
      const paeth = Math.abs(p - a) <= Math.abs(p - b) && Math.abs(p - a) <= Math.abs(p - c) ? a : Math.abs(p - b) <= Math.abs(p - c) ? b : c;
      pixels[out] = raw[y * (line + 1) + 1 + x] + [0, a, b, (a + b) >> 1, paeth][filter];
    }
  }
  return { width, height, bytes, pixels };
}

/** Null when the images match. A pixel differs when a channel moves more than `delta`; `ratio` of them may differ. */
export function difference(expected, actual, { delta = 24, ratio = 0.0005 } = {}) {
  const [a, b] = [decodePng(expected), decodePng(actual)];
  if (a.width !== b.width || a.height !== b.height) return `size ${a.width}x${a.height} became ${b.width}x${b.height}`;
  let changed = 0;
  for (let i = 0; i < a.width * a.height; i += 1) {
    for (let channel = 0; channel < 3; channel += 1) {
      if (Math.abs(a.pixels[i * a.bytes + channel] - b.pixels[i * b.bytes + channel]) > delta) { changed += 1; break; }
    }
  }
  return changed > a.width * a.height * ratio ? `${changed} pixels changed` : null;
}

/**
 * Null when `actual` is approved. With `update` it becomes the baseline. Otherwise a missing or different baseline is
 * reported and the new image is written to `outDir`, from where it can be copied over the baseline to approve it.
 */
export function checkBaseline(actual, name, { baselines, outDir, update = false }) {
  const baseline = join(baselines, `${name}.png`);
  const problem = existsSync(baseline) ? difference(readFileSync(baseline), actual) : 'no approved baseline';
  if (!problem) return null;
  const target = update ? baseline : join(outDir, `${name}.png`);
  mkdirSync(dirname(target), { recursive: true });
  writeFileSync(target, actual);
  return update ? null : `visual change not approved (${name}): ${problem}. New image: ${target}`;
}
