// Copies the captured images of OUT_DIR to docs/screenshots/ui under the numbers of the gallery (maintainer helper): node copy-out.mjs <out dir> <repository root>
// The numbers and file names come from gallery-data.mjs. Images marked "Kept from ..." (the first-access form and the reasoning card) are never overwritten.
import fs from 'node:fs'; import path from 'node:path';
import { SHOTS } from './gallery-data.mjs';
const [out, root] = process.argv.slice(2);
const pad = (n) => String(n).padStart(2, '0');
let copied = 0; const missing = [];
SHOTS.forEach((s, i) => {
  const [slug, stem, , , , , , data] = s;
  if (String(data).startsWith('Kept from') || slug === 'access-first-access' || slug === 'chat-thinking') return; // the reasoning card comes from the offline local-echo client
  const src = path.join(out, slug + '.png'); if (!fs.existsSync(src)) { missing.push(slug); return; }
  const size = fs.statSync(src).size; if (size > 250 * 1024) console.log('LARGE', slug, Math.round(size / 1024), 'KB');
  fs.copyFileSync(src, path.join(root, 'docs/screenshots/ui', `${pad(i + 1)}-${stem}.png`)); copied++;
});
console.log(`copied ${copied}`); if (missing.length) console.log('MISSING (kept as they were):', missing.join(', '));
