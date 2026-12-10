#!/usr/bin/env node

/**
 * Acceptance measurement for "no list scrolls sideways". Serves the built gallery and, for each section, window width and theme,
 * measures in a real browser:
 *   1. the page itself does not scroll horizontally;
 *   2. no element inside the section is an inner scroller (overflow-x auto or scroll with scrollWidth > clientWidth), except the
 *      explicit allow-list (code blocks and charts); a table or a list is never on that list;
 *   3. no control is cut (overflow hidden or clip, scrollWidth > clientWidth, with a button, link or field inside);
 *   4. no visible element ends beyond the window (a closed drawer is not visible, so it does not count);
 *   5. every row action button of a record row is fully inside the window.
 *
 *   node scripts/measure-no-hscroll.mjs <outDir> [--chrome <path>] [--sections id,id] [--widths 390,768] [--skip-build] [--port 4174]
 *
 * The browser comes from --chrome, LARI_CHROME_PATH or CHROME_PATH, otherwise a system Chrome in a standard location. The exit
 * code is 1 when any measurement fails. Nothing is written outside <outDir>.
 */
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright-core';

const appRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const distRoot = path.join(appRoot, 'dist');

const DEFAULT_SECTIONS = ['lari-adaptive-lists', 'lari-data-table', 'lari-row-actions', 'lari-audit-trail', 'composed-table-page'];
const DEFAULT_WIDTHS = [390, 768, 992, 1024, 1280, 1920];
const THEMES = ['light', 'dark'];
/** Elements that may scroll inside themselves: code blocks and charts. Tables and lists are never allowed. */
const ALLOWED_SCROLLERS = 'pre, code, svg, canvas, .lari-code-block, .lari-chart';

function parseArguments(argv) {
  const options = { out: null, chrome: null, sections: DEFAULT_SECTIONS, widths: DEFAULT_WIDTHS, skipBuild: false, port: 4174 };
  for (let i = 0; i < argv.length; i += 1) {
    const argument = argv[i];
    if (argument === '--chrome') options.chrome = argv[++i];
    else if (argument === '--sections') options.sections = argv[++i].split(',').filter(Boolean);
    else if (argument === '--widths') options.widths = argv[++i].split(',').map(Number).filter(Boolean);
    else if (argument === '--port') options.port = Number(argv[++i]);
    else if (argument === '--skip-build') options.skipBuild = true;
    else if (!argument.startsWith('--') && !options.out) options.out = argument;
    else throw new Error(`Unknown argument: ${argument}`);
  }
  if (!options.out) throw new Error('Usage: node scripts/measure-no-hscroll.mjs <outDir> [--chrome <path>] [--sections ids] [--widths list] [--skip-build]');
  return options;
}

function findChrome(explicit) {
  const candidates = [
    explicit,
    process.env.LARI_CHROME_PATH,
    process.env.CHROME_PATH,
    'C:/Program Files/Google/Chrome/Application/chrome.exe',
    'C:/Program Files (x86)/Google/Chrome/Application/chrome.exe',
    '/usr/bin/google-chrome',
    '/usr/bin/google-chrome-stable',
    '/usr/bin/chromium',
    '/usr/bin/chromium-browser',
    '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  ].filter(Boolean);
  const found = candidates.find((candidate) => fs.existsSync(candidate));
  if (!found) throw new Error('No Chrome found. Pass --chrome <path> or set LARI_CHROME_PATH.');
  return found;
}

const mime = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.json': 'application/json', '.svg': 'image/svg+xml', '.woff2': 'font/woff2', '.woff': 'font/woff', '.png': 'image/png' };

function serveDist(port) {
  const server = http.createServer((request, response) => {
    const pathname = decodeURIComponent(new URL(request.url, 'http://localhost').pathname);
    const requested = path.normalize(path.join(distRoot, pathname === '/' ? 'index.html' : pathname));
    const file = requested.startsWith(distRoot) && fs.existsSync(requested) && fs.statSync(requested).isFile() ? requested : path.join(distRoot, 'index.html');
    response.writeHead(200, { 'Content-Type': mime[path.extname(file)] ?? 'application/octet-stream' });
    fs.createReadStream(file).pipe(response);
  });
  return new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(port, '127.0.0.1', () => resolve(server));
  });
}

/** Runs in the page. Mirrors the measureHorizontalScroll function of the design document. */
function measureInPage({ sectionId, allowed }) {
  const root = document.querySelector(`[data-section="${sectionId}"]`) ?? document.body;
  const vw = document.documentElement.clientWidth;
  const offenders = [];
  const describe = (node) => `${node.tagName.toLowerCase()}${node.className && typeof node.className === 'string' ? `.${node.className.trim().split(/\s+/).slice(0, 3).join('.')}` : ''}`;
  if (document.documentElement.scrollWidth > vw + 1) offenders.push({ type: 'page', detail: `scrollWidth ${document.documentElement.scrollWidth} > ${vw}` });
  for (const node of root.querySelectorAll('*')) {
    const style = getComputedStyle(node);
    if (style.display === 'none' || style.visibility === 'hidden') continue;
    const rect = node.getBoundingClientRect();
    if (!rect.width && !rect.height) continue;
    const inAllowed = node.closest(allowed) !== null;
    if (!inAllowed && rect.right > vw + 1) offenders.push({ type: 'beyond-viewport', detail: `${describe(node)} right ${Math.round(rect.right)} > ${vw}` });
    if (!inAllowed && ['auto', 'scroll'].includes(style.overflowX) && node.scrollWidth > node.clientWidth + 1) {
      offenders.push({ type: 'inner-scroller', detail: `${describe(node)} scrollWidth ${node.scrollWidth} > ${node.clientWidth}` });
    }
    if (!inAllowed && ['hidden', 'clip'].includes(style.overflowX) && node.scrollWidth > node.clientWidth + 1 && node.querySelector('button, a, input, select')) {
      offenders.push({ type: 'clipped-controls', detail: `${describe(node)} scrollWidth ${node.scrollWidth} > ${node.clientWidth}` });
    }
  }
  for (const button of root.querySelectorAll('.lari-dt-row .ant-btn, .lari-dt-table__row .ant-btn')) {
    const rect = button.getBoundingClientRect();
    if (rect.width && (rect.left < -1 || rect.right > vw + 1)) offenders.push({ type: 'row-action-outside', detail: `${describe(button)} ${Math.round(rect.left)}..${Math.round(rect.right)} of ${vw}` });
  }
  return { width: vw, offenders: offenders.slice(0, 12), count: offenders.length };
}

const options = parseArguments(process.argv.slice(2));
const outDir = path.resolve(options.out);
if (!options.skipBuild) {
  const npm = process.platform === 'win32' ? 'npm.cmd' : 'npm';
  const result = spawnSync(npm, ['run', 'build'], { cwd: appRoot, stdio: 'inherit', shell: process.platform === 'win32' });
  if (result.status !== 0) throw new Error('Gallery build failed.');
}
if (!fs.existsSync(path.join(distRoot, 'index.html'))) throw new Error('dist/index.html is missing. Build the gallery first.');
fs.mkdirSync(outDir, { recursive: true });

const server = await serveDist(options.port);
const base = `http://127.0.0.1:${options.port}/`;
const browser = await chromium.launch({ executablePath: findChrome(options.chrome), args: ['--no-sandbox'] });
const results = [];

try {
  for (const theme of THEMES) {
    for (const width of options.widths) {
      const context = await browser.newContext({ viewport: { width, height: 900 }, colorScheme: theme, deviceScaleFactor: 1 });
      await context.addInitScript((mode) => { try { localStorage.setItem('lari.theme-mode', mode); } catch { /* storage unavailable */ } }, theme);
      for (const sectionId of options.sections) {
        const page = await context.newPage();
        const entry = { theme, width, section: sectionId, pass: false, count: 0, offenders: [], error: null };
        try {
          await page.goto(`${base}#/${sectionId}`, { waitUntil: 'networkidle' });
          await page.waitForSelector(`[data-section="${sectionId}"]`, { state: 'attached', timeout: 15000 });
          await page.waitForTimeout(700);
          // Open every row detail so the expanded content is measured too.
          for (const toggle of await page.$$('.lari-dt-toggle')) await toggle.click().catch(() => undefined);
          await page.waitForTimeout(150);
          const measured = await page.evaluate(measureInPage, { sectionId, allowed: ALLOWED_SCROLLERS });
          entry.count = measured.count;
          entry.offenders = measured.offenders;
          entry.pass = measured.count === 0;
        } catch (error) {
          entry.error = String(error).slice(0, 300);
        }
        results.push(entry);
        await page.close();
      }
      await context.close();
    }
  }
} finally {
  await browser.close();
  server.close();
}

const failed = results.filter((entry) => !entry.pass);
fs.writeFileSync(path.join(outDir, 'no-hscroll.json'), `${JSON.stringify({ sections: options.sections, widths: options.widths, themes: THEMES, failed: failed.length, results }, null, 2)}\n`);
for (const entry of failed) console.log(`FAIL ${entry.theme} ${entry.width}px ${entry.section}: ${entry.error ?? entry.offenders.map((offender) => `${offender.type} ${offender.detail}`).join('; ')}`);
console.log(`[no-hscroll] ${results.length} measurements, ${failed.length} failed. Output: ${outDir}`);
if (failed.length > 0) process.exitCode = 1;
